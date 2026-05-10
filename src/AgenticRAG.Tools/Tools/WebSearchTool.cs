// =====================================================================================
// WebSearchTool — AI TOOL: Searches the public internet via Google Custom Search API
// =====================================================================================
//
// SECURITY MODEL:
//   1. Query length capped at 500 chars — prevents oversized URL construction
//   2. API key/CX never logged — only the sanitized query is written to logs
//   3. No raw exception messages returned to the LLM — generic error strings only
//   4. Result URLs validated as well-formed absolute URIs before surfacing to LLM
//   5. Google CSE HTTP-200 error body parsed — quota/auth errors handled specifically
//
// HTTP CLIENT PATTERN:
//   Uses IHttpClientFactory with named client "GoogleSearch" (10s timeout, configured
//   in Program.cs). This avoids socket exhaustion from long-lived HttpClient instances
//   and correctly respects DNS TTL on the underlying SocketsHttpHandler.
// =====================================================================================
using System.Net;
using System.Text.Json;
using AgenticRAG.Core.Configuration;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;

namespace AgenticRAG.Tools.Tools;

public class WebSearchTool
{
    // Named HttpClient registered in Program.cs with Timeout = 10 s
    private const string ClientName    = "GoogleSearch";
    private const int    MaxQueryChars = 500;   // Google CSE URL limit is 2048 chars total; keep queries sane
    private const int    MaxResults    = 10;

    private readonly IHttpClientFactory       _httpClientFactory;
    private readonly GoogleWebSearchSettings  _settings;
    private readonly ILogger<WebSearchTool>   _logger;

    public WebSearchTool(
        IHttpClientFactory      httpClientFactory,
        GoogleWebSearchSettings settings,
        ILogger<WebSearchTool>  logger)
    {
        _httpClientFactory = httpClientFactory;
        _settings          = settings;
        _logger            = logger;
    }

    public async Task<string> SearchWebAsync(
        string query,
        int topK = 5,
        CancellationToken cancellationToken = default)
    {
        // ── Input validation ─────────────────────────────────────────────────────────
        if (string.IsNullOrWhiteSpace(query))
            return "[WebSource] No results: query was empty.";

        if (string.IsNullOrWhiteSpace(_settings.ApiKey) || string.IsNullOrWhiteSpace(_settings.SearchEngineId))
        {
            _logger.LogWarning("Google CSE credentials are not configured.");
            return "[WebSource] Web search is not configured. Contact your administrator.";
        }

        topK = Math.Clamp(topK, 1, MaxResults);

        // Truncate oversized queries — prevents 414 URI Too Long from Google
        if (query.Length > MaxQueryChars)
        {
            _logger.LogDebug("Web search query truncated from {Original} to {Max} chars.", query.Length, MaxQueryChars);
            query = query[..MaxQueryChars];
        }

        // ── Build request URL ────────────────────────────────────────────────────────
        // QueryHelpers.AddQueryString handles RFC 3986 percent-encoding for every value.
        // Google CSE requires the API key as a query parameter — this is by design.
        var requestUrl = QueryHelpers.AddQueryString(_settings.Endpoint, new Dictionary<string, string?>
        {
            ["key"] = _settings.ApiKey,
            ["cx"]  = _settings.SearchEngineId,
            ["q"]   = query,
            ["num"] = topK.ToString()
        });

        _logger.LogDebug("Executing web search: query='{Query}' topK={TopK}.", query, topK);

        try
        {
            // IHttpClientFactory: returns a pooled handler; avoids socket exhaustion.
            using var http     = _httpClientFactory.CreateClient(ClientName);
            using var response = await http.GetAsync(requestUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            // ── Per-status-code handling ─────────────────────────────────────────────
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                _logger.LogWarning("Google CSE rate limit exceeded (429).");
                return "[WebSource] Web search temporarily unavailable (rate limit). Try again shortly.";
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                _logger.LogError("Google CSE authentication failed (HTTP {Status}).", (int)response.StatusCode);
                return "[WebSource] Web search authentication failed. Contact your administrator.";
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Google CSE returned HTTP {Status}.", (int)response.StatusCode);
                return $"[WebSource] Web search returned an error ({(int)response.StatusCode}). Try rephrasing the query.";
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return ParseSearchResults(body, query);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Web search cancelled for query '{Query}'.", query);
            return "[WebSource] Web search was cancelled.";
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Network error during web search for query '{Query}'.", query);
            return "[WebSource] Web search encountered a network error. Try again or use document search instead.";
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Failed to parse Google CSE response for query '{Query}'.", query);
            return "[WebSource] Web search returned an unreadable response. Try again.";
        }
    }

    // ── Response parsing ─────────────────────────────────────────────────────────────
    // Separated from the HTTP call to keep concerns clean and enable unit testing.
    private string ParseSearchResults(string responseBody, string query)
    {
        using var doc  = JsonDocument.Parse(responseBody);
        var       root = doc.RootElement;

        // Google CSE can return HTTP 200 with an "error" object for quota/key errors
        if (root.TryGetProperty("error", out var apiError))
        {
            var code    = apiError.TryGetProperty("code",    out var c) ? c.GetInt32().ToString() : "?";
            var message = apiError.TryGetProperty("message", out var m) ? m.GetString() ?? "unknown" : "unknown";
            _logger.LogError("Google CSE API error {Code}: {Message}", code, message);
            // Do not surface the raw API message — it may contain quota/key information
            return $"[WebSource] Google search API error ({code}). Contact your administrator.";
        }

        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            _logger.LogDebug("No web results returned for query '{Query}'.", query);
            return "[WebSource] No web results found for this query.";
        }

        var results = new List<string>();
        int index   = 1;

        foreach (var item in items.EnumerateArray())
        {
            var title   = item.TryGetProperty("title",   out var t) ? t.GetString() ?? "Untitled" : "Untitled";
            var link    = item.TryGetProperty("link",    out var l) ? l.GetString() ?? ""          : "";
            var snippet = item.TryGetProperty("snippet", out var s) ? s.GetString() ?? ""          : "";

            // Validate the URL is a well-formed absolute URI before surfacing it to the LLM
            if (!Uri.IsWellFormedUriString(link, UriKind.Absolute))
                link = "[URL unavailable]";

            results.Add($"[WebSource {index}] {title}\nURL: {link}\nSnippet: {snippet}");
            index++;
        }

        return results.Count > 0
            ? string.Join("\n\n---\n\n", results)
            : "[WebSource] No web results found for this query.";
    }
}
