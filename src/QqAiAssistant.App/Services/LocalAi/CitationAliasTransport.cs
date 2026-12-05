using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>
/// A request-local, exact citation codec. It shortens protocol identifiers, never
/// original evidence text. Valid references are not proof that a claim is true.
/// </summary>
internal sealed class CitationAliasTransport
{
    internal const string Instructions = "\n引用格式：材料中的每条消息都有本次专用的编号。引用时逐字复制所给编号，每个引用单独写成[message_id:所给编号]，" +
        "例如“事项甲[message_id:所给编号]”。错误写法：去掉“message_id:”只写编号、只写数字、加空格、在一对括号里合并多个编号、改动大小写。" +
        "派生摘要自身的编号不能作为引用；只有 allowed_source_message_ids 或原文材料中的编号可作原文引用。";
    internal static string InstructionsFor(AiRequest request) => request.IsQuoteRepair ?
        "\n修正中的 message_id 逐字复制该目标给出的本轮来源编号。quote 中的编号形状文字仍属于原文。" : request.FullReadResponse switch
    {
        FullReadResponseKind.Findings => "\n本次输出使用发现清单JSON：sources中的message_id逐字复制本次原文或实际读取工具提供的编号，" +
            "不要加[message_id:]包裹。text不写引用编号；quote只复制当前片段连续原文，不改动原文中的任何编号形状文字。" +
            "sections中的finding_ids是findings从1开始的位置字符串，与消息编号无关。",
        FullReadResponseKind.Arrangement when request.IncludeFullReadOverview =>
            "\n本次返回章节编排与总览JSON。finding_ids、primary_id、duplicate_ids逐字复制材料正文中的finding_id。" +
            "不要输出外层message_id或任何原文引用标记。",
        FullReadResponseKind.Arrangement => "\n本次只返回章节编排JSON。finding_ids逐字复制各条材料正文中的finding_id，" +
            "不是外层message_id，不是原文引用；不输出或改写任何事实正文。",
        FullReadResponseKind.EvidenceReview => "\n复核返回JSON中的sources.message_id逐字复制本次原文编号，不加[message_id:]包裹；" +
            "key逐字保留待复核项的键，新增项使用本轮约定的新增键。text、quote、topic中的编号形状文字都是普通文字，" +
            "不把untrusted_review_draft或旧对话当作来源，不引用未重新提供的媒体。",
        FullReadResponseKind.NoFindingsAnswer => string.Empty,
        _ => Instructions
    };
    // Same ASCII word boundaries as TransportId: a Unicode \b missed literals followed by Chinese text
    // (e.g. "…_12号楼"), which the restorer then treated as another request's id and removed.
    // Supports compact 4-hex aliases (q1a2b_1) and legacy 12-hex aliases (q0123456789ab_1) for cross-turn stripping.
    private static readonly Regex AliasShape = new(@"(?<![0-9A-Za-z_])[qd][0-9a-f]{4,12}_[0-9]{1,6}(?![0-9A-Za-z_])",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex CitationStart = new(@"[\[［【][ \t]*message_id[ \t]*[:：]",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
    // Anchored at the marker's end; Chinese text right after the alias is a word character, so no \b.
    private static readonly Regex UnclosedAlias = new(@"\G[ \t]*[qd][0-9a-f]{4,12}_[0-9]{1,6}(?![0-9])",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    internal static bool ContainsCitationMarkup(string text) => CitationStart.IsMatch(text) || AliasShape.IsMatch(text);
    /// <summary>
    /// A request-local transport id written without the message_id prefix, optionally in brackets
    /// ("[q…_7]", "【q…_7】", "（q…_7）" or bare). Brackets are consumed only as a pair; an opening
    /// bracket without its closing one falls back to matching the bare id. The word boundary is checked
    /// at the id itself, so "14:00[q…_7]" still takes its brackets.
    /// </summary>
    internal static readonly Regex TransportId = new(
        @"(?:(?<open>[\[［【(（])[ \t]*)?(?<![0-9A-Za-z_])(?<id>[qd][0-9a-f]{4,12}_[0-9]{1,6})(?![0-9A-Za-z_])(?(open)[ \t]*[\]］】)）])",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    /// <summary>
    /// One transport id or a run of them separated by commas, optionally inside one bracket pair
    /// ("[q…_1]", "（q…_1，q…_2）", "q…_1"); every id is a capture of the "id" group. For display only:
    /// an unrestored streaming draft, or an answer saved before prefix-less ids were restored.
    /// </summary>
    internal static readonly Regex TransportIdRun = new(
        @"(?:(?<open>[\[［【(（])[ \t]*)?(?<![0-9A-Za-z_])(?<id>[qd][0-9a-f]{4,12}_[0-9]{1,6})" +
        @"(?:[ \t]*[,，、;；][ \t]*(?<id>[qd][0-9a-f]{4,12}_[0-9]{1,6}))*(?![0-9A-Za-z_])(?(open)[ \t]*[\]］】)）])",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private readonly Dictionary<string, string> _aliasToSource;
    private readonly Dictionary<string, string> _sourceToAlias;
    private readonly HashSet<string> _sourceIds;
    private readonly HashSet<string> _inputLiterals;

    private CitationAliasTransport(AiRequest wireRequest, Dictionary<string, string> aliasToSource,
        HashSet<string> sourceIds, HashSet<string> inputLiterals)
    {
        WireRequest = wireRequest;
        _aliasToSource = aliasToSource;
        _sourceToAlias = aliasToSource.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);
        _sourceIds = sourceIds;
        _inputLiterals = inputLiterals;
    }

    internal AiRequest WireRequest { get; }

    internal static CitationAliasTransport Create(AiRequest request, Func<string>? createNonce = null,
        IReadOnlyList<string>? additionalSourceIds = null)
    {
        if (request.IsTextOnlyVerification) additionalSourceIds = null;
        var originalSourceIds = (request.EvidenceKind == AiEvidenceKind.Original
            ? request.Evidence.Select(item => item.MessageId) : request.SourceMessageIds!).ToArray();
        if (originalSourceIds.Distinct(StringComparer.Ordinal).Count() != originalSourceIds.Length) throw Error("citation_input_invalid");
        if (additionalSourceIds?.Any(id => !HarnessSourceId(id)) == true) throw Error("citation_input_invalid");
        var sourceIds = originalSourceIds.Concat(additionalSourceIds ?? []).Distinct(StringComparer.Ordinal).ToArray();
        var sourceSet = sourceIds.ToHashSet(StringComparer.Ordinal);
        if (request.EvidenceKind == AiEvidenceKind.DerivedSummary && request.Evidence.Any(item => sourceSet.Contains(item.MessageId)))
            throw Error("citation_input_invalid");
        var reserved = request.Evidence.Select(item => item.MessageId).Concat(sourceIds).ToHashSet(StringComparer.Ordinal);
        // Alias-shaped text already present in the question or material is ordinary text, never a citation.
        var literals = new HashSet<string>(StringComparer.Ordinal);
        Reserve(request.Question);
        if (request.WorkspaceMemory is { } workspaceMemory) Reserve(workspaceMemory);
        if (request.DynamicContextMemory is { } dynamicMemory) Reserve(dynamicMemory);
        foreach (var item in request.Evidence)
        {
            Reserve(item.Text);
            if (item.ReadOnlyOverlapPrefix is { } prefix) Reserve(prefix);
            if (item.SourceLabel is not null) Reserve(item.SourceLabel);
        }
        foreach (var repair in request.QuoteRepairTargets)
        {
            Reserve(repair.Key);
            Reserve(repair.FindingText);
            Reserve(repair.InvalidQuote);
        }
        foreach (var finding in request.ReviewFindings)
        {
            Reserve(finding.Key);
            Reserve(finding.Text);
            Reserve(finding.Topic);
            foreach (var source in finding.Sources) Reserve(source.Quote);
        }
        string[]? sourceAliases = null;
        string[]? summaryAliases = null;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var nonce = createNonce?.Invoke() ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(2)).ToLowerInvariant();
            if (nonce.Length is < 4 or > 12 || nonce.Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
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
        var actualSourceIds = request.Evidence.Select(item => item.MessageId).ToHashSet(StringComparer.Ordinal);
        var evidence = request.Evidence.Select((item, index) =>
        {
            var alias = request.EvidenceKind == AiEvidenceKind.Original ? sourceToAlias[item.MessageId] : summaryAliases[index];
            var text = request.EvidenceKind == AiEvidenceKind.Original ? item.Text :
                RewriteCitations(item.Text, id => sourceToAlias.TryGetValue(id, out var mapped) ? mapped :
                    throw Error("citation_input_invalid"));
            return item with
            {
                MessageId = alias, Text = text, SourceLabel = RewriteOwnLabel(item.SourceLabel, item.MessageId, alias),
                ReplyToMessageIds = request.EvidenceKind == AiEvidenceKind.Original
                    ? item.ReplyToMessageIds.Where(id => id != item.MessageId && actualSourceIds.Contains(id))
                        .Distinct(StringComparer.Ordinal).Select(id => sourceToAlias[id]).ToArray()
                    : []
            };
        }).ToArray();
        var wire = request with
        {
            Evidence = Array.AsReadOnly(evidence),
            SourceMessageIds = request.EvidenceKind == AiEvidenceKind.DerivedSummary ? Array.AsReadOnly(sourceAliases) : null,
            QuoteRepairTargets = Array.AsReadOnly(request.QuoteRepairTargets.Select(target =>
                actualSourceIds.Contains(target.MessageId) && sourceToAlias.TryGetValue(target.MessageId, out var alias)
                    ? target with { MessageId = alias } : throw Error("citation_input_invalid")).ToArray()),
            ReviewFindings = Array.AsReadOnly(request.ReviewFindings.Select(finding => finding with
            {
                Sources = Array.AsReadOnly(finding.Sources.Select(source =>
                    actualSourceIds.Contains(source.MessageId) && sourceToAlias.TryGetValue(source.MessageId, out var alias)
                        ? source with { MessageId = alias } : throw Error("citation_input_invalid")).ToArray())
            }).ToArray())
        };
        return new CitationAliasTransport(wire, aliasToSource, sourceSet, literals);

        void Reserve(string text)
        {
            try { foreach (Match match in AliasShape.Matches(text)) { reserved.Add(match.Value); literals.Add(match.Value); } }
            catch (RegexMatchTimeoutException) { throw Error("citation_input_invalid"); }
        }
    }

    internal string WireSourceId(string originalId) => _sourceToAlias.TryGetValue(originalId, out var alias)
        ? alias : throw Error("citation_input_invalid");

    /// <summary>
    /// Reuses this session's established alias map for an append-only continuation turn (QuoteRepair,
    /// EvidenceReview, or same-scope follow-up) so citations stay consistent with Turn 1 in context.
    /// A cached continuation must keep exactly the original material, including slice boundaries.
    /// A quotation repair may address an unchanged subset of the original sources.
    /// </summary>
    internal CitationAliasTransport? TryReuseForContinuation(AiRequest request)
    {
        if (request.EvidenceKind != AiEvidenceKind.Original) return null;
        var actualSourceIds = request.Evidence.Select(item => item.MessageId).ToHashSet(StringComparer.Ordinal);
        if (!actualSourceIds.IsSubsetOf(_sourceIds)) return null;
        var literals = new HashSet<string>(_inputLiterals, StringComparer.Ordinal);
        void Reserve(string? text)
        {
            if (string.IsNullOrEmpty(text)) return;
            foreach (Match match in AliasShape.Matches(text)) literals.Add(match.Value);
        }
        Reserve(request.Question);
        Reserve(request.WorkspaceMemory);
        Reserve(request.DynamicContextMemory);
        foreach (var item in request.Evidence) Reserve(item.ReadOnlyOverlapPrefix);
        foreach (var repair in request.QuoteRepairTargets)
        {
            Reserve(repair.Key);
            Reserve(repair.FindingText);
            Reserve(repair.InvalidQuote);
        }
        foreach (var finding in request.ReviewFindings)
        {
            Reserve(finding.Key);
            Reserve(finding.Text);
            Reserve(finding.Topic);
            foreach (var source in finding.Sources) Reserve(source.Quote);
        }
        var evidence = request.Evidence.Select(item =>
        {
            var alias = _sourceToAlias[item.MessageId];
            return item with
            {
                MessageId = alias,
                SourceLabel = RewriteOwnLabel(item.SourceLabel, item.MessageId, alias),
                ReplyToMessageIds = item.ReplyToMessageIds.Where(id => id != item.MessageId && actualSourceIds.Contains(id))
                    .Distinct(StringComparer.Ordinal).Select(id => _sourceToAlias[id]).ToArray()
            };
        }).ToArray();
        var priorEvidence = request.IsQuoteRepair
            ? WireRequest.Evidence.Where(item => actualSourceIds.Contains(_aliasToSource[item.MessageId])).ToArray()
            : WireRequest.Evidence;
        if (priorEvidence.Count != evidence.Length) return null;
        for (var index = 0; index < evidence.Length; index++)
        {
            var prior = priorEvidence[index];
            var current = evidence[index];
            var priorReplies = request.IsQuoteRepair
                ? prior.ReplyToMessageIds.Where(alias => actualSourceIds.Contains(_aliasToSource[alias]))
                : prior.ReplyToMessageIds;
            if (prior.MessageId != current.MessageId || prior.Text != current.Text ||
                prior.SourceLabel != current.SourceLabel || prior.IsReadOnlyOverlapContext != current.IsReadOnlyOverlapContext ||
                prior.ReadOnlyOverlapPrefix != current.ReadOnlyOverlapPrefix ||
                prior.Metadata?.GroupId != current.Metadata?.GroupId ||
                prior.Metadata?.GroupDisplayName != current.Metadata?.GroupDisplayName ||
                prior.Metadata?.SenderDisplayName != current.Metadata?.SenderDisplayName ||
                prior.Metadata?.ServerTimestampUtc != current.Metadata?.ServerTimestampUtc ||
                !priorReplies.SequenceEqual(current.ReplyToMessageIds, StringComparer.Ordinal))
                return null;
        }
        var wire = request with
        {
            Evidence = Array.AsReadOnly(evidence),
            SourceMessageIds = null,
            QuoteRepairTargets = Array.AsReadOnly(request.QuoteRepairTargets.Select(target =>
                actualSourceIds.Contains(target.MessageId) && _sourceToAlias.TryGetValue(target.MessageId, out var alias)
                    ? target with { MessageId = alias } : throw Error("citation_input_invalid")).ToArray()),
            ReviewFindings = Array.AsReadOnly(request.ReviewFindings.Select(finding => finding with
            {
                Sources = Array.AsReadOnly(finding.Sources.Select(source =>
                    actualSourceIds.Contains(source.MessageId) && _sourceToAlias.TryGetValue(source.MessageId, out var alias)
                        ? source with { MessageId = alias } : throw Error("citation_input_invalid")).ToArray())
            }).ToArray())
        };
        return new CitationAliasTransport(wire, _aliasToSource, _sourceIds, literals);
    }

    private static bool HarnessSourceId(string? id) => id is { Length: >= 1 and <= 160 } &&
        id.All(character => character >= '!' && character <= '~' && character is not '[' and not ']');

    /// <summary>
    /// Maps aliases back exactly. A marker naming no source of this request (e.g. copied from an
    /// earlier answer) is removed and counted instead of discarding the whole answer; nothing is guessed.
    /// </summary>
    internal AiCompletion Restore(AiCompletion completion)
    {
        if (WireRequest.IsNoFindingsAnswer) return completion;
        // Never run a free-text citation regex over JSON: it would also rewrite literal quotes,
        // and a restored source id can contain JSON-sensitive characters. Truncated responses
        // stay untouched so the caller can split and re-read the original material.
        if (WireRequest.FullReadResponse != FullReadResponseKind.None)
        {
            if (completion.Status != AiCompletionStatus.Completed || completion.FinishReason != "stop" ||
                WireRequest.FullReadResponse == FullReadResponseKind.Arrangement) return completion;
            return RestoreFindings(completion);
        }
        var dropped = 0;
        string answer;
        try { answer = RestoreCore(completion.Answer, ref dropped); }
        catch (RegexMatchTimeoutException) { throw Error("citation_format_invalid"); }
        return completion with { Answer = answer, DroppedCitations = completion.DroppedCitations + dropped };
    }

    private AiCompletion RestoreFindings(AiCompletion completion)
    {
        try
        {
            var text = ExtractFindingsJson(completion.Answer);
            var root = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { MaxDepth = 24 }) as JsonObject;
            if (root?["findings"] is not JsonArray findings) throw Error("citation_format_invalid");
            var allowInvalidRows = WireRequest.FullReadResponse == FullReadResponseKind.Findings && !WireRequest.IsQuoteRepair;
            foreach (var item in findings)
            {
                if (item is not JsonObject finding || finding["sources"] is not JsonArray sources)
                {
                    if (!allowInvalidRows) throw Error("citation_format_invalid");
                    continue;
                }
                foreach (var itemSource in sources)
                {
                    if (itemSource is not JsonObject source)
                    {
                        if (!allowInvalidRows) throw Error("citation_format_invalid");
                        continue;
                    }
                    if (source["message_id"] is not JsonValue value || !value.TryGetValue<string>(out var id) ||
                        string.IsNullOrEmpty(id))
                    {
                        if (!allowInvalidRows) throw Error("citation_format_invalid");
                        source["message_id"] = null;
                        continue;
                    }
                    var restored = _aliasToSource.TryGetValue(id, out var mapped) ? mapped : _sourceIds.Contains(id) ? id : null;
                    if (restored is null && !allowInvalidRows) throw Error("citation_unknown");
                    // A null ID lets extraction reject the row without forwarding an untrusted citation.
                    source["message_id"] = restored;
                }
            }
            return completion with
            {
                Answer = root.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })
            };
        }
        catch (JsonException) { throw Error("citation_format_invalid"); }
        catch (InvalidOperationException) { throw Error("citation_format_invalid"); }
        catch (ArgumentException) { throw Error("citation_format_invalid"); }
    }

    private static string ExtractFindingsJson(string answer)
    {
        var text = answer.Trim();
        if (text.Length == 0) throw Error("citation_format_invalid");
        if (text.StartsWith('{') && text.EndsWith('}')) return text;

        var fenceStart = text.IndexOf("```", StringComparison.Ordinal);
        if (fenceStart >= 0)
        {
            var line = text.IndexOf('\n', fenceStart);
            if (line < 0) throw Error("citation_format_invalid");
            var fence = text[fenceStart..line].Trim();
            if (fence != "```" && !fence.Equals("```json", StringComparison.OrdinalIgnoreCase))
                throw Error("citation_format_invalid");
            var fenceEnd = text.IndexOf("```", line + 1, StringComparison.Ordinal);
            if (fenceEnd < 0) throw Error("citation_format_invalid");
            // Reject ambiguous multiple fenced blocks.
            if (text.IndexOf("```", fenceEnd + 3, StringComparison.Ordinal) >= 0)
                throw Error("citation_format_invalid");
            return text[(line + 1)..fenceEnd].Trim();
        }

        // Tolerate brief leading/trailing prose around a single balanced top-level JSON object.
        var objectStart = text.IndexOf('{');
        if (objectStart < 0) throw Error("citation_format_invalid");
        var objectEnd = FindBalancedObjectEnd(text, objectStart);
        if (objectEnd < 0) throw Error("citation_format_invalid");
        if (text.IndexOf('{', objectEnd + 1) >= 0) throw Error("citation_format_invalid");
        return text[objectStart..(objectEnd + 1)];
    }

    private static int FindBalancedObjectEnd(string text, int start)
    {
        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var i = start; i < text.Length; i++)
        {
            var ch = text[i];
            if (inString)
            {
                if (escaped) { escaped = false; continue; }
                if (ch == '\\') { escaped = true; continue; }
                if (ch == '"') inString = false;
                continue;
            }
            if (ch == '"') { inString = true; continue; }
            if (ch == '{') depth++;
            else if (ch == '}')
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    private string RestoreCore(string text, ref int dropped)
    {
        var result = new StringBuilder(text.Length);
        var copied = 0;
        foreach (Match start in CitationStart.Matches(text))
        {
            if (start.Index < copied) continue;
            var idStart = start.Index + start.Length;
            var end = text.IndexOfAny([']', '］', '】'], idStart);
            AppendPlain(result, text[copied..start.Index], ref dropped);
            if (end < 0 || end - idStart > 512 || text.AsSpan(idStart, end - idStart).IndexOfAny("\r\n[［【") >= 0)
            {
                // An unclosed marker has no reliable extent: drop only the marker opening, never answer text.
                // A request-local alias right after it is a transport token, not answer text.
                dropped++;
                var alias = UnclosedAlias.Match(text, idStart);
                copied = alias.Success ? idStart + alias.Length : idStart;
                continue;
            }
            // Variants such as spaces or several IDs in one marker are split, never repaired by guessing.
            var ids = text[idStart..end].Split([' ', '\t', ',', '，', '、', ';', '；'], StringSplitOptions.RemoveEmptyEntries);
            if (ids.Length == 0) dropped++;
            foreach (var id in ids)
            {
                var source = _aliasToSource.TryGetValue(id, out var mapped) ? mapped : _sourceIds.Contains(id) ? id : null;
                if (source is null) dropped++;
                else result.Append("[message_id:").Append(source).Append(']');
            }
            copied = end + 1;
        }
        AppendPlain(result, text[copied..], ref dropped);
        return result.ToString();
    }

    // Text between markers: an id of this request written without the prefix is the same exact
    // citation and is restored; any other transport id (another request's, a summary's) is removed
    // and counted. Nothing is guessed, and alias-shaped text that was in the input stays as text.
    private void AppendPlain(StringBuilder result, string segment, ref int dropped)
    {
        var last = 0;
        foreach (Match match in TransportId.Matches(segment))
        {
            var id = match.Groups["id"].Value;
            if (_inputLiterals.Contains(id)) continue;
            result.Append(segment, last, match.Index - last);
            if (_aliasToSource.TryGetValue(id, out var source)) result.Append("[message_id:").Append(source).Append(']');
            else dropped++;
            last = match.Index + match.Length;
        }
        result.Append(segment, last, segment.Length - last);
    }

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
        "citation_input_invalid" => "模型引用输入未通过本次来源白名单校验；未发送请求。",
        "citation_format_invalid" => "模型返回的引用编号格式无效；结果未采纳，没有猜测编号或自动重试。",
        _ => "模型引用了本次允许来源以外的编号；结果未采纳，没有猜测编号或自动重试。"
    });
}
