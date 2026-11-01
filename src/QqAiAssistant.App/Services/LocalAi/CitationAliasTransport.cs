using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>
/// A request-local, exact citation codec. It shortens protocol identifiers, never
/// original evidence text. Valid references are not proof that a claim is true.
/// </summary>
internal sealed class CitationAliasTransport
{
    internal const string Instructions = "\n本次 message_id 使用请求专属的短编号。逐字复制所给编号，每个引用单独写成[message_id:编号]；" +
        "不要加空格、合并多个编号、改动大小写或引用派生摘要自身编号。只有 allowed_source_message_ids 或原文证据的编号可作原文引用。";
    private static readonly Regex AliasShape = new(@"[qd][0-9a-f]{12}_[0-9]{1,6}\b",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
    private static readonly Regex CitationStart = new(@"[\[［【][ \t]*message_id[ \t]*[:：]",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
    private readonly Dictionary<string, string> _aliasToSource;
    private readonly HashSet<string> _sourceIds;

    private CitationAliasTransport(AiRequest wireRequest, Dictionary<string, string> aliasToSource,
        HashSet<string> sourceIds)
    {
        WireRequest = wireRequest;
        _aliasToSource = aliasToSource;
        _sourceIds = sourceIds;
    }

    internal AiRequest WireRequest { get; }

    internal static CitationAliasTransport Create(AiRequest request, Func<string>? createNonce = null,
        IReadOnlyList<string>? additionalSourceIds = null)
    {
        var originalSourceIds = (request.EvidenceKind == AiEvidenceKind.Original
            ? request.Evidence.Select(item => item.MessageId) : request.SourceMessageIds!).ToArray();
        if (originalSourceIds.Distinct(StringComparer.Ordinal).Count() != originalSourceIds.Length) throw Error("citation_input_invalid");
        if (additionalSourceIds?.Any(id => !HarnessSourceId(id)) == true) throw Error("citation_input_invalid");
        var sourceIds = originalSourceIds.Concat(additionalSourceIds ?? []).Distinct(StringComparer.Ordinal).ToArray();
        var sourceSet = sourceIds.ToHashSet(StringComparer.Ordinal);
        if (request.EvidenceKind == AiEvidenceKind.DerivedSummary && request.Evidence.Any(item => sourceSet.Contains(item.MessageId)))
            throw Error("citation_input_invalid");
        var reserved = request.Evidence.Select(item => item.MessageId).Concat(sourceIds).ToHashSet(StringComparer.Ordinal);
        Reserve(request.Question);
        foreach (var item in request.Evidence) { Reserve(item.Text); if (item.SourceLabel is not null) Reserve(item.SourceLabel); }
        string[]? sourceAliases = null;
        string[]? summaryAliases = null;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var nonce = createNonce?.Invoke() ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
            if (nonce.Length != 12 || nonce.Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
                throw Error("citation_input_invalid");
            var candidates = Enumerable.Range(1, sourceIds.Length).Select(index => $"q{nonce}_{index}").ToArray();
            var summaries = request.EvidenceKind == AiEvidenceKind.DerivedSummary
                ? Enumerable.Range(1, request.Evidence.Count).Select(index => $"d{nonce}_{index}").ToArray() : [];
            if (candidates.Concat(summaries).Any(reserved.Contains)) continue;
            sourceAliases = candidates;
            summaryAliases = summaries;
            break;
        }
        if (sourceAliases is null || summaryAliases is null) throw Error("citation_input_invalid");
        var sourceToAlias = sourceIds.Select((id, index) => (id, alias: sourceAliases[index]))
            .ToDictionary(item => item.id, item => item.alias, StringComparer.Ordinal);
        var aliasToSource = sourceToAlias.ToDictionary(item => item.Value, item => item.Key, StringComparer.Ordinal);
        var evidence = request.Evidence.Select((item, index) =>
        {
            var alias = request.EvidenceKind == AiEvidenceKind.Original ? sourceToAlias[item.MessageId] : summaryAliases[index];
            var text = request.EvidenceKind == AiEvidenceKind.Original ? item.Text :
                RewriteCitations(item.Text, id => sourceToAlias.TryGetValue(id, out var mapped) ? mapped :
                    throw Error("citation_input_invalid"));
            return item with { MessageId = alias, Text = text, SourceLabel = RewriteOwnLabel(item.SourceLabel, item.MessageId, alias) };
        }).ToArray();
        var wire = request with
        {
            Evidence = Array.AsReadOnly(evidence),
            SourceMessageIds = request.EvidenceKind == AiEvidenceKind.DerivedSummary ? Array.AsReadOnly(sourceAliases) : null
        };
        return new CitationAliasTransport(wire, aliasToSource, sourceSet);

        void Reserve(string text)
        {
            try { foreach (Match match in AliasShape.Matches(text)) reserved.Add(match.Value); }
            catch (RegexMatchTimeoutException) { throw Error("citation_input_invalid"); }
        }
    }

    internal string WireSourceId(string originalId) => _aliasToSource.FirstOrDefault(pair => pair.Value == originalId).Key
        ?? throw Error("citation_input_invalid");

    private static bool HarnessSourceId(string? id) => id is { Length: >= 1 and <= 160 } &&
        id.All(character => character >= '!' && character <= '~' && character is not '[' and not ']');

    internal AiCompletion Restore(AiCompletion completion) => completion with
    {
        Answer = RewriteCitations(completion.Answer, id => _aliasToSource.TryGetValue(id, out var source) ? source :
            _sourceIds.Contains(id) ? id : throw Error("citation_unknown"))
    };

    private static string? RewriteOwnLabel(string? label, string sourceId, string alias)
    {
        // The app's own MessageSearchHit.Citation format. Never replace arbitrary
        // occurrences in a label or touch evidence text, even if they resemble IDs.
        var suffix = " | " + sourceId + "]";
        return label is not null && label.StartsWith("[QQ | ", StringComparison.Ordinal) &&
            label.EndsWith(suffix, StringComparison.Ordinal) ? label[..^suffix.Length] + " | " + alias + "]" : label;
    }

    private static string RewriteCitations(string text, Func<string, string> map)
    {
        try { return RewriteCitationsCore(text, map); }
        catch (RegexMatchTimeoutException) { throw Error("citation_format_invalid"); }
    }

    private static string RewriteCitationsCore(string text, Func<string, string> map)
    {
        var result = new StringBuilder(text.Length);
        var copied = 0;
        foreach (Match start in CitationStart.Matches(text))
        {
            if (start.Index < copied || start.Value != "[message_id:") throw Error("citation_format_invalid");
            var idStart = start.Index + start.Length;
            var end = text.IndexOf(']', idStart);
            if (end < 0) throw Error("citation_format_invalid");
            var id = text[idStart..end];
            if (id.Length == 0 || id.Any(character => char.IsWhiteSpace(character) || character is '[' or '［' or '【' or '］' or '】' or ',' or '，' or '、'))
                throw Error("citation_format_invalid");
            // Commas are not split or repaired; a composite is not a known source.
            var mapped = map(id);
            result.Append(text, copied, start.Index - copied);
            result.Append("[message_id:").Append(mapped).Append(']');
            copied = end + 1;
        }
        result.Append(text, copied, text.Length - copied);
        return result.ToString();
    }

    private static LocalAiException Error(string code) => new(code, code switch
    {
        "citation_input_invalid" => "千问引用输入未通过本次来源白名单校验；未发送请求。",
        "citation_format_invalid" => "千问引用编号格式无效；结果未采纳，没有猜测编号或自动重试。",
        _ => "千问引用了本次允许来源以外的编号；结果未采纳，没有猜测编号或自动重试。"
    });
}
