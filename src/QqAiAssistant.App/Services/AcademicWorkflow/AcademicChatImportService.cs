using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public enum AcademicChatProposalAction { Create, Update }

public sealed record AcademicChatImportProposal(
    string Id,
    AcademicChatProposalAction Action,
    string? TargetItemId,
    string? TargetItemTitle,
    AcademicItemKind Kind,
    string Title,
    string? Course,
    DateOnly? Date,
    TimeOnly? Time,
    TimeOnly? EndTime,
    string? Location,
    string? Details,
    string Evidence,
    string? ChangeSummary);

public sealed record AcademicChatContextTurn(string Role, string Content, DateTimeOffset? AtUtc = null);

public sealed record AcademicChatImportResult(
    string Reply,
    IReadOnlyList<AcademicChatImportProposal> Proposals)
{
    public string? RawModelOutput { get; init; }
    public string? ContextSummary { get; init; }
    public AiTokenUsage? TokenUsage { get; init; }
}

internal static class AcademicChatImportService
{
    private const int MaximumContextTurns = 6;
    private const int MaximumContextTurnChars = 500;
    private static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };
    private static readonly Regex JsonFence = new(@"```(?:json)?\s*([\s\S]*?)```",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    private static readonly Regex CitationMarker = new(@"\[message_id:[A-Za-z0-9_-]+\]",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    internal static async Task<AcademicChatImportResult> ParseAsync(
        ILocalAiClient client,
        string modelId,
        string? reasoningEffort,
        string userInput,
        IReadOnlyList<AiEvidence> attachmentEvidence,
        IReadOnlyList<HarnessImageAsset> attachedImages,
        IReadOnlyList<AcademicItem> mentionedItems,
        string? workspaceMemory,
        CancellationToken cancellationToken,
        IReadOnlyList<AcademicChatContextTurn>? recentTurns = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        var nowLocal = DateTimeOffset.UtcNow.ToOffset(BeijingOffset);
        var weekday = "日一二三四五六"[(int)nowLocal.DayOfWeek];
        var contextSummary = BuildContextSummary(recentTurns, mentionedItems);
        var prompt = BuildQuestion(nowLocal, weekday, userInput, mentionedItems, recentTurns);

        var evidence = new List<AiEvidence>();
        if (!string.IsNullOrWhiteSpace(userInput))
        {
            evidence.Add(new AiEvidence("chat-input", userInput.Trim(),
                $"用户粘贴或输入的文本 · 提交时间（北京时间）{nowLocal:yyyy-MM-dd} 周{weekday} {nowLocal:HH:mm}"));
        }
        var seenIds = new HashSet<string>(evidence.Select(e => e.MessageId), StringComparer.Ordinal);
        foreach (var item in attachmentEvidence)
        {
            if (seenIds.Add(item.MessageId)) evidence.Add(item);
        }
        foreach (var img in attachedImages)
        {
            if (seenIds.Add(img.SourceEvidenceId))
                evidence.Add(new AiEvidence(img.SourceEvidenceId, "用户附加的图片，请结合原图内容提取学业事项。", "用户附加图片"));
        }

        // Manual chat import uses Codex's normal visual attachments. AcademicImages belongs to
        // the background extractor's request contract and is rejected on this kind of request.
        var effectiveClient = client is CodexCliAiClient codex && attachedImages.Count > 0
            ? codex.WithImages(attachedImages)
            : client;

        var request = new AiRequest(modelId, prompt, evidence)
        {
            ReasoningEffort = reasoningEffort,
            WorkspaceMemory = workspaceMemory,
            MaximumOutputTokens = 4096
        };

        var completion = await effectiveClient.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
        if (completion.Status != AiCompletionStatus.Completed || string.IsNullOrWhiteSpace(completion.Answer))
            throw new LocalAiException("incomplete", "模型未能完成事项整理，请重试。");

        return ParseModelReply(completion.Answer, userInput, mentionedItems) with
        {
            RawModelOutput = AcademicProcessingLedgerBuilder.TruncateRawOutput(completion.Answer),
            ContextSummary = contextSummary,
            TokenUsage = completion.Usage
        };
    }

    internal static AcademicChatImportResult ParseModelReply(string rawAnswer, string userInput,
        IReadOnlyList<AcademicItem> mentionedItems)
    {
        var jsonText = ExtractJsonObject(rawAnswer);
        ParsedEnvelope? envelope = null;
        if (jsonText is not null)
        {
            try { envelope = JsonSerializer.Deserialize<ParsedEnvelope>(jsonText, JsonOptions); }
            catch (JsonException) { envelope = null; }
        }

        if (envelope is null)
        {
            return new AcademicChatImportResult(
                string.IsNullOrWhiteSpace(rawAnswer) ? "未能从这段内容中识别出学业事项。" : rawAnswer.Trim(),
                []);
        }

        var mentionedById = mentionedItems.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var proposals = new List<AcademicChatImportProposal>();
        foreach (var raw in (envelope.Proposals ?? []).Take(12))
        {
            if (raw is null || string.IsNullOrWhiteSpace(raw.Title)) continue;
            var action = string.Equals(raw.Action?.Trim(), "update", StringComparison.OrdinalIgnoreCase)
                ? AcademicChatProposalAction.Update
                : AcademicChatProposalAction.Create;

            AcademicItem? target = null;
            if (action == AcademicChatProposalAction.Update)
            {
                if (string.IsNullOrWhiteSpace(raw.TargetItemId) || !mentionedById.TryGetValue(raw.TargetItemId.Trim(), out target))
                {
                    // If exactly one item was mentioned, bind an update cleanly to it; otherwise fall back to create.
                    if (mentionedItems.Count == 1) target = mentionedItems[0];
                    else action = AcademicChatProposalAction.Create;
                }
            }

            var kind = (raw.Kind?.Trim().ToLowerInvariant()) switch
            {
                "event" => AcademicItemKind.Event,
                "notice" => AcademicItemKind.Notice,
                "task" => AcademicItemKind.Task,
                _ => target?.Value.Kind ?? AcademicItemKind.Task
            };

            var date = ParseDate(raw.Date);
            var time = ParseTime(raw.Time, allowEndOfDay: kind == AcademicItemKind.Task);
            if (date is null && time is null && CleanMultiline(WithoutCitationMarkers(raw.Evidence), 800) is { } quote)
                time = AcademicNoticeExtractor.ReadSingleQuotedClock(quote, allowEndOfDay: kind == AcademicItemKind.Task);
            var endTime = time is null || time == AcademicClockTime.EndOfDay ? null : ParseTime(raw.EndTime, allowEndOfDay: false);
            if (endTime <= time) endTime = null;

            var title = CleanLine(raw.Title, 80);
            if (title.Length == 0) continue;
            var course = CleanOptional(raw.Course, 64);
            var location = CleanOptional(raw.Location, 96);
            var details = CleanMultiline(WithoutCitationMarkers(raw.Details), 500);
            var evidence = CleanMultiline(WithoutCitationMarkers(raw.Evidence), 800) ?? CleanMultiline(userInput, 400) ?? title;
            var changeSummary = action == AcademicChatProposalAction.Update
                ? CleanMultiline(WithoutCitationMarkers(raw.ChangeSummary), 240) ?? BuildFallbackChangeSummary(target!, date, time, endTime, location, details)
                : null;

            proposals.Add(new AcademicChatImportProposal(
                "prop-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)[..10],
                action,
                target?.Id,
                target is null ? null : target.Value.DisplayTitle ?? target.Value.Title,
                kind,
                title,
                course,
                date,
                time,
                endTime,
                location,
                details,
                evidence,
                changeSummary));
        }

        var reply = string.IsNullOrWhiteSpace(envelope.Reply)
            ? proposals.Count == 0
                ? "这段内容里没有识别出明确的学业事项或通知。"
                : $"已从你提供的材料中整理出 {proposals.Count} 条建议卡片，请核对后点击确认入账（未确认前不会改动你的日程）。"
            : envelope.Reply.Trim();

        return new AcademicChatImportResult(reply, proposals);
    }

    internal static string BuildMentionContextBlock(IReadOnlyList<AcademicItem> mentionedItems)
    {
        if (mentionedItems.Count == 0) return string.Empty;
        var sb = new StringBuilder();
        sb.AppendLine("用户本轮用 @ 明确提及的已有学业事项如下（供回答问题或核对修改参考）：");
        foreach (var item in mentionedItems)
        {
            var v = item.Value;
            var kind = v.Kind switch { AcademicItemKind.Task => "待办", AcademicItemKind.Notice => "通知", _ => "日程" };
            var folder = item.GetDisposition() switch
            {
                AcademicItemDisposition.Held => item.GetCalendarItem() is not null ? "已排入周历" : "挂起",
                AcademicItemDisposition.Read => "已读",
                AcademicItemDisposition.Unrelated => "与我无关",
                _ => "待确认"
            };
            sb.Append($"- [id={item.Id}] [{kind} · {folder}] {v.DisplayTitle ?? v.Title}");
            if (!string.IsNullOrWhiteSpace(v.Course)) sb.Append($" | 课程：{v.Course}");
            if (v.Date is { } d) sb.Append($" | 日期：{d:yyyy-MM-dd}");
            if (v.Time is { } t) sb.Append($" {AcademicClockTime.Format(t)}");
            if (v.EndTime is { } et) sb.Append($"–{AcademicClockTime.Format(et)}");
            if (!string.IsNullOrWhiteSpace(v.Location)) sb.Append($" | 地点：{v.Location}");
            if (!string.IsNullOrWhiteSpace(v.Details)) sb.Append($" | 说明：{v.Details}");
            if (!string.IsNullOrWhiteSpace(v.Evidence)) sb.Append($" | 原文：{AcademicProcessingLedgerBuilder.Truncate(v.Evidence, 220)}");
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd();
    }

    private static string? BuildContextSummary(IReadOnlyList<AcademicChatContextTurn>? recentTurns, IReadOnlyList<AcademicItem> mentionedItems)
    {
        var turns = (recentTurns ?? [])
            .Where(t => !string.IsNullOrWhiteSpace(t.Content))
            .TakeLast(MaximumContextTurns * 2)
            .ToArray();
        if (turns.Length == 0 && mentionedItems.Count == 0) return null;
        var sb = new StringBuilder();
        if (mentionedItems.Count > 0)
            sb.AppendLine("@ 提及：" + string.Join("、", mentionedItems.Select(i => $"「{i.Value.DisplayTitle ?? i.Value.Title}」")));
        foreach (var turn in turns)
        {
            var stamp = turn.AtUtc is { } at ? $"[{at.ToOffset(BeijingOffset):MM-dd HH:mm}] " : "";
            var speaker = string.Equals(turn.Role, "assistant", StringComparison.OrdinalIgnoreCase) ? "助手" : "用户";
            var body = turn.Content.Trim();
            if (body.Length > MaximumContextTurnChars)
                body = $"{body[..MaximumContextTurnChars]}…（原文 {body.Length} 字）";
            sb.AppendLine($"{stamp}{speaker}：{body}");
        }
        return AcademicProcessingLedgerBuilder.TruncateRawOutput(sb.ToString(), AcademicProcessingLedgerBuilder.MaximumContextSummaryLength);
    }

    private static string BuildQuestion(DateTimeOffset nowLocal, char weekday, string userInput,
        IReadOnlyList<AcademicItem> mentionedItems, IReadOnlyList<AcademicChatContextTurn>? recentTurns)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"当前提交时间（北京时间）：{nowLocal:yyyy-MM-dd} 周{weekday} {nowLocal:HH:mm}。");
        sb.AppendLine("任务：把用户在对话框里发来的外部信息（微信文字、网页摘录、截图/附件或口头备忘）整理为结构化的学业事项预览卡片，供用户人工确认后入账。");
        sb.AppendLine("规则（严格遵守）：");
        sb.AppendLine("1. 先做双向损失审计与备忘录测试，再判类（不靠关键词硬判类）：");
        sb.AppendLine("   - task：需要用户办理、提交、报名、填写或打卡的待办。");
        sb.AppendLine("   - event：需要用户到场或参加的课程、考试、讲座、会议、答疑等安排。");
        sb.AppendLine("   - notice：无需待办动作或到场、但用户可能想回头查的确定事实或有用资料入口（如换教室、调课、出分/公示、系统维护、政策说明、转发的课件/链接/影音——把链接或入口收进 details）。结构红线：notice 不得含截止时间（时间不得写 24:00），有明确截止的应判为 task。");
        sb.AppendLine("2. 日期用 yyyy-MM-dd，时间用 HH:mm（仅 task 截止可用 24:00），未知字段一律填 null，绝不臆造日期或地点。用户亲口输入的相对日期（「明天/下周」）以当前提交时间为锚；若文本是转发旧通知且自带日期锚，按原文锚点算。");
        sb.AppendLine("截图或转发资料没有可靠日期时，date 留空。只要活动的具体钟点明确，time 仍填写，并在 evidence 保留原来的星期和钟点表述。");
        sb.AppendLine("3. 如果用户通过 @ 提及了已有事项或结合最近对话指代了该事项，并给出了改期、换地点或补充要求，action 填 \"update\"、target_item_id 填对应的已有事项 id，并在 change_summary 用简洁中文写明修改前后对比；否则 action 填 \"create\"、target_item_id 填 null。");
        sb.AppendLine("4. evidence 尽量逐字摘自用户本轮输入或图片可见原话。卡片字段只写可读内容，不带内部引用编号。下方的「提交前最近对话上下文」仅用于消解指代（「那个/它」），不是待录入的新原文。");
        sb.AppendLine("5. 仅返回一个合法 JSON 对象，不要输出 Markdown 代码块之外的多余解释，格式如下：");
        sb.AppendLine("{\"reply\":\"一句简明中文摘要\",\"proposals\":[{\"action\":\"create\",\"target_item_id\":null,\"kind\":\"task|event|notice\",\"title\":\"标题\",\"course\":null,\"date\":null,\"time\":null,\"end_time\":null,\"location\":null,\"details\":\"补充要点（含链接/入口）\",\"evidence\":\"逐字关键原话\",\"change_summary\":null}]}");
        var turns = (recentTurns ?? [])
            .Where(t => !string.IsNullOrWhiteSpace(t.Content))
            .TakeLast(MaximumContextTurns * 2)
            .ToArray();
        if (turns.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine("[提交前的最近对话上下文（仅用于消解指代，不是待录入原文）]");
            foreach (var turn in turns)
            {
                var speaker = string.Equals(turn.Role, "assistant", StringComparison.OrdinalIgnoreCase) ? "助手" : "用户";
                var body = turn.Content.Trim();
                if (body.Length > MaximumContextTurnChars)
                    body = $"{body[..MaximumContextTurnChars]}…（原文 {body.Length} 字）";
                sb.AppendLine($"- {speaker}：{body}");
            }
        }
        if (mentionedItems.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(BuildMentionContextBlock(mentionedItems));
        }
        if (!string.IsNullOrWhiteSpace(userInput))
        {
            sb.AppendLine();
            sb.AppendLine("本轮用户输入原文：");
            sb.AppendLine(userInput.Trim());
        }
        return sb.ToString();
    }

    private static string? ExtractJsonObject(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.StartsWith('{') && trimmed.EndsWith('}')) return trimmed;
        var fenced = JsonFence.Match(trimmed);
        if (fenced.Success)
        {
            var inner = fenced.Groups[1].Value.Trim();
            if (inner.StartsWith('{') && inner.EndsWith('}')) return inner;
        }
        var first = trimmed.IndexOf('{');
        var last = trimmed.LastIndexOf('}');
        return first >= 0 && last > first ? trimmed[first..(last + 1)] : null;
    }

    private static DateOnly? ParseDate(string? value) =>
        !string.IsNullOrWhiteSpace(value) && DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    private static TimeOnly? ParseTime(string? value, bool allowEndOfDay)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        if (allowEndOfDay && text == AcademicClockTime.EndOfDayText) return AcademicClockTime.EndOfDay;
        return TimeOnly.TryParseExact(text, ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time : null;
    }

    private static string CleanLine(string? value, int limit) =>
        CleanOptional(value, limit) ?? string.Empty;

    private static string? CleanOptional(string? value, int limit) =>
        AcademicProcessingLedgerBuilder.CleanSingleLine(WithoutCitationMarkers(value), limit);

    private static string? WithoutCitationMarkers(string? value) =>
        value is null ? null : CitationMarker.Replace(value, string.Empty);

    private static string? CleanMultiline(string? value, int limit)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim().Replace("\0", "");
        return trimmed.Length <= limit ? trimmed : trimmed[..(limit - 1)] + "…";
    }

    private static string BuildFallbackChangeSummary(AcademicItem target, DateOnly? date, TimeOnly? time,
        TimeOnly? endTime, string? location, string? details)
    {
        var changes = new List<string>();
        if (date is not null && date != target.Value.Date)
            changes.Add($"日期：{target.Value.Date?.ToString("yyyy-MM-dd") ?? "未定"} → {date:yyyy-MM-dd}");
        if (time is not null && time != target.Value.Time)
            changes.Add($"时间：{AcademicClockTime.Format(target.Value.Time) ?? "未定"} → {AcademicClockTime.Format(time)}");
        if (endTime is not null && endTime != target.Value.EndTime)
            changes.Add($"结束：{AcademicClockTime.Format(target.Value.EndTime) ?? "未定"} → {AcademicClockTime.Format(endTime)}");
        if (!string.IsNullOrWhiteSpace(location) && location != target.Value.Location)
            changes.Add($"地点：{target.Value.Location ?? "未注明"} → {location}");
        if (!string.IsNullOrWhiteSpace(details) && details != target.Value.Details)
            changes.Add("补充了新的详情说明");
        return changes.Count == 0 ? "核对并更新事项内容" : string.Join("；", changes);
    }

    private sealed class ParsedEnvelope
    {
        public string? Reply { get; init; }
        public ParsedProposal[]? Proposals { get; init; }
    }

    private sealed class ParsedProposal
    {
        public string? Action { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("target_item_id")]
        public string? TargetItemId { get; init; }
        public string? Kind { get; init; }
        public string? Title { get; init; }
        public string? Course { get; init; }
        public string? Date { get; init; }
        public string? Time { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("end_time")]
        public string? EndTime { get; init; }
        public string? Location { get; init; }
        public string? Details { get; init; }
        public string? Evidence { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("change_summary")]
        public string? ChangeSummary { get; init; }
    }
}
