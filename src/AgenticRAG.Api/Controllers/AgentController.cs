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
using AgenticRAG.Core.Configuration;
using AgenticRAG.Core.Models;
using AgenticRAG.Core.Observability;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json;
using System.Threading.Channels;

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

        // RBAC: Set the user's role level for this request.
        // In production, extract from JWT claims: User.FindFirst(ClaimTypes.Role)
        // For now, the client sends it in the request body (default 1 = employee).
        // AccessContext uses AsyncLocal — safe for concurrent requests.
        AccessContext.CurrentRoleLevel = request.UserRoleLevel;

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

        // RBAC: Set the user's role level for this streaming request.
        // Same pattern as /ask — flows via AsyncLocal to DocumentSearchTool and SemanticCacheService.
        AccessContext.CurrentRoleLevel = request.UserRoleLevel;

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

    // =====================================================================================
    // POST /api/agent/ask/batch — PARALLEL BATCH endpoint using SSE + Channel<T>
    // =====================================================================================
    //
    // WHY THIS EXISTS:
    // Users may paste 50-200 questions at once (e.g., from a spreadsheet or eval run).
    // Sequential processing would take N × 4s. This endpoint runs questions in bounded
    // parallel (SemaphoreSlim) and streams results via SSE as each one completes.
    //
    // ARCHITECTURE (Producer-Consumer with Channel<T>):
    //
    //   Questions [1..N]
    //        │
    //   SemaphoreSlim(MaxConcurrency)  ← only N questions fly concurrently
    //        │
    //        ├── Q1 → ProcessAsync → Channel.Writer.WriteAsync → SSE
    //        ├── Q2 → ProcessAsync → Channel.Writer.WriteAsync → SSE
    //        ├── Q3 → ProcessAsync → Channel.Writer.WriteAsync → SSE
    //        │
    //        └── Q4..200 wait here until a semaphore slot frees
    //
    // WHY Channel<T> INSTEAD OF Task.WhenEach:
    // - Task.WhenEach requires .NET 9 — this project targets .NET 8
    // - Channel provides backpressure: if the client is slow to read SSE events,
    //   producers pause (BoundedChannelFullMode.Wait) instead of unbounded memory growth
    // - SingleReader = true enables lock-free fast path in the consumer loop
    //
    // ERROR ISOLATION:
    // Each question is try/caught independently. If Q3 throws, Q1/Q2/Q4..N still succeed.
    // Failed questions get an AgentResponse with the error message — the batch never aborts.
    //
    // INTERVIEW TIP: "We use a Channel<T> producer-consumer pattern for batch streaming.
    // SemaphoreSlim bounds concurrency, Channel provides backpressure, and results stream
    // via SSE as they complete — the user sees real-time progress on a 200-question batch."
    // =====================================================================================
    [HttpPost("ask/batch")]
    public async Task BatchAsk([FromBody] BatchRequest request, CancellationToken cancellationToken)
    {
        // ── VALIDATE: 1-200 questions allowed ──
        if (request.Questions is not { Count: > 0 and <= 200 })
        {
            Response.StatusCode = 400;
            await Response.WriteAsync("Provide 1-200 questions.");
            return;
        }

        // ── SSE HEADERS: must be set BEFORE writing any data ──
        Response.ContentType = "text/event-stream";
        Response.Headers["Cache-Control"] = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";  // Disable nginx buffering

        // ── RBAC: set role level once for the entire batch ──
        // AccessContext uses AsyncLocal — each parallel task inherits this value.
        AccessContext.CurrentRoleLevel = request.UserRoleLevel;

        int total = request.Questions.Count;
        // Clamp concurrency to [1, 10] — too high risks OpenAI TPM rate limits
        int concurrency = Math.Clamp(request.MaxConcurrency ?? 5, 1, 10);

        _logger.LogInformation("Batch request: {Total} questions, concurrency={Concurrency}",
            total, concurrency);

        // ── CHANNEL: thread-safe pipe between parallel producers and SSE consumer ──
        // BoundedCapacity = 2x concurrency: enough buffer to keep producers busy
        // without unbounded memory growth if the client reads slowly.
        var channel = Channel.CreateBounded<BatchProgressChunk>(
            new BoundedChannelOptions(concurrency * 2)
            {
                FullMode = BoundedChannelFullMode.Wait,      // backpressure: slow down producers
                SingleReader = true,                          // one SSE consumer = lock-free fast path
                AllowSynchronousContinuations = false          // prevent producer from blocking on Write
            });

        // ── SEMAPHORE: bounds how many ProcessAsync calls run simultaneously ──
        var semaphore = new SemaphoreSlim(concurrency);
        int completed = 0;

        // ── PRODUCER TASK: launch all questions, bounded by semaphore ──
        // Each question awaits a semaphore slot, processes independently, and writes
        // its result to the channel. Individual failures are caught and wrapped as
        // error responses — they never abort the whole batch.
        var producer = Task.Run(async () =>
        {
            var tasks = request.Questions.Select(async (question, index) =>
            {
                await semaphore.WaitAsync(cancellationToken);
                try
                {
                    var agentRequest = new AgentRequest
                    {
                        Question = question,
                        TopK = request.TopK,
                        UserRoleLevel = request.UserRoleLevel
                        // No SessionId — each batch question is independent (no multi-turn)
                    };

                    AgentResponse response;
                    try
                    {
                        response = await _orchestrator.ProcessAsync(agentRequest);
                    }
                    catch (Exception ex)
                    {
                        // Individual failure — wrap as error response, don't abort the batch
                        _logger.LogError(ex, "Batch question {Index} failed: {Question}",
                            index, question[..Math.Min(50, question.Length)]);
                        response = new AgentResponse
                        {
                            Answer = $"[Error] {ex.Message}",
                            SessionId = ""
                        };
                    }

                    var chunk = new BatchProgressChunk
                    {
                        Index = index,
                        Question = question,
                        Response = response,
                        Completed = Interlocked.Increment(ref completed),  // thread-safe counter
                        Total = total
                    };

                    await channel.Writer.WriteAsync(chunk, cancellationToken);
                }
                finally
                {
                    semaphore.Release();  // free slot for the next waiting question
                }
            });

            await Task.WhenAll(tasks);
            channel.Writer.Complete();  // signal consumer: all results are in
        }, cancellationToken);

        // ── CONSUMER LOOP: read from channel → write SSE events to client ──
        // Results arrive out-of-order (whichever question finishes first streams first).
        // The client uses the Index field to reorder into the original input order.
        await foreach (var chunk in channel.Reader.ReadAllAsync(cancellationToken))
        {
            var json = JsonSerializer.Serialize(chunk);
            await Response.WriteAsync($"data: {json}\n\n", cancellationToken);
            await Response.Body.FlushAsync(cancellationToken);  // push each result immediately
        }

        await producer;  // surface any producer exceptions (unlikely — individual errors are caught)

        _logger.LogInformation("Batch complete: {Completed}/{Total} questions processed", completed, total);
    }
}
