using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>Joins personal background to only the originals present in this request, independent of display names.</summary>
internal static class BackgroundGroupBindingTransport
{
    private static readonly JsonSerializerOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private const string Instructions = "\n群分组头中的 background_group_id（或非分组材料的 background_group_bindings）将用户背景中的 group_id 精确绑定到对应原文；" +
        "同名群仍按这个稳定身份区分，不能只按群名匹配。绑定不是原文或新增阅读授权，不猜测未提供绑定的背景所属消息。";

    internal static bool NeedsBindings(string? memory) => memory is not null &&
        (memory.Contains("user_confirmed_clarifications", StringComparison.Ordinal) ||
         memory.Contains("user_group_note", StringComparison.Ordinal));

    internal static bool Enabled(AiRequest request) => request.EvidenceKind == AiEvidenceKind.Original &&
        !request.IsAcademicExtraction && !request.IsAcademicMemoryLearning && !request.IsQuoteRepair &&
        NeedsBindings(request.DynamicContextMemory);

    internal static string Guidance(AiRequest request) => Enabled(request) ? Instructions : "";

    internal static string AddToBody(string body, AiRequest request)
    {
        // Compact grouped evidence attaches background_group_id directly on each group header,
        // avoiding a redundant full-batch message_ids list. Keep legacy bindings only for non-compact payloads.
        if (!Enabled(request) || CompactEvidenceTransport.UsesCompact(request)) return body;
        var bindings = request.Evidence.Where(item => !string.IsNullOrWhiteSpace(item.Metadata?.GroupId))
            .GroupBy(item => item.Metadata!.GroupId!, StringComparer.Ordinal)
            .Select(group => Binding(group.Key, group.Select(item => item.MessageId).Distinct(StringComparer.Ordinal).ToArray()))
            .ToArray();
        return bindings.Length == 0 ? body : body[..^1] + ",\"background_group_bindings\":" +
            JsonSerializer.Serialize(bindings, Options) + "}";
    }

    // A singleton per original is a conservative incremental bound; callers that track seen groups in a batch
    // can pay the full group binding once and only the message ID delta for subsequent messages of the same group.
    internal static int PackingBytes(AiEvidence evidence) => PackingFirstInGroupBytes(evidence);

    internal static int PackingFirstInGroupBytes(AiEvidence evidence) => string.IsNullOrWhiteSpace(evidence.Metadata?.GroupId) ? 0 :
        checked(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(Binding(evidence.Metadata.GroupId, [evidence.MessageId]), Options)) + 1);

    internal static int PackingAdditionalInGroupBytes(AiEvidence evidence) => string.IsNullOrWhiteSpace(evidence.Metadata?.GroupId) ? 0 :
        checked(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(evidence.MessageId, Options)) + 1);

    private static object Binding(string groupId, string[] messages) => new
    {
        background_group_id = AcademicExtractionWire.BackgroundGroupId(groupId), message_ids = messages
    };
}
