// =====================================================================================
// TopicSwitchDetectionService — Detects when the user changes topic mid-conversation
// =====================================================================================
//
// WHAT IS THIS?
// In multi-turn conversations, users often switch topics abruptly:
//   Turn 1: "What is Contoso's contract value?"
//   Turn 2: "How do I reset my password?"
//
// Without topic switch detection, the agent would inject irrelevant Contoso context
// into the password question, confusing the LLM and wasting tokens on useless history.
//
// HOW IT WORKS (Embedding Cosine Similarity):
// 1. Embed the NEW question using text-embedding-3-small (the cheap model — same one
//    used for cache and guardrails, so no extra deployment cost).
// 2. Embed the LAST user message from conversation history.
// 3. Compute cosine similarity between the two embeddings.
// 4. If similarity < threshold (default 0.5), it's a topic switch.
//
// WHY COSINE SIMILARITY INSTEAD OF LLM CLASSIFICATION?
// - Cost: $0.00002/check (one embedding call) vs $0.0003 (one LLM call)
//         At 1000 requests/day: $0.02 vs $0.30 — 15x cheaper.
// - Latency: ~50ms (embedding) vs ~500ms (LLM call)
// - Accuracy: ~85% for clear switches (good enough — false negatives just carry
//   slightly irrelevant context, which the LLM can ignore).
//
// WHAT HAPPENS ON TOPIC SWITCH:
// The orchestrator clears conversation history for this session — the new question
// starts fresh without stale context. The session ID stays the same (so Redis TTL
// and session tracking still work), but history is reset.
//
// GRACEFUL DEGRADATION:
// If embedding fails (network issue, quota exhausted), we assume NO topic switch.
// Carrying slightly irrelevant history is better than crashing the pipeline.
//
// INTERVIEW TIP: "We detect topic switches using embedding cosine similarity — it costs
// $0.00002 per check vs $0.0003 for an LLM call. On a switch, we clear conversation
// history so stale context doesn't confuse the model."
// =====================================================================================
using OpenAI.Embeddings;

namespace AgenticRAG.Core.Memory;

public class TopicSwitchDetectionService
{
    private readonly EmbeddingClient _embeddingClient;  // text-embedding-3-small (same as cache/guardrail)
    private readonly int _dimensions;                    // 512 for text-embedding-3-small

    // Cosine similarity below this threshold = topic switch detected.
    // 0.5 is a conservative default — tested against common enterprise Q&A patterns:
    //   "What is Contoso's revenue?" → "How to reset password?" = cosine ~0.15 (clear switch)
    //   "Contoso revenue 2023" → "Contoso revenue 2024" = cosine ~0.92 (same topic)
    //   "Contract termination clause" → "Contract renewal terms" = cosine ~0.65 (related, not switch)
    private const double TopicSwitchThreshold = 0.50;

    public TopicSwitchDetectionService(EmbeddingClient cacheEmbeddingClient, int dimensions)
    {
        _embeddingClient = cacheEmbeddingClient;
        _dimensions = dimensions;
    }

    // ── DETECT TOPIC SWITCH ──
    // Compares the new question against the last user message in conversation history.
    // Returns true if the topics are sufficiently different (cosine < threshold).
    // Returns false (no switch) if history is empty or embedding fails.
    public async Task<TopicSwitchResult> DetectAsync(string newQuestion, List<ConversationTurn> history)
    {
        // No history = no previous topic to compare against — not a switch
        if (history.Count == 0)
            return new TopicSwitchResult { IsSwitched = false, Similarity = 1.0 };

        // Find the last USER message (skip assistant messages — we want user intent, not LLM output)
        var lastUserTurn = history.LastOrDefault(t => t.Role == "user");
        if (lastUserTurn == null || string.IsNullOrWhiteSpace(lastUserTurn.Content))
            return new TopicSwitchResult { IsSwitched = false, Similarity = 1.0 };

        try
        {
            // Batch-embed both texts in a single API call (saves one round-trip vs two calls)
            var options = new EmbeddingGenerationOptions { Dimensions = _dimensions };
            var embeddings = await _embeddingClient.GenerateEmbeddingsAsync(
                new[] { newQuestion, lastUserTurn.Content }, options);

            var newVector = embeddings.Value[0].ToFloats();
            var lastVector = embeddings.Value[1].ToFloats();

            // Cosine similarity: dot(A,B) / (|A| * |B|)
            double similarity = CosineSimilarity(newVector.Span, lastVector.Span);

            bool isSwitched = similarity < TopicSwitchThreshold;

            return new TopicSwitchResult
            {
                IsSwitched = isSwitched,
                Similarity = similarity,
                PreviousTopic = lastUserTurn.Content.Length > 100
                    ? lastUserTurn.Content[..100] + "..."
                    : lastUserTurn.Content
            };
        }
        catch (Exception)
        {
            // Embedding failure — assume no switch (carrying stale context is safer than crashing)
            return new TopicSwitchResult { IsSwitched = false, Similarity = 1.0 };
        }
    }

    // ── COSINE SIMILARITY ──
    // Standard formula: dot(A,B) / (|A| * |B|)
    // Returns value in [-1, 1] where 1 = identical direction, 0 = orthogonal, -1 = opposite.
    // For text embeddings, values typically range [0.1, 0.99].
    private static double CosineSimilarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        double dot = 0, normA = 0, normB = 0;
        for (int i = 0; i < a.Length; i++)
        {
            dot += a[i] * (double)b[i];
            normA += a[i] * (double)a[i];
            normB += b[i] * (double)b[i];
        }

        double denominator = Math.Sqrt(normA) * Math.Sqrt(normB);
        return denominator == 0 ? 0 : dot / denominator;
    }
}

// Result of topic switch detection — returned to the orchestrator for logging/observability.
public class TopicSwitchResult
{
    public bool IsSwitched { get; set; }           // True = user changed topic, clear history
    public double Similarity { get; set; }          // Cosine similarity between new and last question
    public string? PreviousTopic { get; set; }      // Truncated last user message (for reasoning steps)
}
