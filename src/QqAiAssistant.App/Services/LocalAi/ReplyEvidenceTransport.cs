using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>Request-local reply edges are metadata, never an alteration of source text or extra evidence.</summary>
internal static class ReplyEvidenceTransport
{
    internal const string Instructions = "\n材料若含 reply_links，其中 message_id 对 reply_to_message_ids 所列消息有原始回复关系，" +
        "编号与本次材料编号一致；结合被回复消息理解短答、条件和更正，不能因正文里的原生回复数字与材料编号不同就认定回复对象不明。" +
        "该关系只指向本次实际提供的消息，不增加原文、权限或权威；未提供的回复对象不得猜测，quote 仍只能逐字来自消息正文。";
    private static readonly JsonSerializerOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static string AddToBody(string body, AiRequest request)
    {
        if (request.EvidenceKind != AiEvidenceKind.Original) return body;
        var ids = request.Evidence.Select(item => item.MessageId).ToHashSet(StringComparer.Ordinal);
        var links = request.Evidence.Select(item => new
        {
            message_id = item.MessageId,
            reply_to_message_ids = item.ReplyToMessageIds.Where(id => id != item.MessageId && ids.Contains(id))
                .Distinct(StringComparer.Ordinal).ToArray()
        }).Where(item => item.reply_to_message_ids.Length != 0).ToArray();
        if (links.Length == 0) return body;
        // body is a freshly serialized JSON object, not an untrusted string fragment.
        return body[..^1] + ",\"reply_links\":" + JsonSerializer.Serialize(links, Options) + "}";
    }

    internal static int PackingBytes(AiEvidence evidence) => evidence.ReplyToMessageIds.Count == 0 ? 0 :
        checked(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(new
        {
            message_id = evidence.MessageId,
            reply_to_message_ids = evidence.ReplyToMessageIds
        }, Options)) + 1);

    internal static long PackingTokens(AiEvidence evidence, string? targetAlias, bool useCalibratedTokens)
    {
        if (evidence.ReplyToMessageIds.Count == 0) return 0;
        var targets = targetAlias is null ? evidence.ReplyToMessageIds :
            Enumerable.Repeat(targetAlias, evidence.ReplyToMessageIds.Count).ToArray();
        var link = JsonSerializer.Serialize(new { message_id = evidence.MessageId, reply_to_message_ids = targets }, Options);
        return RequestTokenEstimator.EstimateFullReadTokens(link, useCalibratedTokens) + 1;
    }
}
