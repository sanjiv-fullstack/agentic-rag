// =====================================================================================
// LangfuseTracingService.cs — AGENT-LEVEL LLM TRACING via Langfuse
// =====================================================================================
//
// WHAT IS THIS?
// A lightweight Langfuse client for .NET that sends traces, spans, and generation
// events to Langfuse's REST API. This gives us prompt-level observability that
// Azure Monitor cannot provide: see the exact prompt, response, token count, and
// timing for every LLM call in every pipeline execution.
//
// WHY LANGFUSE + AZURE MONITOR?
// Azure Monitor (via OpenTelemetry) gives us: HTTP metrics, custom counters/histograms,
// dependency tracking, alerts, and dashboards. Great for SRE and production ops.
// Langfuse gives us: prompt inspection, tool-call trees, generation replay, evaluation
// datasets, and regression detection. Great for AI/ML quality engineering.
// They are COMPLEMENTARY, not competing. Both run simultaneously.
//
// ARCHITECTURE:
//   Orchestrator → LangfuseTracingService.CreateTrace/Span/Generation
//                → Events enqueued into Channel<LangfuseEvent> (non-blocking)
//                → Background task reads channel, batches events
//                → HTTP POST to Langfuse /api/public/ingestion every N seconds
//
// WHY A CHANNEL-BASED BACKGROUND QUEUE?
// Langfuse calls must NEVER slow down the user-facing pipeline. By using a Channel:
// 1. CreateTrace/CreateSpan/etc. are fire-and-forget (~1μs to enqueue)
// 2. HTTP calls to Langfuse happen in a background task
// 3. If Langfuse is down, events are dropped silently (no pipeline impact)
// 4. Thread-safe: multiple concurrent requests can enqueue simultaneously
//
// COST: Zero additional Azure resources. Langfuse Cloud has a generous free tier
// (50k observations/month). Self-hosted Langfuse runs on a single Docker container.
//
// INTERVIEW TIP: "We use a Channel-based background queue for Langfuse tracing.
// The pipeline enqueues events in <1μs; a background task batches and flushes them.
// If Langfuse is down, events are silently dropped — zero impact on user latency."
// =====================================================================================
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using AgenticRAG.Core.Configuration;
using Microsoft.Extensions.Logging;

namespace AgenticRAG.Core.Observability;

public class LangfuseTracingService : IDisposable
{
    // ── Configuration ──
    private readonly LangfuseSettings _settings;
    private readonly ILogger<LangfuseTracingService> _logger;

    // ── HTTP client for Langfuse API calls ──
    // Single HttpClient instance shared across all requests (best practice for .NET).
    private readonly HttpClient _httpClient;

    // ── Background event queue ──
    // Channel = a thread-safe producer/consumer queue built into .NET.
    // Pipeline steps PRODUCE events (non-blocking), background task CONSUMES them.
    // BoundedChannel with capacity 10000 prevents unbounded memory growth.
    private readonly Channel<LangfuseEvent> _eventChannel;

    // ── Background flush task ──
    // Reads from the channel and sends batches to Langfuse on a timer.
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _flushTask;

    // ── JSON serialization options ──
    // Shared options instance: camelCase property names to match Langfuse API,
    // ignore nulls to keep payloads small, and handle enums as strings.
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    // =====================================================================================
    // CONSTRUCTOR — Initializes HTTP client and starts the background flush loop
    // =====================================================================================
    public LangfuseTracingService(LangfuseSettings settings, ILogger<LangfuseTracingService> logger)
    {
        _settings = settings;
        _logger = logger;

        // BoundedChannel: if the channel fills up (10000 events), new events are dropped.
        // This prevents memory leaks if Langfuse is down and events can't be flushed.
        _eventChannel = Channel.CreateBounded<LangfuseEvent>(new BoundedChannelOptions(10000)
        {
            FullMode = BoundedChannelFullMode.DropOldest, // Drop oldest events if full
            SingleReader = true    // Only the flush task reads from this channel
        });

        _httpClient = new HttpClient();

        // Only configure HTTP client if Langfuse is enabled.
        // Basic Auth: base64(publicKey:secretKey) as per Langfuse API docs.
        if (_settings.Enabled && !string.IsNullOrEmpty(_settings.PublicKey))
        {
            var authBytes = Encoding.UTF8.GetBytes($"{_settings.PublicKey}:{_settings.SecretKey}");
            _httpClient.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Basic", Convert.ToBase64String(authBytes));
            _httpClient.BaseAddress = new Uri(_settings.Host.TrimEnd('/'));
            _httpClient.Timeout = TimeSpan.FromSeconds(10); // Don't wait forever on Langfuse
        }

        // Start the background flush loop (runs continuously until Dispose is called)
        _flushTask = Task.Run(() => FlushLoopAsync(_cts.Token));
    }

    // =====================================================================================
    // PUBLIC API — Called by the orchestrator at each pipeline step
    // =====================================================================================
    // All methods are fire-and-forget: they enqueue an event and return immediately.
    // If Langfuse is disabled, they return a dummy ID and do nothing.
    // =====================================================================================

    /// <summary>
    /// Creates a new trace — the top-level container for one pipeline execution.
    /// Call this at the START of ProcessAsync/StreamProcessAsync.
    /// Returns the trace ID (used to link spans and generations to this trace).
    /// </summary>
    /// <param name="name">Trace name (e.g., "agent-pipeline" or "agent-pipeline-stream").</param>
    /// <param name="sessionId">Conversation session ID (links multi-turn traces).</param>
    /// <param name="input">The user's question.</param>
    /// <param name="metadata">Optional key-value pairs for filtering.</param>
    /// <param name="tags">Optional tags for quick filtering in Langfuse UI.</param>
    /// <returns>The trace ID string.</returns>
    public string CreateTrace(string name, string sessionId, object? input = null,
        Dictionary<string, object>? metadata = null, List<string>? tags = null)
    {
        // If disabled, return a valid ID so callers don't need null checks,
        // but don't enqueue any event.
        var traceId = Guid.NewGuid().ToString();
        if (!_settings.Enabled) return traceId;

        Enqueue(new LangfuseEvent
        {
            Type = "trace-create",
            Body = new LangfuseTraceBody
            {
                Id = traceId,
                Name = name,
                SessionId = sessionId,
                Input = input,
                Metadata = metadata,
                Tags = tags
            }
        });

        return traceId;
    }

    /// <summary>
    /// Updates a trace with final output and status.
    /// Call this at the END of ProcessAsync/StreamProcessAsync.
    /// </summary>
    /// <param name="traceId">The trace ID returned by CreateTrace.</param>
    /// <param name="output">The final answer or response object.</param>
    /// <param name="level">Severity: "DEFAULT", "WARNING", "ERROR".</param>
    /// <param name="tags">Additional tags to append (e.g., "low-confidence").</param>
    public void UpdateTrace(string traceId, object? output = null,
        string? level = null, List<string>? tags = null)
    {
        if (!_settings.Enabled) return;

        Enqueue(new LangfuseEvent
        {
            Type = "trace-create", // Langfuse uses "trace-create" for both create and update (upsert by ID)
            Body = new LangfuseTraceBody
            {
                Id = traceId,
                Output = output,
                Level = level,
                Tags = tags
            }
        });
    }

    /// <summary>
    /// Creates a span for a non-LLM pipeline step (cache check, routing, guardrails, etc.).
    /// Returns the span ID for later EndSpan call.
    /// </summary>
    /// <param name="traceId">Parent trace ID.</param>
    /// <param name="name">Step name: "cache-check", "guardrail-input", "routing", etc.</param>
    /// <param name="input">What went into this step.</param>
    /// <param name="parentSpanId">Optional parent span for nested hierarchies.</param>
    /// <returns>The span ID string.</returns>
    public string CreateSpan(string traceId, string name, object? input = null,
        string? parentSpanId = null)
    {
        var spanId = Guid.NewGuid().ToString();
        if (!_settings.Enabled) return spanId;

        Enqueue(new LangfuseEvent
        {
            Type = "span-create",
            Body = new LangfuseSpanBody
            {
                Id = spanId,
                TraceId = traceId,
                Name = name,
                Input = input,
                ParentObservationId = parentSpanId
            }
        });

        return spanId;
    }

    /// <summary>
    /// Ends a span with output and timing.
    /// Call this after the step completes.
    /// </summary>
    /// <param name="spanId">The span ID returned by CreateSpan.</param>
    /// <param name="traceId">Parent trace ID.</param>
    /// <param name="output">What came out of this step.</param>
    /// <param name="level">Severity: "DEFAULT", "WARNING", "ERROR".</param>
    /// <param name="statusMessage">Optional status text.</param>
    public void EndSpan(string spanId, string traceId, object? output = null,
        string? level = null, string? statusMessage = null)
    {
        if (!_settings.Enabled) return;

        Enqueue(new LangfuseEvent
        {
            Type = "span-update",
            Body = new LangfuseSpanBody
            {
                Id = spanId,
                TraceId = traceId,
                EndTime = DateTime.UtcNow,
                Output = output,
                Level = level,
                StatusMessage = statusMessage
            }
        });
    }

    /// <summary>
    /// Creates a generation event for an LLM call (planning, generation, reflection).
    /// Returns the generation ID for later EndGeneration call.
    /// </summary>
    /// <param name="traceId">Parent trace ID.</param>
    /// <param name="name">LLM call name: "planning", "generation", "reflection".</param>
    /// <param name="model">Model identifier: "gpt-4o-mini" or "gpt-4o".</param>
    /// <param name="input">The prompt/messages sent to the LLM.</param>
    /// <param name="parentSpanId">Optional parent span.</param>
    /// <returns>The generation ID string.</returns>
    public string CreateGeneration(string traceId, string name, string model,
        object? input = null, string? parentSpanId = null)
    {
        var genId = Guid.NewGuid().ToString();
        if (!_settings.Enabled) return genId;

        Enqueue(new LangfuseEvent
        {
            Type = "generation-create",
            Body = new LangfuseGenerationBody
            {
                Id = genId,
                TraceId = traceId,
                Name = name,
                Model = model,
                Input = input,
                ParentObservationId = parentSpanId,
                ModelParameters = new Dictionary<string, object> { ["temperature"] = 0.1 }
            }
        });

        return genId;
    }

    /// <summary>
    /// Ends a generation with output, token usage, and timing.
    /// Langfuse uses the token counts to compute cost automatically via its model pricing table.
    /// </summary>
    /// <param name="generationId">The generation ID returned by CreateGeneration.</param>
    /// <param name="traceId">Parent trace ID.</param>
    /// <param name="output">The LLM's response text.</param>
    /// <param name="promptTokens">Estimated input tokens (null if unknown).</param>
    /// <param name="completionTokens">Estimated output tokens (null if unknown).</param>
    /// <param name="level">Severity: "DEFAULT", "WARNING", "ERROR".</param>
    /// <param name="metadata">Optional metadata (e.g., reflection score).</param>
    public void EndGeneration(string generationId, string traceId, object? output = null,
        int? promptTokens = null, int? completionTokens = null,
        string? level = null, Dictionary<string, object>? metadata = null)
    {
        if (!_settings.Enabled) return;

        Enqueue(new LangfuseEvent
        {
            Type = "generation-update",
            Body = new LangfuseGenerationBody
            {
                Id = generationId,
                TraceId = traceId,
                EndTime = DateTime.UtcNow,
                Output = output,
                Level = level,
                Metadata = metadata,
                Usage = (promptTokens.HasValue || completionTokens.HasValue) ? new LangfuseUsage
                {
                    PromptTokens = promptTokens,
                    CompletionTokens = completionTokens,
                    TotalTokens = (promptTokens ?? 0) + (completionTokens ?? 0)
                } : null
            }
        });
    }

    // =====================================================================================
    // FlushAsync — Force-flush all pending events (called during graceful shutdown)
    // =====================================================================================
    /// <summary>
    /// Flushes all pending events to Langfuse immediately.
    /// Called during application shutdown to ensure no events are lost.
    /// </summary>
    public async Task FlushAsync()
    {
        if (!_settings.Enabled) return;

        var batch = new List<LangfuseEvent>();
        while (_eventChannel.Reader.TryRead(out var evt))
            batch.Add(evt);

        if (batch.Count > 0)
            await SendBatchAsync(batch);
    }

    // =====================================================================================
    // PRIVATE: Background flush loop
    // =====================================================================================
    // Runs continuously, reading events from the channel and sending them in batches.
    // Two flush triggers:
    //   1. Timer: every FlushIntervalSeconds (default 5s) — ensures events don't sit too long
    //   2. Batch size: when MaxBatchSize (default 50) events accumulate — efficient batching
    // If an HTTP request fails, the events are lost (not re-queued) to prevent cascading.
    // =====================================================================================

    /// <summary>Enqueues an event into the channel. Non-blocking, ~1μs.</summary>
    private void Enqueue(LangfuseEvent evt)
    {
        // TryWrite returns false if the channel is full — event is silently dropped.
        // This is intentional: Langfuse tracing should never block the pipeline.
        if (!_eventChannel.Writer.TryWrite(evt))
        {
            _logger.LogDebug("Langfuse event channel full — dropping oldest event");
        }
    }

    /// <summary>
    /// The background loop that reads from the channel and flushes batches.
    /// Runs until the CancellationToken is cancelled (during Dispose).
    /// </summary>
    private async Task FlushLoopAsync(CancellationToken ct)
    {
        var batch = new List<LangfuseEvent>();
        var flushInterval = TimeSpan.FromSeconds(_settings.FlushIntervalSeconds);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Wait for either: (a) an event arrives, or (b) flush interval elapses.
                // WaitToReadAsync blocks efficiently (no busy loop).
                using var timerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timerCts.CancelAfter(flushInterval);

                try
                {
                    while (await _eventChannel.Reader.WaitToReadAsync(timerCts.Token))
                    {
                        while (_eventChannel.Reader.TryRead(out var evt))
                        {
                            batch.Add(evt);

                            // Flush when batch reaches max size (don't wait for timer)
                            if (batch.Count >= _settings.MaxBatchSize)
                            {
                                await SendBatchAsync(batch);
                                batch.Clear();
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Timer expired — flush whatever we have accumulated
                }

                // Flush remaining events after timer expires
                if (batch.Count > 0)
                {
                    await SendBatchAsync(batch);
                    batch.Clear();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Shutdown requested — flush remaining events and exit
                break;
            }
            catch (Exception ex)
            {
                // Log but don't crash — Langfuse failures must never affect the pipeline
                _logger.LogWarning(ex, "Langfuse flush loop encountered an error — events may be dropped");
                batch.Clear(); // Drop the failed batch to prevent infinite retry
            }
        }

        // Final flush on shutdown
        while (_eventChannel.Reader.TryRead(out var evt))
            batch.Add(evt);
        if (batch.Count > 0)
            await SendBatchAsync(batch);
    }

    /// <summary>
    /// Sends a batch of events to the Langfuse ingestion API.
    /// POST /api/public/ingestion with Basic Auth.
    /// </summary>
    private async Task SendBatchAsync(List<LangfuseEvent> batch)
    {
        if (batch.Count == 0) return;

        try
        {
            var request = new LangfuseIngestionRequest { Batch = new List<LangfuseEvent>(batch) };
            var json = JsonSerializer.Serialize(request, JsonOptions);
            var content = new StringContent(json, Encoding.UTF8, "application/json");

            // POST to /api/public/ingestion (Langfuse's batch ingestion endpoint)
            var response = await _httpClient.PostAsync("/api/public/ingestion", content);

            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync();
                _logger.LogWarning("Langfuse ingestion failed: {StatusCode} — {Error}",
                    response.StatusCode, errorBody.Length > 500 ? errorBody[..500] : errorBody);
            }
            else
            {
                _logger.LogDebug("Langfuse: flushed {Count} events successfully", batch.Count);
            }
        }
        catch (TaskCanceledException)
        {
            // HTTP timeout — log and drop the batch
            _logger.LogWarning("Langfuse ingestion timed out — dropping {Count} events", batch.Count);
        }
        catch (HttpRequestException ex)
        {
            // Network error — Langfuse might be down. Log and continue.
            _logger.LogWarning(ex, "Langfuse ingestion network error — dropping {Count} events", batch.Count);
        }
    }

    // =====================================================================================
    // IDisposable — Clean shutdown: cancel background task and flush remaining events
    // =====================================================================================
    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            // Wait for the flush task to complete (it will do a final flush)
            _flushTask.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException) { /* Swallow — we're shutting down */ }

        _httpClient.Dispose();
        _cts.Dispose();
    }
}
