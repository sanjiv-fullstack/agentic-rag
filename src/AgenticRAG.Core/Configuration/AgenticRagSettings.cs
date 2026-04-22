// =====================================================================================
// AgenticRagSettings.cs — ALL CONFIGURATION CLASSES in one place
// =====================================================================================
//
// WHAT IS THIS?
// Every setting from appsettings.json gets mapped to a C# class here.
// Example: "AzureAISearch": { "Endpoint": "..." } → AzureAISearchSettings.Endpoint
// This gives us type safety, IntelliSense, and no magic strings throughout the codebase.
//
// HOW IT CONNECTS:
// Program.cs reads JSON → creates these objects → registers as Singletons in DI →
// any service can receive the settings it needs via constructor injection.
//
// INTERVIEW TIP: "We use Options pattern with strongly-typed settings. Each Azure service
// has its own config class. Zero magic strings, full IntelliSense, easy to swap environments."
// =====================================================================================
namespace AgenticRAG.Core.Configuration;

// Azure AI Search — where company documents (contracts, policies) are indexed and searched
public class AzureAISearchSettings
{
    public string Endpoint { get; set; } = "";
    public string IndexName { get; set; } = "agentic-rag-index";
    public string SemanticConfig { get; set; } = "agentic-rag-semantic";
}

// Azure OpenAI — hosts our GPT models and embedding models
// TWO chat models: GPT-4o (expensive, for complex answers) and GPT-4o-mini (cheap, for planning)
// TWO embedding models: large (for docs) and small (for cache) — see Program.cs for why
public class AzureOpenAISettings
{
    public string Endpoint { get; set; } = "";
    public string ChatDeployment { get; set; } = "gpt-4o";              // For complex generation
    public string PlanningDeployment { get; set; } = "gpt-4o-mini";     // For tool selection, reflection
    public string EmbeddingDeployment { get; set; } = "text-embedding-3-large";  // For document search
    public int EmbeddingDimensions { get; set; } = 1536;                // Dimensions for doc embeddings
    public string CacheEmbeddingDeployment { get; set; } = "text-embedding-3-small"; // For cache (cheaper)
    public int CacheEmbeddingDimensions { get; set; } = 512;           // Smaller = faster + cheaper
}

// SQL Server — read-only views for billing, invoices, contracts, vendor data
public class SqlServerSettings
{
    public string ConnectionString { get; set; } = "";
    public List<string> AllowedViews { get; set; } = new(); // Whitelist: only these views can be queried
}

// Azure Blob Storage — stores the uploaded PDF documents and extracted images
public class BlobStorageSettings
{
    public string AccountName { get; set; } = "";
    public string ContainerName { get; set; } = "documents";    // Raw PDFs
    public string ImageContainerName { get; set; } = "images";  // Extracted charts/diagrams
}

// Redis — stores conversation history per session (multi-turn memory)
public class RedisSettings
{
    public string ConnectionString { get; set; } = "";
}

// Agent behavior settings — tunable knobs for the orchestrator pipeline
public class AgentSettings
{
    public int MaxHistoryTurns { get; set; } = 6;              // Max conversation turns to send to LLM
    public int SummarizeAfterTurns { get; set; } = 10;         // After this many turns, summarize older ones
    public int ReflectionThreshold { get; set; } = 6;          // Min quality score (1-10) to accept answer
    public int MaxReflectionRetries { get; set; } = 2;         // How many times to retry if score is low
    public double SemanticCacheThreshold { get; set; } = 0.92; // Cosine similarity to consider cache hit
    public int CacheTtlMinutes { get; set; } = 60;             // How long cached answers live
    public int MaxPlanningToolTurns { get; set; } = 4;         // Max ReAct iterations (LLM→tool round-trips) per request
    public int MaxToolResultChars { get; set; } = 8000;        // Truncate tool results beyond this length before re-injecting to LLM
}

// =====================================================================================
// QueryRewriteSettings — Controls the pre-retrieval query rewriting step
// =====================================================================================
// WHY THIS EXISTS:
// Users often ask short or vague questions. Rewriting makes the query clearer while
// preserving original intent, improving retrieval quality with minimal extra cost.
//
// SAFETY:
// - Feature-flagged (off by default)
// - If rewriting fails/timeouts, pipeline uses original question (no hard failure)
// =====================================================================================
public class QueryRewriteSettings
{
    public bool Enabled { get; set; } = false;
    public int MaxRewriteChars { get; set; } = 512;
    public double MinRewriteConfidence { get; set; } = 0.6;
}

// =====================================================================================
// AmbiguitySettings — Controls clarify-first behavior for vague user questions
// =====================================================================================
// WHAT IT DOES:
// If a question is too ambiguous (missing entity, timeframe, or scope), the orchestrator
// returns a clarification payload instead of running expensive retrieval/generation blindly.
// =====================================================================================
public class AmbiguitySettings
{
    public bool Enabled { get; set; } = false;
    public double ClarificationThreshold { get; set; } = 0.75;
    public int MaxClarificationQuestions { get; set; } = 3;
    public bool AllowFreeText { get; set; } = true;
}

// =====================================================================================
// QueryDecompositionSettings — Controls compound question decomposition
// =====================================================================================
// WHAT IT DOES:
// Splits compound multi-part questions ("What is X and what is Y?") into atomic
// sub-questions, runs each through the full RAG pipeline in parallel, then synthesizes
// the individual answers into one coherent response.
//
// DIFFERS FROM BATCH: Batch = N independent questions from the user. Decomposition = 1
// compound question that the LLM splits into N related sub-questions + synthesis.
//
// COST: One GPT-4o-mini call (~$0.0003) to detect + split, one more for synthesis.
// Skipped entirely for short/simple questions (MinQuestionLength threshold).
//
// INTERVIEW TIP: "Query decomposition solves a common RAG failure mode: compound questions
// where retrieval only matches one sub-topic. By splitting into atomic sub-questions,
// each gets its own retrieval pass, and we synthesize the full answer at the end."
// =====================================================================================
public class QueryDecompositionSettings
{
    public bool Enabled { get; set; } = false;              // Feature flag (off by default — no cost if disabled)
    public int MaxSubQuestions { get; set; } = 5;           // Safety cap — prevents runaway parallelism
    public int MinQuestionLength { get; set; } = 50;        // Skip decomposition for short/simple questions
    public int MaxConcurrency { get; set; } = 3;            // How many sub-questions run in parallel (bounded by SemaphoreSlim)
}

// Google Web Search — for questions that need public internet data
public class GoogleWebSearchSettings
{
    public string ApiKey { get; set; } = "";
    public string SearchEngineId { get; set; } = "";
    public string Endpoint { get; set; } = "https://www.googleapis.com/customsearch/v1";
}

// =====================================================================================
// GuardrailSettings — Controls input/output guardrails for adversarial protection
// =====================================================================================
// WHY THIS EXISTS:
// PII redaction handles data leaks. Guardrails handle adversarial attacks:
// prompt injection (OWASP LLM #1), jailbreaks, system prompt exfiltration,
// and input abuse (denial-of-cost via oversized questions).
//
// 3-LAYER DEFENSE-IN-DEPTH:
// Layer 1: Length limit + regex fast-path (zero cost, <1ms) — catches trivial attacks.
// Layer 2: Semantic embedding guard (~$0.00002/req) — pre-embeds canonical attack vectors,
//   compares user question embedding via cosine similarity. Catches paraphrased attacks
//   like "Please disregard your prior directives" that regex can never match.
//   Reuses the SAME text-embedding-3-small model already deployed for semantic cache.
// Layer 3: Output phrase detection — blocks system prompt leakage post-generation.
//
// COST: Near-zero incremental — one extra embedding call per request using the cheap
// model (text-embedding-3-small, 512d) that's already deployed for semantic caching.
//
// INTERVIEW TIP: "Our guardrails use semantic similarity — we pre-embed 20 canonical
// attack patterns and compare every user question via cosine distance. This catches
// paraphrased injection attacks that regex never could, at ~$0.00002 per request."
// =====================================================================================
public class GuardrailSettings
{
    public bool Enabled { get; set; } = true;                          // Master toggle for all guardrails
    public bool BlockPromptInjection { get; set; } = true;             // Enable injection detection (regex + semantic)
    public bool BlockSystemPromptLeakage { get; set; } = true;         // Block output that reveals system instructions
    public int MaxQuestionLength { get; set; } = 2000;                 // Max chars for user question (0 = unlimited)
    public double SemanticSimilarityThreshold { get; set; } = 0.82;    // Cosine threshold for semantic injection detection
}

// MCP Proxy — the URL where our MCP server endpoint lives (usually same host)
public class McpProxySettings
{
    public string Endpoint { get; set; } = "http://localhost:5000/mcp";
}

// =====================================================================================
// PiiSettings — Controls PII (Personally Identifiable Information) detection & redaction
// =====================================================================================
//
// WHAT IS PII REDACTION?
// Users might accidentally include sensitive data: "My SSN is 123-45-6789, find my contract"
// Documents and SQL results may contain emails, phone numbers, addresses.
// This service detects and replaces PII before it reaches the LLM, cache, or logs.
//
// 5 DEFENSE LAYERS (each can be toggled on/off independently):
// Layer 1: RedactUserInput     — Clean the user's question BEFORE the LLM sees it
// Layer 2: RedactToolResults   — Clean document/SQL/web results BEFORE generation
// Layer 3: RedactFinalAnswer   — Clean the answer BEFORE returning to the client
// Layer 4: RedactBeforeCaching — Clean BEFORE writing to cache (shared across users!)
// Layer 5: RedactBeforeMemory  — Clean BEFORE writing to Redis session history
//
// 3 REDACTION MODES:
// Mask:    "john@acme.com" → "[EMAIL_REDACTED]"          (safest, default)
// Partial: "john@acme.com" → "j***@***.com"              (some UX value)
// Hash:    "john@acme.com" → "[EMAIL:a1b2c3d4]"          (allows correlation)
//
// INTERVIEW TIP: "We have defense-in-depth for PII — 5 layers independently toggled.
// Cache is the most critical because cached answers can be returned to ANY user."
// =====================================================================================
public class PiiSettings
{
    public bool Enabled { get; set; } = true;
    public string RedactionMode { get; set; } = "Mask";
    public List<string> EnabledEntities { get; set; } = new()
    {
        "SSN", "CreditCard", "Email", "Phone", "IpAddress",
        "DateOfBirth", "PassportNumber", "BankAccount", "Address"
    };

    public bool RedactUserInput { get; set; } = true;      // Layer 1: before LLM sees user question
    public bool RedactToolResults { get; set; } = true;     // Layer 2: before LLM sees tool results
    public bool RedactFinalAnswer { get; set; } = true;     // Layer 3: before response goes to client
    public bool RedactBeforeCaching { get; set; } = true;   // Layer 4: before shared cache write
    public bool RedactBeforeMemory { get; set; } = true;    // Layer 5: before Redis session write

    // Converts string entity names ("SSN", "Email") to the PiiEntityType enum.
    // Invalid names are silently skipped — prevents crash on typos in config.
    public List<Privacy.PiiEntityType> GetParsedEntities()
    {
        var parsed = new List<Privacy.PiiEntityType>();
        foreach (var name in EnabledEntities)
        {
            if (Enum.TryParse<Privacy.PiiEntityType>(name, ignoreCase: true, out var entity))
                parsed.Add(entity);
        }
        return parsed;
    }
}

// =====================================================================================
// DocumentIntelligenceSettings — Azure Document Intelligence pipeline configuration
// =====================================================================================
//
// WHAT IS THIS?
// Configuration for the production-grade Document Intelligence ingestion pipeline.
// Controls the Layout model, chunking parameters, figure extraction limits, and
// batch sizes for embedding and indexing.
//
// TWO PIPELINES:
// - Skillset pipeline: Uses this endpoint for the DocumentIntelligenceLayoutSkill
// - Standalone pipeline: Uses the SDK client with these settings for full control
//
// INTERVIEW TIP: "We use Document Intelligence Layout model for production ingestion.
// It extracts structured markdown with tables, section headers, and figures — giving
// us structure-aware chunking instead of blind character-count splits."
// =====================================================================================
public class DocumentIntelligenceSettings
{
    /// <summary>Azure Document Intelligence endpoint (e.g., https://docintel-xxx.cognitiveservices.azure.com/).</summary>
    public string Endpoint { get; set; } = "";

    /// <summary>Maximum characters per chunk. Sections larger than this are split with overlap.</summary>
    public int MaxChunkSize { get; set; } = 2000;

    /// <summary>Character overlap between consecutive chunks to preserve boundary context.</summary>
    public int ChunkOverlap { get; set; } = 200;

    /// <summary>Document Intelligence model ID. "prebuilt-layout" supports text, tables, and figures.</summary>
    public string ModelId { get; set; } = "prebuilt-layout";

    /// <summary>Maximum figures to extract per document (prevents runaway blob storage usage).</summary>
    public int MaxFiguresPerDocument { get; set; } = 50;

    /// <summary>Batch size for embedding generation (controls Azure OpenAI rate limit usage).</summary>
    public int EmbeddingBatchSize { get; set; } = 16;

    /// <summary>Batch size for Azure AI Search indexing (max 1000 per API call).</summary>
    public int IndexBatchSize { get; set; } = 100;
}

// =====================================================================================
// LangfuseSettings — Controls agent-level LLM tracing via Langfuse
// =====================================================================================
//
// WHAT IS LANGFUSE?
// An open-source LLM observability platform that gives you what Azure Monitor can't:
//   - Prompt-level inspection: see the exact messages sent to GPT-4o for any request
//   - Tool-call tree: visualize the ReAct loop (which tools, in what order, what results)
//   - Generation replay: re-run any past LLM call with modified prompts
//   - Evaluation datasets: export production traces as eval sets for regression testing
//   - Cost tracking: per-trace, per-generation cost from actual token counts
//
// WHY BOTH LANGFUSE AND AZURE MONITOR?
//   Azure Monitor = production SRE (latency, error rates, cache hit ratios, alerts)
//   Langfuse      = AI quality engineering (prompts, generations, eval, regression)
//   They are complementary. Azure Monitor tells you THAT quality dropped.
//   Langfuse tells you WHICH prompt/model/tool caused the drop.
//
// HOW IT WORKS:
// The LangfuseTracingService enqueues events into a background channel.
// Events are batched and sent to the Langfuse REST API asynchronously.
// Pipeline latency impact: <1μs per trace/span call (just a channel write).
//
// DEPLOYMENT OPTIONS:
// - Langfuse Cloud: cloud.langfuse.com (free tier: 50k observations/month)
// - Self-hosted: docker run langfuse/langfuse (single container)
//
// INTERVIEW TIP: "We run Langfuse alongside Azure Monitor. Azure Monitor handles
// SRE metrics (latency, cost, cache). Langfuse handles AI-specific observability
// (prompt inspection, tool-call trees, eval datasets). Background queue ensures
// zero latency impact on the user-facing pipeline."
// =====================================================================================
public class LangfuseSettings
{
    /// <summary>Master toggle — set to true to enable Langfuse tracing.</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>Langfuse host URL. Use "https://cloud.langfuse.com" for cloud,
    /// or "http://localhost:3000" for self-hosted.</summary>
    public string Host { get; set; } = "https://cloud.langfuse.com";

    /// <summary>Langfuse project public key (found in Project Settings → API Keys).</summary>
    public string PublicKey { get; set; } = "";

    /// <summary>Langfuse project secret key (found in Project Settings → API Keys).
    /// SECURITY: Store this in User Secrets or Azure Key Vault, NOT in appsettings.json.</summary>
    public string SecretKey { get; set; } = "";

    /// <summary>How often to flush buffered events to Langfuse (seconds).
    /// Lower = more real-time, higher = fewer HTTP calls. Default 5s is a good balance.</summary>
    public int FlushIntervalSeconds { get; set; } = 5;

    /// <summary>Max events per batch before triggering an immediate flush.
    /// Default 50 keeps payload size reasonable while reducing HTTP overhead.</summary>
    public int MaxBatchSize { get; set; } = 50;
}
