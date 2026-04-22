// =====================================================================================
// QueryDecompositionService — Splits compound questions into atomic sub-questions
// =====================================================================================
//
// WHAT IT DOES:
// When a user asks a multi-part question like "What is the contract value for Acme and
// when does it expire, and also what were last month's invoices?", this service detects
// the compound structure and decomposes it into independent atomic sub-questions.
//
// HOW IT DIFFERS FROM BATCH PROCESSING:
// - Batch:         User pastes N independent questions → run N pipelines in parallel.
// - Decomposition: User asks 1 compound question → LLM splits into N related sub-questions
//                  → run each through the full RAG pipeline → synthesize into one answer.
//
// WHERE IT FITS IN THE PIPELINE:
// Runs between Step 2B (QueryRewrite) and Step 2C (IntentClassification).
// If the question is NOT compound → returns the original question unchanged (zero overhead).
// If compound → returns atomic sub-questions for parallel execution + final synthesis.
//
// COST:
// One GPT-4o-mini call (~$0.0003) to analyze whether the question is compound and split it.
// Only runs when enabled via feature flag (QueryDecomposition:Enabled = true).
//
// SAFETY:
// - Feature-flagged (off by default) — no cost if disabled
// - If LLM response is invalid JSON → returns original question (graceful fallback)
// - Max sub-questions capped (default 5) to prevent runaway parallelism
// - MinQuestionLength threshold skips short/simple questions (default 50 chars)
//
// INTERVIEW TIP: "We use query decomposition for compound questions — one LLM call splits
// 'What is X and what is Y?' into atomic sub-questions. Each runs the full RAG pipeline
// in parallel, then we synthesize. This handles multi-part questions that would otherwise
// get partial answers because the retrieval step only matches one sub-topic."
// =====================================================================================
using System.Text.Json;
using AgenticRAG.Core.Configuration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgenticRAG.Core.Agents;

public class QueryDecompositionService
{
    private readonly IChatClient _planningClient;
    private readonly QueryDecompositionSettings _settings;
    private readonly ILogger<QueryDecompositionService> _logger;

    public QueryDecompositionService(
        [FromKeyedServices("planning")] IChatClient planningClient,
        QueryDecompositionSettings settings,
        ILogger<QueryDecompositionService> logger)
    {
        _planningClient = planningClient;
        _settings = settings;
        _logger = logger;
    }

    // =====================================================================================
    // DecomposeAsync — Analyze whether a question is compound and split it if so
    // =====================================================================================
    // Returns a DecompositionResult with:
    //   IsCompound = true  → SubQuestions contains 2+ atomic questions
    //   IsCompound = false → SubQuestions contains just the original (pass-through)
    //
    // COST: One GPT-4o-mini call (~$0.0003). Skipped entirely if:
    //   - Feature flag disabled (QueryDecomposition:Enabled = false)
    //   - Question is too short (< MinQuestionLength chars, likely already atomic)
    // =====================================================================================
    public async Task<DecompositionResult> DecomposeAsync(string question)
    {
        var passThrough = new DecompositionResult
        {
            OriginalQuestion = question,
            IsCompound = false,
            SubQuestions = new List<string> { question }
        };

        // Skip if disabled or question is too short to be compound
        if (!_settings.Enabled)
        {
            _logger.LogDebug("Query decomposition disabled — passing through original question");
            return passThrough;
        }

        if (question.Length < _settings.MinQuestionLength)
        {
            _logger.LogDebug("Question too short ({Length} < {Min}) — skipping decomposition",
                question.Length, _settings.MinQuestionLength);
            return passThrough;
        }

        try
        {
            // Ask GPT-4o-mini to analyze whether the question is compound
            // and if so, return atomic sub-questions
            var messages = new List<ChatMessage>
            {
                new(ChatRole.System, """
                    You are a query decomposition assistant. Analyze the user's question and determine
                    if it contains MULTIPLE INDEPENDENT sub-questions that should be answered separately.

                    Rules:
                    - A compound question asks about 2+ DISTINCT topics or entities.
                    - "What is X and how does X work?" is NOT compound (same topic).
                    - "What is X and what is Y?" IS compound (different topics).
                    - "Compare X and Y" is NOT compound (single comparison task).
                    - Each sub-question must be self-contained and answerable independently.
                    - Preserve the original phrasing/intent — do NOT add information.
                    - Maximum sub-questions: limit to the most important ones.

                    Return strict JSON:
                    {
                      "isCompound": true/false,
                      "subQuestions": ["question1", "question2", ...],
                      "reasoning": "brief explanation"
                    }

                    If NOT compound, return subQuestions with just the original question.
                    """),
                new(ChatRole.User, $"Question: {question}")
            };

            var response = await _planningClient.GetResponseAsync(messages, new ChatOptions { Temperature = 0.0f });
            var json = response.Text ?? "";

            // Strip markdown code fences if the LLM wraps JSON in ```json...```
            json = json.Trim();
            if (json.StartsWith("```"))
            {
                var firstNewline = json.IndexOf('\n');
                if (firstNewline > 0) json = json[(firstNewline + 1)..];
                if (json.EndsWith("```")) json = json[..^3];
                json = json.Trim();
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var isCompound = root.TryGetProperty("isCompound", out var ic) && ic.GetBoolean();
            var reasoning = root.TryGetProperty("reasoning", out var r) ? r.GetString() ?? "" : "";

            if (!isCompound)
            {
                _logger.LogInformation("Question is atomic — no decomposition needed. Reasoning: {Reasoning}", reasoning);
                return passThrough;
            }

            // Extract sub-questions from the LLM response
            var subQuestions = new List<string>();
            if (root.TryGetProperty("subQuestions", out var sq) && sq.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in sq.EnumerateArray())
                {
                    var subQ = item.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(subQ))
                        subQuestions.Add(subQ);
                }
            }

            // Safety cap: don't allow more than MaxSubQuestions to prevent runaway parallelism
            if (subQuestions.Count > _settings.MaxSubQuestions)
            {
                _logger.LogWarning("Decomposition returned {Count} sub-questions, capping at {Max}",
                    subQuestions.Count, _settings.MaxSubQuestions);
                subQuestions = subQuestions.Take(_settings.MaxSubQuestions).ToList();
            }

            // Need at least 2 sub-questions for decomposition to be useful
            if (subQuestions.Count < 2)
            {
                _logger.LogInformation("Decomposition returned <2 sub-questions — treating as atomic");
                return passThrough;
            }

            _logger.LogInformation(
                "Decomposed compound question into {Count} sub-questions. Reasoning: {Reasoning}",
                subQuestions.Count, reasoning);

            return new DecompositionResult
            {
                OriginalQuestion = question,
                IsCompound = true,
                SubQuestions = subQuestions,
                Reasoning = reasoning
            };
        }
        catch (JsonException ex)
        {
            // LLM returned invalid JSON — graceful fallback to original question
            _logger.LogWarning(ex, "Failed to parse decomposition JSON — passing through original question");
            return passThrough;
        }
        catch (Exception ex)
        {
            // Any other error (timeout, rate limit) — graceful fallback
            _logger.LogWarning(ex, "Decomposition failed — passing through original question");
            return passThrough;
        }
    }

    // =====================================================================================
    // SynthesizeAsync — Merge sub-answers into one coherent final answer
    // =====================================================================================
    // After running each sub-question through the full RAG pipeline in parallel,
    // this method combines the individual answers into a single, well-structured response.
    //
    // COST: One GPT-4o-mini call (~$0.0003) for synthesis.
    // If synthesis fails → concatenates sub-answers as bullet points (safe fallback).
    // =====================================================================================
    public async Task<string> SynthesizeAsync(string originalQuestion, List<SubQuestionResult> subResults)
    {
        try
        {
            // Build context showing each sub-question and its answer
            var subAnswersText = string.Join("\n\n", subResults.Select((r, i) =>
                $"Sub-question {i + 1}: {r.Question}\nAnswer: {r.Answer}"));

            var messages = new List<ChatMessage>
            {
                new(ChatRole.System, """
                    You are an answer synthesis assistant. The user asked a compound question that was
                    decomposed into sub-questions. Each sub-question was answered independently.
                    Your job: combine these sub-answers into ONE coherent, well-structured response.

                    Rules:
                    - Preserve ALL information from each sub-answer — do not drop details.
                    - Use clear section headers or numbered points to organize the response.
                    - Preserve citation markers like [DocSource N], [SQLSource], [WebSource N] exactly.
                    - Do NOT add information that isn't in the sub-answers.
                    - If sub-answers contradict each other, note the discrepancy.
                    - Write in a natural, unified tone — not "Sub-question 1 said X, sub-question 2 said Y."
                    """),
                new(ChatRole.User, $"""
                    Original question: {originalQuestion}

                    Sub-answers:
                    {subAnswersText}

                    Provide a unified, well-structured answer:
                    """)
            };

            var response = await _planningClient.GetResponseAsync(messages, new ChatOptions { Temperature = 0.2f });
            var synthesized = response.Text?.Trim();

            if (!string.IsNullOrWhiteSpace(synthesized))
            {
                _logger.LogInformation("Successfully synthesized {Count} sub-answers into unified response",
                    subResults.Count);
                return synthesized;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Synthesis failed — falling back to bullet-point concatenation");
        }

        // Fallback: simple concatenation with headers
        return string.Join("\n\n", subResults.Select((r, i) =>
            $"**{r.Question}**\n{r.Answer}"));
    }
}

// =====================================================================================
// DecompositionResult — Output of the decomposition analysis
// =====================================================================================
public class DecompositionResult
{
    public string OriginalQuestion { get; set; } = "";        // The user's original compound question
    public bool IsCompound { get; set; }                       // True = multiple independent sub-questions detected
    public List<string> SubQuestions { get; set; } = new();    // Atomic sub-questions (or just the original if not compound)
    public string Reasoning { get; set; } = "";                // LLM's explanation of why it split (or didn't)
}

// =====================================================================================
// SubQuestionResult — Pairs a sub-question with its RAG pipeline answer
// =====================================================================================
public class SubQuestionResult
{
    public string Question { get; set; } = "";                // The atomic sub-question
    public string Answer { get; set; } = "";                  // Answer from the full RAG pipeline
    public List<string> ToolsUsed { get; set; } = new();      // Tools called for this sub-question
    public int ReflectionScore { get; set; }                   // Quality score for this sub-answer
}
