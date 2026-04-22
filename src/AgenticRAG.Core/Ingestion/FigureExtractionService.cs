// =====================================================================================
// FigureExtractionService — Extracts charts/diagrams from PDFs via Document Intelligence
// =====================================================================================
//
// WHAT IS THIS?
// When Document Intelligence analyzes a PDF with the Layout model, it identifies figures
// (charts, diagrams, graphs, photos). This service extracts those figures as cropped
// PNG images and stores them in Azure Blob Storage for the ImageCitationTool to serve.
//
// HOW IT WORKS:
//   1. Document Intelligence returns figure metadata (bounding regions, captions)
//   2. We request the cropped figure image via GetAnalyzeResultFigure API
//   3. Each image is uploaded to blob: {docName}/page{N}-figure{id}.png
//   4. ImageCitationTool later generates SAS URLs for these images
//
// WHY SEPARATE SERVICE?
// Figure extraction is I/O-heavy (downloading images, uploading blobs). Isolating it
// makes the pipeline easier to test, retry on failure, and scale independently.
//
// INTERVIEW TIP: "We extract figures from PDFs using Document Intelligence's Layout
// model. Each chart/diagram gets stored as a separate blob image with metadata,
// enabling multimodal RAG responses with inline visuals."
// =====================================================================================
using Azure.AI.DocumentIntelligence;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using AgenticRAG.Core.Configuration;
using Microsoft.Extensions.Logging;

namespace AgenticRAG.Core.Ingestion;

public class FigureExtractionService
{
    private readonly DocumentIntelligenceClient _docIntelClient;
    private readonly BlobServiceClient _blobClient;
    private readonly string _imageContainer;
    private readonly int _maxFigures;
    private readonly ILogger<FigureExtractionService> _logger;

    public FigureExtractionService(
        DocumentIntelligenceClient docIntelClient,
        BlobServiceClient blobClient,
        BlobStorageSettings blobSettings,
        DocumentIntelligenceSettings docIntelSettings,
        ILogger<FigureExtractionService> logger)
    {
        _docIntelClient = docIntelClient;
        _blobClient = blobClient;
        _imageContainer = blobSettings.ImageContainerName;
        _maxFigures = docIntelSettings.MaxFiguresPerDocument;
        _logger = logger;
    }

    /// <summary>
    /// Extracts figures from a Document Intelligence analysis result and stores them in blob storage.
    /// Returns metadata about each extracted figure including its blob URL.
    /// </summary>
    public async Task<List<ExtractedFigure>> ExtractAndStoreFiguresAsync(
        AnalyzeResult analyzeResult,
        string operationId,
        string documentName,
        CancellationToken ct = default)
    {
        var figures = new List<ExtractedFigure>();

        if (analyzeResult.Figures == null || analyzeResult.Figures.Count == 0)
        {
            _logger.LogInformation("No figures detected in {Document}", documentName);
            return figures;
        }

        var container = _blobClient.GetBlobContainerClient(_imageContainer);
        await container.CreateIfNotExistsAsync(cancellationToken: ct);

        var docPrefix = Path.GetFileNameWithoutExtension(documentName);
        int processed = 0;

        foreach (var figure in analyzeResult.Figures)
        {
            if (processed >= _maxFigures)
            {
                _logger.LogWarning("Reached max figures limit ({Max}) for {Document}", _maxFigures, documentName);
                break;
            }

            try
            {
                var pageNum = figure.BoundingRegions is { Count: > 0 }
                    ? figure.BoundingRegions[0].PageNumber : 0;
                var blobName = $"{docPrefix}/page{pageNum}-figure{figure.Id}.png";

                // Request the cropped figure image from Document Intelligence
                var imageResponse = await _docIntelClient.GetAnalyzeResultFigureAsync(
                    "prebuilt-layout", operationId, figure.Id, ct);

                var imageData = imageResponse.Value;

                // Upload to blob storage with content type metadata
                var blobClient = container.GetBlobClient(blobName);
                await blobClient.UploadAsync(
                    imageData.ToStream(),
                    new BlobUploadOptions
                    {
                        HttpHeaders = new BlobHttpHeaders { ContentType = "image/png" },
                        Metadata = new Dictionary<string, string>
                        {
                            ["sourceDocument"] = documentName,
                            ["pageNumber"] = pageNum.ToString(),
                            ["caption"] = figure.Caption?.Content ?? "",
                            ["figureId"] = figure.Id
                        }
                    },
                    ct);

                figures.Add(new ExtractedFigure
                {
                    FigureId = figure.Id,
                    Caption = figure.Caption?.Content ?? "",
                    PageNumber = pageNum,
                    BlobPath = blobName,
                    BlobUrl = blobClient.Uri.ToString(),
                    SizeBytes = imageData.ToMemory().Length
                });

                processed++;
                _logger.LogDebug("Extracted figure {FigureId} from page {Page} of {Document}",
                    figure.Id, pageNum, documentName);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to extract figure {FigureId} from {Document}",
                    figure.Id, documentName);
            }
        }

        _logger.LogInformation("Extracted {Count}/{Total} figures from {Document}",
            figures.Count, analyzeResult.Figures.Count, documentName);

        return figures;
    }
}
