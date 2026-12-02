using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Search.Authorization;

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
    string? ChangeSummary,
    AcademicItemDisposition? TargetDisposition = null,
    bool PlaceOnCalendar = false,
    DateOnly? CalendarDate = null,
    TimeOnly? CalendarTime = null)
{
    public bool UserSpecifiedTime { get; init; }
    public bool UserSpecifiedCalendarTime { get; init; }
}

public sealed record AcademicChatContextTurn(string Role, string Content, DateTimeOffset? AtUtc = null);

internal sealed record MentionedSourceDetail(
    string MessageId,
    string GroupId,
    string GroupName,
    string? SenderName,
    DateTimeOffset SentAtUtc,
    string FullText,
    IReadOnlyList<AiSourceResource> Resources);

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
    private const int MaximumContextTurnChars = 12_000;
    private const int MaximumTotalContextChars = 24_000;
    internal const int MaximumProposalsPerReply = 64;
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
        IReadOnlyList<AcademicChatContextTurn>? recentTurns = null,
        IReadOnlyDictionary<string, MentionedSourceDetail>? mentionedSourceDetails = null,
        QueryScope? sourceScope = null, Func<AiRequest, CancellationToken, Task<AiCompletion>>? send = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        var nowLocal = DateTimeOffset.UtcNow.ToOffset(BeijingOffset);
        var weekday = "日一二三四五六"[(int)nowLocal.DayOfWeek];
        var contextSummary = BuildContextSummary(recentTurns, mentionedItems);
        var prompt = BuildQuestion(nowLocal, weekday, userInput, mentionedItems, recentTurns, mentionedSourceDetails, sourceScope);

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
        var effectiveClient = send is null && client is CodexCliAiClient codex && attachedImages.Count > 0
            ? codex.WithImages(attachedImages)
            : client;

        var request = new AiRequest(modelId, prompt, evidence)
        {
            ReasoningEffort = reasoningEffort,
            WorkspaceMemory = workspaceMemory,
            MaximumOutputTokens = AiQuestionBudgetSettings.DefaultMaximumOutputTokens
        };

        var completion = await (send is null ? effectiveClient.CompleteAsync(request, cancellationToken) :
            send(request, cancellationToken)).ConfigureAwait(false);
        if (completion.Status != AiCompletionStatus.Completed || string.IsNullOrWhiteSpace(completion.Answer))
            throw new LocalAiException("incomplete", "模型未能完成事项整理，请重试。");

        return ParseModelReply(completion.Answer, userInput, mentionedItems, DateOnly.FromDateTime(nowLocal.DateTime)) with
        {
            RawModelOutput = AcademicProcessingLedgerBuilder.TruncateRawOutput(completion.Answer),
            ContextSummary = contextSummary,
            TokenUsage = completion.Usage
        };
    }

    internal static AcademicChatImportResult ParseModelReply(string rawAnswer, string userInput,
        IReadOnlyList<AcademicItem> mentionedItems, DateOnly? referenceDate = null)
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
        var rawProposals = (envelope.Proposals ?? [])
            .Where(raw => raw is not null && !string.IsNullOrWhiteSpace(raw.Title))
            .ToArray();
        var omittedCount = Math.Max(0, rawProposals.Length - MaximumProposalsPerReply);
        var proposals = new List<AcademicChatImportProposal>();
        foreach (var raw in rawProposals.Take(MaximumProposalsPerReply))
        {
            var action = string.Equals(raw!.Action?.Trim(), "update", StringComparison.OrdinalIgnoreCase)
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
            var cleanEvidence = CleanMultiline(WithoutCitationMarkers(raw.Evidence), 2400);
            if (date is null && referenceDate is { } anchorDate)
                date = TryResolveRelativeDate(cleanEvidence, envelope.Reply, userInput, anchorDate);
            var time = ParseTime(raw.Time, allowEndOfDay: kind == AcademicItemKind.Task);
            if (time is null && ParseTime(raw.EndTime, allowEndOfDay: false) is not null &&
                target?.Value is { Date: { } savedDate, Time: { } savedStart } && (date is null || date == savedDate))
                time = savedStart;
            if (date is null && time is null && cleanEvidence is { } quote)
                time = AcademicNoticeExtractor.ReadSingleQuotedClock(quote, allowEndOfDay: kind == AcademicItemKind.Task);
            else if (date is not null && time is null && cleanEvidence is { } datedQuote)
                time = AcademicNoticeExtractor.ReadSingleQuotedClock(datedQuote, allowEndOfDay: kind == AcademicItemKind.Task);
            var endTime = time is null || time == AcademicClockTime.EndOfDay ? null : ParseTime(raw.EndTime, allowEndOfDay: false);
            if (endTime <= time) endTime = null;

            var targetDisposition = ParseDisposition(raw.Disposition);
            var calendarDate = ParseDate(raw.CalendarDate);
            var calendarTime = ParseTime(raw.CalendarTime, allowEndOfDay: false);
            var placeOnCalendar = raw.PlaceOnCalendar == true || calendarDate is not null || calendarTime is not null;
            if (!placeOnCalendar && MountCalendarIntentPattern.IsMatch(userInput))
                placeOnCalendar = true;
            if (placeOnCalendar)
            {
                targetDisposition = AcademicItemDisposition.Held;
                calendarDate ??= date ?? (referenceDate is { } mountAnchor
                    ? TryResolveRelativeDate(userInput, cleanEvidence, envelope.Reply, mountAnchor) : null) ?? target?.Value.Date;
                calendarTime ??= time is { } t && t != AcademicClockTime.EndOfDay ? t : null;
                if (date is null && calendarDate is not null)
                {
                    date = calendarDate;
                    time ??= calendarTime;
                }
            }
            else if (targetDisposition is null && HoldIntentPattern.IsMatch(userInput))
            {
                targetDisposition = AcademicItemDisposition.Held;
            }

            var title = CleanLine(raw.Title, 200);
            if (title.Length == 0) continue;
            var course = CleanOptional(raw.Course, 150);
            var location = CleanOptional(raw.Location, 200);
            var details = CleanMultiline(WithoutCitationMarkers(raw.Details), 1600);
            var evidence = CleanMultiline(WithoutCitationMarkers(raw.Evidence), 2400) ?? CleanMultiline(userInput, 1200) ?? title;
            var changeSummary = action == AcademicChatProposalAction.Update
                ? CleanMultiline(WithoutCitationMarkers(raw.ChangeSummary), 600)
                  ?? BuildFallbackChangeSummary(target!, title, date, time, endTime, location, details, targetDisposition, placeOnCalendar, calendarDate, calendarTime)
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
                changeSummary,
                targetDisposition,
                placeOnCalendar,
                calendarDate,
                calendarTime)
            {
                UserSpecifiedTime = (date is not null || time is not null || endTime is not null) && InUserInput(raw.UserTimeQuote),
                UserSpecifiedCalendarTime = placeOnCalendar && InUserInput(raw.UserCalendarTimeQuote)
            });
        }

        var cleanReply = CleanMultiline(WithoutCitationMarkers(envelope.Reply), 4000);
        var reply = string.IsNullOrWhiteSpace(cleanReply)
            ? proposals.Count == 0
                ? "这段内容里没有识别出明确的学业事项或通知。"
                : $"已从你提供的材料中整理出 {proposals.Count} 条建议卡片，请核对后点击确认入账（未确认前不会改动你的日程）。"
            : cleanReply;
        if (omittedCount > 0)
            reply += $"\n（本次共识别出 {rawProposals.Length} 条建议，单次最多展示前 {MaximumProposalsPerReply} 条，其余 {omittedCount} 条请分段继续导入。）";

        return new AcademicChatImportResult(reply, proposals);

        bool InUserInput(string? quote) => !string.IsNullOrWhiteSpace(quote) && userInput.Contains(quote.Trim(), StringComparison.Ordinal);
    }

    internal static string BuildMentionContextBlock(IReadOnlyList<AcademicItem> mentionedItems,
        IReadOnlyDictionary<string, MentionedSourceDetail>? sourceDetails = null, QueryScope? sourceScope = null)
    {
        if (mentionedItems.Count == 0) return string.Empty;
        var sb = new StringBuilder();
        sb.AppendLine("用户本轮用 @ 选中的本机卡片如下。卡面记录可供回答或修改，群消息依据仅限本轮所选会话和时间内提供的来源。");
        bool InScope(AcademicSource source) => sourceScope?.Contains(source.GroupId, source.SentAtUtc) == true;
        foreach (var item in mentionedItems)
        {
            var v = item.Value;
            var sourceEvidence = CandidateEvidence(v).ToArray();
            var currentSourcesInScope = item.Sources.All(InScope) && sourceEvidence.All(e => InScope(e.Source));
            var historyInScope = (item.PreviousValues ?? []).All(rev =>
                (rev.Source is null || InScope(rev.Source)) &&
                CandidateEvidence(rev.Value).All(e => InScope(e.Source)) &&
                (rev.FollowUp is not { } change || InScope(change.Current.Source) &&
                    (change.Previous is null || InScope(change.Previous.Source))));
            var allSourcesInScope = currentSourcesInScope && historyInScope &&
                (item.UserConfirmedScheduleSource is null || InScope(item.UserConfirmedScheduleSource));
            var kind = v.Kind switch { AcademicItemKind.Task => "待办", AcademicItemKind.Notice => "通知", _ => "日程" };
            var disposition = item.GetDisposition();
            var calendarItem = item.GetCalendarItem();
            var folder = disposition switch
            {
                AcademicItemDisposition.Held => calendarItem is not null ? "挂起 · 已排入周历" : "挂起",
                AcademicItemDisposition.Read => "已读",
                AcademicItemDisposition.Unrelated => "与我无关",
                _ => "待确认"
            };
            var statusTags = new List<string> { kind, folder };
            if (item.IsCompleted) statusTags.Add("已完成");
            if (item.Status == AcademicItemStatus.Review || v.NeedsReview) statusTags.Add("待核对");
            if (item.Status == AcademicItemStatus.Cancelled) statusTags.Add("已取消");
            if (item.Status == AcademicItemStatus.Dismissed) statusTags.Add("已关闭");
            if (item.Participation == AcademicParticipationDecision.Participating) statusTags.Add("已确认参加");
            else if (item.Participation == AcademicParticipationDecision.Declined) statusTags.Add("已选择不参加");

            var title = v.DisplayTitle ?? v.Title;
            sb.Append($"- [id={item.Id}] [{string.Join(" · ", statusTags)}] {title}");
            if (!string.IsNullOrWhiteSpace(v.DisplayTitle) && !string.Equals(v.DisplayTitle, v.Title, StringComparison.Ordinal))
                sb.Append($"（原标题：{v.Title}）");
            if (!string.IsNullOrWhiteSpace(v.Course)) sb.Append($" | 课程：{v.Course}");
            if (currentSourcesInScope && !string.IsNullOrWhiteSpace(v.GroupCourse) && !string.Equals(v.GroupCourse, v.Course, StringComparison.Ordinal))
                sb.Append($" | 群所属课程：{v.GroupCourse}");
            if (!string.IsNullOrWhiteSpace(v.Audience)) sb.Append($" | 面向人群：{v.Audience}");
            if (v.DateRole is { } dateRole && dateRole != AcademicDateRole.Unspecified)
            {
                var roleLabel = dateRole switch
                {
                    AcademicDateRole.Deadline => "截止",
                    AcademicDateRole.Start => "开始",
                    AcademicDateRole.ExamStartCutoff => "考试开始截止",
                    AcademicDateRole.PublishedDeadlinePending => "截止时间待公布",
                    _ => null
                };
                if (roleLabel is not null) sb.Append($" | 时间类型：{roleLabel}");
            }
            if (v.Date is { } d)
            {
                sb.Append($" | 日期：{d:yyyy-MM-dd} 周{"日一二三四五六"[(int)d.DayOfWeek]}");
                if (v.Time is { } t) sb.Append($" {AcademicClockTime.Format(t)}");
                if (v.EndTime is { } et) sb.Append($"–{AcademicClockTime.Format(et)}");
            }
            else if (v.UndatedTime is { } ut)
            {
                sb.Append($" | 未定日期时刻：{AcademicClockTime.Format(ut)}");
            }
            if (v.DateOptions is { IsDefaultOrEmpty: false } dateOptions)
                sb.Append(" | 备选日期：" + string.Join("、", dateOptions.Select(opt => $"{opt:yyyy-MM-dd}")));
            if (currentSourcesInScope && !string.IsNullOrWhiteSpace(v.ScheduleWording)) sb.Append($" | 时间表述：{v.ScheduleWording}");
            if (v.UnrepresentableRange is { EndsAtUtc: { } rangeEnd })
                sb.Append($" | 跨日时段截止：{rangeEnd.ToOffset(BeijingOffset):yyyy-MM-dd HH:mm}");
            if (calendarItem is not null &&
                (calendarItem.Value.Date != v.Date || calendarItem.Value.Time != v.Time) &&
                calendarItem.Value.Date is { } calDate)
            {
                sb.Append($" | 周历排入：{calDate:yyyy-MM-dd}");
                if (calendarItem.Value.Time is { } calTime) sb.Append($" {AcademicClockTime.Format(calTime)}");
            }
            if (!string.IsNullOrWhiteSpace(v.Location)) sb.Append($" | 地点：{v.Location}");
            if (!string.IsNullOrWhiteSpace(v.Details)) sb.Append($" | 说明：{v.Details}");
            sb.AppendLine();

            // Provenance: QQ source groups / senders / timestamps / archived full messages, or manual / timetable origin.
            var includedFullTexts = new List<string>();
            if (item.Sources.Count > 0)
            {
                var orderedSources = item.Sources.Where(InScope)
                    .DistinctBy(source => (source.GroupId, source.MessageId, source.SentAtUtc))
                    .OrderBy(source => source.IsCommunity)
                    .ThenBy(source => source.SentAtUtc)
                    .ToArray();
                foreach (var source in orderedSources)
                {
                    var groupKind = source.IsCommunity ? "其他群聊" : "官方通知群";
                    var sentLocal = source.SentAtUtc.ToOffset(BeijingOffset);
                    MentionedSourceDetail? detail = null;
                    sourceDetails?.TryGetValue(source.MessageId, out detail);
                    if (detail is not null && (detail.MessageId != source.MessageId ||
                        detail.GroupId != source.GroupId || detail.SentAtUtc != source.SentAtUtc)) detail = null;
                    var senderPart = !string.IsNullOrWhiteSpace(detail?.SenderName) ? $"，发信人：{detail.SenderName}" : "";
                    sb.Append($"  · 来源群聊：「{source.GroupName}」（{groupKind}，群号：{source.GroupId}，发送时间：{sentLocal:yyyy-MM-dd HH:mm}{senderPart}）");
                    if (detail is not null && !string.IsNullOrWhiteSpace(detail.FullText))
                    {
                        var text = detail.FullText.Trim();
                        includedFullTexts.Add(text);
                        if (text.Length > 2400) text = text[..2400] + $"…（原消息共 {text.Length} 字）";
                        sb.Append($" | 原消息全文：{text}");
                    }
                    if (detail is { Resources.Count: > 0 })
                    {
                        var resLabels = detail.Resources.Take(16).Select(r =>
                            string.IsNullOrWhiteSpace(r.Url) ? $"{r.Kind}:{r.Title}" : $"{r.Title}({r.Url})");
                        sb.Append(" | 原消息链接/附件：" + string.Join("；", resLabels));
                    }
                    sb.AppendLine();
                }
            }
            else if (item.Timetable is { } tt)
            {
                var ttMeta = new List<string> { tt.TermName };
                if (!string.IsNullOrWhiteSpace(tt.Occurrence.Teacher)) ttMeta.Add($"教师：{tt.Occurrence.Teacher}");
                if (!string.IsNullOrWhiteSpace(tt.Occurrence.CourseCode)) ttMeta.Add($"课程号：{tt.Occurrence.CourseCode}");
                if (tt.Occurrence.TeachingWeek is { } week) ttMeta.Add($"第 {week} 周");
                if (tt.Occurrence.StartPeriod is { } sp && tt.Occurrence.EndPeriod is { } ep) ttMeta.Add($"第 {sp}–{ep} 节");
                sb.AppendLine($"  · 来源：教务课表导入（{string.Join("，", ttMeta)}；非 QQ 群聊消息）");
            }
            else if (item.IsManual)
            {
                var originLabel = item.IsChatImported ? "对话随手录入" : "用户手动录入";
                sb.AppendLine($"  · 来源：{originLabel}（非 QQ 群聊消息，无对应 QQ 群聊）");
            }

            // This legacy quote has no per-message ownership. A mixed-source card cannot authorize it.
            if (allSourcesInScope && (item.Sources.Count > 0 || item.IsManual || item.Timetable is not null)
                && !string.IsNullOrWhiteSpace(v.Evidence))
            {
                var trimmedEvidence = v.Evidence.Trim();
                if (!includedFullTexts.Any(full => string.Equals(full, trimmedEvidence, StringComparison.Ordinal)))
                    sb.AppendLine($"  · 事项原文引文：{trimmedEvidence}");
            }

            // Linked materials across evidences & proposals.
            var linkedMaterials = CandidateEvidence(v, item.PendingScheduleProposals)
                .Where(e => InScope(e.Source)).Select(e => e.LinkedMaterial)
                .OfType<AcademicLinkedScheduleMaterial>().Where(m => !string.IsNullOrWhiteSpace(m.Url))
                .DistinctBy(m => m.Url, StringComparer.Ordinal).ToArray();
            if (linkedMaterials.Length > 0)
            {
                sb.AppendLine("  · 关联材料：" + string.Join("；", linkedMaterials.Select(m =>
                    m.Origin == AcademicMaterialOrigin.Web && !AcademicLinkedScheduleMaterial.IsQqMediaKey(m.Url)
                        ? $"{m.Title}（{m.Url}）"
                        : $"{m.Title}（{(m.Origin == AcademicMaterialOrigin.QqImage ? "QQ图片" : m.Origin == AcademicMaterialOrigin.QqFile ? "QQ文件" : "材料")}）")));
            }

            // Registration & sessions.
            if (v.Registration is { } reg)
            {
                var sessions = item.GetRegistrationSessions();
                sb.Append($"  · 活动报名：{reg.ActivityTitle}");
                if (sessions.Count > 0)
                {
                    sb.AppendLine($"（共 {sessions.Count} 个场次）");
                    for (var i = 0; i < sessions.Count; i++)
                    {
                        var s = sessions[i];
                        var selectedTag = item.IsRegistrationSessionSelected(s) ? "已选入周历" : "未选";
                        var slotTime = s.Time is { } st
                            ? AcademicClockTime.Format(st) + (s.EndTime is { } se ? $"–{AcademicClockTime.Format(se)}" : "")
                            : InScope(s.Evidence.Source) ? s.ScheduleWording ?? "时间未明" : "时间未明";
                        var loc = string.IsNullOrWhiteSpace(s.Location) ? "" : $" @ {s.Location}";
                        var sourceLabel = InScope(s.Evidence.Source) ? $"（来源群聊：「{s.Evidence.Source.GroupName}」）" : "";
                        sb.AppendLine($"    - 场次 {i + 1} [{selectedTag}]：{s.Title ?? reg.ActivityTitle} | {s.Date:yyyy-MM-dd} {slotTime}{loc}{sourceLabel}");
                    }
                }
                else
                {
                    sb.AppendLine();
                }
            }

            // Review reason & pending conflicting proposals.
            if (allSourcesInScope && !string.IsNullOrWhiteSpace(v.ReviewReason))
                sb.AppendLine($"  · 待核对原因：{v.ReviewReason}");
            if (item.UserConfirmedScheduleSource is { } confirmedSrc && InScope(confirmedSrc))
                sb.AppendLine($"  · 用户已核定来源：「{confirmedSrc.GroupName}」（{confirmedSrc.SentAtUtc.ToOffset(BeijingOffset):yyyy-MM-dd HH:mm}）");
            var pendingProposals = item.PendingScheduleProposals;
            if (pendingProposals.Count > 0)
            {
                foreach (var proposal in pendingProposals.Where(p => InScope(p.Evidence.Source) &&
                    (p.LocationEvidence is null || InScope(p.LocationEvidence.Source))).Take(8))
                {
                    var pDate = proposal.Date is { } pd ? pd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "未定日期";
                    var pTime = proposal.Time is { } pt
                        ? AcademicClockTime.Format(pt) + (proposal.EndTime is { } pe ? $"–{AcademicClockTime.Format(pe)}" : "")
                        : "";
                    var pLoc = string.IsNullOrWhiteSpace(proposal.Location) ? "" : $" | 地点：{proposal.Location}";
                    var reason = allSourcesInScope ? $"原因：{proposal.Reason}；" : "";
                    sb.AppendLine($"  · 待核对冲突建议：{proposal.Title} | {pDate} {pTime}{pLoc}（{reason}来源群聊：「{proposal.Evidence.Source.GroupName}」；引文：{proposal.Evidence.Quote}）");
                }
            }

            // Revision history.
            if (allSourcesInScope && item.PreviousValues is { Count: > 0 } revisions)
            {
                foreach (var rev in revisions.TakeLast(5))
                {
                    var old = rev.Value;
                    var oldTitle = old.DisplayTitle ?? old.Title;
                    var oldWhen = old.Date is { } od
                        ? od.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + (old.Time is { } ot ? " " + AcademicClockTime.Format(ot) : "")
                        : "未定日期";
                    var oldLoc = string.IsNullOrWhiteSpace(old.Location) ? "" : $" @ {old.Location}";
                    var revSrc = rev.Source is { } rs ? $"，触发来源群聊：「{rs.GroupName}」" : "";
                    var followUp = !string.IsNullOrWhiteSpace(rev.FollowUp?.Summary) ? $"（{rev.FollowUp.Summary}）" : "";
                    sb.AppendLine($"  · 历史记录[{rev.ChangedAtUtc.ToOffset(BeijingOffset):yyyy-MM-dd HH:mm}]：此前为「{oldTitle}」{oldWhen}{oldLoc}{revSrc}{followUp}");
                }
            }
            if (!allSourcesInScope)
                sb.AppendLine("  · 部分来源在本轮范围外。如需核对原文，请用户手动勾选来源会话及相应时段。");
        }
        return sb.ToString().Replace("\0", string.Empty, StringComparison.Ordinal).TrimEnd();
    }

    private static IEnumerable<AcademicScheduleEvidence> CandidateEvidence(AcademicCandidate value,
        IEnumerable<AcademicScheduleProposal>? proposals = null)
    {
        if (value.ScheduleEvidence is { } schedule) yield return schedule;
        if (value.LocationEvidence is { } location) yield return location;
        if (value.SubjectEvidence is { } subject) yield return subject;
        foreach (var session in value.Registration?.GetSessions() ?? [])
        {
            yield return session.Evidence;
            if (session.LocationEvidence is { } sessionLocation) yield return sessionLocation;
        }
        foreach (var proposal in proposals ?? value.ScheduleProposals ?? [])
        {
            yield return proposal.Evidence;
            if (proposal.LocationEvidence is { } proposalLocation) yield return proposalLocation;
        }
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
        IReadOnlyList<AcademicItem> mentionedItems, IReadOnlyList<AcademicChatContextTurn>? recentTurns,
        IReadOnlyDictionary<string, MentionedSourceDetail>? mentionedSourceDetails, QueryScope? sourceScope)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"当前提交时间（北京时间）：{nowLocal:yyyy-MM-dd} 周{weekday} {nowLocal:HH:mm}。");
        sb.AppendLine(BuildUpcomingCalendarReference(DateOnly.FromDateTime(nowLocal.DateTime)));
        sb.AppendLine("任务：把用户在对话框里发来的外部信息（微信文字、网页摘录、截图/附件或口头备忘）整理为结构化的学业事项预览卡片，供用户人工确认后入账。");
        sb.AppendLine("规则（严格遵守）：");
        sb.AppendLine("1. 先做双向损失审计与备忘录测试，再判类（不靠关键词硬判类）：");
        sb.AppendLine("   - task：需要用户办理、提交、报名、填写或打卡的待办。");
        sb.AppendLine("   - event：需要用户到场或参加的课程、考试、讲座、会议、答疑等安排。");
        sb.AppendLine("   - notice：无需待办动作或到场、但用户可能想回头查的确定事实或有用资料入口（如换教室、调课、出分/公示、系统维护、政策说明、转发的课件/链接/影音——把链接或入口收进 details）。结构红线：notice 不得含截止时间（时间不得写 24:00），有明确截止的应判为 task。");
        sb.AppendLine("2. 日期用 yyyy-MM-dd，时间用 HH:mm（仅 task 截止可用 24:00），未知字段一律填 null，绝不臆造日期或地点。");
        sb.AppendLine("   相对日期（「今天/明天/后天/本周六/周六/下周一」等）换算：若原文或截图自带明确的日历日期锚点（如「2026年11月10日」「11月10日」），按原文锚点换算；否则（包括刚截取的聊天截图、仅有「昨天/今天/星期X」聊天头或无日期锚点的材料）一律以当前提交时间（上方对照表）为锚点算出确切 yyyy-MM-dd，不要留空。只有完全没提日期/星期，或明确写了「待定/暂定/未定/另行通知」时，date 才填 null（此时若钟点明确，time 仍填写）。");
        sb.AppendLine("3. 一切以用户本轮指令为准（最高权威）：用户直接要求修改标题、编号、内容、时间、地点、状态或排期（例如把 Session 2.3 改成 Session 2.2、挂载到周日下午一点）时，用户的口头/文字指令就是最终权威事实，必须严格照办，绝不质疑用户与原通知是否一致，绝不在 reply、details 或 change_summary 中输出「未核实引用」「现有检索证据不足」「无法确定具体要求是否相同」等质疑或免责话术。");
        sb.AppendLine("   - 如果用户通过 @ 提及了已有事项或结合最近对话指代了该事项，action 填 \"update\"、target_item_id 填对应的已有事项 id，并在 change_summary 用简洁中文写明修改前后对比；否则 action 填 \"create\"、target_item_id 填 null。");
        sb.AppendLine("   - 修改已有事项时，title 与 details 请输出完整更新后的内容（同步替换被改动的编号/字样，保留用户未要求改动的原有说明，不留旧的矛盾字样；若用户未要求改 details 且原说明中无须同步替换的旧字样，details 可填 null 以保留原说明）。");
        sb.AppendLine("4. 支持挂载到周历与状态移动：若用户要求把事项「挂载到/挂到/排到/排入周历/加入周历/安排到某个时间」，将 \"disposition\" 设为 \"held\"、\"place_on_calendar\" 设为 true，并按上方近几日对照表填好确切 \"calendar_date\"（yyyy-MM-dd）与 \"calendar_time\"（HH:mm，如周日下午一点 → 13:00）；若原事项没有日期或用户是在改期，也同步填到 date/time；若原事项已有不同截止日期且用户仅要把执行时段挂载到周历，保留原截止 date/time 并把周历挂载槽位填在 calendar_date/calendar_time。若用户仅要求「挂起/移到待确认/标记已读/移到与我无关」，填对应 \"disposition\"（held|pending|read|unrelated），不需要变动时填 null。");
        sb.AppendLine("5. evidence 尽量逐字摘自用户本轮输入、图片可见原话或前几轮对话上下文中对应的原文要点。卡片字段只写可读内容，不带内部引用编号。下方的「提交前的最近对话上下文」始终对本轮有效：当用户要求把上一轮总结或回答中提到的某项活动/待办/通知加入日程或周历时，直接从中提取完整标题、日期、时间、地点、链接与说明生成预览卡片，不要拒录或遗漏。");
        sb.AppendLine("若本轮用户本人指定事项的日期或时段，把其设置时间的原话填入 user_time_quote。若用户本人指定独立的周历日期或时段，把相应原话填入 user_calendar_time_quote。沿用旧值、转述群通知、从材料提取或仅要求挂入周历时，对应字段填 null。");
        sb.AppendLine("6. 仅返回一个合法 JSON 对象，不要输出 Markdown 代码块之外的多余解释，格式如下：");
        sb.AppendLine("{\"reply\":\"一句简明中文摘要\",\"proposals\":[{\"action\":\"create|update\",\"target_item_id\":null,\"kind\":\"task|event|notice\",\"title\":\"标题\",\"course\":null,\"date\":null,\"time\":null,\"end_time\":null,\"location\":null,\"details\":\"补充要点（含链接/入口）\",\"evidence\":\"逐字关键原话\",\"change_summary\":null,\"disposition\":null,\"place_on_calendar\":false,\"calendar_date\":null,\"calendar_time\":null}]}");
        var turns = SelectContextTurns(recentTurns);
        if (turns.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("[提交前的最近对话上下文（本对话内始终有效；可用于消解指代，也可直接从中提取用户指定加入日程的事项）]");
            foreach (var turn in turns)
            {
                var speaker = string.Equals(turn.Role, "assistant", StringComparison.OrdinalIgnoreCase) ? "助手" : "用户";
                sb.AppendLine($"- {speaker}：{turn.Content}");
            }
        }
        if (mentionedItems.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(BuildMentionContextBlock(mentionedItems, mentionedSourceDetails, sourceScope));
        }
        if (!string.IsNullOrWhiteSpace(userInput))
        {
            sb.AppendLine();
            sb.AppendLine("本轮用户输入原文：");
            sb.AppendLine(userInput.Trim());
        }
        return sb.ToString();
    }

    internal static IReadOnlyList<AcademicChatContextTurn> SelectContextTurns(IReadOnlyList<AcademicChatContextTurn>? recentTurns)
    {
        var candidates = (recentTurns ?? [])
            .Where(t => !string.IsNullOrWhiteSpace(t.Content))
            .TakeLast(MaximumContextTurns * 2)
            .ToArray();
        if (candidates.Length == 0) return [];
        var selected = new List<AcademicChatContextTurn>(candidates.Length);
        var used = 0;
        // Prioritize the newest turns so the immediately preceding summary/Q&A is never truncated at 500 chars.
        for (var i = candidates.Length - 1; i >= 0; i--)
        {
            var body = candidates[i].Content.Trim();
            if (body.Length > MaximumContextTurnChars)
                body = $"{body[..MaximumContextTurnChars]}…（原文 {body.Length} 字）";
            if (selected.Count > 0 && used + body.Length > MaximumTotalContextChars) break;
            if (body.Length > MaximumTotalContextChars)
                body = $"{body[..MaximumTotalContextChars]}…（原文 {candidates[i].Content.Trim().Length} 字）";
            selected.Add(candidates[i] with { Content = body });
            used += body.Length;
        }
        selected.Reverse();
        return selected;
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

    private static readonly Regex TentativeDatePattern = new(
        @"待定|暂定|未定|另行通知|时间待|日期待",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex ExplicitCalendarDatePattern = new(
        @"(?:\d{4}\s*[-/.年]\s*)?\d{1,2}\s*(?:月\s*\d{1,2}\s*[日号]?|[-/]\s*\d{1,2})",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex RelativeDayTokenPattern = new(
        @"(?<word>大后天|后天|明天|明日|今天|今日)|(?<prefix>本周|这周|下周|下星期|本星期|这星期|周|星期)(?<day>[一二三四五六日天])",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string BuildUpcomingCalendarReference(DateOnly today)
    {
        var items = new List<string>(8);
        for (var offset = 0; offset < 8; offset++)
        {
            var d = today.AddDays(offset);
            var w = "日一二三四五六"[(int)d.DayOfWeek];
            var tag = offset switch { 0 => "今天", 1 => "明天", 2 => "后天", _ => "" };
            items.Add(tag.Length > 0 ? $"{tag}={d:yyyy-MM-dd}(周{w})" : $"{d:MM-dd}(周{w})");
        }
        return "近几日日期对照：" + string.Join("，", items) + "。";
    }

    internal static DateOnly? TryResolveRelativeDate(string? evidence, string? reply, string? userInput, DateOnly anchor)
    {
        foreach (var candidate in new[] { evidence, reply, userInput })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            if (TentativeDatePattern.IsMatch(candidate)) return null;
            if (ExplicitCalendarDatePattern.IsMatch(candidate)) return null;
            var matches = RelativeDayTokenPattern.Matches(candidate);
            if (matches.Count == 0) continue;
            DateOnly? resolved = null;
            var conflict = false;
            foreach (Match match in matches)
            {
                // Skip recurring expressions like "每周六" or past references like "上周六".
                if (match.Index > 0 && candidate[match.Index - 1] is '每' or '上') continue;
                var parsed = ResolveRelativeToken(match, anchor);
                if (parsed is null) continue;
                if (resolved is { } existing && existing != parsed)
                {
                    conflict = true;
                    break;
                }
                resolved = parsed;
            }
            if (!conflict && resolved is not null) return resolved;
        }
        return null;
    }

    private static DateOnly? ResolveRelativeToken(Match match, DateOnly anchor)
    {
        var word = match.Groups["word"].Value;
        if (word.Length > 0)
        {
            return word switch
            {
                "今天" or "今日" => anchor,
                "明天" or "明日" => anchor.AddDays(1),
                "后天" => anchor.AddDays(2),
                "大后天" => anchor.AddDays(3),
                _ => null
            };
        }
        var targetIso = match.Groups["day"].Value switch
        {
            "一" => 1,
            "二" => 2,
            "三" => 3,
            "四" => 4,
            "五" => 5,
            "六" => 6,
            "日" or "天" => 7,
            _ => 0
        };
        if (targetIso == 0) return null;
        var anchorIso = anchor.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)anchor.DayOfWeek;
        var weekStart = anchor.AddDays(1 - anchorIso); // Monday of current week
        var prefix = match.Groups["prefix"].Value;
        if (prefix is "下周" or "下星期")
            return weekStart.AddDays(7 + targetIso - 1);
        if (prefix is "本周" or "这周" or "本星期" or "这星期")
            return weekStart.AddDays(targetIso - 1);
        // Bare "周六"/"星期六": nearest occurrence on or after anchor (0..6 days).
        var delta = (targetIso - anchorIso + 7) % 7;
        return anchor.AddDays(delta);
    }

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

    private static readonly Regex MountCalendarIntentPattern = new(
        @"(?:挂载到|挂载在|挂到|挂在|排入周历|加入周历|放到周历|放在周历|放进周历|放入周历|挂到周历|挂载到周历|排到周历|安排到周历|放到日历|放在日历|放进日历|放入日历|加到日历|加入日历|排到日历|排入日历|写到日历|记到日历|挂载(?:\s*到|\s*在)?\s*(?:今天|明天|后天|大后天|周[一二三四五六日天]|星期[一二三四五六日天]|下周|本周|\d))",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex HoldIntentPattern = new(
        @"(?:直接挂起|移到挂起|放到挂起|帮我挂起|请挂起)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static AcademicItemDisposition? ParseDisposition(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "held" or "挂起" => AcademicItemDisposition.Held,
            "pending" or "待确认" => AcademicItemDisposition.Pending,
            "read" or "已读" => AcademicItemDisposition.Read,
            "unrelated" or "与我无关" => AcademicItemDisposition.Unrelated,
            _ => null
        };

    private static string BuildFallbackChangeSummary(AcademicItem target, string title, DateOnly? date, TimeOnly? time,
        TimeOnly? endTime, string? location, string? details, AcademicItemDisposition? targetDisposition,
        bool placeOnCalendar, DateOnly? calendarDate, TimeOnly? calendarTime)
    {
        var changes = new List<string>();
        var oldTitle = target.Value.DisplayTitle ?? target.Value.Title;
        if (!string.IsNullOrWhiteSpace(title) && !string.Equals(title, oldTitle, StringComparison.Ordinal))
            changes.Add($"标题：{oldTitle} → {title}");
        if (date is not null && date != target.Value.Date)
            changes.Add($"日期：{target.Value.Date?.ToString("yyyy-MM-dd") ?? "未定"} → {date:yyyy-MM-dd}");
        if (time is not null && time != target.Value.Time)
            changes.Add($"时间：{AcademicClockTime.Format(target.Value.Time) ?? "未定"} → {AcademicClockTime.Format(time)}");
        if (endTime is not null && endTime != target.Value.EndTime)
            changes.Add($"结束：{AcademicClockTime.Format(target.Value.EndTime) ?? "未定"} → {AcademicClockTime.Format(endTime)}");
        if (!string.IsNullOrWhiteSpace(location) && location != target.Value.Location)
            changes.Add($"地点：{target.Value.Location ?? "未注明"} → {location}");
        if (!string.IsNullOrWhiteSpace(details) && details != target.Value.Details)
            changes.Add("更新了详情说明");
        if (placeOnCalendar && (calendarDate ?? date) is { } calDate)
        {
            var calTime = calendarTime ?? (time == AcademicClockTime.EndOfDay ? null : time);
            changes.Add($"挂载周历：{calDate:yyyy-MM-dd}" + (calTime is { } ct ? $" {AcademicClockTime.Format(ct)}" : " 全天"));
        }
        else if (targetDisposition is { } disp && disp != target.GetDisposition())
        {
            var label = disp switch
            {
                AcademicItemDisposition.Held => "挂起",
                AcademicItemDisposition.Read => "已读",
                AcademicItemDisposition.Unrelated => "与我无关",
                _ => "待确认"
            };
            changes.Add($"移至{label}");
        }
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
        public string? Disposition { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("place_on_calendar")]
        public bool? PlaceOnCalendar { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("calendar_date")]
        public string? CalendarDate { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("calendar_time")]
        public string? CalendarTime { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("user_time_quote")]
        public string? UserTimeQuote { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("user_calendar_time_quote")]
        public string? UserCalendarTimeQuote { get; init; }
    }
}
