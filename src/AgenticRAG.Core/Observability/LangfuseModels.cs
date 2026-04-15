// =====================================================================================
// LangfuseModels.cs — DATA MODELS for the Langfuse Ingestion API
// =====================================================================================
//
// WHAT IS THIS?
// These classes map to the Langfuse REST API's /api/public/ingestion endpoint.
// Langfuse uses three core concepts:
//   1. TRACE — The top-level container for one pipeline execution (one user question).
//   2. SPAN  — A sub-step within a trace (cache check, routing, guardrails, etc.).
//   3. GENERATION — A specific LLM call (planning, generation, reflection).
//
// HOW IT CONNECTS:
// LangfuseTracingService creates these objects, serializes them to JSON, and sends
// them in batches to Langfuse's ingestion API. The orchestrator calls the service
// at each pipeline step; the service enqueues events and flushes them asynchronously.
//
// WHY CUSTOM MODELS? (instead of an SDK)
// Langfuse does not publish an official .NET SDK. These lightweight models talk to
// the same REST API that the Python/JS SDKs use. Zero extra NuGet dependencies —
// only System.Text.Json (already in the project).
//
// LANGFUSE API DOCS: https://langfuse.com/docs/api
// =====================================================================================
using System.Text.Json.Serialization;

namespace AgenticRAG.Core.Observability;

// ─────────────────────────────────────────────────────────────────────────────
// INGESTION BATCH — The envelope sent to POST /api/public/ingestion
// ─────────────────────────────────────────────────────────────────────────────
// Langfuse accepts events in batches. Each event has a type (trace-create,
// span-create, generation-create, etc.) and a body with the actual data.
// Batching reduces HTTP overhead: instead of one request per event, we send
// 10-50 events per request depending on FlushIntervalSeconds and MaxBatchSize.
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Wrapper for a single event in the ingestion batch.
/// The "type" field tells Langfuse how to interpret the body.
/// </summary>
public class LangfuseEvent
{
    /// <summary>Unique ID for this event (used for deduplication on the server).</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>
    /// Event type — determines how Langfuse processes the body.
    /// Valid values: "trace-create", "span-create", "span-update",
    /// "generation-create", "generation-update".
    /// </summary>
    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    /// <summary>When this event was created (ISO 8601 UTC).</summary>
    [JsonPropertyName("timestamp")]
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;

    /// <summary>The payload — different shape depending on Type.</summary>
    [JsonPropertyName("body")]
    public object Body { get; set; } = new();
}

/// <summary>
/// The batch envelope sent to POST /api/public/ingestion.
/// Contains 1-N events that Langfuse processes atomically.
/// </summary>
public class LangfuseIngestionRequest
{
    [JsonPropertyName("batch")]
    public List<LangfuseEvent> Batch { get; set; } = new();
}

// ─────────────────────────────────────────────────────────────────────────────
// TRACE — One complete pipeline execution (one user question → one answer)
// ─────────────────────────────────────────────────────────────────────────────
// A trace is the root of the observability tree. All spans and generations
// reference their parent trace via TraceId. In Langfuse's UI, clicking a trace
// shows the full timeline of every sub-step and LLM call.
//
// MAPPING TO OUR PIPELINE:
//   Trace = one call to ProcessAsync or StreamProcessAsync
//   Trace.Input = the user's question
//   Trace.Output = the final answer
//   Trace.SessionId = links multiple questions in the same conversation
//   Trace.Tags = ["cache-hit"], ["complex"], ["reflection-retry"], etc.
// ─────────────────────────────────────────────────────────────────────────────

public class LangfuseTraceBody
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>Groups traces into conversations (same as our Redis session ID).</summary>
    [JsonPropertyName("sessionId")]
    public string? SessionId { get; set; }

    /// <summary>The user's question (or structured input object).</summary>
    [JsonPropertyName("input")]
    public object? Input { get; set; }

    /// <summary>The final answer (set when trace is updated/completed).</summary>
    [JsonPropertyName("output")]
    public object? Output { get; set; }

    /// <summary>Arbitrary key-value pairs for filtering in Langfuse UI.</summary>
    [JsonPropertyName("metadata")]
    public Dictionary<string, object>? Metadata { get; set; }

    /// <summary>Tags for quick filtering: "cache-hit", "complex", "low-confidence".</summary>
    [JsonPropertyName("tags")]
    public List<string>? Tags { get; set; }

    /// <summary>Severity: DEFAULT, DEBUG, WARNING, ERROR.</summary>
    [JsonPropertyName("level")]
    public string? Level { get; set; }

    [JsonPropertyName("timestamp")]
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}

// ─────────────────────────────────────────────────────────────────────────────
// SPAN — A non-LLM sub-step within a trace
// ─────────────────────────────────────────────────────────────────────────────
// Spans represent deterministic operations: cache lookups, routing decisions,
// guardrail checks, memory loads, PII redaction. They have start/end times
// and optional input/output for debugging.
//
// MAPPING TO OUR PIPELINE:
//   "cache-check"        → SemanticCacheService.TryGetCachedAnswerAsync
//   "guardrail-input"    → GuardrailService.CheckInputAsync
//   "ambiguity-check"    → AmbiguityDetectionService.AnalyzeAsync
//   "query-rewrite"      → QueryRewriteService.RewriteAsync
//   "intent-classify"    → IntentClassifierService.Classify
//   "complexity-routing"  → ComplexityRouterService.Classify
//   "guardrail-output"   → GuardrailService.CheckOutput / CheckOutputAsync
//   "cache-write"        → SemanticCacheService.CacheAnswerAsync
//   "memory-write"       → ConversationMemoryService.AddTurnAsync
// ─────────────────────────────────────────────────────────────────────────────

public class LangfuseSpanBody
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    /// <summary>Links this span to its parent trace.</summary>
    [JsonPropertyName("traceId")]
    public string TraceId { get; set; } = "";

    /// <summary>Optional parent span for nested span hierarchies.</summary>
    [JsonPropertyName("parentObservationId")]
    public string? ParentObservationId { get; set; }

    /// <summary>Human-readable step name (e.g., "cache-check", "routing").</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("startTime")]
    public DateTime StartTime { get; set; } = DateTime.UtcNow;

    [JsonPropertyName("endTime")]
    public DateTime? EndTime { get; set; }

    /// <summary>What went into this step (e.g., the user question for cache check).</summary>
    [JsonPropertyName("input")]
    public object? Input { get; set; }

    /// <summary>What came out of this step (e.g., cache hit/miss result).</summary>
    [JsonPropertyName("output")]
    public object? Output { get; set; }

    [JsonPropertyName("metadata")]
    public Dictionary<string, object>? Metadata { get; set; }

    /// <summary>DEFAULT, DEBUG, WARNING, ERROR — used for visual indicators in Langfuse UI.</summary>
    [JsonPropertyName("level")]
    public string? Level { get; set; }

    [JsonPropertyName("statusMessage")]
    public string? StatusMessage { get; set; }
}

// ─────────────────────────────────────────────────────────────────────────────
// GENERATION — An LLM call within a trace
// ─────────────────────────────────────────────────────────────────────────────
// Generations are the most important Langfuse concept for LLM observability.
// They record: which model was called, what prompt was sent, what came back,
// how many tokens were used, and how long it took. This is what Langfuse does
// that Azure Monitor CANNOT — prompt-level inspection of every LLM call.
//
// MAPPING TO OUR PIPELINE:
//   "planning"   → GPT-4o-mini (Step 6A: ReAct tool selection)
//   "generation"  → GPT-4o (Step 6C: complex answer synthesis)
//   "reflection"  → GPT-4o-mini (Step 7: quality scoring)
//   "fallback"    → GPT-4o-mini (Step 6A.1: retry after tool failure)
//   "retry"       → GPT-4o (Step 7 retry: re-generation after low score)
// ─────────────────────────────────────────────────────────────────────────────

public class LangfuseGenerationBody
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    /// <summary>Links this generation to its parent trace.</summary>
    [JsonPropertyName("traceId")]
    public string TraceId { get; set; } = "";

    /// <summary>Optional parent span (e.g., generation nested inside a "planning" span).</summary>
    [JsonPropertyName("parentObservationId")]
    public string? ParentObservationId { get; set; }

    /// <summary>Name for this LLM call: "planning", "generation", "reflection".</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("startTime")]
    public DateTime StartTime { get; set; } = DateTime.UtcNow;

    [JsonPropertyName("endTime")]
    public DateTime? EndTime { get; set; }

    /// <summary>Model identifier: "gpt-4o-mini", "gpt-4o".</summary>
    [JsonPropertyName("model")]
    public string? Model { get; set; }

    /// <summary>Model parameters like temperature, max_tokens.</summary>
    [JsonPropertyName("modelParameters")]
    public Dictionary<string, object>? ModelParameters { get; set; }

    /// <summary>The prompt/messages sent to the LLM.</summary>
    [JsonPropertyName("input")]
    public object? Input { get; set; }

    /// <summary>The LLM's response text.</summary>
    [JsonPropertyName("output")]
    public object? Output { get; set; }

    /// <summary>Token usage breakdown for cost tracking.</summary>
    [JsonPropertyName("usage")]
    public LangfuseUsage? Usage { get; set; }

    [JsonPropertyName("metadata")]
    public Dictionary<string, object>? Metadata { get; set; }

    /// <summary>DEFAULT, DEBUG, WARNING, ERROR.</summary>
    [JsonPropertyName("level")]
    public string? Level { get; set; }
}

/// <summary>
/// Token usage for a generation. Langfuse uses these to compute cost automatically
/// based on its built-in model pricing table (GPT-4o, GPT-4o-mini, etc.).
/// </summary>
public class LangfuseUsage
{
    [JsonPropertyName("promptTokens")]
    public int? PromptTokens { get; set; }

    [JsonPropertyName("completionTokens")]
    public int? CompletionTokens { get; set; }

    [JsonPropertyName("totalTokens")]
    public int? TotalTokens { get; set; }
}
