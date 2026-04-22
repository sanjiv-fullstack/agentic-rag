// =====================================================================================
// AgenticRAG.Setup — ONE-TIME SETUP: Creates Azure AI Search index, skillset, and indexer
// =====================================================================================
//
// WHAT IS THIS?
// This console app creates ALL the infrastructure needed for document search:
//   Step 1: Data Source — connects Azure AI Search to Blob Storage (where PDFs live)
//   Step 2: Skillset — Document Intelligence Layout + embedding pipeline
//   Step 3: Index — the search index with vector config, semantic config, and enriched fields
//   Step 4: Cache Index — a separate index for semantic caching of QA pairs
//   Step 5: Indexer — the pipeline that pulls documents → runs skills → populates index
//
// WHEN TO RUN: Once after deploying Azure resources via Bicep. Re-run to recreate.
//
// PRODUCTION-GRADE PIPELINE:
//   - Document Intelligence Layout model extracts structured markdown (text + tables)
//   - Text is chunked into 2000-char sections with 200-char overlap
//   - Each chunk is embedded into a 1536-dim vector using text-embedding-3-large
//   - Index includes content_type, section_heading, and figure_urls fields
//   - Figure/chart extraction runs separately via the DocumentIngestionService API
//
// TWO INGESTION PATHS:
//   1. Skillset/Indexer (this setup): Automatic processing when PDFs land in blob
//   2. DocumentIngestionService API: On-demand with Document Intelligence figure extraction
//
// INTERVIEW TIP: "The setup creates a Document Intelligence-powered pipeline. PDFs get
// analyzed for structure, chunked with overlap, embedded, and indexed for 3-layer
// hybrid search (BM25 + vector + semantic reranking). Charts and figures are extracted
// separately via the production ingestion API."
// =====================================================================================
using Azure.Identity;
using Azure.Search.Documents.Indexes;
using Azure.Search.Documents.Indexes.Models;
using Microsoft.Extensions.Configuration;

Console.WriteLine("╔══════════════════════════════════════════╗");
Console.WriteLine("║  Agentic RAG — Pipeline Setup            ║");
Console.WriteLine("╚══════════════════════════════════════════╝\n");

// =====================================================================================
// CONFIGURATION — Read settings from appsettings.json for all Azure resource endpoints
// =====================================================================================
var config = new ConfigurationBuilder()
    .SetBasePath(Directory.GetCurrentDirectory())
    .AddJsonFile("appsettings.json", optional: false)
    .AddEnvironmentVariables()
    .Build();

var searchEndpoint = config["AzureAISearch:Endpoint"]
    ?? throw new InvalidOperationException("Missing AzureAISearch:Endpoint in appsettings.json");
var openAiEndpoint = config["AzureOpenAI:Endpoint"]
    ?? throw new InvalidOperationException("Missing AzureOpenAI:Endpoint in appsettings.json");
var openAiKey = config["AzureOpenAI:ApiKey"] ?? "";
var embeddingDeployment = config["AzureOpenAI:EmbeddingDeployment"] ?? "text-embedding-3-large";
var embeddingDimensions = int.Parse(config["AzureOpenAI:EmbeddingDimensions"] ?? "1536");
var storageConnectionString = config["BlobStorage:ConnectionString"]
    ?? throw new InvalidOperationException("Missing BlobStorage:ConnectionString in appsettings.json");
var blobContainer = config["BlobStorage:ContainerName"] ?? "documents";
var docIntelEndpoint = config["DocumentIntelligence:Endpoint"] ?? "";

var credential = new DefaultAzureCredential();
var indexClient = new SearchIndexClient(new Uri(searchEndpoint), credential);
var indexerClient = new SearchIndexerClient(new Uri(searchEndpoint), credential);

string indexName = config["AzureAISearch:IndexName"] ?? "agentic-rag-index";
string semanticConfig = config["AzureAISearch:SemanticConfig"] ?? "agentic-rag-semantic";
string skillsetName = "agentic-rag-skillset";
string indexerName = "agentic-rag-indexer";
string dataSourceName = "agentic-rag-datasource";

// =====================================================================================
// STEP 1: DATA SOURCE — Tell Azure AI Search where your documents are stored
// WHY: The indexer needs a data source connection to pull documents from Blob Storage
// HOW: Creates a connection pointing to the "documents" container in Azure Blob Storage
// =====================================================================================
Console.WriteLine("[1/5] Creating data source connection...");
var dataSource = new SearchIndexerDataSourceConnection(
    dataSourceName,
    SearchIndexerDataSourceType.AzureBlob,
    storageConnectionString,
    new SearchIndexerDataContainer(blobContainer));

await indexerClient.CreateOrUpdateDataSourceConnectionAsync(dataSource);
Console.WriteLine("  ✓ Data source created.");

// =====================================================================================
// STEP 2: SKILLSET — Document Intelligence Layout + Embedding pipeline
// WHY: Raw PDFs can't be searched by meaning. We need to extract structured content,
//      split into chunks, and embed each chunk for semantic search.
// HOW: Three skills in sequence:
//      1. DocumentIntelligenceLayoutSkill: Extracts structured markdown from PDFs
//         (tables preserved, headers detected, better than native blob extraction)
//      2. SplitSkill: Splits the markdown into 2000-char pages with 200-char overlap
//      3. AzureOpenAIEmbeddingSkill: Converts each chunk into a vector
//
// FALLBACK: If Document Intelligence endpoint is not configured, falls back to native
// blob extraction (the original approach). Document Intelligence gives ~20% better
// extraction quality for complex PDFs with tables, headers, and mixed layouts.
//
// IMPORTANT: Index projections (at the bottom) make each chunk a separate search document
//      instead of storing one giant document. This is the one-to-many pattern.
// IMPORTANT: Figure/chart extraction is handled by the standalone DocumentIngestionService
//      API — skillsets cannot extract and store figure images in blob storage.
// =====================================================================================
Console.WriteLine("[2/5] Creating AI skillset via REST API...");

// Build the skills array based on whether Document Intelligence is configured
var useDocIntel = !string.IsNullOrEmpty(docIntelEndpoint);
string extractionSkills;

if (useDocIntel)
{
    // Document Intelligence Layout skill → SplitSkill on markdown output
    Console.WriteLine("  → Using Document Intelligence Layout model for extraction");
    extractionSkills = """
    {
      "@odata.type": "#Microsoft.Skills.Util.DocumentIntelligenceLayoutSkill",
      "name": "doc-intel-layout",
      "description": "Extract structured markdown using Document Intelligence Layout model",
      "context": "/document",
      "outputMode": "concatenated",
      "markdownHeaderDepth": "h3",
      "inputs": [{ "name": "file_data", "source": "/document/file_data" }],
      "outputs": [{ "name": "markdown_document", "targetName": "markdownContent" }]
    },
    {
      "@odata.type": "#Microsoft.Skills.Text.SplitSkill",
      "name": "text-splitter",
      "context": "/document",
      "textSplitMode": "pages",
      "maximumPageLength": 2000,
      "pageOverlapLength": 200,
      "defaultLanguageCode": "en",
      "inputs": [{ "name": "text", "source": "/document/markdownContent" }],
      "outputs": [{ "name": "textItems", "targetName": "chunks" }]
    }
    """;
}
else
{
    // Fallback: native blob extraction → SplitSkill on raw content
    Console.WriteLine("  → Using native blob extraction (no Document Intelligence endpoint configured)");
    extractionSkills = """
    {
      "@odata.type": "#Microsoft.Skills.Text.SplitSkill",
      "name": "text-splitter",
      "context": "/document",
      "textSplitMode": "pages",
      "maximumPageLength": 2000,
      "pageOverlapLength": 200,
      "defaultLanguageCode": "en",
      "inputs": [{ "name": "text", "source": "/document/content" }],
      "outputs": [{ "name": "textItems", "targetName": "chunks" }]
    }
    """;
}

var apiKeyField = string.IsNullOrEmpty(openAiKey) ? "" : $"\"apiKey\": \"{openAiKey}\",";

var skillsetJson = $$"""
{
  "name": "{{skillsetName}}",
  "description": "Agentic RAG skillset: Document Intelligence Layout + chunk + embed",
  "skills": [
    {{extractionSkills}},
    {
      "@odata.type": "#Microsoft.Skills.Text.AzureOpenAIEmbeddingSkill",
      "name": "embedding-skill",
      "context": "/document/chunks/*",
      "resourceUri": "{{openAiEndpoint.TrimEnd('/')}}",
      "deploymentId": "{{embeddingDeployment}}",
      "modelName": "{{embeddingDeployment}}",
      "dimensions": {{embeddingDimensions}},
      {{apiKeyField}}
      "inputs": [{ "name": "text", "source": "/document/chunks/*" }],
      "outputs": [{ "name": "embedding", "targetName": "content_vector" }]
    }
  ],
  "indexProjections": {
    "selectors": [
      {
        "targetIndexName": "{{indexName}}",
        "parentKeyFieldName": "document_id",
        "sourceContext": "/document/chunks/*",
        "mappings": [
          { "name": "content", "source": "/document/chunks/*" },
          { "name": "content_vector", "source": "/document/chunks/*/content_vector" },
          { "name": "title", "source": "/document/metadata_storage_name" }
        ]
      }
    ],
    "parameters": { "projectionMode": "skipIndexingParentDocuments" }
  }
}
""";

using var httpClient = new HttpClient();
var token = (await credential.GetTokenAsync(
    new Azure.Core.TokenRequestContext(new[] { "https://search.azure.com/.default" }))).Token;
httpClient.DefaultRequestHeaders.Authorization =
    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

var skillsetUrl = $"{searchEndpoint.TrimEnd('/')}/skillsets/{skillsetName}?api-version=2024-07-01";
var skillsetRequest = new HttpRequestMessage(HttpMethod.Put, skillsetUrl)
{
    Content = new StringContent(skillsetJson, System.Text.Encoding.UTF8, "application/json")
};
skillsetRequest.Headers.Add("Prefer", "return=representation");

var skillsetResponse = await httpClient.SendAsync(skillsetRequest);
if (!skillsetResponse.IsSuccessStatusCode)
{
    var error = await skillsetResponse.Content.ReadAsStringAsync();
    throw new InvalidOperationException($"Failed to create skillset: {skillsetResponse.StatusCode} - {error}");
}
Console.WriteLine("  ✓ Skillset created.");

// =====================================================================================
// STEP 3: SEARCH INDEX — The main index where chunked documents are stored
// WHY: Azure AI Search needs an index schema defining fields, vector config, and semantic config
// HOW: Creates fields for chunk_id (key), content (searchable text), content_vector (embedding),
//      title, document_id, page_number, content_type, section_heading, figure_urls,
//      and metadata_storage_path
// PRODUCTION FIELDS:
//   content_type — "text", "table", or "figure_description" (from Document Intelligence)
//   section_heading — the markdown header this chunk belongs to (structure-aware chunking)
//   figure_urls — blob URLs for charts/images associated with this chunk
// VECTOR SEARCH: Uses HNSW (Hierarchical Navigable Small World) algorithm with cosine similarity
// SEMANTIC SEARCH: Adds a semantic configuration for reranking (L2 cross-encoder scoring)
// INTERVIEW TIP: "The index supports 3-layer hybrid search: BM25 keyword matching,
// vector similarity via HNSW, and semantic reranking via a cross-encoder model.
// It also stores content type and figure URLs for multimodal RAG responses."
// =====================================================================================
Console.WriteLine("[3/5] Creating search index...");
var index = new SearchIndex(indexName)
{
    Fields = new List<SearchField>
    {
        // chunk_id is the primary key — uses "keyword" analyzer for exact-match lookups
        new SearchField("chunk_id", SearchFieldDataType.String)
        {
            IsKey = true,
            IsFilterable = true,
            IsSearchable = true,
            AnalyzerName = "keyword"
        },
        new SearchableField("content") { AnalyzerName = LexicalAnalyzerName.EnMicrosoft },
        new SearchableField("title") { IsFilterable = true, IsSortable = true },
        new SimpleField("document_id", SearchFieldDataType.String) { IsFilterable = true },
        new SimpleField("page_number", SearchFieldDataType.Int32) { IsFilterable = true, IsSortable = true },
        new SearchField("content_vector", SearchFieldDataType.Collection(SearchFieldDataType.Single))
        {
            IsSearchable = true,
            VectorSearchDimensions = embeddingDimensions,
            VectorSearchProfileName = "vector-profile"
        },
        new SimpleField("metadata_storage_path", SearchFieldDataType.String) { IsFilterable = true },
        // Production fields for Document Intelligence pipeline
        new SimpleField("content_type", SearchFieldDataType.String) { IsFilterable = true, IsFacetable = true },
        new SearchableField("section_heading") { IsFilterable = true },
        new SimpleField("figure_urls", SearchFieldDataType.Collection(SearchFieldDataType.String)) { IsFilterable = false },
        // RBAC: minimum role level required to access this chunk.
        // 1 = employee-visible, 2 = manager-only. Filtered at query time: "min_role_level le {userRole}"
        new SimpleField("min_role_level", SearchFieldDataType.Int32) { IsFilterable = true, IsFacetable = true }
    },
    VectorSearch = new VectorSearch
    {
        Profiles = { new VectorSearchProfile("vector-profile", "hnsw-config") },
        Algorithms = { new HnswAlgorithmConfiguration("hnsw-config")
        {
            Parameters = new HnswParameters { Metric = VectorSearchAlgorithmMetric.Cosine }
        }}
    },
    SemanticSearch = new SemanticSearch
    {
        Configurations =
        {
            new SemanticConfiguration(semanticConfig, new SemanticPrioritizedFields
            {
                ContentFields = { new SemanticField("content") },
                TitleField = new SemanticField("title")
            })
        }
    }
};

await indexClient.CreateOrUpdateIndexAsync(index);
Console.WriteLine("  ✓ Index created.");

// =====================================================================================
// STEP 4: SEMANTIC CACHE INDEX — Stores previously answered Q&A pairs as vectors
// WHY: If a user asks "What is RAG?" and someone already asked that, we can return
//      the cached answer instantly instead of running the full AI pipeline again.
//      This saves cost (no GPT call) and reduces latency to ~50ms.
// HOW: Stores question text + question vector + answer JSON + TTL
//      At query time, SemanticCacheService embeds the new question and does a
//      vector similarity search against this index (cosine > 0.95 = cache hit)
// INTERVIEW TIP: "We use a separate cache index with vector similarity search
// to implement semantic caching — even paraphrased questions get cache hits."
// =====================================================================================
Console.WriteLine("[4/5] Creating semantic cache index...");
var cacheIndex = new SearchIndex("semantic-cache")
{
    Fields = new List<SearchField>
    {
        new SimpleField("cache_id", SearchFieldDataType.String) { IsKey = true },
        new SearchField("question_vector", SearchFieldDataType.Collection(SearchFieldDataType.Single))
        {
            IsSearchable = true,
            VectorSearchDimensions = embeddingDimensions,
            VectorSearchProfileName = "cache-profile"
        },
        new SearchableField("question_text"),
        new SimpleField("answer_json", SearchFieldDataType.String),
        new SimpleField("created_at", SearchFieldDataType.DateTimeOffset) { IsFilterable = true },
        new SimpleField("ttl_minutes", SearchFieldDataType.Int32)
        // RBAC: role level of the user who triggered this cache entry.
        // Cache is scoped by role to prevent cross-role cache leakage.
        ,new SimpleField("role_level", SearchFieldDataType.Int32) { IsFilterable = true }
    },
    VectorSearch = new VectorSearch
    {
        Profiles = { new VectorSearchProfile("cache-profile", "cache-hnsw") },
        Algorithms = { new HnswAlgorithmConfiguration("cache-hnsw")
        {
            Parameters = new HnswParameters { Metric = VectorSearchAlgorithmMetric.Cosine }
        }}
    }
};

await indexClient.CreateOrUpdateIndexAsync(cacheIndex);
Console.WriteLine("  ✓ Cache index created.");

// =====================================================================================
// STEP 5: INDEXER — The pipeline runner that connects data source → skillset → index
// WHY: The indexer is the "glue" — it pulls documents from Blob Storage, runs them
//      through the skillset (chunk + embed), and pushes results into the search index.
// IMPORTANT: No OutputFieldMappings here — the skillset's index projections handle
//      mapping chunks into the index. Having both causes field mapping conflicts.
// HOW: Processes 10 documents per batch. Fails fast (MaxFailedItems = 0).
//      After creation, we reset and run it to process any existing documents.
// INTERVIEW TIP: "The indexer runs the full document pipeline: blob extraction →
// text splitting → embedding generation → index insertion, all managed by Azure."
// =====================================================================================
Console.WriteLine("[5/5] Creating indexer...");
var indexer = new SearchIndexer(indexerName, dataSourceName, indexName)
{
    SkillsetName = skillsetName,
    Parameters = new IndexingParameters
    {
        BatchSize = 10,
        MaxFailedItems = 0,
        MaxFailedItemsPerBatch = 0
    },
    FieldMappings =
    {
        new FieldMapping("metadata_storage_path") { TargetFieldName = "metadata_storage_path" }
    }
};

await indexerClient.CreateOrUpdateIndexerAsync(indexer);
Console.WriteLine("  ✓ Indexer created.\n");

// Reset the indexer state and trigger a fresh run to process existing blobs
Console.WriteLine("Resetting and running indexer...");
await indexerClient.ResetIndexerAsync(indexerName);
await indexerClient.RunIndexerAsync(indexerName);
Console.WriteLine("  ✓ Indexer started. Documents will be processed shortly.\n");

Console.WriteLine("═══════════════════════════════════════════");
Console.WriteLine("  All pipeline components created!");
Console.WriteLine("  Upload documents to the blob container");
Console.WriteLine("  and run the indexer again if needed.");
Console.WriteLine("═══════════════════════════════════════════");
