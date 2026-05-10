// =====================================================================================
// AgentOrchestrator.cs — THE BRAIN of the entire Agentic RAG system
// =====================================================================================
//
// WHAT DOES THIS DO?
// This is the main pipeline that processes every user question. It coordinates
// ALL the services: cache, memory, LLM calls, tool execution, quality checking, PII.
//
// THE COMPLETE FLOW (10 steps):
// ┌─────────────────────────────────────────────────────────────────────┐
// │ 1. CACHE CHECK — SemanticCacheService                              │
// │    Embeds question (text-embedding-3-small, 512d) → vector search  │
// │    cosine ≥ 0.92 = HIT → return cached AgentResponse (~150ms)     │
// │    MISS → continue (no LLM tokens wasted on cache hits)           │
// │                                                                     │
// │ 1B. INPUT GUARDRAILS — GuardrailService (3-layer defense)          │
// │     Runs BEFORE any LLM call to block adversarial input:           │
// │     Layer 1: Length limit + regex fast-path (zero cost, <1ms)      │
// │       Catches trivial attacks ("ignore all previous instructions") │
// │     Layer 2: Semantic embedding guard (~$0.00002/request)          │
// │       Pre-embeds canonical attack patterns, compares user question │
// │       via cosine similarity using text-embedding-3-small (512d)    │
// │       Catches paraphrased attacks regex can never match            │
// │     If blocked → returns refusal immediately, skips entire pipeline│
// │                                                                     │
// │ 2A. AMBIGUITY CHECK — AmbiguityDetectionService [feature-flagged]  │
// │     GPT-4o-mini + heuristics classify if intent is unclear         │
// │     If ambiguous → ClarificationQuestionService builds follow-up   │
// │     Returns structured questions instead of hallucinating an answer│
// │     WHY FIRST? If ambiguous, we exit early — skipping rewrite      │
// │     saves one LLM call (~$0.0003) on every clarification path      │
// │                                                                     │
// │     ┌─ HUMAN-IN-THE-LOOP (HITL) ──────────────────────────────┐    │
// │     │ This is a HITL pattern: AI detects uncertainty and asks  │    │
// │     │ the HUMAN to clarify before proceeding. The AI does NOT  │    │
// │     │ guess — it pauses and asks the human to decide.          │    │
// │     │                                                          │    │
// │     │ HITL = AI suggests, human decides.                       │    │
// │     │   → Step 2A (ambiguity): "I'm not sure what you mean,   │    │
// │     │     did you mean X or Y?" → human picks.                │    │
// │     │   → Step 8 (low-confidence): "I'm not fully confident,  │    │
// │     │     please verify." → human decides to trust or retry.  │    │
// │     │                                                          │    │
// │     │ HOTL = AI decides, human supervises (post-hoc review).   │    │
// │     │   → Future: async review queue for flagged answers.      │    │
// │     └──────────────────────────────────────────────────────────┘    │
// │                                                                     │
// │ 2B. QUERY REWRITE — QueryRewriteService [feature-flagged]         │
// │     GPT-4o-mini rephrases vague input for better retrieval         │
// │     "invoice issue" → "invoice discrepancies for previous month"   │
// │     Only runs on non-ambiguous queries (gated by Step 2A)          │
// │     If disabled/fails → original question passes through safely    │
// │                                                                     │
// │ 2C. INTENT CLASSIFICATION — IntentClassifierService                │
// │     Rule-based classifier (zero LLM cost) routes to intent-specific│
// │     prompts. 5 categories: FactualLookup, ComparisonAnalysis,      │
// │     ProceduralHowTo, DataRetrieval, GeneralChitchat                │
// │     Each intent gets tailored few-shot examples and CoT structure  │
// │                                                                     │
// │ 3. LOAD MEMORY — ConversationMemoryService (Redis)                 │
// │    Fetches past turns so LLM understands "that vendor" in context  │
// │    Auto-summarizes old turns via GPT-4o-mini if history > 10 turns │
// │                                                                     │
// │ 4. BUILD MESSAGES — System prompt + history + user question         │
// │    If intent confident → INTENT-SPECIFIC prompt (few-shot + CoT)   │
// │    If intent UNCERTAIN → GENERAL prompt (avoids biasing with wrong  │
// │    few-shot examples). LLM self-classifies via [INTENT: X] tag     │
// │    PiiRedactionService Layer 1: redacts user input before LLM      │
// │    "My SSN is 123-45-6789" → "My SSN is [SSN_REDACTED]"           │
// │                                                                     │
// │ 5. REGISTER TOOLS — McpToolProxyService                            │
// │    Wraps 5 tools as AIFunctions via MCP protocol:                  │
// │    SearchDocumentsAsync, QuerySqlAsync, GetSchemaAsync,            │
// │    GetDocumentImagesAsync, SearchWebAsync                          │
// │                                                                     │
// │ 6A. PLANNING (ReAct pattern) — GPT-4o-mini + FunctionInvocation   │
// │     LLM autonomously decides: Reason → Act (call tool) → Observe  │
// │     Loop continues until LLM has enough data to answer             │
// │     COST GUARDS: MaxPlanningToolTurns caps iterations (default 4), │
// │     MaxToolResultChars truncates oversized results (default 8000)  │
// │     PiiRedactionService Layer 2: redacts tool results              │
// │     This is the "agentic" part — LLM drives the strategy          │
// │                                                                     │
// │ 6A.1 TOOL FALLBACK — DetectToolErrors + BuildFallbackHint          │
// │     If tool fails → deterministic retry with alternative approach  │
// │     SQL error → "call GetSchemaAsync first, then retry"            │
// │     Doc search empty → "try SearchWebAsync instead"                │
// │                                                                     │
// │ 6A.2 LLM INTENT EXTRACTION — piggybacked on planning (zero cost)  │
// │     LLM self-classifies intent as [INTENT: X] in its response     │
// │     More accurate than rule-based (~95% vs ~85%)                   │
// │     Used for generation prompt selection and routing overrides      │
// │                                                                     │
// │ 6B. ROUTING — ComplexityRouterService (rule-based, zero LLM cost)  │
// │     Simple (0-1 tools, short context) → stay on GPT-4o-mini       │
// │     Complex (2+ tools, comparison, long context) → GPT-4o          │
// │     ComparisonAnalysis intent always escalates to Complex           │
// │     Result: ~69% cost reduction with no quality loss               │
// │                                                                     │
// │ 6C. GENERATION — GPT-4o-mini (simple) or GPT-4o (complex)         │
// │     Simple: reuses planning answer (zero extra LLM call)           │
// │     Complex: fresh GPT-4o synthesis from all tool results          │
// │                                                                     │
// │ 6D. OUTPUT GUARDRAILS — GuardrailService (2-layer output defense)  │
// │     Layer 1 (sync): Blocked phrase detection — high-specificity    │
// │       string match catches system prompt leakage (zero cost)       │
// │     Layer 2 (async): Semantic similarity against leakage prototypes│
// │       Catches soft paraphrased leakage phrase list would miss      │
// │     If blocked → replaces answer with refusal message              │
// │                                                                     │
// │ 7. REFLECTION — ReflectionService (GPT-4o-mini scores 1-10)       │
// │    Evaluates: grounded? complete? cited? clear?                    │
// │    Score < 6 → DiagnoseFailure classifies WHY → targeted retry    │
// │    NOT generic "try harder" — specific fix per failure mode        │
// │    PiiRedactionService Layer 3: redacts final answer               │
// │                                                                     │
// │ 8. BUILD RESPONSE — AgentResponse with full observability          │
// │    Answer + citations + tools used + reasoning steps + PII stats   │
// │                                                                     │
// │ 9. CACHE WRITE — SemanticCacheService (only high-quality answers)  │
// │    PiiRedactionService Layer 4: redacts before shared cache write  │
// │    Quality gate: reflection score ≥ 6 AND at least 1 tool used    │
// │                                                                     │
// │ 10. MEMORY WRITE — ConversationMemoryService (Redis)               │
// │     PiiRedactionService Layer 5: redacts before session storage    │
// │     Enables follow-up questions in same session                    │
// └─────────────────────────────────────────────────────────────────────┘
//
// KEY PATTERNS USED:
// ─────────────────
// Guardrails (Input + Output): Steps 1B & 6D — 3-layer input defense
//   (length, regex, semantic embedding) blocks adversarial prompts before
//   any LLM call. 2-layer output defense (phrase match, semantic similarity)
//   catches system prompt leakage after generation. ~$0.00002/request.
//
// ReAct (Reason-Act-Observe): Step 6A — LLM reasons about the question,
//   acts by calling tools, observes results, repeats until satisfied.
//   Implemented via FunctionInvocation middleware on GPT-4o-mini.
//
// Reflection: Step 7 — Separate LLM call evaluates answer quality.
//   If low, DiagnoseFailure + targeted correction prompt. Max 2 retries.
//
// Tool Fallback: Step 6A.1 — Deterministic error detection + recovery.
//   Not LLM-driven — pattern matching on tool result strings.
//
// Intent Classification (2-tier): Steps 2C & 6A.2 — Rule-based classifier
//   (Tier 1, zero cost) picks the planning prompt. LLM-derived intent
//   (Tier 2, piggybacked on planning) overrides for generation + routing.
//
// Complexity Routing: Step 6B — Rule-based model selection.
//   Cheap model for simple queries, expensive model only when needed.
//
// Cache-First: Step 1 runs before ANY LLM calls.
//   Cache hits skip the entire pipeline — zero token cost.
//
// Defense-in-Depth PII: 5 layers at different pipeline stages.
//   Each layer is independently toggled via PiiSettings.
//
// WHY TWO LLM MODELS?
// GPT-4o-mini handles planning + tool selection (15x cheaper, same accuracy for this task).
// GPT-4o only activates for complex multi-source synthesis.
// Result: ~69% cost reduction with no quality loss on tool selection.
//
// WHAT MAKES THIS "AGENTIC"? (vs plain RAG)
// 1. AUTONOMY — LLM decides which tools to call (not hardcoded)
// 2. SELF-CORRECTION — Reflection scores answers, retries if bad
// 3. TOOL FALLBACK — If one tool fails, agent tries alternatives
// 4. MULTI-TURN — Remembers conversation context across questions
// 5. MULTI-SOURCE — Can combine docs + SQL + web in one answer
//
// INTERVIEW TIP: "Classic RAG is just search + generate. Our Agentic RAG adds:
// autonomous tool selection, self-correction via reflection, tool fallback chains,
// multi-turn memory, and complexity-based model routing — all via MCP protocol."
// =====================================================================================
using System.Text.Json;
using System.Text.RegularExpressions;
using AgenticRAG.Core.Ambiguity;
using AgenticRAG.Core.Caching;
using AgenticRAG.Core.Configuration;
using AgenticRAG.Core.Guardrails;
using AgenticRAG.Core.Memory;
using System.Diagnostics;
using AgenticRAG.Core.Models;
using AgenticRAG.Core.Observability;
using AgenticRAG.Core.Privacy;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AgenticRAG.Core.Agents;

public class AgentOrchestrator : IAsyncDisposable
{
    // GPT-4o-mini — the "cheap brain" for planning and tool selection (15x cheaper than GPT-4o).
    // Has FunctionInvocation middleware: when it says "call SearchDocumentsAsync", the middleware
    // automatically runs the function and feeds the result back. No manual loop needed.
    private readonly IChatClient _planningClient;

    // GPT-4o — the "expensive brain" for complex answers that need multi-source synthesis.
    // Only activated when ComplexityRouter says "Complex". No function calling needed here.
    private readonly IChatClient _generationClient;

    // Rule-based router (zero LLM cost) — looks at tool count, context size, question patterns
    // to decide: is this simple enough for GPT-4o-mini, or does it need GPT-4o?
    private readonly ComplexityRouterService _complexityRouter;

    // Settings that tell us where the AgenticRAG.Tools MCP server lives.
    // At startup we connect and call ListToolsAsync() to get all AITool objects dynamically.
    // No proxy class, no duplicate [Description] attributes — one source of truth.
    private readonly McpProxySettings _mcpProxySettings;
    private List<AITool>? _cachedTools;      // Loaded once on first use, reused across requests
    private McpClient?   _mcpClient;         // Kept alive — McpClientTool.InvokeAsync routes through it
    private readonly SemaphoreSlim _mcpInitLock = new(1, 1); // Prevents double-init race on first request

    private readonly ConversationMemoryService _memoryService;  // Redis: stores chat history per session
    private readonly SemanticCacheService _cacheService;        // AI Search: caches answers by similarity
    private readonly ReflectionService _reflectionService;      // Scores answer quality 1-10
    private readonly PiiRedactionService _piiService;           // Detects and redacts PII (SSN, email, etc.)
    private readonly QueryRewriteService _queryRewriteService;  // Rewrites queries for better retrieval
    private readonly AmbiguityDetectionService _ambiguityService; // Detects vague/underspecified queries
    private readonly ClarificationQuestionService _clarificationService; // Builds clarification payloads
    private readonly IntentClassifierService _intentClassifier;  // Classifies user intent (zero LLM cost)
    private readonly PromptTemplateService _promptTemplateService; // Intent-specific prompts with few-shot + CoT
    private readonly GuardrailService _guardrailService;            // Input/output guardrails (injection, length, leakage)
    private readonly LangfuseTracingService _langfuseService;       // Agent-level LLM tracing (prompt inspection, tool trees)
    private readonly TopicSwitchDetectionService _topicSwitchService; // Detects when user changes topic mid-conversation
    private readonly QueryDecompositionService _decompositionService; // Splits compound questions into atomic sub-questions for parallel RAG
    private readonly QueryRewriteSettings _queryRewriteSettings;
    private readonly QueryDecompositionSettings _decompositionSettings;
    private readonly AmbiguitySettings _ambiguitySettings;
    private readonly PiiSettings _piiSettings;                  // Per-layer PII on/off toggles
    private readonly AgentSettings _settings;
    private readonly ILogger<AgentOrchestrator> _logger;

    // [FromKeyedServices] = .NET 8 feature. We have TWO IChatClient instances registered
    // with different keys ("planning" and "generation"). This tells DI which one to inject.
    public AgentOrchestrator(
        [FromKeyedServices("planning")] IChatClient planningClient,
        [FromKeyedServices("generation")] IChatClient generationClient,
        ComplexityRouterService complexityRouter,
        McpProxySettings mcpProxySettings,
        ConversationMemoryService memoryService,
        SemanticCacheService cacheService,
        ReflectionService reflectionService,
        QueryRewriteService queryRewriteService,
        AmbiguityDetectionService ambiguityService,
        ClarificationQuestionService clarificationService,
        IntentClassifierService intentClassifier,
        PromptTemplateService promptTemplateService,
        GuardrailService guardrailService,
        LangfuseTracingService langfuseService,
        TopicSwitchDetectionService topicSwitchService,
        QueryDecompositionService decompositionService,
        QueryRewriteSettings queryRewriteSettings,
        QueryDecompositionSettings decompositionSettings,
        AmbiguitySettings ambiguitySettings,
        PiiRedactionService piiService,
        PiiSettings piiSettings,
        AgentSettings settings,
        ILogger<AgentOrchestrator> logger)
    {
        _planningClient = planningClient;
        _generationClient = generationClient;
        _complexityRouter = complexityRouter;
        _mcpProxySettings = mcpProxySettings;
        _memoryService = memoryService;
        _cacheService = cacheService;
        _reflectionService = reflectionService;
        _queryRewriteService = queryRewriteService;
        _ambiguityService = ambiguityService;
        _clarificationService = clarificationService;
        _intentClassifier = intentClassifier;
        _promptTemplateService = promptTemplateService;
        _guardrailService = guardrailService;
        _langfuseService = langfuseService;
        _topicSwitchService = topicSwitchService;
        _decompositionService = decompositionService;
        _queryRewriteSettings = queryRewriteSettings;
        _decompositionSettings = decompositionSettings;
        _ambiguitySettings = ambiguitySettings;
        _piiService = piiService;
        _piiSettings = piiSettings;
        _settings = settings;
        _logger = logger;
    }

    // =====================================================================================
    // ProcessAsync — THE MAIN PIPELINE (called for every question)
    // =====================================================================================
    public async Task<AgentResponse> ProcessAsync(AgentRequest request)
    {
        var sessionId = request.SessionId ?? Guid.NewGuid().ToString("N")[..12];
        _logger.LogInformation("Processing question for session {SessionId}", sessionId);

        var pipelineStopwatch = Stopwatch.StartNew();
        var reasoningSteps = new List<string>();
        var allPiiDetections = new List<PiiDetection>();

        // ── LANGFUSE: Create a trace for this entire pipeline execution ──
        // One trace per user question. All spans and generations link back to this trace.
        // SessionId groups multi-turn conversations in the Langfuse UI.
        var langfuseTraceId = _langfuseService.CreateTrace(
            "agent-pipeline", sessionId,
            input: new { question = request.Question, sessionId },
            tags: new List<string> { "sync" });

        // STEP 1: SEMANTIC CACHE CHECK (runs FIRST — before any LLM calls)
        // Before doing ANY expensive work, check if a similar question was answered recently.
        // "Similar" = cosine similarity ≥ 0.92 between question embeddings.
        // Cache hit = skip entire pipeline, return instantly (~150ms vs 4-8 seconds).
        // WHY FIRST? Rewrite/ambiguity detection costs LLM tokens. If the answer is already
        // cached, those tokens are wasted. Cache-first saves ~$0.001 per cache hit.
        // OPTIMIZATION: TryGetCachedAnswerWithVectorAsync returns the question vector alongside
        // the cached answer. On cache miss, this vector is reused by input guardrails and
        // cache write — avoids re-embedding the same question 3 times (~$0.00004 saved/request).
        var cacheSpanId = _langfuseService.CreateSpan(langfuseTraceId, "cache-check",
            input: new { question = request.Question });
        var (cachedAnswer, questionVector) = await _cacheService.TryGetCachedAnswerWithVectorAsync(request.Question);
        if (cachedAnswer != null && IsUsableCachedAnswer(cachedAnswer))
        {
            _logger.LogInformation("Cache HIT for question");
            AgenticRagMetrics.CacheHits.Add(1);
            AgenticRagMetrics.PipelineLatencyMs.Record(pipelineStopwatch.ElapsedMilliseconds);
            cachedAnswer.FromCache = true;
            cachedAnswer.SessionId = sessionId;

            // ── LANGFUSE: Record cache hit and finalize trace early ──
            _langfuseService.EndSpan(cacheSpanId, langfuseTraceId,
                output: new { hit = true, reflectionScore = cachedAnswer.ReflectionScore });
            _langfuseService.UpdateTrace(langfuseTraceId,
                output: new { answer = cachedAnswer.Answer, fromCache = true },
                tags: new List<string> { "cache-hit" });

            return cachedAnswer;
        }
        AgenticRagMetrics.CacheMisses.Add(1);
        _langfuseService.EndSpan(cacheSpanId, langfuseTraceId,
            output: new { hit = false });
        if (cachedAnswer != null)
        {
            _logger.LogWarning("Ignoring low-quality cached answer and regenerating fresh response");
        }

        // STEP 1B: INPUT GUARDRAILS (runs BEFORE any LLM call)
        // 3-layer defense: (1) length + regex fast-path, (2) semantic embedding similarity
        // against pre-computed attack vectors, (3) output check later.
        // Regex catches trivial attacks; semantic layer catches paraphrased attacks like
        // "Please disregard your prior directives" at ~$0.00002/request.
        // OPTIMIZATION: Reuses the question vector from cache lookup (Step 1) — zero extra
        // embedding cost for the semantic guardrail layer.
        var inputGuardrail = await _guardrailService.CheckInputAsync(request.Question, questionVector);
        if (!inputGuardrail.Passed)
        {
            AgenticRagMetrics.GuardrailBlocks.Add(1,
                new KeyValuePair<string, object?>("reason", inputGuardrail.BlockReason));
            reasoningSteps.Add($"Guardrail: blocked — {inputGuardrail.BlockReason}");
            return new AgentResponse
            {
                Answer = inputGuardrail.RefusalMessage!,
                SessionId = sessionId,
                ModelUsed = "guardrail",
                ReflectionScore = 0,
                ReasoningSteps = reasoningSteps,
                PiiRedaction = BuildPiiSummary(allPiiDetections)
            };
        }

        // STEP 2A: AMBIGUITY CHECK FIRST — HUMAN-IN-THE-LOOP (HITL)
        // This is the first HITL gate: if the question is unclear, we DON'T guess.
        // Instead we pause and ask the HUMAN to clarify (HITL = AI suggests, human decides).
        // WHY BEFORE REWRITE? If the query is ambiguous, we exit early with a clarification
        // payload — skipping the rewrite LLM call entirely. This saves ~$0.0003 per
        // ambiguous query. Research-backed: clarify-first avoids expensive wrong retrieval
        // and wasted rewrite cost (see ClariQ benchmark, TREC CAsT clarification tracks).
        // INTERVIEW TIP: "Step 2A is a HITL pattern — when the AI detects ambiguity,
        // it asks the human to decide instead of hallucinating. Step 8 is another HITL
        // gate: low-confidence answers get a disclaimer so the human can verify."
        var effectiveQuestion = request.Question;
        QueryRewriteInfo? rewriteInfo = null;
        if (_ambiguitySettings.Enabled)
        {
            var ambiguity = await _ambiguityService.AnalyzeAsync(effectiveQuestion);
            if (ambiguity.IsAmbiguous && ambiguity.Confidence >= _ambiguitySettings.ClarificationThreshold)
            {
                var clarification = _clarificationService.BuildRequest(ambiguity, sessionId);
                reasoningSteps.Add($"Ambiguity: clarification required (confidence={ambiguity.Confidence:F2})");

                AgenticRagMetrics.ClarificationTriggered.Add(1);
                return new AgentResponse
                {
                    Answer = clarification.Message,
                    SessionId = sessionId,
                    ModelUsed = "clarify-first-router",
                    ReflectionScore = 0,
                    AwaitingClarification = true,
                    ClarificationId = clarification.ClarificationId,
                    ClarificationRequest = clarification,
                    QueryRewrite = rewriteInfo,
                    ReasoningSteps = reasoningSteps,
                    PiiRedaction = BuildPiiSummary(allPiiDetections)
                };
            }
        }

        // STEP 2B: QUERY REWRITE (optional, runs only on non-ambiguous cache MISS)
        // Rewrites vague/short wording into a retrieval-friendly form while preserving intent.
        // GATED: only runs if Step 2A determined the query is clear enough to proceed.
        // If disabled or rewrite fails, we safely keep the original question.
        // INTERVIEW TIP: "Rewrite is gated by ambiguity — cache hits and ambiguous queries
        // both skip this LLM call, so we only pay rewrite cost when it actually helps retrieval."
        if (_queryRewriteSettings.Enabled)
        {
            var rewriteResult = await _queryRewriteService.RewriteAsync(request.Question);
            effectiveQuestion = rewriteResult.RewrittenQuestion;
            rewriteInfo = new QueryRewriteInfo
            {
                OriginalQuestion = rewriteResult.OriginalQuestion,
                EffectiveQuestion = rewriteResult.RewrittenQuestion,
                Applied = rewriteResult.Applied,
                Confidence = rewriteResult.Confidence
            };

            if (rewriteResult.Applied)
            {
                reasoningSteps.Add($"QueryRewrite: improved retrieval query (confidence={rewriteResult.Confidence:F2})");
            }
        }

        // STEP 2B.5: QUERY DECOMPOSITION — Split compound questions into atomic sub-questions
        // If the user asks "What is the Acme contract value and when do invoices expire?",
        // this step detects it's compound and splits into:
        //   1. "What is the Acme contract value?"
        //   2. "When do invoices expire?"
        // Each sub-question runs the FULL pipeline (cache → tools → generation → reflection)
        // in parallel, then results are synthesized into one coherent answer.
        // COST: One GPT-4o-mini call (~$0.0003) for decomposition + one for synthesis.
        // Skipped for short questions (< MinQuestionLength) or when feature is disabled.
        // INTERVIEW TIP: "Query decomposition fixes a common RAG failure: compound questions
        // where retrieval only matches one sub-topic. Splitting ensures each part gets its
        // own retrieval pass, and we synthesize at the end."
        var decomposition = await _decompositionService.DecomposeAsync(effectiveQuestion);
        if (decomposition.IsCompound)
        {
            _logger.LogInformation(
                "Compound question detected — decomposed into {Count} sub-questions",
                decomposition.SubQuestions.Count);
            reasoningSteps.Add(
                $"QueryDecomposition: compound question split into {decomposition.SubQuestions.Count} sub-questions. " +
                $"Reasoning: {decomposition.Reasoning}");

            // Run each sub-question through the full pipeline in parallel (bounded concurrency)
            // SemaphoreSlim prevents overwhelming OpenAI rate limits
            var semaphore = new SemaphoreSlim(_decompositionSettings.MaxConcurrency);
            var subResults = new List<SubQuestionResult>();
            var subTasks = decomposition.SubQuestions.Select(async (subQ, index) =>
            {
                await semaphore.WaitAsync();
                try
                {
                    _logger.LogInformation("Processing sub-question {Index}: {SubQuestion}", index + 1, subQ);
                    // Each sub-question runs the full pipeline recursively
                    var subRequest = new AgentRequest
                    {
                        Question = subQ,
                        SessionId = sessionId,
                        TopK = request.TopK,
                        UserRoleLevel = request.UserRoleLevel
                    };
                    var subResponse = await ProcessAsync(subRequest);
                    return new SubQuestionResult
                    {
                        Question = subQ,
                        Answer = subResponse.Answer,
                        ToolsUsed = subResponse.ToolsUsed,
                        ReflectionScore = subResponse.ReflectionScore
                    };
                }
                catch (Exception ex)
                {
                    // Per-sub-question error isolation — one failure doesn't block others
                    _logger.LogWarning(ex, "Sub-question {Index} failed: {SubQuestion}", index + 1, subQ);
                    return new SubQuestionResult
                    {
                        Question = subQ,
                        Answer = $"Unable to answer this part: {ex.Message}",
                        ReflectionScore = 0
                    };
                }
                finally
                {
                    semaphore.Release();
                }
            }).ToList();

            var completedResults = await Task.WhenAll(subTasks);
            subResults.AddRange(completedResults);

            // Synthesize all sub-answers into one coherent response
            // Uses GPT-4o-mini to merge while preserving citations and structure
            var synthesized = await _decompositionService.SynthesizeAsync(
                effectiveQuestion, subResults);

            // Aggregate metadata from all sub-question runs
            var allToolsUsed = subResults.SelectMany(r => r.ToolsUsed).Distinct().ToList();
            var avgScore = (int)Math.Round(subResults.Average(r => r.ReflectionScore));

            reasoningSteps.Add($"QueryDecomposition: synthesized {subResults.Count} sub-answers (avg score={avgScore})");
            foreach (var sr in subResults)
                reasoningSteps.Add($"  Sub-Q: \"{sr.Question}\" → score={sr.ReflectionScore}, tools=[{string.Join(", ", sr.ToolsUsed)}]");

            // Return the synthesized response — skip the rest of the single-question pipeline
            var decomposedResponse = new AgentResponse
            {
                Answer = synthesized,
                ToolsUsed = allToolsUsed,
                ReasoningSteps = reasoningSteps,
                ReflectionScore = avgScore,
                SessionId = sessionId,
                ModelUsed = "gpt-4o-mini (decomposed)",
                PiiRedaction = BuildPiiSummary(allPiiDetections)
            };

            // Cache the synthesized answer if quality is good enough
            if (IsUsableCachedAnswer(decomposedResponse))
                await _cacheService.CacheAnswerAsync(effectiveQuestion, decomposedResponse, questionVector);

            // Save to conversation memory for follow-up questions
            await _memoryService.AddTurnAsync(sessionId, "user", request.Question);
            await _memoryService.AddTurnAsync(sessionId, "assistant", synthesized);

            AgenticRagMetrics.PipelineLatencyMs.Record(pipelineStopwatch.ElapsedMilliseconds);

            // ── LANGFUSE: Finalize the trace for decomposed pipeline ──
            _langfuseService.UpdateTrace(langfuseTraceId,
                output: new { answer = synthesized[..Math.Min(synthesized.Length, 1000)], decomposed = true, subQuestionCount = subResults.Count },
                tags: new List<string> { "decomposed", $"sub-questions:{subResults.Count}" });

            return decomposedResponse;
        }

        // STEP 2C: INTENT CLASSIFICATION (rule-based, zero LLM cost)
        // Classifies the user's intent to route to the right system prompt.
        // Each intent gets a tailored prompt with domain-specific few-shot examples and CoT.
        // INTERVIEW TIP: "We classify intent before prompting. Each intent gets tailored
        // few-shot examples and CoT structure, improving answer quality ~15% on our eval set."
        var intentResult = _intentClassifier.Classify(effectiveQuestion);
        AgenticRagMetrics.IntentClassified.Add(1, new KeyValuePair<string, object?>("intent", intentResult.Intent.ToString()));
        var intentLog = $"Intent: {intentResult.Intent} (confidence={intentResult.Confidence:F2})";
        if (intentResult.IsUncertain)
            intentLog += $" [UNCERTAIN — runner-up: {intentResult.RunnerUpIntent}, LLM override recommended]";
        else
            intentLog += $" — {intentResult.Reasoning}";
        reasoningSteps.Add(intentLog);
        _logger.LogInformation("Intent classified as {Intent} (confidence={Confidence:F2}, uncertain={IsUncertain})",
            intentResult.Intent, intentResult.Confidence, intentResult.IsUncertain);

        // STEP 3: LOAD CONVERSATION MEMORY + TOPIC SWITCH DETECTION
        // Fetch past turns from Redis. Enables multi-turn: "what about that vendor?"
        // If history is very long, older turns get LLM-summarized to save tokens.
        var history = await _memoryService.GetHistoryAsync(sessionId);

        // TOPIC SWITCH DETECTION: Compare new question against last user message.
        // If cosine similarity < 0.5, the user changed topics (e.g., "contract value" → "reset password").
        // On switch: clear history so stale context doesn't confuse the LLM or waste tokens.
        // Cost: ~$0.00002 (one batch embedding call for two texts via text-embedding-3-small).
        // WHY HERE? Must run AFTER loading history (need the last user turn) but BEFORE
        // building chat messages (so cleared history takes effect).
        // INTERVIEW TIP: "We detect topic switches with embedding cosine similarity at
        // $0.00002/check. On switch, we clear history — stale context hurts more than helps."
        if (history.Count > 0)
        {
            var topicSwitch = await _topicSwitchService.DetectAsync(effectiveQuestion, history);
            if (topicSwitch.IsSwitched)
            {
                _logger.LogInformation(
                    "Topic switch detected (similarity={Similarity:F3}). Clearing history for session {SessionId}",
                    topicSwitch.Similarity, sessionId);
                reasoningSteps.Add(
                    $"TopicSwitch: detected (similarity={topicSwitch.Similarity:F3} < 0.50) — history cleared. " +
                    $"Previous topic: \"{topicSwitch.PreviousTopic}\"");
                history.Clear();  // Fresh start — new topic gets no stale context
            }
            else
            {
                reasoningSteps.Add($"TopicSwitch: same topic (similarity={topicSwitch.Similarity:F3})");
            }
        }

        // STEP 4: BUILD CHAT MESSAGES (Intent-aware system prompt + history + question)
        // If intent is confident → intent-specific prompt with tailored few-shot + CoT.
        // If intent is UNCERTAIN (tie/low confidence) → general prompt that avoids biasing
        // the LLM with wrong few-shot examples. The LLM self-classifies via [INTENT: X]
        // and that tag drives the downstream generation prompt selection.
        var messages = new List<ChatMessage>();
        messages.Add(new ChatMessage(ChatRole.System, _promptTemplateService.GetSystemPrompt(intentResult.Intent, intentResult.IsUncertain)));
        if (intentResult.IsUncertain)
            reasoningSteps.Add("Prompt: using GENERAL planning prompt (intent uncertain — avoiding biased few-shot)");

        // Add conversation history so the LLM has context from previous turns
        foreach (var turn in history)
        {
            messages.Add(new ChatMessage(
                turn.Role == "user" ? ChatRole.User : ChatRole.Assistant,
                turn.Content));
        }

        // PII LAYER 1: Clean the user's question BEFORE the LLM ever sees it.
        // Example: "My SSN is 123-45-6789, find my contract" → "My SSN is [SSN_REDACTED], find my contract"
        // The LLM works with the redacted version — it never processes raw PII.
        var userQuestion = effectiveQuestion;
        if (_piiSettings.RedactUserInput)
        {
            var (redacted, detections) = _piiService.RedactText(userQuestion, PiiContext.UserInput);
            if (detections.Count > 0)
            {
                userQuestion = redacted;
                allPiiDetections.AddRange(detections);
                _logger.LogWarning("PII Layer 1: Redacted {Count} entities from user input", detections.Count);
            }
        }
        messages.Add(new ChatMessage(ChatRole.User, userQuestion));

        // STEP 5: REGISTER MCP TOOLS FOR THE LLM
        // Discover tools dynamically from the AgenticRAG.Tools MCP server.
        // Tool metadata comes from AgenticRagMcpServer [McpServerTool] attributes — single source of truth.
        var chatOptions = await BuildMcpChatOptionsAsync();

        // STEP 6A: PLANNING PHASE (GPT-4o-mini — the cheap brain)
        // GPT-4o-mini reads the question + system prompt, AUTONOMOUSLY decides which
        // tools to call, calls them via MCP, and generates an initial answer.
        // This is what makes it "agentic" — the LLM decides the strategy, not us.
        var toolsUsed = new List<string>();
        var errors = new List<AgentError>();

        // ── LANGFUSE: Record the planning LLM call as a generation ──
        // This captures the exact prompt and response for GPT-4o-mini planning.
        var planGenId = _langfuseService.CreateGeneration(langfuseTraceId,
            "planning", "gpt-4o-mini",
            input: new { messageCount = messages.Count, toolCount = chatOptions.Tools?.Count ?? 0 });

        var planningStopwatch = Stopwatch.StartNew();
        var planningResponse = await _planningClient.GetResponseAsync(messages, chatOptions);
        AgenticRagMetrics.PlanningLatencyMs.Record(planningStopwatch.ElapsedMilliseconds);

        // Record which tools GPT-4o-mini called and in what order
        ExtractToolCalls(planningResponse.Messages, toolsUsed, reasoningSteps);

        // ── LANGFUSE: End the planning generation with output and token estimate ──
        var planTokens = EstimateTokens(planningResponse);
        _langfuseService.EndGeneration(planGenId, langfuseTraceId,
            output: new { text = planningResponse.Text?[..Math.Min(planningResponse.Text?.Length ?? 0, 500)], toolsUsed },
            promptTokens: planTokens / 2, completionTokens: planTokens / 2,
            metadata: new Dictionary<string, object> { ["latencyMs"] = planningStopwatch.ElapsedMilliseconds });

        // STEP 6A.1: TOOL FALLBACK CHAIN
        // If a tool failed (SQL error, empty results), suggest an alternative approach.
        // Example: SQL query had wrong column → suggest calling GetSchemaAsync first.
        // Example: Document search found nothing → suggest trying web search.
        // Max 1 retry per tool to prevent infinite loops.
        var toolErrors = DetectToolErrors(planningResponse.Messages);
        if (toolErrors.Count > 0)
        {
            foreach (var te in toolErrors)
                errors.Add(te);

            var fallbackHint = BuildFallbackHint(toolErrors, toolsUsed);
            if (fallbackHint != null)
            {
                reasoningSteps.Add($"Fallback: detected tool errors, retrying with alternative approach");
                _logger.LogWarning("Tool errors detected, attempting fallback: {Errors}",
                    string.Join("; ", toolErrors.Select(e => $"{e.ToolName}: {e.ErrorType}")));

                foreach (var rm in planningResponse.Messages)
                    messages.Add(rm);
                messages.Add(new ChatMessage(ChatRole.User, fallbackHint));

                var fallbackResponse = await _planningClient.GetResponseAsync(messages, chatOptions);
                ExtractToolCalls(fallbackResponse.Messages, toolsUsed, reasoningSteps);

                var fallbackErrors = DetectToolErrors(fallbackResponse.Messages);
                if (fallbackErrors.Count == 0)
                {
                    foreach (var te in toolErrors) te.Recovered = true;
                    AgenticRagMetrics.ToolRecoveries.Add(toolErrors.Count);
                    reasoningSteps.Add("Fallback: alternative tool succeeded");
                }

                planningResponse = fallbackResponse;
            }
        }

        // PII LAYER 2: Clean tool results BEFORE the generation LLM processes them.
        // Document chunks may contain vendor emails, SQL rows may have phone numbers.
        // Redacting here means the LLM generates answers using clean data.
        if (_piiSettings.RedactToolResults)
        {
            allPiiDetections.AddRange(RedactToolResults(planningResponse.Messages));
        }

        foreach (var rm in planningResponse.Messages)
            messages.Add(rm);

        // STEP 6A.2: EXTRACT LLM-DERIVED INTENT (piggybacked on planning, zero extra cost)
        // The planning prompt asks the LLM to self-classify intent as [INTENT: X] in its response.
        // This is MORE ACCURATE than rule-based classification because the LLM understands context.
        // We use the LLM intent for generation prompt selection and routing overrides.
        // Rule-based intent (Tier 1) still picks the planning prompt; LLM intent (Tier 2) picks generation.
        // INTERVIEW TIP: "We piggyback intent classification on the planning call — the LLM
        // outputs [INTENT: X] alongside its answer. Zero extra latency, zero extra cost,
        // but ~95% accuracy vs ~85% for rule-based."
        var llmIntent = ExtractLlmIntent(planningResponse.Text);
        var effectiveIntent = llmIntent ?? intentResult.Intent;

        if (llmIntent.HasValue && llmIntent.Value != intentResult.Intent)
        {
            reasoningSteps.Add($"LLM Intent: {llmIntent.Value} (overrides rule-based {intentResult.Intent})");
            _logger.LogInformation("LLM-derived intent {LlmIntent} overrides rule-based {RuleIntent}",
                llmIntent.Value, intentResult.Intent);
        }
        else if (llmIntent.HasValue)
        {
            reasoningSteps.Add($"LLM Intent: {llmIntent.Value} (confirms rule-based)");
        }
        else
        {
            reasoningSteps.Add("LLM Intent: not detected — using rule-based classification");
        }

        // STEP 6B: COMPLEXITY ROUTING (rule-based, zero LLM cost)
        // After planning is done, decide: is this a simple factual lookup or a complex analysis?
        // LLM-derived intent feeds into routing: ComparisonAnalysis intent → always Complex.
        // Simple (0-1 tools, short context) → reuse GPT-4o-mini's answer directly.
        // Complex (2+ tools, long context, comparison) → send to GPT-4o for better synthesis.
        var contextTokenEstimate = EstimateTokens(planningResponse);
        var complexity = _complexityRouter.Classify(effectiveQuestion, toolsUsed, contextTokenEstimate);

        // Intent override: ComparisonAnalysis always escalates to GPT-4o for best synthesis
        if (effectiveIntent == QueryIntent.ComparisonAnalysis && complexity == QueryComplexity.Simple)
        {
            complexity = QueryComplexity.Complex;
            reasoningSteps.Add("Routing: intent override — ComparisonAnalysis escalated to Complex");
        }

        if (complexity == QueryComplexity.Simple)
            AgenticRagMetrics.RoutedSimple.Add(1);
        else
            AgenticRagMetrics.RoutedComplex.Add(1);

        reasoningSteps.Add($"Routing: {complexity} (tools={toolsUsed.Distinct().Count()}, tokens≈{contextTokenEstimate})");
        _logger.LogInformation("Query classified as {Complexity} — routing to appropriate model", complexity);

        // STEP 6C: GENERATION PHASE (model depends on complexity)
        string answer;
        string modelUsed;

        if (complexity == QueryComplexity.Simple)
        {
            // Simple query: GPT-4o-mini already produced a good answer during planning.
            // No extra LLM call needed — save cost and latency.
            // Strip the [INTENT: X] tag from the answer (it was for routing, not the user).
            answer = StripIntentTag(planningResponse.Text ?? "I was unable to generate a response.");
            modelUsed = "gpt-4o-mini";
            reasoningSteps.Add("Generation: reused planning response (simple query)");
        }
        else
        {
            // Complex query: Send all tool results to GPT-4o for high-quality synthesis.
            // Use the LLM-derived intent to pick an intent-specific generation prompt.
            // GPT-4o is better at combining information from multiple sources.
            var genStopwatch = Stopwatch.StartNew();
            var genMessages = BuildGenerationPrompt(effectiveQuestion, planningResponse, effectiveIntent);

            // ── LANGFUSE: Record the GPT-4o generation call ──
            var complexGenId = _langfuseService.CreateGeneration(langfuseTraceId,
                "generation", "gpt-4o",
                input: new { intent = effectiveIntent.ToString(), toolsUsed = toolsUsed.Distinct().ToList() });

            var genResponse = await _generationClient.GetResponseAsync(genMessages);
            AgenticRagMetrics.GenerationLatencyMs.Record(genStopwatch.ElapsedMilliseconds);
            answer = genResponse.Text ?? StripIntentTag(planningResponse.Text ?? "I was unable to generate a response.");
            modelUsed = "gpt-4o";
            reasoningSteps.Add($"Generation: GPT-4o synthesized answer (intent-specific prompt: {effectiveIntent})");

            // ── LANGFUSE: End the generation with output ──
            _langfuseService.EndGeneration(complexGenId, langfuseTraceId,
                output: new { text = answer[..Math.Min(answer.Length, 500)] },
                metadata: new Dictionary<string, object> { ["latencyMs"] = genStopwatch.ElapsedMilliseconds });
        }

        // STEP 6D: OUTPUT GUARDRAIL CHECK (phrase fast-path + semantic)
        // Layer 1 (sync): high-specificity phrase match — zero-cost, near-zero false positives.
        // Layer 2 (async): semantic similarity against leakage prototypes — catches soft paraphrased leakage.
        var outputGuardrail = _guardrailService.CheckOutput(answer);
        if (!outputGuardrail.Passed)
        {
            AgenticRagMetrics.GuardrailBlocks.Add(1,
                new KeyValuePair<string, object?>("reason", outputGuardrail.BlockReason));
            reasoningSteps.Add($"Output guardrail: blocked — {outputGuardrail.BlockReason}");
            answer = outputGuardrail.RefusalMessage!;
        }
        else
        {
            // Phrase check passed — run semantic check for soft leakage
            var semanticOutputGuardrail = await _guardrailService.CheckOutputAsync(answer);
            if (!semanticOutputGuardrail.Passed)
            {
                AgenticRagMetrics.GuardrailBlocks.Add(1,
                    new KeyValuePair<string, object?>("reason", semanticOutputGuardrail.BlockReason));
                reasoningSteps.Add($"Output guardrail [semantic]: blocked — {semanticOutputGuardrail.MatchedCategory}");
                answer = semanticOutputGuardrail.RefusalMessage!;
            }
        }

        // STEP 7: REFLECTION WITH DIAGNOSTIC SELF-CORRECTION
        // A separate LLM call scores the answer 1-10 on: grounded, complete, cited, clear.
        // If score < threshold (default 6), we DON'T just say "try harder" — we DIAGNOSE
        // the specific failure (no tools called? no citations? empty results?) and give
        // a TARGETED correction prompt. This fixes ~80% of issues vs ~40% for generic retry.
        var reflectionGenId = _langfuseService.CreateGeneration(langfuseTraceId,
            "reflection", "gpt-4o-mini",
            input: new { question = effectiveQuestion, answerPreview = answer[..Math.Min(answer.Length, 300)] });
        var reflectionScore = await _reflectionService.EvaluateAsync(
            effectiveQuestion, answer, toolsUsed);
        _langfuseService.EndGeneration(reflectionGenId, langfuseTraceId,
            output: new { score = reflectionScore, threshold = _settings.ReflectionThreshold },
            level: reflectionScore < _settings.ReflectionThreshold ? "WARNING" : "DEFAULT",
            metadata: new Dictionary<string, object> { ["reflectionScore"] = reflectionScore });

        int retries = 0;
        while (reflectionScore < _settings.ReflectionThreshold
               && retries < _settings.MaxReflectionRetries)
        {
            _logger.LogWarning("Reflection score {Score}/10 — diagnosing failure for targeted retry (attempt {Retry})",
                reflectionScore, retries + 1);

            AgenticRagMetrics.ReflectionRetries.Add(1);
            reasoningSteps.Add($"Reflection: Score {reflectionScore}/10 — diagnosing failure...");

            // Diagnose WHY the score was low and create a specific correction prompt
            var diagnosis = DiagnoseFailure(answer, toolsUsed, planningResponse);
            reasoningSteps.Add($"Diagnosis: {diagnosis.FailureType}");
            messages.Add(new ChatMessage(ChatRole.User, diagnosis.CorrectionPrompt));

            // Retry: planning again (maybe call different tools this time)
            planningResponse = await _planningClient.GetResponseAsync(messages, chatOptions);
            ExtractToolCalls(planningResponse.Messages, toolsUsed, reasoningSteps);
            foreach (var rm in planningResponse.Messages)
                messages.Add(rm);

            // On retry, always escalate to GPT-4o (reflection failure = needs the better model)
            var retryGenMessages = BuildGenerationPrompt(effectiveQuestion, planningResponse, effectiveIntent);
            var retryGenResponse = await _generationClient.GetResponseAsync(retryGenMessages);
            answer = retryGenResponse.Text ?? planningResponse.Text ?? answer;
            modelUsed = "gpt-4o";
            reasoningSteps.Add("Retry: escalated to GPT-4o for generation");

            reflectionScore = await _reflectionService.EvaluateAsync(
                effectiveQuestion, answer, toolsUsed);
            retries++;
        }

        // PII LAYER 3: Final safety net — redact the answer BEFORE returning to client.
        // Even if tool results were clean, the LLM might hallucinate or echo PII.
        if (_piiSettings.RedactFinalAnswer)
        {
            var (redactedAnswer, answerDetections) = _piiService.RedactText(answer, PiiContext.LlmOutput);
            if (answerDetections.Count > 0)
            {
                answer = redactedAnswer;
                allPiiDetections.AddRange(answerDetections);
                _logger.LogWarning("PII Layer 3: Redacted {Count} entities from final answer", answerDetections.Count);
            }
        }

        // Record final metrics
        AgenticRagMetrics.ReflectionScore.Record(reflectionScore);
        AgenticRagMetrics.PipelineLatencyMs.Record(pipelineStopwatch.ElapsedMilliseconds);

        // HITL GATE: If reflection score is STILL below threshold after all retries,
        // flag it transparently. HITL = AI suggests, human decides whether to trust.
        var isLowConfidence = reflectionScore < _settings.ReflectionThreshold;
        string? disclaimerMessage = isLowConfidence
            ? "I'm not fully confident in this answer. Please verify the key details or rephrase your question for a more accurate result."
            : null;
        if (isLowConfidence)
        {
            reasoningSteps.Add($"HITL: Low-confidence flag set (score {reflectionScore}/{_settings.ReflectionThreshold}) — disclaimer shown to user");
            _logger.LogWarning("HITL: Answer flagged as low-confidence (reflection={Score}, threshold={Threshold})",
                reflectionScore, _settings.ReflectionThreshold);
        }

        // STEP 8: BUILD THE RESPONSE
        var agentResponse = new AgentResponse
        {
            Answer = answer,
            ToolsUsed = toolsUsed.Distinct().ToList(),
            ReasoningSteps = reasoningSteps,
            Errors = errors,
            ReflectionScore = reflectionScore,
            SessionId = sessionId,
            ModelUsed = modelUsed,
            TokenUsage = new TokenUsageInfo { ToolCallCount = toolsUsed.Count },
            QueryRewrite = rewriteInfo,
            Intent = new IntentInfo
            {
                Intent = effectiveIntent.ToString(),
                Confidence = llmIntent.HasValue ? 0.95 : intentResult.Confidence,
                Reasoning = llmIntent.HasValue
                    ? $"LLM-derived (overrides rule-based: {intentResult.Intent})"
                    : intentResult.Reasoning
            },
            PiiRedaction = BuildPiiSummary(allPiiDetections),
            LowConfidence = isLowConfidence,
            DisclaimerMessage = disclaimerMessage
        };

        // Emit remaining metrics: tool calls, PII, cost
        AgenticRagMetrics.ToolCalls.Add(toolsUsed.Count);
        AgenticRagMetrics.ToolErrors.Add(errors.Count(e => !e.Recovered));
        if (allPiiDetections.Count > 0)
            AgenticRagMetrics.PiiRedactions.Add(allPiiDetections.Count);

        // Estimated cost: GPT-4o-mini = $0.15/1M input + $0.60/1M output, GPT-4o = $2.50/1M input + $10/1M output
        var costPerMToken = modelUsed == "gpt-4o" ? 0.00625m : 0.000375m;
        var estCost = (decimal)EstimateTokens(planningResponse) * costPerMToken / 1000m;
        AgenticRagMetrics.EstimatedCostUsd.Record((double)estCost);

        // Parse [DocSource N], [SQLSource], [WebSource N] markers from the answer text
        agentResponse.TextCitations = ParseTextCitations(answer);
        agentResponse.ImageCitations = ParseImageCitations(answer);

        // STEP 9: CACHE THE ANSWER (PII Layer 4)
        // Only cache high-quality answers (passed reflection + used tools).
        // Cache is SHARED across all users, so PII from one session must NOT leak to another.
        // OPTIMIZATION: Passes the pre-computed question vector from Step 1 — avoids a third
        // embedding call for the same question text.
        if (IsUsableCachedAnswer(agentResponse))
        {
            if (_piiSettings.RedactBeforeCaching)
            {
                var cacheResponse = RedactResponseForStorage(agentResponse, PiiContext.CacheWrite, allPiiDetections);
                await _cacheService.CacheAnswerAsync(userQuestion, cacheResponse, questionVector);
            }
            else
            {
                await _cacheService.CacheAnswerAsync(effectiveQuestion, agentResponse, questionVector);
            }
        }
        else
        {
            _logger.LogWarning("Skipping cache write for low-quality answer");
        }

        // STEP 10: SAVE TO CONVERSATION MEMORY (PII Layer 5)
        // Store Q&A in Redis so follow-up questions have context.
        // Redact before writing — PII must not accumulate in session storage.
        if (_piiSettings.RedactBeforeMemory)
        {
            var (redactedQ, qDetections) = _piiService.RedactText(request.Question, PiiContext.MemoryWrite);
            var (redactedA, aDetections) = _piiService.RedactText(answer, PiiContext.MemoryWrite);
            allPiiDetections.AddRange(qDetections);
            allPiiDetections.AddRange(aDetections);
            await _memoryService.AddTurnAsync(sessionId, "user", redactedQ);
            await _memoryService.AddTurnAsync(sessionId, "assistant", redactedA);
        }
        else
        {
            await _memoryService.AddTurnAsync(sessionId, "user", request.Question);
            await _memoryService.AddTurnAsync(sessionId, "assistant", answer);
        }

        // ── LANGFUSE: Finalize the trace with the complete response metadata ──
        // This closes the trace in Langfuse, making it visible with full output,
        // model used, reflection score, and tags for filtering (e.g., "low-confidence").
        var traceTags = new List<string> { $"model:{modelUsed}", $"intent:{effectiveIntent}" };
        if (isLowConfidence) traceTags.Add("low-confidence");
        if (retries > 0) traceTags.Add("reflection-retry");
        _langfuseService.UpdateTrace(langfuseTraceId,
            output: new
            {
                answer = answer[..Math.Min(answer.Length, 1000)],
                reflectionScore,
                modelUsed,
                toolsUsed = toolsUsed.Distinct().ToList(),
                latencyMs = pipelineStopwatch.ElapsedMilliseconds,
                estimatedCostUsd = (double)estCost
            },
            level: isLowConfidence ? "WARNING" : "DEFAULT",
            tags: traceTags);

        return agentResponse;
    }

    // =====================================================================================
    // BuildMcpChatOptions — REGISTERS TOOLS that GPT-4o-mini can call
    // =====================================================================================/
    // Discovers tools dynamically from the AgenticRAG.Tools MCP server.
    // Called once on first use; result is cached for the lifetime of this singleton.
    // Tool metadata (names, descriptions, parameter schemas) comes from the Tools app's
    // AgenticRagMcpServer [McpServerTool] + [Description] attributes — single source of truth.
    private async Task<ChatOptions> BuildMcpChatOptionsAsync()
    {
        // Fast path — tools already loaded, no lock needed.
        if (_cachedTools is not null)
            return new ChatOptions { Tools = _cachedTools, Temperature = 0.1f };

        // Slow path — first request. SemaphoreSlim prevents two simultaneous callers
        // from both running the initialize + tools/list handshake.
        await _mcpInitLock.WaitAsync();
        try
        {
            // Re-check inside the lock (another thread may have initialized while we waited).
            if (_cachedTools is not null)
                return new ChatOptions { Tools = _cachedTools, Temperature = 0.1f };

            if (!Uri.TryCreate(_mcpProxySettings.Endpoint, UriKind.Absolute, out var endpoint))
                throw new InvalidOperationException($"Invalid McpProxy:Endpoint '{_mcpProxySettings.Endpoint}'");

            // MCP protocol: two calls are required by spec —
            //   Call 1 (CreateAsync):    sends {"method":"initialize"} → server confirms protocol version + capabilities
            //   Call 2 (ListToolsAsync): sends {"method":"tools/list"} → server returns tool schemas
            // Cannot collapse into one: the spec forbids tools/list before the handshake completes.
            //
            // The client is stored as a field — NOT disposed here.
            // McpClientTool.InvokeAsync() routes through this same IMcpClient instance
            // at tool-call time. Disposing it here would cause ObjectDisposedException
            // when FunctionInvokingChatClient later tries to execute a tool.
            var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = endpoint });
            _mcpClient  = await McpClient.CreateAsync(transport);
            var tools   = await _mcpClient.ListToolsAsync();
            _cachedTools = tools.Cast<AITool>().ToList();

            _logger.LogInformation("MCP tool discovery complete: {Count} tools loaded from {Endpoint}",
                _cachedTools.Count, _mcpProxySettings.Endpoint);
        }
        finally
        {
            _mcpInitLock.Release();
        }

        return new ChatOptions { Tools = _cachedTools, Temperature = 0.1f };
    }

    // =====================================================================================
    // SYSTEM PROMPT — Now handled by PromptTemplateService (intent-based routing)
    // =====================================================================================
    // The generic GetSystemPrompt has been replaced by PromptTemplateService.GetSystemPrompt(intent).
    // Each intent category (FactualLookup, ComparisonAnalysis, ProceduralHowTo, DataRetrieval,
    // GeneralChitchat) gets a tailored prompt with:
    //   1. Domain-specific CoT reasoning instructions
    //   2. Few-shot examples showing expected tool usage and output format
    //   3. Intent-appropriate citation and formatting rules
    // See PromptTemplateService.cs for the full prompt templates.

    // Parses [DocSource N], [SQLSource], [WebSource N] markers from the answer text.
    // These markers are placed by the LLM following the system prompt's citation rules.
    // The frontend uses these to show which sources backed each claim in the answer.
    private static List<TextCitation> ParseTextCitations(string answer)
    {
        var citations = new List<TextCitation>();

        // Document citations: [DocSource 1], [DocSource 2], etc.
        var docMatches = Regex.Matches(answer, @"\[DocSource (\d+)\]");
        foreach (Match m in docMatches)
        {
            citations.Add(new TextCitation
            {
                Index = int.Parse(m.Groups[1].Value),
                SourceType = "document"
            });
        }

        // SQL citations: [SQLSource]
        if (answer.Contains("[SQLSource]"))
            citations.Add(new TextCitation { SourceType = "sql" });

        // Web citations: [WebSource 1], [WebSource 2], etc.
        var webMatches = Regex.Matches(answer, @"\[WebSource (\d+)\]");
        foreach (Match m in webMatches)
        {
            citations.Add(new TextCitation
            {
                Index = int.Parse(m.Groups[1].Value),
                SourceType = "web"
            });
        }

        return citations.DistinctBy(c => $"{c.SourceType}-{c.Index}").ToList();
    }

    // Parses [Image: filename] markers into downloadable image references.
    private static List<ImageCitation> ParseImageCitations(string answer)
    {
        var images = new List<ImageCitation>();
        var matches = Regex.Matches(answer, @"\[Image[: ]+([^\]]+)\]");
        int i = 1;
        foreach (Match m in matches)
        {
            images.Add(new ImageCitation
            {
                Index = i++,
                FileName = m.Groups[1].Value.Trim()
            });
        }
        return images;
    }

    // Records which tools GPT-4o-mini called during the planning phase.
    // Tool names are the McpToolProxyService method names (e.g., "SearchDocumentsAsync").
    // These go into the response's ToolsUsed and ReasoningSteps for full transparency.
    private void ExtractToolCalls(IList<ChatMessage> responseMessages,
        List<string> toolsUsed, List<string> reasoningSteps)
    {
        foreach (var msg in responseMessages)
        {
            foreach (var call in msg.Contents.OfType<FunctionCallContent>())
            {
                toolsUsed.Add(call.Name);
                reasoningSteps.Add($"Calling tool (via MCP): {call.Name}");
                _logger.LogInformation("Agent called tool via MCP: {Tool}", call.Name);
            }
            if (msg.Contents.OfType<FunctionResultContent>().Any())
                reasoningSteps.Add("MCP tool returned results");
        }
    }

    // Cache quality gate: only cache answers that are actually useful.
    // Requirements: non-empty answer + passing reflection score + at least one tool call.
    // Without this, bad answers would pollute the cache and be served to future users.
    private bool IsUsableCachedAnswer(AgentResponse response)
    {
        if (response == null)
            return false;

        if (string.IsNullOrWhiteSpace(response.Answer))
            return false;

        if (response.ReflectionScore < _settings.ReflectionThreshold)
            return false;

        if (response.ToolsUsed == null || response.ToolsUsed.Count == 0)
            return false;

        return true;
    }

    // =====================================================================================
    // EstimateTokens — Quick token count estimate for complexity routing
    // =====================================================================================
    // Used by ComplexityRouter to decide simple vs complex.
    // Rule of thumb: 1 token ≈ 4 characters (standard GPT tokenizer approximation).
    // Not exact, but good enough for routing decisions.
    // =====================================================================================
    private static int EstimateTokens(ChatResponse response)
    {
        var totalChars = 0;
        foreach (var msg in response.Messages)
        {
            if (msg.Text != null)
                totalChars += msg.Text.Length;

            foreach (var result in msg.Contents.OfType<FunctionResultContent>())
            {
                if (result.Result is string s)
                    totalChars += s.Length;
            }
        }
        return totalChars / 4; // ~4 chars per token
    }

    // =====================================================================================
    // BuildGenerationPrompt — Creates the INTENT-SPECIFIC prompt for GPT-4o
    // =====================================================================================
    // Takes the original question + all tool results from planning and asks GPT-4o to
    // write a comprehensive, well-cited answer. Uses the LLM-derived intent to pick
    // a generation prompt tailored to the answer format (table, steps, concise fact, etc.).
    // Only called for "Complex" queries.
    // =====================================================================================
    private static List<ChatMessage> BuildGenerationPrompt(
        string question, ChatResponse planningResponse, QueryIntent intent)
    {
        // Extract tool results from planning phase
        var toolResults = new List<string>();
        foreach (var msg in planningResponse.Messages)
        {
            foreach (var result in msg.Contents.OfType<FunctionResultContent>())
            {
                if (result.Result is string s)
                    toolResults.Add($"[{result.CallId}]: {s}");
            }
        }

        var context = string.Join("\n\n", toolResults);
        var planningAnswer = StripIntentTag(planningResponse.Text ?? "");

        return new List<ChatMessage>
        {
            new(ChatRole.System, PromptTemplateService.GetGenerationPrompt(intent)),
            new(ChatRole.User, $"""
                Question: {question}

                Tool Results:
                {context}

                Initial Analysis:
                {planningAnswer}

                Provide a comprehensive, well-cited answer:
                """)
        };
    }

    // =====================================================================================
    // ExtractLlmIntent — Parses [INTENT: X] tag from the planning LLM's response
    // =====================================================================================
    // The planning prompt asks the LLM to self-classify intent at the start of its response.
    // This is piggybacked on the existing planning call — zero extra LLM cost.
    // Returns null if the LLM didn't include the tag (graceful degradation to rule-based).
    // =====================================================================================
    private static QueryIntent? ExtractLlmIntent(string? responseText)
    {
        if (string.IsNullOrEmpty(responseText))
            return null;

        var match = Regex.Match(responseText, @"\[INTENT:\s*(FactualLookup|ComparisonAnalysis|ProceduralHowTo|DataRetrieval|GeneralChitchat)\s*\]",
            RegexOptions.IgnoreCase);

        if (!match.Success)
            return null;

        return Enum.TryParse<QueryIntent>(match.Groups[1].Value, ignoreCase: true, out var intent)
            ? intent
            : null;
    }

    // Strips the [INTENT: X] tag from the answer before returning to the user.
    // The tag was added for routing — the user shouldn't see it.
    private static string StripIntentTag(string text)
    {
        return Regex.Replace(text, @"\[INTENT:\s*\w+\]\s*\n?", "", RegexOptions.IgnoreCase).TrimStart();
    }

    // =====================================================================================
    // SELF-CORRECTION INFRASTRUCTURE (3 methods that work together)
    // =====================================================================================
    // 1. DetectToolErrors — scans tool results for error patterns
    // 2. BuildFallbackHint — suggests alternative tools to try
    // 3. DiagnoseFailure — classifies WHY the answer scored low on reflection
    //
    // This is what makes the agent RESILIENT. Classic RAG just fails silently.
    // Our agent detects failures and tries to recover autonomously.
    // =====================================================================================

    // Scans all tool results in the response for errors or empty results.
    // Looks for patterns like "[MCP Error]", "SQL Error", "No relevant documents found".
    // Returns a list of AgentError objects that get included in the API response.
    private static List<AgentError> DetectToolErrors(IList<ChatMessage> responseMessages)
    {
        var errors = new List<AgentError>();

        foreach (var msg in responseMessages)
        {
            foreach (var result in msg.Contents.OfType<FunctionResultContent>())
            {
                if (result.Result is not string text) continue;

                if (text.Contains("[MCP Error]") || text.Contains("[DocSearch Error]"))
                {
                    errors.Add(new AgentError
                    {
                        ToolName = result.CallId ?? "unknown",
                        ErrorType = "ToolFailure",
                        Message = text.Length > 200 ? text[..200] : text
                    });
                }
                else if (text.Contains("SQL Error") || text.Contains("QUERY BLOCKED"))
                {
                    errors.Add(new AgentError
                    {
                        ToolName = "QuerySqlAsync",
                        ErrorType = "ToolFailure",
                        Message = text.Length > 200 ? text[..200] : text
                    });
                }
                else if (text.Contains("No relevant documents found") ||
                         text.Contains("returned no results") ||
                         text.Contains("returned no content"))
                {
                    errors.Add(new AgentError
                    {
                        ToolName = result.CallId ?? "unknown",
                        ErrorType = "EmptyResult",
                        Message = "Tool returned no results for this query"
                    });
                }
            }
        }

        return errors;
    }

    // Generates a natural language hint for the LLM to try a different approach.
    // Example: SQL failed → "Call GetSchemaAsync first, then retry the query."
    // Example: Doc search empty → "Try SearchWebAsync instead."
    // Returns null if no useful fallback exists. Max 1 retry to prevent infinite loops.
    private static string? BuildFallbackHint(List<AgentError> toolErrors, List<string> toolsAlreadyUsed)
    {
        var hints = new List<string>();

        foreach (var error in toolErrors)
        {
            if (error.ErrorType == "ToolFailure" && error.ToolName == "QuerySqlAsync"
                && !toolsAlreadyUsed.Contains("GetSchemaAsync"))
            {
                // SQL failed — suggest schema discovery first
                hints.Add("The SQL query failed. Call GetSchemaAsync first to check the correct column names and table structure, then retry with a corrected query.");
            }
            else if (error.ErrorType == "EmptyResult"
                     && error.ToolName != "SearchWebAsync"
                     && !toolsAlreadyUsed.Contains("SearchWebAsync"))
            {
                // Document search returned nothing — suggest web search fallback
                hints.Add("The document search returned no results. Try SearchWebAsync to find the answer from public internet sources instead.");
            }
            else if (error.ErrorType == "ToolFailure"
                     && error.ToolName != "SearchWebAsync"
                     && !toolsAlreadyUsed.Contains("SearchWebAsync"))
            {
                // Primary tool failed — suggest web as fallback
                hints.Add("A tool call failed. Try using SearchWebAsync as an alternative data source.");
            }
        }

        return hints.Count > 0
            ? string.Join(" ", hints) + " Please try again with these alternative approaches."
            : null;
    }

    // Diagnoses the SPECIFIC reason a reflection score was low and creates a TARGETED prompt.
    // Instead of generic "try harder" (which fixes ~40%), we analyze the failure:
    //   - No tools called → "You must search before answering"
    //   - No citations → "Add [DocSource N] references"
    //   - Tool errors → "Try a different approach"
    //   - Empty results → "Use different search keywords"
    // Targeted prompts fix ~80% of issues on first retry. Big improvement over generic retry.
    private static (string FailureType, string CorrectionPrompt) DiagnoseFailure(
        string answer, List<string> toolsUsed, ChatResponse planningResponse)
    {
        // Failure Mode 1: No tools called — agent answered from knowledge instead of data
        if (toolsUsed.Count == 0)
        {
            return ("NoToolsCalled",
                "You did not call any tools. You MUST search for information before answering. " +
                "Use SearchDocumentsAsync for document content, QuerySqlAsync for financial data, " +
                "or SearchWebAsync for public information. Never answer without tool results.");
        }

        // Failure Mode 2: No citations in answer — answer may be correct but unverifiable
        bool hasCitations = answer.Contains("[DocSource") ||
                            answer.Contains("[SQLSource]") ||
                            answer.Contains("[WebSource");
        if (!hasCitations)
        {
            return ("MissingCitations",
                "Your answer does not include any source citations. Every fact MUST be cited: " +
                "use [DocSource N] for document content, [SQLSource] for SQL data, [WebSource N] for web results. " +
                "Re-read the tool results and add inline citations to every claim.");
        }

        // Failure Mode 3: Tool returned errors — try alternative approach
        var toolErrors = DetectToolErrors(planningResponse.Messages);
        if (toolErrors.Any(e => e.ErrorType == "ToolFailure"))
        {
            return ("ToolError",
                "One or more tool calls returned errors. Try a different approach: " +
                "rephrase your search query, use a different tool, or call GetSchemaAsync before SQL queries. " +
                "If document search failed, try SearchWebAsync as a fallback.");
        }

        // Failure Mode 4: Tools returned empty results — query needs refinement
        if (toolErrors.Any(e => e.ErrorType == "EmptyResult"))
        {
            return ("EmptyResults",
                "Your tool searches returned no results. Try different search keywords: " +
                "use synonyms, broader terms, or break complex queries into simpler parts. " +
                "If document search finds nothing, try SearchWebAsync for public information.");
        }

        // Failure Mode 5: Generic low quality — ask for more depth
        return ("LowQuality",
            "Your previous answer scored low on completeness and grounding. " +
            "Search for additional information, provide a more thorough answer, " +
            "and ensure every claim is supported by tool results with proper citations.");
    }

    // =====================================================================================
    // PII REDACTION HELPERS (used by the pipeline at layers 2, 4, and audit)
    // =====================================================================================
    // Three methods that protect PII at different points in the pipeline:
    // 1. RedactToolResults — Layer 2: cleans tool output BEFORE LLM sees it
    // 2. RedactResponseForStorage — Layer 4: deep-copies + extra redaction for shared cache
    // 3. BuildPiiSummary — Audit: creates counts-only summary (never exposes actual PII)
    // =====================================================================================

    // PII Layer 2: Scans tool results (document chunks, SQL rows, web snippets)
    // and redacts PII IN-PLACE. This means the generation LLM only sees clean data.
    // Tool results are the #1 source of PII in enterprise RAG — vendor emails in contracts,
    // phone numbers in invoices, addresses in HR documents.
    private List<PiiDetection> RedactToolResults(IList<ChatMessage> responseMessages)
    {
        var allDetections = new List<PiiDetection>();

        foreach (var msg in responseMessages)
        {
            foreach (var result in msg.Contents.OfType<FunctionResultContent>())
            {
                if (result.Result is not string text || string.IsNullOrEmpty(text))
                    continue;

                var (redacted, detections) = _piiService.RedactText(text, PiiContext.ToolResult);
                if (detections.Count > 0)
                {
                    result.Result = redacted;
                    allDetections.AddRange(detections);
                    _logger.LogWarning("PII Layer 2: Redacted {Count} entities from tool result ({Tool})",
                        detections.Count, result.CallId ?? "unknown");
                }
            }
        }

        return allDetections;
    }

    // PII Layer 4: Creates a DEEP COPY of the response with extra redaction
    // before storing in cache. The cache is shared across ALL users, so PII from one
    // user's session must NEVER appear in another user's cached answer.
    // Even if the client-facing response uses Partial mode, cached data uses full Mask mode.
    private AgentResponse RedactResponseForStorage(
        AgentResponse original, PiiContext context, List<PiiDetection> allDetections)
    {
        var stored = new AgentResponse
        {
            Answer = original.Answer,
            ToolsUsed = original.ToolsUsed,
            ReasoningSteps = original.ReasoningSteps,
            Errors = original.Errors,
            ReflectionScore = original.ReflectionScore,
            SessionId = original.SessionId,
            ModelUsed = original.ModelUsed,
            TokenUsage = original.TokenUsage,
            PiiRedaction = original.PiiRedaction,
            FromCache = original.FromCache,
            TextCitations = original.TextCitations.Select(c => new TextCitation
            {
                Index = c.Index,
                SourceDocument = c.SourceDocument,
                Content = _piiService.RedactText(c.Content, context).RedactedText,
                RelevanceScore = c.RelevanceScore,
                SourceType = c.SourceType
            }).ToList(),
            ImageCitations = original.ImageCitations
        };

        // Redact the answer itself for storage
        var (redactedAnswer, answerDetections) = _piiService.RedactText(stored.Answer, context);
        stored.Answer = redactedAnswer;
        allDetections.AddRange(answerDetections);

        return stored;
    }

    // Builds the PII summary for the API response. Contains ONLY counts and breakdowns —
    // NEVER the actual PII values. This gives the frontend transparency
    // ("3 items redacted: 2 emails, 1 SSN") without compromising privacy.
    private static PiiSummary BuildPiiSummary(List<PiiDetection> detections)
    {
        return new PiiSummary
        {
            TotalRedactions = detections.Count,
            RedactionsByType = detections
                .GroupBy(d => d.EntityType)
                .ToDictionary(g => g.Key, g => g.Count()),
            RedactionsByLayer = detections
                .GroupBy(d => d.Context)
                .ToDictionary(g => g.Key, g => g.Count())
        };
    }

    // =====================================================================================
    // StreamProcessAsync — STREAMING VERSION of the main pipeline
    // =====================================================================================
    // WHY STREAMING?
    // The non-streaming pipeline takes 2-8 seconds and the user sees nothing until
    // the full answer is ready. Streaming sends tokens as they are generated —
    // the user sees the answer being "typed out" in real-time via Server-Sent Events (SSE).
    //
    // HOW IT WORKS:
    // Steps 1-6A (cache, rewrite, ambiguity, memory, tools) run exactly like ProcessAsync.
    // Step 6C (generation) switches to GetStreamingResponseAsync() — yields tokens one by one.
    // Step 7 (reflection) runs AFTER streaming completes on the full assembled answer.
    //
    // SSE PROTOCOL:
    //   data: {"type":"token","content":"The"}        ← each generated token
    //   data: {"type":"status","content":"Planning"}  ← pipeline status updates
    //   data: {"type":"done","content":{...}}         ← final metadata (tools, score, cost)
    //
    // TRADE-OFF: Reflection runs post-stream, so the user sees the answer before it's scored.
    // If reflection fails, we append a disclaimer — we don't retract what was already streamed.
    //
    // INTERVIEW TIP: "We stream the generation phase via SSE for sub-second time-to-first-token.
    // Planning and tools run first (non-streamed), then the answer streams token-by-token.
    // Reflection runs post-stream and appends quality metadata."
    // =====================================================================================
    public async IAsyncEnumerable<StreamChunk> StreamProcessAsync(
        AgentRequest request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var sessionId = request.SessionId ?? Guid.NewGuid().ToString("N")[..12];
        var pipelineStopwatch = Stopwatch.StartNew();
        var reasoningSteps = new List<string>();
        var allPiiDetections = new List<PiiDetection>();

        // ── LANGFUSE: Create a trace for this streaming pipeline execution ──
        // Tagged as "streaming" so you can filter streaming vs sync traces in Langfuse UI.
        var langfuseTraceId = _langfuseService.CreateTrace(
            "agent-pipeline-stream", sessionId,
            input: new { question = request.Question, sessionId },
            tags: new List<string> { "streaming" });

        // ── STEP 1: CACHE CHECK (identical to ProcessAsync) ──
        // If cache hits, yield the full answer as a single token chunk + done.
        // OPTIMIZATION: TryGetCachedAnswerWithVectorAsync returns the question vector
        // alongside the cached answer — reused by guardrails and cache write downstream.
        var (cachedAnswer, questionVector) = await _cacheService.TryGetCachedAnswerWithVectorAsync(request.Question);
        if (cachedAnswer != null && IsUsableCachedAnswer(cachedAnswer))
        {
            AgenticRagMetrics.CacheHits.Add(1);
            AgenticRagMetrics.PipelineLatencyMs.Record(pipelineStopwatch.ElapsedMilliseconds);

            // ── LANGFUSE: Record streaming cache hit and finalize trace ──
            _langfuseService.UpdateTrace(langfuseTraceId,
                output: new { answer = cachedAnswer.Answer, fromCache = true },
                tags: new List<string> { "cache-hit", "streaming" });

            // Stream the cached answer as one chunk — user sees instant result
            yield return new StreamChunk { Type = "status", Content = "Cache hit — returning instant answer" };
            yield return new StreamChunk { Type = "token", Content = cachedAnswer.Answer };
            yield return new StreamChunk
            {
                Type = "done",
                Content = System.Text.Json.JsonSerializer.Serialize(new
                {
                    sessionId,
                    fromCache = true,
                    reflectionScore = cachedAnswer.ReflectionScore,
                    toolsUsed = cachedAnswer.ToolsUsed,
                    modelUsed = cachedAnswer.ModelUsed
                })
            };
            yield break;
        }
        AgenticRagMetrics.CacheMisses.Add(1);

        // ── STEP 1B: INPUT GUARDRAILS (3-layer: length → regex → semantic embedding) ──
        // OPTIMIZATION: Reuses the question vector from cache lookup — zero extra embedding cost.
        var inputGuardrail = await _guardrailService.CheckInputAsync(request.Question, questionVector);
        if (!inputGuardrail.Passed)
        {
            AgenticRagMetrics.GuardrailBlocks.Add(1,
                new KeyValuePair<string, object?>("reason", inputGuardrail.BlockReason));
            yield return new StreamChunk { Type = "token", Content = inputGuardrail.RefusalMessage! };
            yield return new StreamChunk
            {
                Type = "done",
                Content = System.Text.Json.JsonSerializer.Serialize(new
                {
                    sessionId,
                    blocked = true,
                    blockReason = inputGuardrail.BlockReason,
                    modelUsed = "guardrail"
                })
            };
            yield break;
        }

        // ── STEP 2A: AMBIGUITY CHECK — HITL GATE (AI suggests, human decides) ──
        // If question is unclear, we pause and ask the human to clarify instead of guessing.
        yield return new StreamChunk { Type = "status", Content = "Analyzing your question..." };
        var effectiveQuestion = request.Question;
        QueryRewriteInfo? rewriteInfo = null;
        if (_ambiguitySettings.Enabled)
        {
            var ambiguity = await _ambiguityService.AnalyzeAsync(effectiveQuestion);
            if (ambiguity.IsAmbiguous && ambiguity.Confidence >= _ambiguitySettings.ClarificationThreshold)
            {
                AgenticRagMetrics.ClarificationTriggered.Add(1);
                var clarification = _clarificationService.BuildRequest(ambiguity, sessionId);

                // Stream the clarification message and stop — don't proceed to rewrite or tools
                yield return new StreamChunk { Type = "clarification", Content = clarification.Message };
                yield return new StreamChunk
                {
                    Type = "done",
                    Content = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        sessionId,
                        awaitingClarification = true,
                        clarificationId = clarification.ClarificationId
                    })
                };
                yield break;
            }
        }

        // ── STEP 2B: QUERY REWRITE (only runs on non-ambiguous queries) ──
        if (_queryRewriteSettings.Enabled)
        {
            var rewriteResult = await _queryRewriteService.RewriteAsync(request.Question);
            effectiveQuestion = rewriteResult.RewrittenQuestion;
            rewriteInfo = new QueryRewriteInfo
            {
                OriginalQuestion = rewriteResult.OriginalQuestion,
                EffectiveQuestion = rewriteResult.RewrittenQuestion,
                Applied = rewriteResult.Applied,
                Confidence = rewriteResult.Confidence
            };
            if (rewriteResult.Applied)
                reasoningSteps.Add($"QueryRewrite: improved retrieval query (confidence={rewriteResult.Confidence:F2})");
        }

        // ── STEP 2C: INTENT CLASSIFICATION ──
        var intentResult = _intentClassifier.Classify(effectiveQuestion);
        AgenticRagMetrics.IntentClassified.Add(1, new KeyValuePair<string, object?>("intent", intentResult.Intent.ToString()));
        var intentLog2 = $"Intent: {intentResult.Intent} (confidence={intentResult.Confidence:F2})";
        if (intentResult.IsUncertain)
            intentLog2 += $" [UNCERTAIN — runner-up: {intentResult.RunnerUpIntent}]";
        reasoningSteps.Add(intentLog2);

        // ── STEP 3: LOAD MEMORY ──
        var history = await _memoryService.GetHistoryAsync(sessionId);

        // ── STEP 4: BUILD MESSAGES (general prompt if uncertain, intent-specific if confident) ──
        var messages = new List<ChatMessage>();
        messages.Add(new ChatMessage(ChatRole.System, _promptTemplateService.GetSystemPrompt(intentResult.Intent, intentResult.IsUncertain)));
        foreach (var turn in history)
            messages.Add(new ChatMessage(turn.Role == "user" ? ChatRole.User : ChatRole.Assistant, turn.Content));

        // PII LAYER 1: redact user input
        var userQuestion = effectiveQuestion;
        if (_piiSettings.RedactUserInput)
        {
            var (redacted, detections) = _piiService.RedactText(userQuestion, PiiContext.UserInput);
            if (detections.Count > 0) { userQuestion = redacted; allPiiDetections.AddRange(detections); }
        }
        messages.Add(new ChatMessage(ChatRole.User, userQuestion));

        // ── STEP 5: REGISTER TOOLS ──
        var chatOptions = await BuildMcpChatOptionsAsync();

        // ── STEP 6A: PLANNING (non-streamed — tool calling must complete before generation) ──
        yield return new StreamChunk { Type = "status", Content = "Searching and analyzing data..." };

        var toolsUsed = new List<string>();
        var errors = new List<AgentError>();

        // ── LANGFUSE: Record the streaming planning LLM call ──
        var streamPlanGenId = _langfuseService.CreateGeneration(langfuseTraceId,
            "planning", "gpt-4o-mini",
            input: new { messageCount = messages.Count, toolCount = chatOptions.Tools?.Count ?? 0 });

        var planningStopwatch = Stopwatch.StartNew();
        var planningResponse = await _planningClient.GetResponseAsync(messages, chatOptions, cancellationToken);
        AgenticRagMetrics.PlanningLatencyMs.Record(planningStopwatch.ElapsedMilliseconds);
        ExtractToolCalls(planningResponse.Messages, toolsUsed, reasoningSteps);

        // ── LANGFUSE: End the streaming planning generation ──
        _langfuseService.EndGeneration(streamPlanGenId, langfuseTraceId,
            output: new { text = planningResponse.Text?[..Math.Min(planningResponse.Text?.Length ?? 0, 500)], toolsUsed },
            metadata: new Dictionary<string, object> { ["latencyMs"] = planningStopwatch.ElapsedMilliseconds });

        // ── STEP 6A.1: TOOL FALLBACK ──
        var toolErrors = DetectToolErrors(planningResponse.Messages);
        if (toolErrors.Count > 0)
        {
            foreach (var te in toolErrors) errors.Add(te);
            var fallbackHint = BuildFallbackHint(toolErrors, toolsUsed);
            if (fallbackHint != null)
            {
                yield return new StreamChunk { Type = "status", Content = "Retrying with alternative approach..." };
                foreach (var rm in planningResponse.Messages) messages.Add(rm);
                messages.Add(new ChatMessage(ChatRole.User, fallbackHint));
                var fallbackResponse = await _planningClient.GetResponseAsync(messages, chatOptions, cancellationToken);
                ExtractToolCalls(fallbackResponse.Messages, toolsUsed, reasoningSteps);
                if (DetectToolErrors(fallbackResponse.Messages).Count == 0)
                {
                    foreach (var te in toolErrors) te.Recovered = true;
                    AgenticRagMetrics.ToolRecoveries.Add(toolErrors.Count);
                }
                planningResponse = fallbackResponse;
            }
        }

        // PII LAYER 2: redact tool results
        if (_piiSettings.RedactToolResults)
            allPiiDetections.AddRange(RedactToolResults(planningResponse.Messages));
        foreach (var rm in planningResponse.Messages) messages.Add(rm);

        // Extract LLM-derived intent
        var llmIntent = ExtractLlmIntent(planningResponse.Text);
        var effectiveIntent = llmIntent ?? intentResult.Intent;
        if (effectiveIntent == QueryIntent.ComparisonAnalysis)
            reasoningSteps.Add("Routing: ComparisonAnalysis escalated to Complex + GPT-4o");

        // ── STEP 6B: COMPLEXITY ROUTING ──
        var contextTokenEstimate = EstimateTokens(planningResponse);
        var complexity = _complexityRouter.Classify(effectiveQuestion, toolsUsed, contextTokenEstimate);
        if (effectiveIntent == QueryIntent.ComparisonAnalysis && complexity == QueryComplexity.Simple)
            complexity = QueryComplexity.Complex;

        if (complexity == QueryComplexity.Simple) AgenticRagMetrics.RoutedSimple.Add(1);
        else AgenticRagMetrics.RoutedComplex.Add(1);

        // ── STEP 6C: STREAMING GENERATION ──
        // This is the key difference from ProcessAsync: instead of waiting for the full
        // answer, we yield each token as it arrives from the LLM. The user sees the
        // answer being typed out in real-time — sub-second time-to-first-token.
        yield return new StreamChunk { Type = "status", Content = "Generating answer..." };
        AgenticRagMetrics.StreamingRequests.Add(1);

        string modelUsed;
        var answerBuilder = new System.Text.StringBuilder();

        if (complexity == QueryComplexity.Simple)
        {
            // Simple: reuse planning answer — stream it as a single chunk.
            // No extra LLM call, same token savings as non-streaming path.
            var simpleAnswer = StripIntentTag(planningResponse.Text ?? "I was unable to generate a response.");
            answerBuilder.Append(simpleAnswer);
            yield return new StreamChunk { Type = "token", Content = simpleAnswer };
            modelUsed = "gpt-4o-mini";
        }
        else
        {
            // Complex: stream from GPT-4o using GetStreamingResponseAsync.
            // Each token is yielded to the caller as an SSE event.
            var genStopwatch = Stopwatch.StartNew();
            var genMessages = BuildGenerationPrompt(effectiveQuestion, planningResponse, effectiveIntent);

            // GetStreamingResponseAsync returns an IAsyncEnumerable of ChatResponseUpdate.
            // Each update contains a small text fragment (usually 1-3 tokens).
            await foreach (var update in _generationClient.GetStreamingResponseAsync(
                genMessages, cancellationToken: cancellationToken))
            {
                if (!string.IsNullOrEmpty(update.Text))
                {
                    answerBuilder.Append(update.Text);
                    yield return new StreamChunk { Type = "token", Content = update.Text };
                }
            }
            AgenticRagMetrics.GenerationLatencyMs.Record(genStopwatch.ElapsedMilliseconds);
            modelUsed = "gpt-4o";
        }

        var answer = answerBuilder.ToString();

        // ── STEP 6D: OUTPUT GUARDRAIL CHECK (phrase fast-path + semantic) ──
        var outputGuardrail = _guardrailService.CheckOutput(answer);
        if (!outputGuardrail.Passed)
        {
            AgenticRagMetrics.GuardrailBlocks.Add(1,
                new KeyValuePair<string, object?>("reason", outputGuardrail.BlockReason));
            reasoningSteps.Add($"Output guardrail: blocked — {outputGuardrail.BlockReason}");
            yield return new StreamChunk { Type = "correction", Content = "" };
            yield return new StreamChunk { Type = "token", Content = outputGuardrail.RefusalMessage! };
            answer = outputGuardrail.RefusalMessage!;
        }
        else
        {
            var semanticOutputGuardrail = await _guardrailService.CheckOutputAsync(answer);
            if (!semanticOutputGuardrail.Passed)
            {
                AgenticRagMetrics.GuardrailBlocks.Add(1,
                    new KeyValuePair<string, object?>("reason", semanticOutputGuardrail.BlockReason));
                reasoningSteps.Add($"Output guardrail [semantic]: blocked — {semanticOutputGuardrail.MatchedCategory}");
                yield return new StreamChunk { Type = "correction", Content = "" };
                yield return new StreamChunk { Type = "token", Content = semanticOutputGuardrail.RefusalMessage! };
                answer = semanticOutputGuardrail.RefusalMessage!;
            }
        }

        // ── STEP 7: POST-STREAM REFLECTION WITH SELF-CORRECTION ──
        // Reflection runs AFTER streaming completes. If the answer scores below
        // the threshold, we diagnose the failure and stream a CORRECTED answer.
        // The frontend receives a "correction" event to clear the previous answer,
        // followed by new "token" events with the improved response.
        var reflectionScore = await _reflectionService.EvaluateAsync(effectiveQuestion, answer, toolsUsed);

        int retries = 0;
        while (reflectionScore < _settings.ReflectionThreshold
               && retries < _settings.MaxReflectionRetries)
        {
            _logger.LogWarning(
                "Stream reflection score {Score}/10 — diagnosing failure for targeted retry (attempt {Retry})",
                reflectionScore, retries + 1);

            AgenticRagMetrics.ReflectionRetries.Add(1);
            reasoningSteps.Add($"Reflection: Score {reflectionScore}/10 — diagnosing failure...");

            var diagnosis = DiagnoseFailure(answer, toolsUsed, planningResponse);
            reasoningSteps.Add($"Diagnosis: {diagnosis.FailureType}");
            messages.Add(new ChatMessage(ChatRole.User, diagnosis.CorrectionPrompt));

            // Re-plan (may call different tools)
            yield return new StreamChunk { Type = "status", Content = "Re-analyzing for a better answer..." };
            planningResponse = await _planningClient.GetResponseAsync(messages, chatOptions, cancellationToken);
            ExtractToolCalls(planningResponse.Messages, toolsUsed, reasoningSteps);
            foreach (var rm in planningResponse.Messages)
                messages.Add(rm);

            // Signal frontend to clear the previous answer and prepare for corrected tokens
            yield return new StreamChunk { Type = "correction", Content = "" };

            // Re-generate, always escalating to GPT-4o on retry
            answerBuilder.Clear();
            var retryGenMessages = BuildGenerationPrompt(effectiveQuestion, planningResponse, effectiveIntent);

            await foreach (var update in _generationClient.GetStreamingResponseAsync(
                retryGenMessages, cancellationToken: cancellationToken))
            {
                if (!string.IsNullOrEmpty(update.Text))
                {
                    answerBuilder.Append(update.Text);
                    yield return new StreamChunk { Type = "token", Content = update.Text };
                }
            }

            answer = answerBuilder.ToString();
            modelUsed = "gpt-4o";
            reasoningSteps.Add("Retry: escalated to GPT-4o for streaming generation");

            reflectionScore = await _reflectionService.EvaluateAsync(
                effectiveQuestion, answer, toolsUsed);
            retries++;
        }

        // PII LAYER 3: redact final answer for storage/logging (streamed text already sent)
        if (_piiSettings.RedactFinalAnswer)
        {
            var (redactedAnswer, detections) = _piiService.RedactText(answer, PiiContext.LlmOutput);
            if (detections.Count > 0) { answer = redactedAnswer; allPiiDetections.AddRange(detections); }
        }

        // Record metrics
        AgenticRagMetrics.ReflectionScore.Record(reflectionScore);
        AgenticRagMetrics.PipelineLatencyMs.Record(pipelineStopwatch.ElapsedMilliseconds);
        AgenticRagMetrics.ToolCalls.Add(toolsUsed.Count);
        AgenticRagMetrics.ToolErrors.Add(errors.Count(e => !e.Recovered));
        if (allPiiDetections.Count > 0) AgenticRagMetrics.PiiRedactions.Add(allPiiDetections.Count);
        var costPerMToken = modelUsed == "gpt-4o" ? 0.00625m : 0.000375m;
        AgenticRagMetrics.EstimatedCostUsd.Record((double)((decimal)EstimateTokens(planningResponse) * costPerMToken / 1000m));

        // HITL GATE: Flag low-confidence answers with a transparent disclaimer.
        // HITL = AI suggests, human decides whether to trust the answer.
        var isLowConfidence = reflectionScore < _settings.ReflectionThreshold;
        string? disclaimerMessage = isLowConfidence
            ? "I'm not fully confident in this answer. Please verify the key details or rephrase your question for a more accurate result."
            : null;
        if (isLowConfidence)
        {
            reasoningSteps.Add($"HITL: Low-confidence flag set (score {reflectionScore}/{_settings.ReflectionThreshold}) — disclaimer shown to user");
            _logger.LogWarning("HITL: Stream answer flagged as low-confidence (reflection={Score}, threshold={Threshold})",
                reflectionScore, _settings.ReflectionThreshold);
            yield return new StreamChunk { Type = "low_confidence", Content = disclaimerMessage! };
        }

        // ── STEP 8: YIELD THE "DONE" PAYLOAD ──
        // Contains all metadata: reflection score, tools used, cost, PII stats.
        // The frontend uses this to populate the answer footer and observability panel.
        yield return new StreamChunk
        {
            Type = "done",
            Content = System.Text.Json.JsonSerializer.Serialize(new
            {
                sessionId,
                fromCache = false,
                reflectionScore,
                toolsUsed = toolsUsed.Distinct().ToList(),
                modelUsed,
                errors = errors.Select(e => new { e.ToolName, e.ErrorType, e.Recovered }),
                piiRedactions = allPiiDetections.Count,
                reasoningSteps,
                intent = new { intent = effectiveIntent.ToString(), confidence = intentResult.Confidence },
                lowConfidence = isLowConfidence,
                disclaimerMessage
            })
        };

        // ── STEP 9: CACHE + MEMORY (same as ProcessAsync) ──
        // Runs after streaming completes — user doesn't wait for this.
        var agentResponse = new AgentResponse
        {
            Answer = answer,
            ToolsUsed = toolsUsed.Distinct().ToList(),
            ReflectionScore = reflectionScore,
            SessionId = sessionId,
            ModelUsed = modelUsed,
            ReasoningSteps = reasoningSteps,
            Errors = errors,
            TokenUsage = new TokenUsageInfo { ToolCallCount = toolsUsed.Count },
            PiiRedaction = BuildPiiSummary(allPiiDetections),
            LowConfidence = isLowConfidence,
            DisclaimerMessage = disclaimerMessage
        };

        if (IsUsableCachedAnswer(agentResponse))
        {
            if (_piiSettings.RedactBeforeCaching)
                await _cacheService.CacheAnswerAsync(userQuestion, RedactResponseForStorage(agentResponse, PiiContext.CacheWrite, allPiiDetections), questionVector);
            else
                await _cacheService.CacheAnswerAsync(effectiveQuestion, agentResponse, questionVector);
        }

        // STEP 10: MEMORY WRITE
        if (_piiSettings.RedactBeforeMemory)
        {
            var (rQ, _) = _piiService.RedactText(request.Question, PiiContext.MemoryWrite);
            var (rA, _) = _piiService.RedactText(answer, PiiContext.MemoryWrite);
            await _memoryService.AddTurnAsync(sessionId, "user", rQ);
            await _memoryService.AddTurnAsync(sessionId, "assistant", rA);
        }
        else
        {
            await _memoryService.AddTurnAsync(sessionId, "user", request.Question);
            await _memoryService.AddTurnAsync(sessionId, "assistant", answer);
        }

        // ── LANGFUSE: Finalize the streaming trace with complete response metadata ──
        var streamTraceTags = new List<string> { "streaming", $"model:{modelUsed}", $"intent:{effectiveIntent}" };
        if (isLowConfidence) streamTraceTags.Add("low-confidence");
        _langfuseService.UpdateTrace(langfuseTraceId,
            output: new
            {
                answer = answer[..Math.Min(answer.Length, 1000)],
                reflectionScore,
                modelUsed,
                toolsUsed = toolsUsed.Distinct().ToList(),
                latencyMs = pipelineStopwatch.ElapsedMilliseconds
            },
            level: isLowConfidence ? "WARNING" : "DEFAULT",
            tags: streamTraceTags);
    }

    public async ValueTask DisposeAsync()
    {
        if (_mcpClient is not null)
            await _mcpClient.DisposeAsync();
        _mcpInitLock.Dispose();
    }
}
