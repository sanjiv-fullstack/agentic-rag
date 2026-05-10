// =====================================================================================
// AgenticRagMcpServer — SINGLE SOURCE OF TRUTH for all tool metadata
// =====================================================================================
//
// This is the ONLY place where tool names, descriptions, and parameter schemas live.
// No duplication anywhere else in the solution.
//
// WHO READS THESE ATTRIBUTES?
//   1. MCP protocol framework — builds the tools/list response for any MCP client
//      (Claude, VS Code Copilot) that connects to /mcp
//   2. AgenticRAG.Api (AgentOrchestrator) — calls McpClient.ListToolsAsync() at startup
//      to get AITool objects from this server and registers them directly with GPT-4o-mini.
//      Zero separate proxy descriptions required.
//
// ADDING A NEW TOOL:
//   1. Create the implementation class in AgenticRAG.Tools/Tools/
//   2. Register it as a Singleton in Program.cs
//   3. Add a method here with [McpServerTool] + [Description]
//   → Both GPT and external MCP clients pick it up automatically on next restart.
// =====================================================================================
using System.ComponentModel;
using AgenticRAG.Tools.Tools;
using ModelContextProtocol.Server;

namespace AgenticRAG.Tools.McpServer;

public class AgenticRagMcpServer(
    DocumentSearchTool searchTool,
    SqlQueryTool sqlTool,
    ImageCitationTool imageTool,
    WebSearchTool webSearchTool)
{
    // ── Tool 1: Document Search ────────────────────────────────────────────────────
    [McpServerTool(Name = "search_documents", ReadOnly = true),
     Description("Search company documents (contracts, policies, reports, procedures). " +
                 "Returns relevant text passages with source document names.")]
    public Task<string> SearchDocumentsAsync(
        [Description("The search query — be specific about what you're looking for")] string query,
        [Description("Number of results to return (default 5, max 10)")] int topK = 5)
        => searchTool.SearchDocumentsAsync(query, topK);

    // ── Tool 2: SQL Query ──────────────────────────────────────────────────────────
    [McpServerTool(Name = "query_sql", ReadOnly = true),
     Description("Query structured business data from SQL Server using SELECT statements. " +
                 "Available views: vw_BillingOverview, vw_ContractSummary, vw_InvoiceDetail, vw_VendorAnalysis. " +
                 "Use for billing data, invoice details, vendor financial information.")]
    public Task<string> QuerySqlAsync(
        [Description("A SELECT SQL query using ONLY the allowed views. " +
                     "Example: SELECT VendorName, Amount FROM vw_BillingOverview WHERE VendorName LIKE '%Contoso%'")] string sqlQuery)
        => sqlTool.QuerySqlAsync(sqlQuery);

    // ── Tool 3: Schema Discovery ───────────────────────────────────────────────────
    [McpServerTool(Name = "get_schema", ReadOnly = true),
     Description("Get column names and types for available SQL views. Call this FIRST if unsure about column names.")]
    public Task<string> GetSchemaAsync()
        => sqlTool.GetSchemaAsync();

    // ── Tool 4: Document Images ────────────────────────────────────────────────────
    [McpServerTool(Name = "get_document_images", ReadOnly = true),
     Description("Get downloadable image URLs (charts, diagrams, tables) from a document.")]
    public Task<string> GetDocumentImagesAsync(
        [Description("Document filename (e.g., 'acme-contract.pdf')")] string documentName,
        [Description("Optional: specific page number to get images from")] int? pageNumber = null)
        => imageTool.GetDocumentImagesAsync(documentName, pageNumber);

    // ── Tool 5: Web Search ─────────────────────────────────────────────────────────
    [McpServerTool(Name = "search_web", ReadOnly = true),
     Description("Search the public internet for latest/public information using Google web search.")]
    public Task<string> SearchWebAsync(
        [Description("Web search query")] string query,
        [Description("Number of results to return (default 5, max 10)")] int topK = 5,
        CancellationToken cancellationToken = default)
        => webSearchTool.SearchWebAsync(query, topK, cancellationToken);
}
