// =====================================================================================
// Program.cs — AgenticRAG.Tools (MCP Tool Server)
// =====================================================================================
//
// PURPOSE: This app has ONE job — expose the 4 AI tools via the MCP protocol.
// It is NOT an API, NOT an orchestrator. It only serves tool requests.
//
// WHO CALLS THIS?
//   AgenticRAG.Api (via McpToolProxyService) → HTTP /mcp → this app → real tool
//   External MCP clients (Claude, VS Code Copilot) → HTTP /mcp → this app → real tool
//
// ENDPOINTS (minimal — no controllers, no swagger):
//   /mcp    — MCP protocol (tool discovery + tool invocation)
//   /health — health check for the orchestration tier to probe
// =====================================================================================

using Azure.AI.OpenAI;
using Azure.Identity;
using Azure.Search.Documents;
using Azure.Storage.Blobs;
using AgenticRAG.Core.Configuration;
using AgenticRAG.Tools.McpServer;
using AgenticRAG.Tools.Tools;

var builder = WebApplication.CreateBuilder(args);

// ── Configuration ──────────────────────────────────────────────────────────────────
var searchSettings   = builder.Configuration.GetSection("AzureAISearch").Get<AzureAISearchSettings>()!;
var openAiSettings   = builder.Configuration.GetSection("AzureOpenAI").Get<AzureOpenAISettings>()!;
var sqlSettings      = builder.Configuration.GetSection("SqlServer").Get<SqlServerSettings>()!;
var blobSettings     = builder.Configuration.GetSection("BlobStorage").Get<BlobStorageSettings>()!;
var webSearchSettings = builder.Configuration.GetSection("GoogleWebSearch").Get<GoogleWebSearchSettings>()!;

builder.Services.AddSingleton(searchSettings);
builder.Services.AddSingleton(openAiSettings);
builder.Services.AddSingleton(sqlSettings);
builder.Services.AddSingleton(blobSettings);
builder.Services.AddSingleton(webSearchSettings);

// ── Azure clients ──────────────────────────────────────────────────────────────────
// DefaultAzureCredential = no secrets in config. Uses Managed Identity on Azure,
// VS/CLI login locally.
var credential = new DefaultAzureCredential();

var openAiClient = new AzureOpenAIClient(new Uri(openAiSettings.Endpoint), credential);
builder.Services.AddSingleton(openAiClient);

var searchClient = new SearchClient(
    new Uri(searchSettings.Endpoint),
    searchSettings.IndexName,
    credential);
builder.Services.AddSingleton(searchClient);

var docEmbeddingClient = openAiClient.GetEmbeddingClient(openAiSettings.EmbeddingDeployment);
builder.Services.AddSingleton(docEmbeddingClient);

var blobServiceClient = new BlobServiceClient(
    new Uri($"https://{blobSettings.AccountName}.blob.core.windows.net"), credential);
builder.Services.AddSingleton(blobServiceClient);

// Named HttpClient for web search — IHttpClientFactory avoids socket exhaustion and
// correctly handles DNS TTL via SocketsHttpHandler pooling.
builder.Services.AddHttpClient("GoogleSearch", client =>
{
    client.Timeout = TimeSpan.FromSeconds(10);
    client.DefaultRequestHeaders.Add("Accept", "application/json");
});

// ── Tool registrations ─────────────────────────────────────────────────────────────
// These are the concrete implementations. AgenticRagMcpServer delegates to them.
builder.Services.AddSingleton<DocumentSearchTool>();
builder.Services.AddSingleton<SqlQueryTool>();
builder.Services.AddSingleton<ImageCitationTool>();
builder.Services.AddSingleton<WebSearchTool>();

// ── MCP Server ─────────────────────────────────────────────────────────────────────
// Registers AgenticRagMcpServer and maps /mcp.
// AgenticRagMcpServer is the SINGLE source of truth for tool metadata.
// Its [McpServerTool] + [Description] attributes are used both for:
//   1. External MCP client discovery (this app's /mcp)
//   2. GPT tool schema — AgenticRAG.Api calls ListToolsAsync() at startup
//      and registers the same tools with AIFunctionFactory automatically.
builder.Services.AddMcpServer()
    .WithTools<AgenticRagMcpServer>()
    .WithHttpTransport();

builder.Services.AddHealthChecks();

var app = builder.Build();

app.MapMcp("/mcp");
app.MapHealthChecks("/health");

app.Run();
