// =====================================================================================
// DocumentIngestionService — Production-grade PDF ingestion via Azure Document Intelligence
// =====================================================================================
//
// WHAT IS THIS?
// The MAIN ORCHESTRATOR for the document ingestion pipeline. Processes PDFs end-to-end:
//   Step 1: Download PDF from Blob Storage
//   Step 2: Analyze with Document Intelligence Layout model (text + tables + figures)
//   Step 3: Extract figure/chart images and store in blob (FigureExtractionService)
//   Step 4: Chunk content structure-aware (StructuredChunkingService)
//   Step 5: Generate embeddings in batches (Azure OpenAI text-embedding-3-large)
//   Step 6: Push chunks to Azure AI Search index (merge-or-upload)
//
// WHY STANDALONE PIPELINE (vs. Skillset-only)?
// The Azure AI Search skillset handles basic text extraction automatically. But for
// production-grade ingestion with chart/image extraction, we need the standalone pipeline:
//   1. Figure extraction — skillsets can't extract and store figure images
//   2. Structure-aware chunking — markdown sections > fixed-size character splits
//   3. Full control — retry logic, batch embedding, detailed logging
//   4. On-demand processing — API endpoint for reprocessing specific documents
//
// BOTH PIPELINES COEXIST:
//   - Skillset pipeline: Automatic indexing when new blobs appear (basic text)
//   - This pipeline: On-demand processing with figure extraction (production-grade)
//   Both write to the same search index, using merge-or-upload to avoid conflicts.
//
// INTERVIEW TIP: "We have two ingestion paths: a managed skillset for automatic text
// indexing, and a standalone Document Intelligence pipeline for production-grade
// processing with chart/image extraction and structure-aware chunking."
// =====================================================================================
using System.Diagnostics;
using Azure;
using Azure.AI.DocumentIntelligence;
using Azure.Search.Documents;
using Azure.Search.Documents.Models;
using Azure.Storage.Blobs;
using AgenticRAG.Core.Configuration;
using Microsoft.Extensions.Logging;
using OpenAI.Embeddings;

namespace AgenticRAG.Core.Ingestion;

public class DocumentIngestionService
{
    private readonly DocumentIntelligenceClient _docIntelClient;
    private readonly SearchClient _searchClient;
    private readonly EmbeddingClient _embeddingClient;
    private readonly BlobServiceClient _blobClient;
    private readonly FigureExtractionService _figureService;
    private readonly StructuredChunkingService _chunkingService;
    private readonly DocumentIntelligenceSettings _docIntelSettings;
    private readonly AzureOpenAISettings _openAiSettings;
    private readonly BlobStorageSettings _blobSettings;
    private readonly ILogger<DocumentIngestionService> _logger;

    public DocumentIngestionService(
        DocumentIntelligenceClient docIntelClient,
        SearchClient searchClient,
        EmbeddingClient embeddingClient,
        BlobServiceClient blobClient,
        FigureExtractionService figureService,
        StructuredChunkingService chunkingService,
        DocumentIntelligenceSettings docIntelSettings,
        AzureOpenAISettings openAiSettings,
        BlobStorageSettings blobSettings,
        ILogger<DocumentIngestionService> logger)
    {
        _docIntelClient = docIntelClient;
        _searchClient = searchClient;
        _embeddingClient = embeddingClient;
        _blobClient = blobClient;
        _figureService = figureService;
        _chunkingService = chunkingService;
        _docIntelSettings = docIntelSettings;
        _openAiSettings = openAiSettings;
        _blobSettings = blobSettings;
        _logger = logger;
    }

    // =====================================================================================
    // ProcessDocumentAsync — Process a single PDF through the full pipeline
    // =====================================================================================
    public async Task<IngestionResult> ProcessDocumentAsync(
        string documentName, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var result = new IngestionResult { DocumentName = documentName };

        _logger.LogInformation("Starting ingestion for {Document}", documentName);

        try
        {
            // ── Step 1: Download PDF from Blob Storage ──────────────────
            var container = _blobClient.GetBlobContainerClient(_blobSettings.ContainerName);
            var blobClient = container.GetBlobClient(documentName);

            if (!await blobClient.ExistsAsync(ct))
            {
                result.Errors.Add($"Document '{documentName}' not found in '{_blobSettings.ContainerName}' container");
                return result;
            }

            _logger.LogInformation("[Step 1/6] Downloading {Document} from blob storage", documentName);
            var download = await blobClient.DownloadContentAsync(ct);
            var pdfBytes = download.Value.Content;

            // ── Step 2: Analyze with Document Intelligence Layout model ─
            _logger.LogInformation("[Step 2/6] Analyzing {Document} with Document Intelligence Layout model", documentName);

            // AnalyzeDocumentOptions requires (modelId, bytesSource) in SDK 1.0.0
            var options = new AnalyzeDocumentOptions(_docIntelSettings.ModelId, pdfBytes)
            {
                OutputContentFormat = DocumentContentFormat.Markdown
            };
            options.Output.Add(AnalyzeOutputOption.Figures);

            Operation<AnalyzeResult> operation = await _docIntelClient.AnalyzeDocumentAsync(
                WaitUntil.Completed,
                options,
                ct);

            var analyzeResult = operation.Value;
            result.TotalPages = analyzeResult.Pages?.Count ?? 0;
            result.TablesExtracted = analyzeResult.Tables?.Count ?? 0;
            result.FiguresExtracted = analyzeResult.Figures?.Count ?? 0;

            _logger.LogInformation("Document Intelligence analysis: {Pages} pages, {Tables} tables, {Figures} figures",
                result.TotalPages, result.TablesExtracted, result.FiguresExtracted);

            // ── Step 3: Extract figures/charts → store in blob storage ──
            _logger.LogInformation("[Step 3/6] Extracting {Figures} figures from {Document}",
                result.FiguresExtracted, documentName);

            var figures = await _figureService.ExtractAndStoreFiguresAsync(
                analyzeResult, operation.Id, documentName, ct);
            result.ImagesStored = figures.Count;

            // ── Step 4: Chunk the document (structure-aware) ────────────
            _logger.LogInformation("[Step 4/6] Chunking {Document} using markdown structure", documentName);

            var chunks = _chunkingService.ChunkDocument(analyzeResult, documentName, figures);
            result.TextChunks = chunks.Count;

            if (chunks.Count == 0)
            {
                result.Warnings.Add("No content chunks generated — document may be empty or image-only");
                return result;
            }

            _logger.LogInformation("Generated {Chunks} chunks ({Text} text, {Table} table, {Figure} figure)",
                chunks.Count,
                chunks.Count(c => c.ContentType == "text"),
                chunks.Count(c => c.ContentType == "table"),
                chunks.Count(c => c.ContentType == "figure_description"));

            // ── Step 5: Generate embeddings in batches ──────────────────
            _logger.LogInformation("[Step 5/6] Generating embeddings for {Count} chunks", chunks.Count);
            await GenerateEmbeddingsAsync(chunks, ct);

            // ── Step 6: Push to Azure AI Search index ───────────────────
            _logger.LogInformation("[Step 6/6] Indexing {Count} chunks in Azure AI Search", chunks.Count);
            await IndexChunksAsync(chunks, ct);
            result.ChunksIndexed = chunks.Count;

            _logger.LogInformation("Successfully ingested {Document}: {Chunks} chunks, {Images} images in {Ms}ms",
                documentName, chunks.Count, figures.Count, sw.ElapsedMilliseconds);
        }
        catch (RequestFailedException ex) when (ex.Status == 429)
        {
            _logger.LogError(ex, "Rate limited during ingestion of {Document}", documentName);
            result.Errors.Add($"Rate limited by Azure service: {ex.Message}. Retry after cooling down.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to process document {Document}", documentName);
            result.Errors.Add($"{ex.GetType().Name}: {ex.Message}");
        }

        sw.Stop();
        result.DurationMs = sw.ElapsedMilliseconds;
        return result;
    }

    // =====================================================================================
    // ProcessAllDocumentsAsync — Process all PDFs in the blob container
    // =====================================================================================
    public async Task<BatchIngestionResult> ProcessAllDocumentsAsync(
        bool reprocess = false, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var batch = new BatchIngestionResult();
        var container = _blobClient.GetBlobContainerClient(_blobSettings.ContainerName);

        _logger.LogInformation("Starting batch ingestion of all PDFs in '{Container}'",
            _blobSettings.ContainerName);

        await foreach (var blob in container.GetBlobsAsync(cancellationToken: ct))
        {
            // Only process PDF files
            if (!blob.Name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                continue;

            batch.TotalDocuments++;
            var result = await ProcessDocumentAsync(blob.Name, ct);
            batch.Results.Add(result);

            if (result.Success) batch.Succeeded++;
            else batch.Failed++;
        }

        sw.Stop();
        batch.TotalDurationMs = sw.ElapsedMilliseconds;

        _logger.LogInformation("Batch ingestion complete: {Succeeded}/{Total} succeeded in {Ms}ms",
            batch.Succeeded, batch.TotalDocuments, batch.TotalDurationMs);

        return batch;
    }

    // =====================================================================================
    // GenerateEmbeddingsAsync — Batch embed all chunk texts using text-embedding-3-large
    // Processes in configurable batch sizes to respect Azure OpenAI rate limits.
    // =====================================================================================
    private async Task GenerateEmbeddingsAsync(List<DocumentChunk> chunks, CancellationToken ct)
    {
        int batchSize = _docIntelSettings.EmbeddingBatchSize;
        var options = new EmbeddingGenerationOptions { Dimensions = _openAiSettings.EmbeddingDimensions };

        for (int i = 0; i < chunks.Count; i += batchSize)
        {
            var batch = chunks.Skip(i).Take(batchSize).ToList();
            var texts = batch.Select(c => c.Content).ToList();

            var embeddings = await _embeddingClient.GenerateEmbeddingsAsync(texts, options, ct);

            for (int j = 0; j < batch.Count; j++)
            {
                batch[j].ContentVector = embeddings.Value[j].ToFloats();
            }

            _logger.LogDebug("Embedded batch {Start}-{End} of {Total}",
                i + 1, Math.Min(i + batchSize, chunks.Count), chunks.Count);
        }
    }

    // =====================================================================================
    // IndexChunksAsync — Push chunks to Azure AI Search using merge-or-upload
    // Merge-or-upload ensures existing documents are updated, not duplicated.
    // =====================================================================================
    private async Task IndexChunksAsync(List<DocumentChunk> chunks, CancellationToken ct)
    {
        int batchSize = _docIntelSettings.IndexBatchSize;

        for (int i = 0; i < chunks.Count; i += batchSize)
        {
            var batch = chunks.Skip(i).Take(batchSize).Select(c =>
            {
                var doc = new SearchDocument(new Dictionary<string, object>
                {
                    ["chunk_id"] = c.ChunkId,
                    ["content"] = c.Content,
                    ["title"] = c.Title,
                    ["document_id"] = c.DocumentId,
                    ["page_number"] = c.PageNumber,
                    ["content_type"] = c.ContentType,
                    ["section_heading"] = c.SectionHeading,
                    // RBAC: role level filter — employee(1) sees only level-1 chunks,
                    // manager(2) sees level-1 + level-2. Filter: "min_role_level le {userRole}"
                    ["min_role_level"] = c.MinRoleLevel
                });

                // Add vector field
                if (c.ContentVector.HasValue)
                    doc["content_vector"] = c.ContentVector.Value.ToArray();

                // Add figure URLs if present
                if (c.FigureUrls.Count > 0)
                    doc["figure_urls"] = c.FigureUrls;

                return doc;
            }).ToList();

            await _searchClient.MergeOrUploadDocumentsAsync(batch, cancellationToken: ct);

            _logger.LogDebug("Indexed batch {Start}-{End} of {Total}",
                i + 1, Math.Min(i + batchSize, chunks.Count), chunks.Count);
        }
    }
}
