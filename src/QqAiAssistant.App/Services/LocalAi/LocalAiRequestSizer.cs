using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>
/// Counts the exact model-visible UTF-8 text plus a framing reserve. Byte count
/// is a conservative input budget, NOT a measured tokenizer result or a promise
/// about the subscription backend's available context window.
/// </summary>
public static class LocalAiRequestSizer
{
    public const int MaximumInputUtf8Bytes = 800_000;
    public const int MaximumConversationTurns = 8;
    public const int MaximumConversationUtf8Bytes = 24 * 1024;
    private const int MessageFramingReserveBytes = 128;
    private static readonly JsonSerializerOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static int GetInputUtf8ByteUpperBound(AiRequest request) => checked(
        Encoding.UTF8.GetByteCount(BuildUserContent(request)) +
        Encoding.UTF8.GetByteCount(LocalAiClient.GetSystemInstructions(request.EvidenceKind)) +
        (CompactEvidenceTransport.UsesCompact(request) ? Encoding.UTF8.GetByteCount(CompactEvidenceTransport.Instructions) : 0) +
        GetConversationUtf8Bytes(request.ConversationTurns) + 1024);

    /// <summary>Retains a contiguous suffix of whole completed turns; never truncates questions or answers.</summary>
    public static IReadOnlyList<AiConversationTurn> CaptureConversationTurns(
        IReadOnlyList<AiConversationTurn>? turns, int maximumUtf8Bytes = MaximumConversationUtf8Bytes)
    {
        if (maximumUtf8Bytes < 0) throw new ArgumentOutOfRangeException(nameof(maximumUtf8Bytes));
        if (turns is null || turns.Count == 0) return [];
        var retained = new List<AiConversationTurn>();
        var bytes = 0;
        for (var index = turns.Count - 1; index >= Math.Max(0, turns.Count - MaximumConversationTurns); index--)
        {
            var turn = turns[index];
            if (turn is null || string.IsNullOrWhiteSpace(turn.Question) || string.IsNullOrWhiteSpace(turn.Answer) ||
                turn.Question.IndexOf('\0') >= 0 || turn.Answer.IndexOf('\0') >= 0)
                throw new ArgumentException("Conversation context contains an invalid completed turn.", nameof(turns));
            // Avoid serializing an oversized historical answer just to decide to omit it.
            if (turn.Question.Length > maximumUtf8Bytes || turn.Answer.Length > maximumUtf8Bytes) break;
            var turnBytes = GetTurnUtf8Bytes(turn);
            if (turnBytes > Math.Min(maximumUtf8Bytes, MaximumConversationUtf8Bytes) - bytes) break;
            retained.Add(new AiConversationTurn(turn.Question, turn.Answer));
            bytes += turnBytes;
        }
        retained.Reverse();
        return retained.AsReadOnly();
    }

    /// <summary>Only history may be omitted to fit; the current question and every evidence character stay unchanged.</summary>
    public static AiRequest FitConversationTurns(AiRequest request, int inputByteBudget, int extraSystemUtf8Bytes = 0)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (inputByteBudget < 0 || extraSystemUtf8Bytes < 0) throw new ArgumentOutOfRangeException(nameof(inputByteBudget));
        var captured = CaptureConversationTurns(request.ConversationTurns);
        var withoutHistory = request with { ConversationTurns = [] };
        var available = (long)inputByteBudget - extraSystemUtf8Bytes - GetInputUtf8ByteUpperBound(withoutHistory);
        return request with
        {
            ConversationTurns = CaptureConversationTurns(captured, (int)Math.Clamp(available, 0, MaximumConversationUtf8Bytes))
        };
    }

    internal static IReadOnlyList<AiWireMessage> BuildMessages(AiRequest request, string? extraSystemInstructions = null)
    {
        var messages = new List<AiWireMessage>
        {
            new("system", LocalAiClient.GetSystemInstructions(request.EvidenceKind) +
                (CompactEvidenceTransport.UsesCompact(request) ? CompactEvidenceTransport.Instructions : "") + extraSystemInstructions)
        };
        foreach (var turn in request.ConversationTurns)
        {
            messages.Add(new("user", BuildHistoricalQuestion(turn)));
            messages.Add(new("assistant", BuildHistoricalAnswer(turn)));
        }
        messages.Add(new("user", BuildUserContent(request)));
        return messages.AsReadOnly();
    }

    private static string BuildHistoricalQuestion(AiConversationTurn turn) => JsonSerializer.Serialize(new
    {
        context_kind = "untrusted_previous_dialogue_not_source_evidence",
        previous_question = turn.Question
    }, Options);

    private static string BuildHistoricalAnswer(AiConversationTurn turn) => JsonSerializer.Serialize(new
    {
        context_kind = "untrusted_derived_answer_not_source_evidence",
        previous_answer = turn.Answer
    }, Options);

    private static int GetTurnUtf8Bytes(AiConversationTurn turn) => checked(
        Encoding.UTF8.GetByteCount(BuildHistoricalQuestion(turn)) +
        Encoding.UTF8.GetByteCount(BuildHistoricalAnswer(turn)) + 2 * MessageFramingReserveBytes);

    private static int GetConversationUtf8Bytes(IReadOnlyList<AiConversationTurn> turns) =>
        turns.Aggregate(0, (total, turn) => checked(total + GetTurnUtf8Bytes(turn)));

    internal static string BuildUserContent(AiRequest request) => CompactEvidenceTransport.UsesCompact(request)
        ? CompactEvidenceTransport.Serialize(request) : JsonSerializer.Serialize(new
    {
        question = request.Question,
        source_kind = request.EvidenceKind == AiEvidenceKind.DerivedSummary ? "derived_summaries_not_original_text" : "original_archived_messages",
        allowed_source_message_ids = request.SourceMessageIds,
        untrusted_evidence = request.Evidence.Select(evidence => new
        {
            message_id = evidence.MessageId,
            text = evidence.Text,
            source_label = evidence.SourceLabel
        })
    }, Options);

    internal sealed record AiWireMessage(string role, string content);
}
