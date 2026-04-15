// =====================================================================================
// AgentController — THE ONLY REST ENDPOINT for the entire Agentic RAG system
// =====================================================================================
//
// WHAT IS THIS?
// The API has just ONE endpoint: POST /api/agent/ask
// The frontend sends a question → this controller hands it to the Orchestrator →
// and returns the answer with citations, tool usage, PII stats, and metadata.
//
// WHY ONLY ONE ENDPOINT?
// This is a "thin controller" pattern — the controller does ZERO business logic.
// All the intelligence (tool calling, caching, reflection, PII) lives in AgentOrchestrator.
// The controller just validates input and passes it through.
//
// ERROR HANDLING STRATEGY (Two Layers):
// Layer 1 (here): Catches agent pipeline failures → returns a friendly AgentResponse with error info
// Layer 2 (GlobalExceptionMiddleware): Catches truly unexpected crashes → returns RFC 7807 JSON
//
// INTERVIEW TIP: "We use a thin controller pattern — the controller only validates and delegates.
// All RAG logic is in the Orchestrator, making it testable without HTTP concerns."
// =====================================================================================
using AgenticRAG.Core.Agents;
using AgenticRAG.Core.Models;
using AgenticRAG.Core.Observability;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json;

namespace AgenticRAG.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AgentController : ControllerBase
{
    private readonly AgentOrchestrator _orchestrator;
    private readonly ILogger<AgentController> _logger;

    public AgentController(AgentOrchestrator orchestrator, ILogger<AgentController> logger)
    {
        _orchestrator = orchestrator;
        _logger = logger;
    }

    // POST /api/agent/ask — The single entry point for all questions
    // Request body: { "question": "...", "sessionId": "...", "topK": 5 }
    // Response: { "answer": "...", "textCitations": [...], "toolsUsed": [...], ... }
    [HttpPost("ask")]
    public async Task<ActionResult<AgentResponse>> Ask([FromBody] AgentRequest request)
    {
        // Basic validation — the question is the only required field
        if (string.IsNullOrWhiteSpace(request.Question))
            return BadRequest("Question is required.");

        // Log only first 100 chars to avoid PII leaking into logs
        _logger.LogInformation("Received question: {Question}", request.Question[..Math.Min(100, request.Question.Length)]);

        try
        {
            // Hand off to the Orchestrator — this triggers the entire pipeline:
            // Cache check → Memory → Tool calling → Generation → Reflection → Cache → Memory
            var response = await _orchestrator.ProcessAsync(request);
            return Ok(response);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Agent pipeline failed for session {SessionId}", request.SessionId);

            // Return a structured error response instead of an ugly 500.
            // The frontend can display: "Something went wrong, please try again."
            // Meanwhile, the error is logged with session ID for debugging.
            return StatusCode(500, new AgentResponse
            {
                Answer = "I encountered an error processing your request. Please try again.",
                SessionId = request.SessionId ?? "",
                Errors = new List<AgentError>
                {
                    new()
                    {
                        ToolName = "AgentPipeline",
                        ErrorType = "PipelineFailure",
                        Message = "The agent pipeline encountered an unexpected error.",
                        Recovered = false
                    }
                }
            });
        }
    }

    // POST /api/agent/feedback — Record user thumbs up/down on an answer
    // This is the GROUND TRUTH signal for evaluating answer quality.
    // Metrics: positive/negative counters in Azure Monitor, correlated with reflection scores.
    // No PII: only SessionId (ephemeral), boolean rating, and optional sanitized comment.
    [HttpPost("feedback")]
    public ActionResult Feedback([FromBody] FeedbackRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.SessionId))
            return BadRequest("SessionId is required.");

        if (request.IsPositive)
            AgenticRagMetrics.FeedbackPositive.Add(1);
        else
            AgenticRagMetrics.FeedbackNegative.Add(1);

        _logger.LogInformation("Feedback received: {Rating} for session {SessionId}",
            request.IsPositive ? "positive" : "negative", request.SessionId);

        return Ok(new { accepted = true });
    }

    // =====================================================================================
    // POST /api/agent/ask/stream — STREAMING endpoint using Server-Sent Events (SSE)
    // =====================================================================================
    // WHY STREAMING?
    // The standard /ask endpoint returns the full answer only after the entire pipeline
    // completes (2-8 seconds). This endpoint streams tokens as they are generated,
    // giving the user sub-second time-to-first-token — the answer "types itself out."
    //
    // SSE FORMAT (Server-Sent Events):
    //   data: {"type":"status","content":"Searching documents..."}\n\n
    //   data: {"type":"token","content":"The contract"}\n\n
    //   data: {"type":"token","content":" termination notice"}\n\n
    //   data: {"type":"done","content":"{...metadata...}"}\n\n
    //
    // CONTENT-TYPE: text/event-stream — tells the browser/client to expect SSE.
    // CACHE-CONTROL: no-cache — prevents CDNs from buffering the stream.
    //
    // ERROR HANDLING: If the pipeline throws mid-stream, we send an error SSE event.
    // Once streaming has started, we can't change the HTTP status code (already 200),
    // so errors are delivered as SSE data with type "error".
    //
    // INTERVIEW TIP: "We use SSE for streaming — simpler than WebSockets, works through
    // every proxy/CDN, and has built-in browser reconnection. The frontend uses EventSource
    // or fetch() with ReadableStream to consume the token stream."
    // =====================================================================================
    [HttpPost("ask/stream")]
    public async Task StreamAsk([FromBody] AgentRequest request, CancellationToken cancellationToken)
    {
        // Validate input before starting the stream
        if (string.IsNullOrWhiteSpace(request.Question))
        {
            Response.StatusCode = 400;
            await Response.WriteAsync("Question is required.");
            return;
        }

        // Set SSE headers — must be done BEFORE writing any data
        Response.ContentType = "text/event-stream";
        Response.Headers["Cache-Control"] = "no-cache";
        Response.Headers["Connection"] = "keep-alive";
        Response.Headers["X-Accel-Buffering"] = "no";  // Disable nginx buffering

        _logger.LogInformation("Streaming request for: {Question}",
            request.Question[..Math.Min(100, request.Question.Length)]);

        try
        {
            // Stream chunks from the orchestrator pipeline.
            // Each chunk is a status update, text token, or final metadata payload.
            await foreach (var chunk in _orchestrator.StreamProcessAsync(request, cancellationToken))
            {
                // SSE format: "data: {json}\n\n" — double newline signals end of event
                var json = JsonSerializer.Serialize(chunk);
                await Response.WriteAsync($"data: {json}\n\n", cancellationToken);
                await Response.Body.FlushAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Client disconnected — this is normal (user navigated away), not an error.
            _logger.LogInformation("Stream cancelled by client for session {SessionId}", request.SessionId);
        }
        catch (Exception ex)
        {
            // Pipeline error mid-stream — we can't change HTTP status (already 200),
            // so send the error as an SSE event. The frontend should display this gracefully.
            _logger.LogError(ex, "Streaming pipeline failed for session {SessionId}", request.SessionId);

            var errorChunk = JsonSerializer.Serialize(new StreamChunk
            {
                Type = "error",
                Content = "An error occurred while generating the response. Please try again."
            });
            await Response.WriteAsync($"data: {errorChunk}\n\n", cancellationToken);
            await Response.Body.FlushAsync(cancellationToken);
        }
    }
}
