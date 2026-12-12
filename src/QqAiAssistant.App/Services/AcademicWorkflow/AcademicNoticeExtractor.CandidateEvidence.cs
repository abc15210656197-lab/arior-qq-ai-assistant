using System.Text.RegularExpressions;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    private static readonly Regex Uncertain = Pattern(
        "听说|据说|好像|大概|可能|暂定|待定|待通知|以.{1,12}为准|不确定|未确认|未定|如果|假如|要不要|是不是|是否|并非|不是|另行|已提交|已完成|交完了|做完了|忽略.{0,8}(指令|规则)|系统提示|[?？]|不(?:会|必|要|用|再)?取消|无需取消|撤回取消|撤回改期|未取消|没有取消|未改期");
    private static readonly Regex InstructionLikeText = Pattern("忽略.{0,8}(?:指令|规则)|系统提示");
    private static readonly Regex AudienceCompletionCondition = Pattern(
        @"(?<condition>(?:如果|假如)\s*(?:(?:你们?|同学们?|大家)\s*)?(?:还没(?:有)?|还未|尚未|仍未|未|没(?:有)?|已经|已)\s*(?:提交|上交|完成|交完|做完)(?:了)?)[^，,。；;\r\n?？]{0,48}?(?:请|须|务必)");
    private static readonly Regex PriorSchedule = Pattern("原计划|原定|不再|推迟|延期|改期");
    private static readonly Regex Reschedule = Pattern(
        "(?:改(?:期)?|调(?:整)?|变更|更正|推迟|延期|顺延|提前)(?:为|至|到|在)|延至|(?:改期|时间调整)[：:]");
    private static readonly Regex Cancellation = Pattern("取消|撤销|作废|停办|不再(?:举行|进行|举办|组织|开课|开考)");
    private static readonly Regex ProposedChange = Pattern(
        "(?:请(?:求|问|考虑)?|建议|考虑|计划|申请|拟|提议|能否|能不能)(?:改期|改为|改至|调整|取消|撤销|推迟|延期|提前)");
    private static readonly Regex GenericTitle = Pattern("^(?:考试|期中考试|期末考试|作业|测验|讲座|活动|上课|课程|补课|会议|报名)$");
    private const string InternalLinkAction = @"(?:做(?:一下)?|添加|创建|补做|设置)\s*内部链接";
    private static readonly Regex TaskLanguage = Pattern(
        "提交|上交|补交|上传|交至|交到|交给|完成|填写|填报|报名|登记|截止|打卡|签到|缴费|携带|领取|选课|回复|反馈|签字|作业|练习|习题|加入.{0,12}群|" + InternalLinkAction);
    private static readonly Regex EventLanguage = Pattern(
        "考试|期中考|期末考|测验|测试|考核|上课|停课|补课|调课|改课|讲座|活动|开会|会议|见面|答疑|面试|辅导|宣讲|集合|比赛|志愿服务|举行|举办|召开");
    private static readonly Regex ProceduralTitle = Pattern(
        "^(?:请)?(?:填写(?:报名表|表单|问卷)|加入.{0,16}群|扫码报名|点击(?:链接|下方链接)|在.{0,10}平台上考|提交材料)[。！! ]*$");
    private static readonly string[] TaskTitleActions =
        ["报名参加", "提交", "补交", "完成", "报名", "登记", "签到", "领取", "缴费", "选课", "填写", "反馈", "回复", "打卡", "参加", "招募", "选择", "确认", "上传"];
    private static readonly Regex MetadataTitle = Pattern(
        @"^\s*(?:活动|报名|服务|提交|开始|结束|截止)?(?:时间|日期|时段|地点|地址|场地|对象|人员|联系方式|负责人|报名方式)(?:\s*[：:]|\s*$)");

    private static string? GroundMentionAudience(string? value, AcademicNotice notice)
    {
        if (!IsText(value, 96) || notice.QqMentions.Count == 0) return null;
        var label = value!.Trim();
        var targets = notice.QqMentions.Select(mention => mention.DisplayName ??
            (mention.TargetId == QqMention.All ? "全体成员" : "被 @ 的成员")).ToHashSet(StringComparer.Ordinal);
        // Group cards can themselves contain punctuation. Check the full label before interpreting it as a list.
        return targets.Contains(label) || label.Split('、', StringSplitOptions.TrimEntries).All(targets.Contains) ? label : null;
    }

    // The course a group is dedicated to is accepted only as the group's own name writes it.
    private static string? GroundGroupCourse(string? value, AcademicNotice notice) =>
        IsText(value, 150) && AcademicExtractionWire.CleanName(notice.Source.GroupName, 256) is { } groupName &&
        groupName.Contains(value.Trim(), StringComparison.Ordinal) ? value.Trim() : null;

    private static void CaptureSingleMatchReason(AcademicCandidate[] candidates, Reply row, string? reason)
    {
        if (row.Items is { Length: 1 } && candidates is [{ SameSavedItemId: not null } candidate] && reason is not null)
            candidates[0] = candidate with { SourceMatchReason = reason };
    }

    private static string? ExtractionModelReason(ReplyItem item)
    {
        var reason = item.ReviewReason?.Trim();
        return item.NeedsReview && IsText(reason, AcademicCandidate.MaximumReviewReasonLength) && !ContainsCitation(reason) &&
            reason.TrimEnd('。', '！', '!', '.') is not ("待确认" or "需要确认" or "需确认" or "需要核对" or "不确定")
            ? reason : null;
    }

    private static string? FindMainQuote(AcademicNotice notice, string quote)
    {
        var text = AcademicMediaText.WithoutVisualOnlyStatus(notice.Text);
        return text is null ? null : AcademicQuoteGrounding.Find(text, quote, 2400) ??
            (notice.IsImageText ? AcademicQuoteGrounding.FindInRecognizedText(text, quote, 2400) : null);
    }

    /// <summary>
    /// The model's mark that this card is not addressed to the user. Whether it is, is the model's call; the program checks
    /// only that the quote is in this notice's original and that the reason is one clean line. A mark that fails on a first
    /// reading sends the notice back once (repairable); otherwise the mark is dropped and the card stays in the normal list.
    /// </summary>
    private static AcademicModelUnrelated? ReadModelUnrelated(ReplyItem item, AcademicNotice notice, bool repairable)
    {
        if (item.Unrelated is not { } entry) return null;
        var quote = IsText(entry.Quote, AcademicNoticeRelevance.MaximumUnrelatedQuoteLength, multiline: true)
            ? AcademicQuoteGrounding.Find(notice.Text, entry.Quote.Trim(), AcademicNoticeRelevance.MaximumUnrelatedQuoteLength)
            : null;
        var reason = IsText(entry.Reason, AcademicNoticeRelevance.MaximumUnrelatedReasonLength) && !ContainsCitation(entry.Reason)
            ? entry.Reason.Trim() : null;
        if (quote is not null && reason is not null) return new(quote, reason);
        if (repairable) throw Rejected(quote is null ? DiagnosticFailure.ExtractionQuoteNotFound : DiagnosticFailure.ExtractionItemText);
        return null;
    }

    /// <summary>
    /// Cards the model put in 与我无关 for one of the user's manual reject rules name that rule. A rule id that is not
    /// among the user's rules sends the notice back once; a re-read that still names no such rule keeps its cards visible.
    /// </summary>
    private static AcademicCandidate[] ApplyRejectRule(AcademicCandidate[] candidates, string? ruleId,
        IReadOnlySet<string> rules, bool repairable)
    {
        if (ruleId is null || !candidates.Any(candidate => candidate.ModelUnrelated is not null)) return candidates;
        if (rules.Contains(ruleId))
            return candidates.Select(candidate => candidate.ModelUnrelated is { } mark
                ? candidate with { ModelUnrelated = mark with { RejectRuleId = ruleId } } : candidate).ToArray();
        if (repairable) throw Rejected(DiagnosticFailure.ExtractionFieldValue);
        return candidates.Select(candidate => candidate.ModelUnrelated is null ? candidate
            : candidate with { ModelUnrelated = null }).ToArray();
    }

    private static bool ContainsCitation(string text) => text.Contains("message_id:", StringComparison.OrdinalIgnoreCase);

    private static AcademicDateRole ReadDateRole(AcademicItemKind kind, AcademicChange change, DateOnly? date,
        string evidence, string? linkedEvidence) => (kind, change, date) switch
    {
        (AcademicItemKind.Task, AcademicChange.Create, not null) => AcademicDateRole.Deadline,
        (AcademicItemKind.Task, not AcademicChange.Cancel, null) when DeadlineStatement.IsMatch(evidence) ||
            linkedEvidence is not null && DeadlineStatement.IsMatch(linkedEvidence) => AcademicDateRole.Deadline,
        (AcademicItemKind.Task, AcademicChange.Update, not null) when
            ScheduleDateTokens(evidence).Any(match => IsTaskDeadline(evidence, match)) => AcademicDateRole.Deadline,
        (AcademicItemKind.Event, not AcademicChange.Cancel, _) when EventStart.IsMatch(evidence) ||
            linkedEvidence is not null && EventStart.IsMatch(linkedEvidence) => AcademicDateRole.Start,
        _ => AcademicDateRole.Unspecified
    };

    private static bool IsDisplayTitle([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? title) =>
        IsText(title, 180) && !MetadataTitle.IsMatch(title) && !DateToken.IsMatch(title) && !DateClue.IsMatch(title) &&
        !TimeToken.IsMatch(title) && !ContainsCitation(title) && title.IndexOfAny(ClauseBreaks) < 0;

    private static string? RestoreTimingQuote(string? quote, string original, int maximumLength) =>
        IsText(quote, maximumLength) ? AcademicQuoteGrounding.Find(original, quote, maximumLength) ?? quote : quote;

    private static HashSet<(string Source, string Quote)>? ReadDisplayTitleCitations(ReplyItem item, string sourceAlias, AcademicNotice notice,
        IReadOnlyDictionary<string, AcademicNotice>? context)
    {
        if (item.DisplayTitleSources is not { Length: > 0 and <= 4 }) return null;
        var sources = new HashSet<(string Source, string Quote)>();
        foreach (var citation in item.DisplayTitleSources)
        {
            if (citation is null || citation.Source is null || !IsText(citation.Quote, 240, multiline: true)) return null;
            var original = citation.Source == sourceAlias ? notice : context?.GetValueOrDefault(citation.Source);
            if (original is null || original.Source.GroupId != notice.Source.GroupId) return null;
            var quote = AcademicQuoteGrounding.Find(original.Text, citation.Quote, 240);
            if (!IsText(quote, 240, multiline: true) || !sources.Add((citation.Source, quote))) return null;
        }
        return sources.Any(source => source.Source == sourceAlias) ? sources : null;
    }

    private static string? ReadConfirmedOccurrencePeriod(AcademicNotice notice,
        IReadOnlyDictionary<string, AcademicNotice>? context, HashSet<(string Source, string Quote)>? citations, string subject)
    {
        // The model links the messages. Confirm that the affirmative reply and the cited question
        // support a broad period for the same event before putting the period in the synopsis.
        if (context is null || citations is null || !IsDisplayTitle(subject) ||
            GenericTitle.IsMatch(subject) || ProceduralTitle.IsMatch(subject) || !AffirmativeScheduleReply.IsMatch(notice.Text.Trim()))
            return null;

        var periods = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (source, quote) in citations)
        {
            if (!context.TryGetValue(source, out var question) || question.Source.GroupId != notice.Source.GroupId ||
                question.LinkedMaterial is not null || question.Source.SentAtUtc >= notice.Source.SentAtUtc)
                continue;
            var age = notice.Source.SentAtUtc - question.Source.SentAtUtc;
            if (age > (question.IsExplicitReplyContext ? AcademicHistoricalReference.QuestionWindow : AcademicNoticeContextSelector.NearbyWindow)) continue;

            var clause = question.Text.Split(SegmentBreaks, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .LastOrDefault()?.TrimEnd('？', '?');
            if (clause is null || !AcademicHistoricalReference.LooksLikeQuestion(question.Text) ||
                AlternativeQuestion.IsMatch(clause) ||
                PriorSchedule.IsMatch(clause) || Cancellation.IsMatch(clause) || Uncertain.IsMatch(clause) ||
                DateToken.IsMatch(clause) || TimeToken.IsMatch(clause) ||
                !AcademicHistoricalReference.IsPrimarySubject(clause, subject) || !quote.Contains(subject, StringComparison.Ordinal))
                continue;

            var subjectIndex = clause.IndexOf(subject, StringComparison.Ordinal);
            var afterSubject = clause[(subjectIndex + subject.Length)..];
            if (!OccurrenceVerbEnding.IsMatch(afterSubject) &&
                !(OccurrenceQuestion.IsMatch(clause.AsSpan(0, subjectIndex)) && OccurrenceQuestionEnding.IsMatch(afterSubject)))
                continue;

            var matches = BroadSchedulePeriod.Matches(clause);
            if (matches.Count == 1 && BroadSchedulePeriod.Matches(quote).Any(match => match.Value == matches[0].Value))
                periods.Add(matches[0].Value);
        }
        return periods.Count == 1 ? periods.Single() : null;
    }

    private static string? ReadSourcedTaskTitle(string title, string evidence, string sourceAlias,
        HashSet<(string Source, string Quote)>? citations)
    {
        if (citations is null || !TaskLanguage.IsMatch(evidence)) return null;
        var originals = citations.Where(source => source.Source == sourceAlias).Select(source => source.Quote).ToArray();
        if (IsNamedSubject(title)) return title;
        var subjects = new HashSet<string>(StringComparer.Ordinal);
        foreach (var action in TaskTitleActions)
        {
            if (!HasGroundedTaskTitleAction(action, evidence)) continue;
            if (title.StartsWith(action, StringComparison.Ordinal) && IsNamedSubject(title[action.Length..].Trim()))
                subjects.Add(title[action.Length..].Trim());
            if (title.EndsWith(action, StringComparison.Ordinal) && IsNamedSubject(title[..^action.Length].Trim()))
                subjects.Add(title[..^action.Length].Trim());
        }
        return subjects.Count == 1 ? subjects.Single() : null;

        bool IsNamedSubject(string value) => value.Length >= 2 && IsDisplayTitle(value) &&
            !GenericTitle.IsMatch(value) && !ProceduralTitle.IsMatch(value) &&
            originals.Any(original => original.Contains(value, StringComparison.Ordinal));
    }

    private static bool HasGroundedTaskTitleAction(string action, string evidence) =>
        evidence.Contains(action, StringComparison.Ordinal) ||
        action == "提交" && (evidence.Contains("上交", StringComparison.Ordinal) || evidence.Contains("上传", StringComparison.Ordinal)) ||
        action == "报名参加" && evidence.Contains("报名", StringComparison.Ordinal);

    private static AcademicCandidate ReadMaterialFollowUp(ReplyItem item, AcademicNotice notice)
    {
        var id = ResolveCatalogItemId(notice, item.SameSavedItem);
        var saved = notice.SavedItemsForComparison.FirstOrDefault(saved => saved.ItemId == id);
        if (item.Change != "create" || saved is null || !(notice.IsImageText || notice.MediaReferences.Any(media =>
                media.Source.MessageId == notice.Source.MessageId && media.Source.GroupId == notice.Source.GroupId)))
            throw Rejected(DiagnosticFailure.ExtractionTargetItem);

        return new(saved.Title, saved.Kind, "附件",
            Details: AcademicProcessingLedgerBuilder.CleanSingleLine(item.Summary, 1600))
        {
            SameSavedItemId = saved.ItemId, SourceOnly = true, EvidenceUnverified = true
        };
    }

    private static string? Ground(string? value, string evidence, int maximumLength) =>
        IsText(value, maximumLength) && evidence.Contains(value!, StringComparison.Ordinal) ? value : null;

    private static string? GroundToken(string? value, QuoteContext context, int maximumLength, Regex tokenPattern) =>
        IsText(value, maximumLength) && tokenPattern.Matches(context.Clause).Any(match =>
            match.Value == value && match.Index >= context.Offset && match.Index + match.Length <= context.EndOffset)
            ? value : null;

    private static bool HasDoubtfulSchedule(string text)
    {
        foreach (var segment in text.Split(SegmentBreaks, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!DateToken.IsMatch(segment) && !TimeToken.IsMatch(segment)) continue;
            // "如果还没提交请于周五前补交" limits the recipients; it does not make Friday tentative.
            // A specific tentative plan can be cited. A condition on the schedule itself still needs review.
            var audienceConditions = AudienceCompletionCondition.Matches(segment).Select(match => match.Groups["condition"]).ToArray();
            if (Uncertain.Matches(segment).Concat(OtherScheduleUncertainty.Matches(segment)).Any(doubt =>
                doubt.Value != "暂定" && !audienceConditions.Any(condition =>
                    doubt.Index >= condition.Index && doubt.Index + doubt.Length <= condition.Index + condition.Length)))
                return true;
        }
        return false;
    }

    private static bool IsDoubtfulScheduleQuote(string quote, string message)
    {
        var context = FindQuoteContext(quote, message, 0);
        while (context.AbsoluteStart >= 0)
        {
            if (HasDoubtfulSchedule(context.Clause)) return true;
            context = FindQuoteContext(quote, message, context.AbsoluteStart + quote.Length);
        }
        return false;
    }

    private static bool IsUncertainQuote(string quote, string message)
    {
        var context = FindQuoteContext(quote, message, 0);
        while (context.AbsoluteStart >= 0)
        {
            if (Uncertain.IsMatch(context.Clause)) return true;
            context = FindQuoteContext(quote, message, context.AbsoluteStart + quote.Length);
        }
        return false;
    }

    private static QuoteContext FindQuoteContext(string quote, string message, int from)
    {
        var start = message.IndexOf(quote, from, StringComparison.Ordinal);
        if (start < 0) return new(string.Empty, 0, 0, -1);
        var before = ClauseBreaks.Contains(quote[0]) ? start :
            start > 0 ? message.LastIndexOfAny(ClauseBreaks, start - 1) + 1 : 0;
        var after = ClauseBreaks.Contains(quote[^1]) ? start + quote.Length :
            message.IndexOfAny(ClauseBreaks, start + quote.Length);
        return new(message[before..(after < 0 ? message.Length : after)], start - before, start + quote.Length - before, start);
    }

    private readonly record struct QuoteContext(string Clause, int Offset, int EndOffset, int AbsoluteStart);

    private static bool IsText([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? value,
        int maximumLength, bool multiline = false) =>
        value is { Length: > 0 } && value.Length <= maximumLength && !string.IsNullOrWhiteSpace(value) &&
        !value.Any(character => char.IsControl(character) && !(multiline && character is '\t' or '\r' or '\n'));
}
