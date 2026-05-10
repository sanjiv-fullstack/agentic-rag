// =====================================================================================
// DocumentSearchTool — AI TOOL: Searches company documents using Azure AI Search
// =====================================================================================
//
// WHAT IS THIS?
// This is one of the agent's TOOLS — when GPT-4o decides it needs document content
// (contracts, policies, reports), it calls this tool. The tool searches Azure AI Search
// using a 3-layer hybrid retrieval strategy:
//
// HOW DOES HYBRID SEARCH WORK? (3 layers, each catches what others miss)
//   Layer 1: BM25 (keyword) — traditional text matching ("invoice number 12345")
//   Layer 2: Vector (HNSW)  — semantic meaning matching ("payment obligations" ≈ "amounts due")
//   Layer 3: Semantic Rerank — Microsoft's cross-encoder reranks the combined results
//   Result: Best of both worlds — exact keywords AND semantic understanding
//
// THE FLOW:
//   1. User asks: "What are the payment terms in Contoso's contract?"
//   2. GPT-4o decides to call SearchDocumentsAsync (via dynamic MCP tools)
//   3. This tool embeds the query into a vector using text-embedding-3-large
//   4. Sends hybrid search to Azure AI Search (BM25 + vector + semantic rerank)
//   5. Returns top-K results formatted as "[DocSource N]" for GPT-4o to cite
// =====================================================================================
using Azure.Search.Documents;
using Azure.Search.Documents.Models;
using AgenticRAG.Core.Configuration;
using OpenAI.Embeddings;

namespace AgenticRAG.Tools.Tools;

public class DocumentSearchTool
{
    private readonly SearchClient _searchClient;
    private readonly EmbeddingClient _embeddingClient;
    private readonly string _semanticConfig;
    private readonly int _embeddingDimensions;

    public DocumentSearchTool(SearchClient searchClient, EmbeddingClient embeddingClient,
        AzureAISearchSettings searchSettings, AzureOpenAISettings openAiSettings)
    {
        _searchClient = searchClient;
        _embeddingClient = embeddingClient;
        _semanticConfig = searchSettings.SemanticConfig;
        _embeddingDimensions = openAiSettings.EmbeddingDimensions;
    }

    public async Task<string> SearchDocumentsAsync(string query, int topK = 5)
    {
        Console.WriteLine($"[DocumentSearchTool] SearchDocumentsAsync called with query='{query}'");
        try
        {
            topK = Math.Clamp(topK, 1, 10);

            var embeddingOptions = new EmbeddingGenerationOptions { Dimensions = _embeddingDimensions };
            var embeddingResult = await _embeddingClient.GenerateEmbeddingAsync(query, embeddingOptions);
            ReadOnlyMemory<float> queryVector = embeddingResult.Value.ToFloats();

            var options = new SearchOptions
            {
                Size = topK,
                Filter = AccessContext.BuildSearchFilter(),
                QueryType = SearchQueryType.Semantic,
                SemanticSearch = new SemanticSearchOptions
                {
                    SemanticConfigurationName = _semanticConfig,
                    QueryCaption = new QueryCaption(QueryCaptionType.Extractive)
                },
                VectorSearch = new VectorSearchOptions
                {
                    Queries =
                    {
                        new VectorizedQuery(queryVector)
                        {
                            KNearestNeighborsCount = topK * 2,
                            Fields = { "content_vector" }
                        }
                    }
                },
                Select = { "chunk_id", "content", "title" }
            };

            var response = await _searchClient.SearchAsync<SearchDocument>(query, options);
            var results = new List<string>();
            int index = 1;

            await foreach (var result in response.Value.GetResultsAsync())
            {
                var title = result.Document.GetString("title");
                var content = result.Document.GetString("content");
                var score = result.SemanticSearch?.RerankerScore ?? result.Score ?? 0;

                results.Add($"[DocSource {index}] (Title: {title}, Score: {score:F2})\n{content}");
                index++;
            }

            var output = results.Count > 0
                ? string.Join("\n\n---\n\n", results)
                : "No relevant documents found for this query.";
            Console.WriteLine($"[DocumentSearchTool] Returning {results.Count} results");
            return output;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[DocumentSearchTool] ERROR: {ex.GetType().Name}: {ex.Message}");
            return $"[DocSearch Error] Document search failed: {ex.Message}";
        }
    }
}
