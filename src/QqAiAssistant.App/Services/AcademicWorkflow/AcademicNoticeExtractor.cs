using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>Reads a bounded batch of already-authorized notices and their explicitly linked material.</summary>
public sealed partial class AcademicNoticeExtractor
{
    private readonly ILocalAiClient _client;
    private readonly AcademicNoticeMaterialReader? _materials;

    public AcademicNoticeExtractor(ILocalAiClient client) : this(client, null) { }

    // The live workflow turns on the independent date review; a bare extractor (tests, tools) reads without it.
    internal AcademicNoticeExtractor(ILocalAiClient client, AcademicNoticeMaterialReader? materials, bool reviewSchedules = false)
    {
        _client = client;
        _materials = materials;
        _reviewSchedules = reviewSchedules;
    }

    private readonly bool _reviewSchedules;

    /// <summary>
    /// The advanced options in use: those of the batch the current flow is extracting (its rule group's checks), or else
    /// the account-wide ones the workflow set for the current cycle.
    /// </summary>
    internal AcademicAdvancedOptions Options
    {
        get => BatchOptions.Value ?? Volatile.Read(ref _options);
        set => Volatile.Write(ref _options, value ?? AcademicAdvancedOptions.Default);
    }

    private AcademicAdvancedOptions _options = AcademicAdvancedOptions.Default;
    private static readonly AsyncLocal<AcademicAdvancedOptions?> BatchOptions = new();

    /// <summary>
    /// Extractions started from the current flow use <paramref name="options"/> until the result is disposed. The value
    /// follows that flow only, so the official, community and recheck workers running at the same time keep their own.
    /// </summary>
    internal static IDisposable UseBatchOptions(AcademicAdvancedOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var previous = BatchOptions.Value;
        BatchOptions.Value = options;
        return new BatchOptionsScope(previous);
    }

    private sealed class BatchOptionsScope(AcademicAdvancedOptions? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            BatchOptions.Value = previous;
        }
    }
    public const int MaximumBatchSize = 20;
    public const int MaximumBatchCharacters = 128_000;
    public const int MaximumContextNotices = 24;
    private const int MaximumDateOptions = 12;
    internal const string UnrepresentableRangeReviewReason = "原文中的时段跨日，或起止时刻无法完整录入，请核对原文。";
    private static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 8
    };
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
    private static readonly Regex EventStart = Pattern("开始|举行|举办|召开|开考|开幕|开课|定于|安排在");
    // Group chats often write a cutoff as "ddl：", "最晚", "不晚于", "最晚于", or "截止至" instead of "截止".
    private const string ShorthandDeadline = @"不晚于|不迟于|最晚(?:于|在)?|最迟(?:于|在)?|[dD][dD][lL]|[dD]eadline|DEADLINE";
    private static readonly Regex DeadlineStatement = Pattern("截止(?:时间|日期|时刻|至|到)?|截至(?:至|到)?|" + ShorthandDeadline);
    internal const string UngroundedDateReviewReason = "未能从原文核实这项安排的日期。";
    internal const string UngroundedUpdateReviewReason = "原文不足以核实具体变更内容或新的时间安排。";
    private static readonly Regex DateListSeparator = Pattern(@"^\s*(?:[、，,／/]|或(?:者)?|和|及|以及|与)\s*$");
    private static readonly Regex DateAnnotation = Pattern(
        @"[（(](?:(?:本|这|下|上)?(?:周|星期|礼拜))[一二三四五六日天][）)]|[（(](?<relative>今天|今日|今早|今晚|明天|明日|明早|明晚|大?后天|后晚)[）)]");
    private static readonly Regex SeparateItem = Pattern("另[：:]|另有|另外|此外|还有|至于|分别|第[一二三四五六七八九十][、：:]");
    private const string FieldDecoration = @"(?:[\p{So}\p{Sk}\p{M}\p{Cs}•·-]\s*)*";
    private const string ScheduleField =
        @"^\s*" + FieldDecoration + @"(?:活动|考试|讲座|会议|上课|补课|提交|报名|缴费|作业)?(?:(?:开始|截止)?(?:时间|日期|时刻)|截止)";
    private static readonly Regex ScheduleLine = Pattern(ScheduleField + @"\s*[：:]");
    private static readonly Regex ScheduleLink = Pattern(ScheduleField + @"\s*(?:[：:]|是|为|定在)\s*(?:暂定\s*)?$");
    private static readonly Regex DeadlinePrefix = Pattern(
        @"(?:截止(?:时间|日期|时刻|至|到)?|截至(?:至|到)?|" + ShorthandDeadline + @"|(?:提交|上交|报名|缴费|填写|填报)(?:时间|日期|时刻|截止))\s*(?:[：:为至于到在]\s*)?(?:[【［\[]\s*)?" +
        // "最晚本周日11.22" / "最晚礼拜天": a weekday may stand between the cutoff word and the date it names.
        @"(?:(?:(?:本|这|下)?(?:周|星期|礼拜))[一二三四五六日天]\s*)?$");
    private static readonly Regex DeadlineSuffix = Pattern(
        @"^\s*(?:[】］\]]\s*)?(?:(?:结束前|之前|以前|之内|前|内)(?:[\s，,。；】］\]]|请|须|需|交|将|把|完成|提交|上交|补交|核对|报名|填写|截止|$)|(?:提交|上交|补交|上传|交(?:[^，,。；;\r\n]{0,6}?(?:作业|报告|论文|材料|实验|线代|承诺书|表格|表单|登记表|申请表|报名表|资料))|填写|填报|缴费|报名(?:截止|结束)|完成|(?:将|把)[^，,。；;\r\n]{1,48}?(?:提交|上交|交到|交给|交至)))");
    private static readonly Regex TimeRange = Pattern(@"^\s*(?:至|到|[-~—–～]{1,2})\s*$");
    private static readonly Regex OvernightTimeRange = Pattern(@"^\s*(?:至|到|[-~—–～]{1,2})\s*(?:次日|翌日)\s*$");
    private static readonly Regex ContextScheduleWords = Pattern(
        @"^(?:(?:(?:活动|考试|讲座|会议|上课|补课|提交|报名|缴费|作业)(?:开始|截止)?(?:时间|日期|时刻))|补充|时间|日期|时刻|截止|截至|不晚于|不迟于|最晚于|最晚在|最晚|最迟|截止至|截至到|定在|定于|安排在|将在|将于|暂定|次日|翌日|的|是|为|在|于|前|之前|以前|之内|内|开始|举行|举办|进行|结束|至|到|[\s：:，,。；;！!（）()~—–～-])*$");
    private static readonly Regex DateClue = Pattern(
        "今天|今日|今早|今晚|明天|明日|明早|明晚|后天|后晚|下周|本周|这周|周[一二三四五六日天]|星期[一二三四五六日天]|礼拜[一二三四五六日天]|月底|月初|[0-9]{1,2}月[0-9]{1,2}|[0-9]{1,2}[/-\u2010-\u2014\uFF0D][0-9]{1,2}|[0-9]{1,2}[日号]");
    private static readonly Regex BroadSchedulePeriod = Pattern(
        "(?:上上|下下|上|本|这|下)(?:周末|周|星期|礼拜)|周末|(?:上|本|这|下)个?月(?:初|中|底|末)?|月(?:初|中|底|末)");
    private static readonly Regex AffirmativeScheduleReply = Pattern(
        @"^(?:有(?:的(?:有的)?)?|是的|对的?|照常|(?:如期|照常|正常)(?:举行|举办|进行))[\s。！!，,～~]*$");
    private static readonly Regex OccurrenceQuestion = Pattern(
        @"(?:还有|还会有|会有|有没有|有)\s*(?:一场)?\s*$");
    private static readonly Regex OccurrenceQuestionEnding = Pattern(
        @"^(?:\s*活动)?\s*(?:吗|嘛|么|呢)?$");
    private static readonly Regex OccurrenceVerbEnding = Pattern(
        @"^(?:\s*活动)?\s*(?:还|会|照常|如期)*(?:举行|举办|开展|进行)\s*(?:吗|嘛|么|呢)?$");
    private static readonly Regex AlternativeQuestion = Pattern("还是|或者|或是|哪(?:天|个|场)|挪到|不(?:会|办|举行|举办)");
    private const string WrittenDatePattern =
        @"(?:(?<year>[0-9０-９]{4})[ \t]*年[ \t]*|(?<relativeYear>今年|明年|来年|后年)[ \t]*)?(?<month>[0-9０-９]{1,2})[ \t]*月[ \t]*(?<day>[0-9０-９]{1,2})(?:[ \t]*[日号])?";
    private const string DateSeparator = @"[-/.．\u2010\u2011\u2012\u2013\u2014\uFF0D]";
    private const string NumericDatePattern =
        @"(?:(?<year>[0-9０-９]{4})" + DateSeparator + @")?(?<month>[0-9０-９]{1,2})" + DateSeparator + @"(?<day>[0-9０-９]{1,2})";
    private const string AbsoluteDatePattern = WrittenDatePattern + "|" + NumericDatePattern;
    private static readonly Regex AbsoluteDate = Pattern("^(?:" + AbsoluteDatePattern + ")$");
    private const string RelativeDatePattern = "今天|今日|今早|今晚|明天|明日|明早|明晚|大?后天|后晚|(?:上上|下下|上|本|这|下)?(?:周|星期|礼拜)[一二三四五六日天]";
    // Bound numeric components when scanning prose. A room like 1-304 must never supply January 30.
    // The fixed-width lookarounds require the standard regex engine; all numeric components are bounded.
    private const string InTextDatePattern = WrittenDatePattern + @"|(?<![0-9０-９])(?:" +
        NumericDatePattern + @")(?![0-9０-９])|" + RelativeDatePattern;
    private static readonly Regex DateToken = new(InTextDatePattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex OptionDateToken = new(InTextDatePattern + @"|(?<![0-9０-９])(?<listDay>[0-9０-９]{1,2})[日号]",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex WeekDate = Pattern(@"^(?<week>上上|下下|上|本|这|下)?(?:周|星期|礼拜)(?<day>[一二三四五六日天])$");
    private const string ClockTimePattern =
        // Also "7pm", "7:30 p.m.", "19点一刻", "下午16： 00" (optional spaces around colon), and 清晨/早晨/午后/晚间/夜间/夜里.
        @"(?:(?<period>凌晨|清晨|早晨|早上|上午|中午|午后|下午|傍晚|晚间|晚上|夜间|夜里|(?<![最不更稍较太过今明后])晚)\s*)?(?:(?:(?<hour>[0-9０-９]{1,2})\s*(?<colon>[:：])\s*(?<minute>[0-9０-９]{2})|(?<hour>[0-9０-９]{1,2}|[零〇一二两三四五六七八九十]{1,3})[点时](?:(?<minute>[0-9０-９]{1,2})分?|(?<minute>[零〇一二两三四五六七八九十]{1,3})分|(?<half>半)|(?<quarter>一刻|三刻))?)(?:\s*(?<meridiem>[aApP])\.?[mM]\.?)?|(?<hour>[0-9０-９]{1,2})\s*(?<meridiem>[aApP])\.?[mM]\.?)";
    // The single-character evening prefix has a boundary check so 最晚7:00 remains a deadline at 07:00.
    private static readonly Regex ClockTime = new("^" + ClockTimePattern + "$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex TimeToken = new(ClockTimePattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private const string DayPeriodPattern = "凌晨|清晨|早上|上午|中午|下午|傍晚|晚上";
    private static readonly Regex DayPeriod = Pattern(DayPeriodPattern);
    private const string AllDayWordingPattern = "全天|整天|全日";
    private static readonly Regex AllDayWording = Pattern(AllDayWordingPattern);
    private static readonly Regex AllDayScheduleGap = Pattern(@"^\s*(?:[，,]\s*)?(?:(?:活动时间|时间|时段|当天|当日)\s*[:：]?\s*)?(?:[（(：:]\s*)?一?$");
    private const string DeadlineWordingEnding = "结束前|之前|以前|之内|前|内";
    private static readonly Regex BeforeTime = Pattern(@"^[ \t]*(?:" + DeadlineWordingEnding + ")");
    private static readonly Regex WrappedDeadlineLead = Pattern(@"^\s*(?:(?:请|须|需|务必)\s*)?(?:于|在)\s*[【［\[]\s*$");
    private static readonly Regex WrappedDeadlineAction = Pattern(@"^\s*(?:" + DeadlineWordingEnding +
        @")\s*[】］\]]\s*(?<action>[^【［\[，,。；;\r\n]{1,16})[【［\[]");
    private static readonly char[] ClosingScheduleBrackets = ['】', '］', ']'];
    private static readonly Regex ScheduleWordingPattern = Pattern("^(?:(?:" + RelativeDatePattern + "|" + AbsoluteDatePattern +
        @")[ \t]*(?:(?:" + DayPeriodPattern + @")[ \t]*)?(?:" + DeadlineWordingEnding + ")|(?:" +
        DayPeriodPattern + @")(?:[ \t]*(?:" + DeadlineWordingEnding + "))?|(?:" + AllDayWordingPattern + "))$");
    private static readonly Regex BareDateBoundary = Pattern("^(?:" + RelativeDatePattern + "|" + AbsoluteDatePattern + @")[ \t]*(?:之前|以前|前)$");
    private static readonly Regex ProvisionalTimePrefix = Pattern(@"(?:暂定|暫定|暂拟|待定)\s*(?:于|为|在)?\s*[：:]?\s*$");
    private static readonly Regex ProvisionalTimeSuffix = Pattern(@"^\s*(?:[（(]\s*(?:暂定|暫定|待定|待通知|待确认)\s*[）)]|(?:暂定|暫定|待定)(?:[，,。；;\r\n]|$))");
    private static readonly char[] ClauseBreaks = ['。', '；', ';', '\r', '\n'];
    private static readonly char[] SegmentBreaks = ['，', ',', '。', '；', ';', '\r', '\n'];
    private const string Question = AcademicExtractionPrompt.OfficialQuestion;

    public Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> ExtractAsync(
        IReadOnlyList<AcademicNotice> notices, CancellationToken cancellationToken = default, string? workspaceMemory = null,
        string? workspaceFeedback = null, string? dynamicContextMemory = null,
        string? modelId = null, string? reasoningEffort = null, bool recheckExisting = false,
        bool acceptPartialResults = false, bool verifyWithProgram = true, bool? verifyWithAi = null, bool useQueueForRepair = false, bool allowMultipleOfficialGroups = false) =>
        RecordOutcomeAsync(DiagnosticOperation.AcademicExtraction, notices, () =>
            ExtractBatchAsync(notices, cancellationToken, workspaceMemory,
                workspaceFeedback, dynamicContextMemory, modelId, reasoningEffort, recheckExisting,
                acceptPartial: acceptPartialResults, verifyWithProgram: verifyWithProgram, useQueueForRepair: useQueueForRepair,
                verifyWithAi: verifyWithAi ?? _reviewSchedules, allowMultipleOfficialGroups: allowMultipleOfficialGroups));

    // One diagnostic event per extraction: accepted, or the local rule that rejected it, with the number of
    // notices sent. A notice whose answer still fails after the repair re-read counts once under its rule, so
    // these counts show which rule costs most. Blank notices are never sent; a batch of only those makes no call.
    private static async Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> RecordOutcomeAsync(
        DiagnosticOperation operation, IReadOnlyList<AcademicNotice>? notices,
        Func<Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>>> extract)
    {
        var sent = notices?.Count(notice => !string.IsNullOrWhiteSpace(notice?.Text)) ?? 0;
        try
        {
            var result = await extract().ConfigureAwait(false);
            var failures = AcademicExtractionResult.FailedNotices(result);
            if (sent > failures.Count) DiagnosticEvents.Record(operation, DiagnosticOutcome.Succeeded, count: sent - failures.Count);
            foreach (var rule in failures.Values.GroupBy(rule => rule))
                DiagnosticEvents.Record(operation, DiagnosticOutcome.Failed, rule.Key, count: rule.Count());
            return result;
        }
        catch (InvalidDataException rejected) when (RejectionReason(rejected) is { } reason)
        {
            DiagnosticEvents.Record(operation, DiagnosticOutcome.Failed, reason, count: sent);
            throw;
        }
    }

    /// <summary>
    /// The local rule that rejected a model reply, or null when the error is not such a rejection.
    /// The rule only: neither the reply nor the notice text is attached to the exception.
    /// </summary>
    public static DiagnosticFailure? RejectionReason(Exception error) =>
        error is InvalidDataException && error.Data[RejectionKey] is DiagnosticFailure reason ? reason : null;

    internal static string? RawRejectedOutput(Exception error) =>
        error is not null && RejectedRawOutputs.TryGetValue(error, out var raw) ? raw : null;

    /// <summary>
    /// Provider-reported tokens of the model reply an extraction failure came from, so a rejected or truncated reply
    /// still counts what it cost. Null when the failure happened before any reply or the provider reported no usage.
    /// </summary>
    internal static AcademicRunTokenUsage? ReplyUsage(Exception error) =>
        error is not null && ReplyUsages.TryGetValue(error, out var usage) ? usage : null;

    internal static void IncludeEarlierReplyUsage(Exception error, AcademicRunTokenUsage? earlier)
    {
        if (AcademicRunTokenUsage.Sum(earlier, ReplyUsage(error)) is { } total) ReplyUsages.AddOrUpdate(error, total);
    }

    private const string RejectionKey = "AcademicExtractionRejection";
    private static readonly ConditionalWeakTable<Exception, string> RejectedRawOutputs = new();
    private static readonly ConditionalWeakTable<Exception, AcademicRunTokenUsage> ReplyUsages = new();
    // The usage of the reply this async flow is verifying. It is set right after each completion so that a rule
    // rejecting the reply, however deep in validation, can record the cost. An async method's change to an
    // AsyncLocal is undone when it returns, so the value never leaks into the caller or a later batch.
    private static readonly AsyncLocal<AcademicRunTokenUsage?> VerifyingReplyUsage = new();

    private static TException WithReplyUsage<TException>(TException error) where TException : Exception
    {
        if (VerifyingReplyUsage.Value is { } usage) ReplyUsages.AddOrUpdate(error, usage);
        return error;
    }

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> ExtractBatchAsync(
        IReadOnlyList<AcademicNotice> notices, CancellationToken cancellationToken, string? workspaceMemory,
        string? workspaceFeedback, string? dynamicContextMemory, string? modelId, string? reasoningEffort, bool recheckExisting,
        bool repairRound = false, bool acceptPartial = false, bool verifyWithProgram = true, bool verifyWithAi = false, bool useQueueForRepair = false,
        bool allowMultipleOfficialGroups = false)
    {
        ArgumentNullException.ThrowIfNull(notices);
        cancellationToken.ThrowIfCancellationRequested();
        if (notices.Count > MaximumBatchSize)
            throw new ArgumentException("Academic notice batches must be bounded and from one group.", nameof(notices));
        var anchorCharacters = notices.Sum(item => (long)item.Text.Length);
        var multipleGroups = notices.Select(item => item.Source.GroupId).Distinct(StringComparer.Ordinal).Skip(1).Any();
        if (anchorCharacters > MaximumBatchCharacters ||
            multipleGroups && (!allowMultipleOfficialGroups || !useQueueForRepair || !verifyWithProgram ||
                notices.Any(notice => notice.Source.IsCommunity)) ||
            notices.Any(notice => notice.Context?.Any(context => context.Source.GroupId != notice.Source.GroupId) == true))
            throw new ArgumentException("Academic notice batches must be bounded and from one group.", nameof(notices));
        var result = new AcademicExtractionResult();
        var byId = new Dictionary<string, AcademicNotice>(StringComparer.Ordinal);
        var contextByAnchor = new Dictionary<string, Dictionary<string, AcademicNotice>>(StringComparer.Ordinal);
        var targetsByAnchor = new Dictionary<string, Dictionary<string, ExistingTarget>>(StringComparer.Ordinal);
        var existingItems = new List<AiAcademicExistingItem>();
        var evidence = new List<AiEvidence>(notices.Count);
        foreach (var notice in notices)
        {
            if (!result.TryAdd(notice.Source.MessageId, []))
                throw new ArgumentException("Duplicate notice identity in the batch.", nameof(notices));
            if (string.IsNullOrWhiteSpace(notice.Text)) continue;
            var alias = AcademicExtractionWire.MessageId(evidence.Count + 1);
            byId.Add(alias, notice);
            evidence.Add(BuildEvidence(alias, notice, AnchorRole(notice, "待提取原文")));
        }
        if (evidence.Count == 0) return result;
        multipleGroups = byId.Values.Select(notice => notice.Source.GroupId).Distinct(StringComparer.Ordinal).Skip(1).Any();
        var remainingCharacters = MaximumBatchCharacters - anchorCharacters;
        var materials = WithAttachedMaterials(await ReadLinkedMaterialsAsync(byId.Values, cancellationToken).ConfigureAwait(false),
            byId.Values);
        var remainingMaterials = (int)Math.Min(MaximumLinkedMaterialCharacters, remainingCharacters);
        foreach (var (noticeId, notice) in byId)
        {
            var nearby = notice.Context ?? [];
            var context = new Dictionary<string, AcademicNotice>(StringComparer.Ordinal);
            remainingCharacters -= AppendLinkedMaterialEvidence(notice, noticeId, context, evidence,
                materials, ref remainingMaterials);
            foreach (var item in nearby.Where(item => item.Source.MessageId != notice.Source.MessageId &&
                !string.IsNullOrWhiteSpace(item.Text)).DistinctBy(item => item.Source.MessageId).Take(notice.LookupStatus is null ? MaximumContextNotices : AcademicReadingOptions.UnlimitedContextCap))
            {
                if (item.Text.Length > remainingCharacters) continue;
                var alias = AcademicExtractionWire.MessageId(evidence.Count + 1);
                context.Add(alias, item);
                var role = ContextRole(item);
                if (notice.Source.PublisherKey is { Length: > 0 } publisher &&
                    publisher == item.Source.PublisherKey) role += " · 同一发布者";
                evidence.Add(BuildEvidence(alias, item, role)
                    with { AcademicContextFor = noticeId, AcademicBackgroundOnly = item.IsBackgroundOnlyContext,
                        AcademicExplicitReplyContext = item.IsExplicitReplyContext });
                remainingCharacters -= item.Text.Length;
            }
            AppendRelatedContext(notice, noticeId, evidence, ref remainingCharacters);
            ReportLookupCoverage(notice, noticeId, evidence);
            if (context.Count > 0) contextByAnchor.Add(noticeId, context);
            var targets = AddExistingTargets(noticeId, notice, context, existingItems);
            if (targets.Count > 0) targetsByAnchor.Add(noticeId, targets);
        }

        var memory = WorkspaceMemoryPrompt.Capture(workspaceMemory, _ => InvalidMemory());
        var relevanceRules = ReadLearnedRelevanceRules(dynamicContextMemory);
        var rejectRules = ReadManualRejectRuleIds(dynamicContextMemory);
        var academicImages = CollectAcademicImages(byId, contextByAnchor.Values.SelectMany(items => items));
        var fragments = OpenFragmentAliases(byId.Values);
        var firstSource = byId.Values.First().Source;
        var extraRules = BuildBatchExtraRules(byId.Values, evidence, academicImages, relevanceRules,
            dynamicContextMemory, hasOpenFragments: fragments.Count > 0, recheckExisting: recheckExisting);
        if (multipleGroups)
            extraRules = "本次有多个群。按 source 逐条处理，group_by_notice 标明每条原文所属群。" +
                "只使用属于该条 source 的上下文、附件、事项和同群碎片。群背景按 background_group_id 匹配。" +
                "其他群原文不能用于补全本群事项或作为其引文，已标记的跨群背景仅按原有规则参考。\n" + extraRules;
        var request = new AiRequest(modelId ?? LocalAiDefaults.PreferredModelId, Question, evidence)
        {
            IsAcademicExtraction = true,
            IsAcademicMultiGroupExtraction = multipleGroups,
            AcademicGroupName = multipleGroups ? null : AcademicExtractionWire.CleanName(firstSource.GroupName, 256),
            AcademicGroupCode = multipleGroups ? null : AcademicExtractionWire.ShortGroupCode(firstSource.GroupId),
            AcademicBatchExtraRules = extraRules,
            AcademicExistingItems = existingItems,
            AcademicSavedItemComparisons = AcademicExtractionWire.SelectSavedItemComparisons(byId.Values),
            AcademicExpandedSavedItems = AcademicExtractionWire.SelectExpandedSavedItems(byId),
            AcademicOpenFragments = fragments.Select(pair => new AiAcademicOpenFragment(pair.Key, SentAtLabel(pair.Value.Source),
                pair.Value.Quote, pair.Value.Missing,
                multipleGroups ? AcademicExtractionWire.BackgroundGroupId(pair.Value.Source.GroupId) : null)).ToArray(),
            AcademicImages = academicImages,
            WorkspaceMemory = memory,
            WorkspaceFeedback = WorkspaceMemoryPrompt.CaptureFeedback(workspaceFeedback, _ => InvalidMemory()),
            DynamicContextMemory = dynamicContextMemory,
            ReasoningEffort = reasoningEffort ?? LocalAiDefaults.ReasoningEffort,
            MaximumOutputTokens = AiQuestionBudgetSettings.DefaultMaximumOutputTokens
        };
        var completion = await CompleteWithRuleRequestsAsync(request, byId, result, cancellationToken).ConfigureAwait(false);
        VerifyingReplyUsage.Value = result.TokenUsage;
        if (completion.Status != AiCompletionStatus.Completed) throw Rejected(DiagnosticFailure.ModelIncomplete, completion.Answer);
        if (completion.DroppedCitations != 0) throw Rejected(DiagnosticFailure.ModelCitationRejected, completion.Answer);

        result.RawModelOutput = AcademicProcessingLedgerBuilder.TruncateRawOutput(completion.Answer);
        Reply[]? reply;
        try { reply = JsonSerializer.Deserialize<Reply[]>(AcademicJsonReply.Payload(completion.Answer), JsonOptions); }
        catch (JsonException) { throw Rejected(DiagnosticFailure.ExtractionInvalidJson, completion.Answer); }
        if (reply is null) throw Rejected(DiagnosticFailure.ExtractionRowCount, completion.Answer);
        var mediaProofs = new MediaReplyProofs(academicImages, verifyWithProgram);
        // Each notice's answer is verified on its own. A rule that rejects one answer drops only that notice; it is
        // sent back once with the reason, and the verified answers of the other notices stand.
        var unanswered = new Dictionary<string, AcademicNotice>(byId, StringComparer.Ordinal);
        var rejectedRows = new List<(AcademicNotice Notice, DiagnosticFailure Rule)>();
        var unknownRows = 0;
        foreach (var row in reply)
        {
            if (row?.Source is null || !byId.TryGetValue(row.Source, out var notice))
            {
                // An answer under an identifier that was never sent cannot be bound to any notice.
                unknownRows++;
                continue;
            }
            if (!unanswered.Remove(row.Source))
            {
                // A second answer for the same notice: neither can be trusted.
                result.Forget(notice.Source.MessageId);
                rejectedRows.RemoveAll(rejected => rejected.Notice.Source == notice.Source);
                rejectedRows.Add((notice, DiagnosticFailure.ExtractionUnknownSource));
                continue;
            }
            try
            {
                if (row.Items is null || row.Items.Length > AcademicWorkflowStore.MaximumResultsPerMessage)
                    throw Rejected(DiagnosticFailure.ExtractionItemCount, completion.Answer);
                if (verifyWithProgram)
                {
                    if (row.DecisionReason is { } reason && !IsText(reason, 160) || !ValidDisposition(row))
                        throw Rejected(DiagnosticFailure.ExtractionDisposition, completion.Answer);
                    if (!string.IsNullOrWhiteSpace(row.DecisionReason))
                        result.DecisionReasons[notice.Source.MessageId] = row.DecisionReason.Trim();
                }
                else if (AcademicProcessingLedgerBuilder.CleanSingleLine(row.DecisionReason, 160) is { Length: > 0 } cleanedReason)
                {
                    result.DecisionReasons[notice.Source.MessageId] = cleanedReason;
                }
                var manuallyRejected = false;
                string? rejectedRuleId = null;
                if (IsText(row.RejectedRuleId, 160))
                {
                    rejectedRuleId = row.RejectedRuleId.Trim();
                    result.RejectedRuleIds[notice.Source.MessageId] = rejectedRuleId;
                    manuallyRejected = row.Disposition == "background";
                }
                notice = await mediaProofs.ResolveAsync(notice, row.Source, row.Source, row.Items, cancellationToken).ConfigureAwait(false);
                if (multipleGroups && row.Items.Any(item => item?.Evidence is { Length: > 0 } quote &&
                    FindMainQuote(notice, quote) is null && byId.Values.Any(other =>
                        other.Source.GroupId != notice.Source.GroupId && FindMainQuote(other, quote) is not null)))
                    throw Rejected(DiagnosticFailure.ExtractionQuoteNotFound, completion.Answer);
                var context = await mediaProofs.ResolveContextAsync(contextByAnchor.GetValueOrDefault(row.Source), row.Source,
                    row.Items, cancellationToken).ConfigureAwait(false);
                var targets = targetsByAnchor.GetValueOrDefault(row.Source);
                var candidates = RemoveRedundantRegistrationItems(row.Items.Select(item => verifyWithProgram
                        ? ValidateCandidate(item, notice, context, targets, row.Source, relevanceRules, Options)
                        : ParseUnverifiedCandidate(item, notice, context, targets, relevanceRules, communityOnly: false, Options, row.Source))
                    .OfType<AcademicCandidate>()
                    .Distinct());
                candidates = ApplyRejectRule(candidates, rejectedRuleId, rejectRules,
                    repairable: verifyWithProgram && notice.RepairFeedback is null);
                // D-107: a card kept in 与我无关 for a manual reject rule is still a rule hit.
                manuallyRejected |= candidates.Any(candidate => candidate.ModelUnrelated?.RejectRuleId is not null);
                CaptureSingleMatchReason(candidates, row, result.DecisionReasons.GetValueOrDefault(notice.Source.MessageId));
                result[notice.Source.MessageId] = candidates;
                if (recheckExisting) ReadBackgroundEvidence(result, row, notice);
                ReadLookup(result, row, notice);
                ReadFragments(result, row, notice, candidates, fragments);
                // D-107: hits on user manual reject rules must never spawn follow-up questions/clarifications.
                if (!manuallyRejected)
                {
                    result.Clarifications.AddRange(ReadClarifications(row.Questions, notice, candidates));
                    result.Knowledge.AddRange(ReadKnowledge(row.Knowledge, notice));
                }
                result.ClarificationResolutions.AddRange(ReadClarificationResolutions(row.Questions, notice, dynamicContextMemory));
            }
            catch (InvalidDataException error) when (RejectionReason(error) is { } rule)
            {
                result.Forget(notice.Source.MessageId);
                rejectedRows.Add((notice, rule));
            }
        }
        foreach (var notice in unanswered.Values)
            rejectedRows.Add((notice, unknownRows > 0 ? DiagnosticFailure.ExtractionUnknownSource : DiagnosticFailure.ExtractionRowCount));
        if (rejectedRows.Count > 0)
        {
            foreach (var (notice, rule) in rejectedRows) result.Failures[notice.Source.MessageId] = rule;
            if (!repairRound && verifyWithProgram && !useQueueForRepair)
            {
                result.RepairRequested = rejectedRows.Count;
                await RepairAsync(result, rejectedRows.Select(rejected => rejected.Notice).ToArray(), cancellationToken,
                    workspaceMemory, workspaceFeedback, dynamicContextMemory, modelId, reasoningEffort, recheckExisting).ConfigureAwait(false);
            }
            if (result.Failures.Count > 0 && !acceptPartial)
            {
                // The caller cannot hold back single notices, so the batch fails as a whole as before.
                var failure = Rejected(rejectedRows.Select(rejected => result.Failures.GetValueOrDefault(rejected.Notice.Source.MessageId))
                    .First(rule => rule != DiagnosticFailure.None), completion.Answer);
                if (result.TokenUsage is { } total) ReplyUsages.AddOrUpdate(failure, total);
                throw failure;
            }
        }
        // A repaired row is finalized with its original batch after the verified repair is adopted.
        if (!repairRound)
            await FinalizeExtractionAsync(result, notices.Select(mediaProofs.Get), notices.Select(mediaProofs.Get),
                mediaProofs.GetMaterials(materials), modelId, reasoningEffort, acceptPartial,
                verifyWithProgram, verifyWithAi, verifyWithAi || _reviewSchedules, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task FinalizeExtractionAsync(AcademicExtractionResult result, IEnumerable<AcademicNotice> notices,
        IEnumerable<AcademicNotice> reviewNotices, IReadOnlyDictionary<string, IReadOnlyList<AcademicNotice>> materials,
        string? modelId, string? reasoningEffort, bool acceptPartial, bool verifyWithProgram, bool verifyWithAi,
        bool runScheduleReview, CancellationToken token)
    {
        var deferred = notices.Where(notice => !result.Failures.ContainsKey(notice.Source.MessageId) &&
            result.Lookups.TryGetValue(notice.Source.MessageId, out var lookup) &&
            AcademicContextExpansion.CanDeferFinalization(notice, lookup)).Select(notice => notice.Source.MessageId)
            .ToHashSet(StringComparer.Ordinal);
        if (deferred.Count == 0)
        {
            await FinishAsync(result, notices, reviewNotices, token).ConfigureAwait(false);
            return;
        }

        // Keep this read's rule-group options, background dispatch permission and original evidence
        // until the lookup has selected the version of each notice it will return.
        var context = ExecutionContext.Capture();
        var deferredNotices = notices.Where(notice => deferred.Contains(notice.Source.MessageId)).ToArray();
        var deferredReviews = reviewNotices.Where(notice => deferred.Contains(notice.Source.MessageId)).ToArray();
        foreach (var id in deferred) result.PendingFinalizations[id] = FinishDeferredSelectionAsync;
        var ready = result.Keys.Where(id => !deferred.Contains(id) && !result.Failures.ContainsKey(id))
            .ToHashSet(StringComparer.Ordinal);
        if (ready.Count > 0)
            await result.FinalizeSelectionAsync(ready, (selected, ids, ct) => FinishAsync(selected,
                notices.Where(notice => ids.Contains(notice.Source.MessageId)),
                reviewNotices.Where(notice => ids.Contains(notice.Source.MessageId)), ct), token).ConfigureAwait(false);

        Task FinishDeferredSelectionAsync(AcademicExtractionResult selected, IReadOnlySet<string> ids, CancellationToken ct)
        {
            var selection = deferredNotices.Where(notice => ids.Contains(notice.Source.MessageId));
            var reviews = deferredReviews.Where(notice => ids.Contains(notice.Source.MessageId));
            if (context is null) return FinishAsync(selected, selection, reviews, ct);
            Task? task = null;
            ExecutionContext.Run(context, _ => task = FinishAsync(selected, selection, reviews, ct), null);
            return task!;
        }

        async Task FinishAsync(AcademicExtractionResult selected, IEnumerable<AcademicNotice> original,
            IEnumerable<AcademicNotice> reviews, CancellationToken ct)
        {
            await RewriteLayeredTextAsync(selected, modelId, reasoningEffort, ct).ConfigureAwait(false);
            if (runScheduleReview)
                await ReviewSchedulesAsync(selected, reviews, modelId, reasoningEffort, acceptPartial, ct,
                    verifyWithProgram, materials, reviewRoutineItems: verifyWithAi).ConfigureAwait(false);
            SettleUnreviewedReadings(selected, reviews);
            await SettleKnowledgeAsync(selected, original, modelId, reasoningEffort, verifyWithAi, ct, acceptPartial).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Sends the notices whose answers failed local verification back once, each with the rule its answer broke.
    /// Answers the re-read gets verified replace the failures; a re-read that fails as a whole leaves them failed.
    /// </summary>
    private async Task RepairAsync(AcademicExtractionResult result, IReadOnlyList<AcademicNotice> failed,
        CancellationToken cancellationToken, string? workspaceMemory, string? workspaceFeedback, string? dynamicContextMemory,
        string? modelId, string? reasoningEffort, bool recheckExisting)
    {
        var retry = failed.Select(notice => notice with { RepairFeedback = RepairFeedbackFor(result.Failures[notice.Source.MessageId]) })
            .ToArray();
        try
        {
            var repaired = (AcademicExtractionResult)await ExtractBatchAsync(retry, cancellationToken, workspaceMemory, workspaceFeedback,
                dynamicContextMemory, modelId, reasoningEffort, recheckExisting, repairRound: true, acceptPartial: true).ConfigureAwait(false);
            result.ApplyRepair(repaired);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is InvalidDataException or LocalAiException)
        {
            // An unreadable repair reply or a model outage says nothing new about these notices: they stay failed
            // and are retried later, while the verified answers of the batch are kept.
            result.TokenUsage = AcademicRunTokenUsage.Sum(result.TokenUsage, ReplyUsage(error));
        }
    }

    /// <summary>
    /// The open fragments shown with this batch, newest first, under request-local aliases f1, f2… Fragments left on a
    /// message that is itself in the batch are not shown: that message is being read again.
    /// </summary>
    private static IReadOnlyDictionary<string, AcademicOpenFragment> OpenFragmentAliases(IEnumerable<AcademicNotice> notices)
    {
        var batch = notices.ToArray();
        var inBatch = batch.Select(notice => notice.Source.MessageId).ToHashSet(StringComparer.Ordinal);
        return batch.SelectMany(notice => notice.OpenFragments.Where(fragment => fragment.Source.GroupId == notice.Source.GroupId))
            .Where(fragment => !inBatch.Contains(fragment.Source.MessageId))
            .DistinctBy(fragment => fragment.Id, StringComparer.Ordinal)
            .OrderByDescending(fragment => fragment.Source.SentAtUtc)
            .Take(AiRequestPolicy.MaximumAcademicOpenFragments)
            .Select((fragment, index) => (Alias: "f" + (index + 1).ToString(CultureInfo.InvariantCulture), fragment))
            .ToDictionary(pair => pair.Alias, pair => pair.fragment, StringComparer.Ordinal);
    }

    private static string SentAtLabel(AcademicSource source)
    {
        var local = source.SentAtUtc.ToOffset(BeijingOffset);
        var weekday = "日一二三四五六"[(int)local.DayOfWeek];
        return FormattableString.Invariant($"{local:yyyy-MM-dd} 周{weekday} {local:HH:mm}");
    }

    /// <summary>
    /// Reads the optional fragment and resolves_fragments of a row. Both are hints: one that does not hold up (a quote
    /// not verbatim in the message, a fragment on a row with items, an unknown alias, a resolve without an item) is
    /// dropped without affecting the row's verified answer.
    /// </summary>
    private static void ReadFragments(AcademicExtractionResult result, Reply row, AcademicNotice notice,
        IReadOnlyList<AcademicCandidate> candidates, IReadOnlyDictionary<string, AcademicOpenFragment> fragments)
    {
        var id = notice.Source.MessageId;
        if (row.Fragment is { } fragment && candidates.Count == 0 && row.Items.Length == 0 &&
            IsText(fragment.Quote, AcademicWorkflowStore.MaximumFragmentQuoteLength, multiline: true) &&
            IsText(fragment.Missing, AcademicWorkflowStore.MaximumFragmentMissingLength))
        {
            var matched = AcademicQuoteGrounding.Find(notice.Text, fragment.Quote!, AcademicWorkflowStore.MaximumFragmentQuoteLength) ??
                (notice.IsImageText
                    ? AcademicQuoteGrounding.FindInRecognizedText(notice.Text, fragment.Quote!, AcademicWorkflowStore.MaximumFragmentQuoteLength)
                    : null);
            if (IsText(matched, AcademicWorkflowStore.MaximumFragmentQuoteLength, multiline: true))
                result.NewFragments[id] = (matched, fragment.Missing!.Trim());
        }
        if (row.ResolvesFragments is { Length: > 0 } aliases && candidates.Count > 0)
        {
            var resolved = aliases.Where(alias => alias is not null && fragments.TryGetValue(alias, out var open) &&
                    open.Source.GroupId == notice.Source.GroupId)
                .Select(alias => fragments[alias!].Id).Distinct(StringComparer.Ordinal).ToArray();
            if (resolved.Length > 0) result.ResolvedFragments[id] = resolved;
        }
    }

    /// <summary>The reason given to the model with a repair re-read. Names the rule only, never quotes its reply.</summary>
    internal static string RepairFeedbackFor(DiagnosticFailure rule) => rule switch
    {
        DiagnosticFailure.ExtractionQuoteNotFound => "引文无法在原文中逐字找到。evidence、unrelated.quote 和各引文字段必须逐字复制原文片段，不得改写或拼接。",
        DiagnosticFailure.ExtractionItemText => "事项标题或文字字段为空、过长，或不是从原文得来的说法。",
        DiagnosticFailure.ExtractionFieldValue => "有字段的取值不在允许范围内，例如 kind、change、date_role，日期、时刻的格式，或 rejected_rule_id 不是本轮给出的拒收规则。",
        DiagnosticFailure.ExtractionTargetItem => "target_item 指向的已保存事项不存在，或不属于本群更早的未完成同源事项；跨群同一事项请用 change=create 并填写 same_saved_item。",
        DiagnosticFailure.ExtractionItemCount => "items 缺失，或事项数超过上限。",
        DiagnosticFailure.ExtractionDisposition => "disposition 与 items 不一致，或 decision_reason 过长。",
        DiagnosticFailure.ExtractionUnknownSource => "上次没有收到这条消息可用的回答：回答使用了不存在的消息编号，或同一条消息回答了两次。source 必须使用这里给出的编号，每条一行。",
        DiagnosticFailure.ExtractionRowCount => "上次的回答漏掉了这条消息。每条待提取消息都要恰好一行回答。",
        _ => $"回答未通过本地核验（{rule}）。"
    };

    /// <summary>A lookup is an optional retrieval hint; an invalid hint cannot discard the extracted notice.</summary>
    private static void ReadLookup(AcademicExtractionResult result, Reply row, AcademicNotice notice)
    {
        var id = notice.Source.MessageId;
        if (row.Lookup is { ValueKind: not JsonValueKind.Null } value)
        {
            try
            {
                var lookup = value.Deserialize<LookupReply>(JsonOptions);
                if (lookup is not null && AcademicLookupReply.Read(lookup.Complete, lookup.Missing, lookup.Direction, lookup.Terms,
                    () => Rejected(DiagnosticFailure.ExtractionFieldValue), lookup.WindowMinutes, lookup.MaxMessages,
                    lookup.ExpandItems) is { } request)
                {
                    if (request.ExpandItems is { Count: > 0 } rawIds)
                    {
                        var normalized = rawIds.Select(raw => ResolveCatalogItemId(notice, raw) ?? raw)
                            .Distinct(StringComparer.Ordinal).ToArray();
                        request = request with { ExpandItems = normalized };
                    }
                    result.Lookups[id] = request;
                }
            }
            catch (Exception error) when (error is JsonException or InvalidDataException)
            {
                result.Lookups[id] = new(false, AcademicInformationGap.Reference, null, []);
            }
            return;
        }
        if (row.LookupTerms is not { Length: > 0 } terms) return;
        var legacy = terms.Where(term => IsText(term, AcademicLookupReply.MaximumTermLength))
            .Select(term => term.Trim()).Distinct(StringComparer.Ordinal).Take(AcademicLookupReply.MaximumTerms).ToArray();
        if (legacy.Length > 0)
            result.Lookups[id] = new(false, AcademicInformationGap.Reference, AcademicLookupDirection.Search, legacy);
    }

    private static string AnchorRole(AcademicNotice notice, string role)
    {
        if (notice.IsFileText) return role + (notice.VisualImages.Count == 0
            ? "（这条消息只有群文件，以下为本机读取的文件正文）"
            : "（这条消息只有群文件，以下为读取的文件正文或状态。若本轮另附页面图像，可据页面核对）");
        if (!notice.IsImageText) return role;
        return role + (notice.VisualImages.Count == 0
            ? "（这条消息只有图片，以下仅为本机识别文字，可能有错字或缺漏）"
            : "（这条消息只有图片，以下为识别文字或读取状态。若本轮另附对应原图，可据原图核对）");
    }

    private static string ContextRole(AcademicNotice item)
    {
        var role = item.IsBackgroundOnlyContext ? "同群背景（仅供理解）" :
            item.IsExplicitReplyContext ? "引用回复" :
            item.LookupRole == AcademicLookupRole.Later ? "后续消息（发在本通知之后，须核对是否针对同一事项）" :
            item.IsHistoricalReferenceContext ? "历史安排（须核对本次沿用关系）" :
            item.IsExpandedContext ? "补查的同群历史（须核对事项和本次日期）" : "附近消息";
        role += item.LookupRole switch
        {
            AcademicLookupRole.Earlier => " · 往前补查",
            AcademicLookupRole.Search => " · 检索命中",
            _ => ""
        };
        return item.IsExcerpt ? role + " · 原文过长，已节选" : role;
    }

    private static Dictionary<string, ExistingTarget> AddExistingTargets(string noticeId, AcademicNotice notice,
        Dictionary<string, AcademicNotice> context, List<AiAcademicExistingItem> evidence)
    {
        var targets = new Dictionary<string, ExistingTarget>(StringComparer.Ordinal);
        var legacyCount = 0;
        foreach (var item in (notice.ExistingItems ?? []).DistinctBy(item => item.Id))
        {
            if (legacyCount == AcademicExtractionWire.MaximumExistingItemsPerNotice) break;
            if (item.IsManual && !AcademicWorkflowStore.CanReceiveSourceSchedule(item) || item.IsCompleted || item.Status == AcademicItemStatus.Cancelled ||
                item.Status == AcademicItemStatus.Dismissed && !AcademicWorkflowStore.IsLegacyReadEvent(item) ||
                !IsText(item.Value.Title, 200) || item.Value.Course is { } course && !IsText(course, 150)) continue;
            var source = context.Where(pair => pair.Value.Source.SentAtUtc <= notice.Source.SentAtUtc &&
                    item.Sources.Any(saved => saved.MessageId == pair.Value.Source.MessageId && saved.GroupId == notice.Source.GroupId &&
                        saved.SentAtUtc == pair.Value.Source.SentAtUtc))
                .OrderBy(pair => pair.Value.IsBackgroundOnlyContext).ThenByDescending(pair => pair.Value.IsExplicitReplyContext)
                .FirstOrDefault();
            if (source.Value is null) continue;
            var alias = AcademicExtractionWire.TargetId(++legacyCount);
            targets.Add(alias, new(item, source.Value));
            evidence.Add(new(noticeId, alias, source.Key, item.Value.Title,
                item.Value.Kind switch
                {
                    AcademicItemKind.Task => "task",
                    AcademicItemKind.Notice => "notice",
                    _ => "event"
                }, item.Value.Course, item.Value.Date, item.Value.Time));
        }

        // Unified catalog targeting: any authorized earlier same-group official item shown in saved_items_for_comparison
        // can be targeted directly by its catalog item_id (or short WireId) without pre-loading its old message in Round 1.
        if (!notice.Source.IsCommunity && notice.SavedItemsForComparison.Count > 0)
        {
            var wireByItemId = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var entry in notice.SavedItemsForComparison)
                if (entry.ItemId is { Length: > 0 } entryId)
                    wireByItemId.TryAdd(entryId, entry.WireId);

            foreach (var item in notice.CatalogSavedItems.Concat(notice.ExistingItems ?? []).DistinctBy(item => item.Id, StringComparer.Ordinal))
            {
                if (!wireByItemId.TryGetValue(item.Id, out var wireId)) continue;
                if (item.IsManual && !AcademicWorkflowStore.CanReceiveSourceSchedule(item) || item.IsCompleted ||
                    item.Status is not (AcademicItemStatus.Active or AcademicItemStatus.Review) && !AcademicWorkflowStore.IsLegacyReadEvent(item) ||
                    item.Value.Change != AcademicChange.Create ||
                    !IsText(item.Value.DisplayTitle ?? item.Value.Title, 200))
                    continue;
                var hasEarlierSameGroupOfficialSource = item.Sources.Any(saved =>
                    !saved.IsCommunity && saved.GroupId == notice.Source.GroupId &&
                    (saved.SentAtUtc < notice.Source.SentAtUtc ||
                        saved.SentAtUtc == notice.Source.SentAtUtc &&
                        StringComparer.Ordinal.Compare(saved.MessageId, notice.Source.MessageId) < 0));
                if (!hasEarlierSameGroupOfficialSource) continue;
                var matchedContext = context.Where(pair => pair.Value.Source.SentAtUtc <= notice.Source.SentAtUtc &&
                        item.Sources.Any(saved => saved.MessageId == pair.Value.Source.MessageId &&
                            saved.GroupId == notice.Source.GroupId && saved.SentAtUtc == pair.Value.Source.SentAtUtc))
                    .OrderBy(pair => pair.Value.IsBackgroundOnlyContext)
                    .ThenByDescending(pair => pair.Value.IsExplicitReplyContext)
                    .Select(pair => pair.Value)
                    .FirstOrDefault();
                var target = new ExistingTarget(item, matchedContext);
                targets.TryAdd(item.Id, target);
                if (!string.IsNullOrEmpty(wireId)) targets.TryAdd(wireId, target);
            }
        }
        return targets;
    }

    private sealed record ExistingTarget(AcademicItem Item, AcademicNotice? Source);

    private static bool MatchesTargetTitle(AcademicItem targetItem, string candidateTitle, string groupId) =>
        string.Equals(targetItem.Value.Title, candidateTitle, StringComparison.Ordinal) ||
        AcademicExtractionWire.CleanName(targetItem.Value.Title, 200) is { } cleanedTitle &&
            string.Equals(cleanedTitle, candidateTitle, StringComparison.Ordinal) ||
        AcademicExtractionWire.CleanName(targetItem.Value.DisplayTitle, 180) is { } cleanedDisplay &&
            string.Equals(cleanedDisplay, candidateTitle, StringComparison.Ordinal) ||
        targetItem.IsManual && AcademicWorkflowStore.CanReceiveSourceSchedule(targetItem) &&
            targetItem.PreviousValues?.Any(revision => revision.Source?.GroupId == groupId &&
                (candidateTitle == revision.Value.Title || candidateTitle == revision.Value.DisplayTitle) &&
                AcademicQuoteGrounding.Find(revision.Value.Evidence, candidateTitle, 200) is not null) == true;

    private static string? ResolveCatalogItemId(AcademicNotice notice, string? rawId)
    {
        if (string.IsNullOrWhiteSpace(rawId)) return null;
        var id = rawId.Trim();
        foreach (var saved in notice.SavedItemsForComparison)
        {
            if (saved.ItemId is null) continue;
            if (string.Equals(saved.WireId, id, StringComparison.Ordinal) ||
                string.Equals(saved.ItemId, id, StringComparison.Ordinal))
                return saved.ItemId;
        }
        return null;
    }

    private static AiEvidence BuildEvidence(string alias, AcademicNotice notice, string role)
    {
        var local = notice.Source.SentAtUtc.ToOffset(BeijingOffset);
        // The weekday is stated so the model need not compute it to resolve "周五" or "下周三".
        var weekday = "日一二三四五六"[(int)local.DayOfWeek];
        var sentAtLabel = FormattableString.Invariant($"发信时间（北京时间） {local:yyyy-MM-dd} 周{weekday} {local:HH:mm}");
        return new(alias, notice.Text, role + " · " + sentAtLabel)
        {
            QqMessageSources = [new(notice.Source.GroupId, notice.Source.GroupName, notice.Source.MessageId)],
            // Who said it: without this the model cannot tell a teacher's instruction from a classmate's remark.
            AcademicSender = AcademicExtractionWire.CleanName(notice.SenderName, AcademicExtractionWire.MaximumSenderLength),
            AcademicQqMentions = notice.QqMentions,
            AcademicLookupStatus = notice.LookupStatus,
            AcademicActivityClarificationContext = notice.ActivityClarificationContext,
            AcademicRepairFeedback = notice.RepairFeedback,
            AcademicRecheckTarget = notice.RecheckTarget,
            AcademicBackgroundGroupId = AcademicExtractionWire.BackgroundGroupId(notice.Source.GroupId),
            AcademicPriorScheduleEvidence = AcademicWorkflowStore.CatalogScheduleEvidence(notice),
            AcademicMessageOrigin = new(notice.Source.MessageId, role, sentAtLabel)
        };
    }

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

    private static AcademicCandidate? ValidateCandidate(ReplyItem? item, AcademicNotice notice,
        IReadOnlyDictionary<string, AcademicNotice>? context, IReadOnlyDictionary<string, ExistingTarget>? targets,
        string sourceAlias, IReadOnlyDictionary<string, string> relevanceRules, AcademicAdvancedOptions? advanced = null)
    {
        advanced ??= AcademicAdvancedOptions.Default;
        if (ReadCalendarCancellation(item, notice, targets, community: false) is { } cancellation)
            return ReadLayeredModel(item!, cancellation, notice, context, sourceAlias);
        item = NormalizeSavedSessionUpdate(item, notice, targets);
        if (item is { SourceOnly: true })
            return ReadLayeredModel(item, ReadMaterialFollowUp(item, notice), notice, context, sourceAlias);
        if (item is null || !IsText(item.Title, 200) || !IsText(item.Evidence, 2400, multiline: true))
            throw Rejected(DiagnosticFailure.ExtractionItemText);
        var quote = FindMainQuote(notice, item.Evidence);
        if (!IsText(quote, 2400, multiline: true))
        {
            var proposal = ReadProposalForUnmatchedSourceQuote(item, notice);
            if (proposal is not null) proposal = ReadLayeredModel(item, proposal, notice, context, sourceAlias);
            if (proposal is null && item.Change is "update" or "cancel" && item.TargetItem is { } id &&
                targets?.ContainsKey(id) == true)
            {
                proposal = ParseUnverifiedCandidate(item, notice, context, targets, relevanceRules,
                    communityOnly: false, advanced, sourceAlias);
                proposal = proposal?.RequireReview(AnchorQuoteReviewReason(notice));
            }
            if (proposal is null) throw Rejected(DiagnosticFailure.ExtractionQuoteNotFound);
            // A bad quote for the main item does not invalidate independently cited registration sessions.
            if (proposal.Kind == AcademicItemKind.Task &&
                ReadRegistrationReply(item, notice, context, sourceAlias) is { ActivityTitleGrounded: true } signup)
            {
                var suggestions = new List<AcademicScheduleProposal>();
                var sentDay = DateOnly.FromDateTime(notice.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime);
                var confirmed = ReadRegistration(signup, proposal, notice, context, sentDay, suggestions, advanced.EveningClock, sourceAlias);
                proposal = proposal with
                {
                    Registration = confirmed,
                    DateRole = AcademicDateRole.Deadline,
                    ScheduleProposals = (proposal.ScheduleProposals ?? []).AddRange(suggestions) is { IsEmpty: false } schedules
                        ? schedules : null
                };
            }
            return proposal with { ExtractionClaim = OriginalClaim(item), PendingModelReason = ExtractionModelReason(item) };
        }

        string? linkedQuote = null;
        if (item.ScheduleSource is { } scheduleAlias && context?.GetValueOrDefault(scheduleAlias) is { } scheduleNotice &&
            scheduleNotice.Source.GroupId == notice.Source.GroupId && !scheduleNotice.IsBackgroundOnlyContext &&
            !scheduleNotice.LinkedMaterialUnread && IsText(item.ScheduleEvidence, 2400, multiline: true))
        {
            linkedQuote = AcademicQuoteGrounding.Find(scheduleNotice.Text, item.ScheduleEvidence, 2400) ??
                (scheduleNotice.IsImageText || scheduleNotice.LinkedMaterial is { IsImage: true }
                    ? AcademicQuoteGrounding.FindInRecognizedText(scheduleNotice.Text, item.ScheduleEvidence, 2400) : null);
            if (!IsText(linkedQuote, 2400, multiline: true)) linkedQuote = null;
        }

        var timingEvidence = linkedQuote ?? quote;
        item = item with
        {
            Evidence = quote,
            ScheduleEvidence = linkedQuote ?? item.ScheduleEvidence,
            DateQuote = RestoreTimingQuote(item.DateQuote, timingEvidence, 48),
            TimeQuote = RestoreTimingQuote(item.TimeQuote, timingEvidence, 48),
            EndTimeQuote = RestoreTimingQuote(item.EndTimeQuote, timingEvidence, 48)
        };
        var kind = item.Kind switch
        {
            "task" => AcademicItemKind.Task,
            "event" => AcademicItemKind.Event,
            "notice" => AcademicItemKind.Notice,
            _ => throw Rejected(DiagnosticFailure.ExtractionFieldValue)
        };
        var change = item.Change switch
        {
            "create" => AcademicChange.Create,
            "update" => AcademicChange.Update,
            "cancel" => AcademicChange.Cancel,
            _ => throw Rejected(DiagnosticFailure.ExtractionFieldValue)
        };
        if (item.DateRole is not (null or "unspecified" or "deadline" or "start"))
            throw Rejected(DiagnosticFailure.ExtractionFieldValue);
        var target = item.TargetItem is { } alias ? targets?.GetValueOrDefault(alias) : null;
        if (item.TargetItem is not null &&
            (target is null || change == AcademicChange.Create || target.Item.Value.Kind != kind))
            throw Rejected(DiagnosticFailure.ExtractionTargetItem);
        var localDate = DateOnly.FromDateTime(notice.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime);
        var source = FindQuoteContext(quote, notice.Text, 0);
        var titleInNotice = AcademicQuoteGrounding.Find(quote, item.Title, 200) is not null;
        var titleCitations = ReadDisplayTitleCitations(item, sourceAlias, notice, context);
        var modelDisplayTitle = IsText(item.DisplayTitle, 180) ? item.DisplayTitle.Trim() : null;
        var occurrenceSubject = modelDisplayTitle ?? item.Title;
        var replySubject = kind == AcademicItemKind.Event && change == AcademicChange.Create
            ? ReadQuotedEventSubject(item, notice, context, titleCitations) : null;
        var approximatePeriod = kind == AcademicItemKind.Event && change == AcademicChange.Create
            ? ReadConfirmedOccurrencePeriod(notice, context, titleCitations, occurrenceSubject) : null;
        var sourcedTaskTitle = !titleInNotice && kind == AcademicItemKind.Task && change == AcademicChange.Create
            ? ReadSourcedTaskTitle(item.Title, quote, sourceAlias, titleCitations) : null;
        var sourcedNoticeTitle = !titleInNotice && kind == AcademicItemKind.Notice && change == AcademicChange.Create &&
            titleCitations is not null && IsDisplayTitle(item.Title) && !GenericTitle.IsMatch(item.Title);
        var titleGrounded = !MetadataTitle.IsMatch(item.Title) && (titleInNotice || sourcedTaskTitle is not null || sourcedNoticeTitle || replySubject is not null ||
            approximatePeriod is not null && item.Title == occurrenceSubject ||
            !GenericTitle.IsMatch(item.Title) && !ProceduralTitle.IsMatch(item.Title) && context is not null &&
                AcademicHistoricalReference.HasSubject(notice, HistoricalSubject(item), context.Values) ||
            target is not null && (target.Source is null
                ? !string.IsNullOrWhiteSpace(target.Item.Value.Evidence)
                : target.Source.Text.Contains(item.Title, StringComparison.Ordinal) ||
                  target.Item.Value.Evidence is { Length: > 0 } oldQuote && target.Source.Text.Contains(oldQuote, StringComparison.Ordinal)));
        var registration = ReadRegistrationReply(item, notice, context, sourceAlias, target?.Item);
        var contextClaimed = item.ScheduleSource is not null || item.ScheduleEvidence is not null;
        var invalidScheduleReference = contextClaimed && FindScheduleContext(item, context) is null;
        var update = change == AcademicChange.Update ? Reschedule.Match(quote) : Match.Empty;
        var restated = change == AcademicChange.Update && !contextClaimed
            ? ReadRestatedOccurrence(quote, notice.Text, localDate, target?.Item.Value) : default;
        if (restated.Date is not null &&
            (UseInferredDate(item.Date, item.DateQuote, restated) != restated.Date ||
             UseInferredTime(item.Time, item.TimeQuote, restated.Time, restated.TimeSource) != restated.Time ||
             item.EndTime is not null && (restated.EndTime is null ||
                UseInferredTime(item.EndTime, item.EndTimeQuote, restated.EndTime, restated.EndTimeSource) != restated.EndTime)))
            restated = default;
        if (restated.Date is not null) update = Match.Empty;
        var supplement = change == AcademicChange.Update && !update.Success &&
            (restated.Date is not null || target?.Source is { IsExplicitReplyContext: true, IsBackgroundOnlyContext: false }) && titleGrounded;
        var newTiming = update.Success ? source with { Offset = source.Offset + update.Index + update.Length } : source;
        var inferred = restated.Date is not null ? restated :
            ReadSchedule(quote, notice.Text, kind, supplement ? AcademicChange.Create : change, localDate, item.Title);
        if (supplement && inferred.UnrepresentableRange is null && target?.Item.Value.Date is { } oldDate && inferred.Date != oldDate)
            inferred = default;
        var unrepresentableRange = inferred.UnrepresentableRange;
        var options = unrepresentableRange is null && kind == AcademicItemKind.Event && change == AcademicChange.Create
            ? ReadDateOptions(quote, notice.Text, localDate) : null;
        if (inferred.Date is null && inferred.Wording is null && unrepresentableRange is null && options is null)
            inferred = ReadCurrentOccurrenceSchedule(item, notice.Text, kind, change, localDate);
        var verifiedDayEnd = IsVerifiedEndOfDayDeadline(item, inferred, newTiming.Clause);
        var groundedDate = verifiedDayEnd ? inferred.Date : GroundedDate(item.Date, item.DateQuote, newTiming, localDate);
        var date = groundedDate;
        if (!item.DateWasLeftBlank || restated.Date is not null)
            date ??= contextClaimed ? UseInferredDate(item.Date, null, inferred) : UseInferredDate(item.Date, item.DateQuote, inferred);
        // Where the local reading finds no date at all, a date the model cites verbatim is accepted pending an independent
        // review of the claim: a wording the reader does not know ("周天，22号") is not a failed verification. Where the
        // local reading finds a different date, a date the model cites verbatim goes to the same review, which is shown both
        // readings; a date it does not cite verbatim is still held back as before.
        var awaitsScheduleReview = false;
        var onlyClockAwaitsReview = false;
        AcademicScheduleReading? localReading = null;
        if (unrepresentableRange is not null || options is not null)
            date = null;
        else if (change == AcademicChange.Create || supplement)
        {
            if (date != inferred.Date)
            {
                var conflicting = inferred.Date is not null && groundedDate is not null;
                date = inferred.Date is null || conflicting ? groundedDate : null;
                awaitsScheduleReview = date is not null;
                if (conflicting)
                    localReading = new(inferred.Date!.Value, inferred.Time, inferred.EndTime, inferred.DateSource, inferred.TimeSource)
                    {
                        Evidence = inferred.Evidence ?? quote, Wording = inferred.Time is null ? inferred.Wording : null
                    };
            }
            if (date is null && inferred.Date is null && !item.DateWasLeftBlank && !contextClaimed &&
                QuotedUnparsedDate(item, timingEvidence, localDate) is { } spokenDate)
            {
                date = spokenDate;
                awaitsScheduleReview = true;
            }
        }
        var reviewEvening = advanced.EveningClock == AcademicEveningClock.Review && IsShortEvening(inferred.TimeSource);
        var time = date is null || reviewEvening ? null : verifiedDayEnd ? inferred.Time : GroundedTime(item.Time, item.TimeQuote, newTiming,
            allowEndOfDay: inferred.Time == AcademicClockTime.EndOfDay);
        if ((change == AcademicChange.Create || update.Success || supplement) &&
            time is not null && date == inferred.Date && time != inferred.Time)
            time = null;
        if (!reviewEvening && time is null && (!item.TimeWasLeftBlank || restated.Time is not null) && date is not null && date == inferred.Date)
            time = contextClaimed ? UseInferredTime(item.Time, null, inferred.Time, inferred.TimeSource) : UseInferredTime(item.Time, item.TimeQuote, inferred.Time, inferred.TimeSource);
        var endTime = time is null ? null : GroundedTime(item.EndTime, item.EndTimeQuote, newTiming);
        if ((change == AcademicChange.Create || update.Success || supplement) &&
            endTime is not null && date == inferred.Date && endTime != inferred.EndTime)
            endTime = null;
        if (endTime is null && !item.EndTimeWasLeftBlank && time is not null && time == inferred.Time)
            endTime = contextClaimed ? UseInferredTime(item.EndTime, null, inferred.EndTime, inferred.EndTimeSource) : UseInferredTime(item.EndTime, item.EndTimeQuote, inferred.EndTime, inferred.EndTimeSource);
        // The model's clock comes first. One the local reader confirms stands. One it cannot confirm (a wording it does not
        // know, or a conflict with its own reading) is kept only when cited verbatim as a clock, and goes to the
        // independent review with the date. An end time is kept only when confirmed locally against a local date.
        // The end time of a date waiting for the review goes to the review too, unless the user chose to drop it.
        if (awaitsScheduleReview)
            endTime = advanced.PendingEndTime == AcademicPendingEndTime.Drop ? null : endTime ?? CitedEndClock(item, timingEvidence, time);
        // "晚7点" read locally where the user chose so; "最晚7点" is a cutoff, never an evening clock.
        if (time is null && date is not null && !item.TimeWasLeftBlank && advanced.EveningClock == AcademicEveningClock.ReadLocally &&
            EveningClock(item, timingEvidence) is { } evening)
            time = evening;
        // A clock the local reader could not read at all goes to the review. For a new item or a supplement, so does a cited
        // clock where the local reader read a different one for this date: the review is shown both readings.
        if (time is null && date is not null && !item.TimeWasLeftBlank && !contextClaimed && change != AcademicChange.Cancel &&
            (inferred.Time is null || date != inferred.Date || change == AcademicChange.Create || supplement) &&
            CitedClock(item, timingEvidence, kind) is { } citedClock)
        {
            if (date == inferred.Date && inferred.Time is { } localClock && localClock != citedClock)
                localReading = new(date.Value, localClock, inferred.EndTime, inferred.DateSource, inferred.TimeSource)
                {
                    Evidence = inferred.Evidence ?? quote
                };
            time = citedClock;
            endTime = advanced.PendingEndTime == AcademicPendingEndTime.Drop ? null : CitedEndClock(item, timingEvidence, time);
            onlyClockAwaitsReview = !awaitsScheduleReview;
            awaitsScheduleReview = true;
        }
        AcademicScheduleEvidence? contextEvidence = null;
        string? contextWording = null;
        var contextNeedsReview = false;
        if (unrepresentableRange is null && options is null && change == AcademicChange.Create && titleGrounded && time is null &&
            ReadContextSchedule(item, notice, context, kind, date, registration, replySubject?.Title) is { } linked)
        {
            var linkedDate = linked.Schedule.Date;
            var addedDate = date is null && linkedDate is not null;
            var addedTime = linked.Schedule.Time is not null;
            if (linked.Schedule.UnrepresentableRange is { } linkedRange)
            {
                date = null;
                unrepresentableRange = linkedRange;
                contextEvidence = linked.Evidence;
            }
            else if (addedDate || addedTime || linked.Schedule.Wording is not null)
            {
                if (!item.DateWasLeftBlank) date ??= linkedDate;
                if (date is not null && !item.TimeWasLeftBlank) time = linked.Schedule.Time;
                if (time is not null && !item.EndTimeWasLeftBlank) endTime = linked.Schedule.EndTime;
                if (date is not null) contextEvidence = linked.Evidence;
                contextWording = linked.Schedule.Wording;
                contextNeedsReview = linked.NeedsReview;
            }
        }
        if (endTime <= time) endTime = null;
        var course = Ground(item.Course, quote, 150);
        var locationEvidence = ReadLocationEvidence(item.Location, item.LocationQuote, item.LocationSource, notice, context, notice, quote, sourceAlias);
        if (locationEvidence is null && item.LocationQuote is null && item.LocationSource is null &&
            Ground(item.Location, contextEvidence?.Quote ?? "", 200) is { } linkedLocation)
            locationEvidence = contextEvidence! with { Quote = linkedLocation };
        var location = locationEvidence is null ? null : AcademicQuoteGrounding.Find(locationEvidence.Quote, item.Location!.Trim(), 200);
        var audience = Ground(item.Audience, quote, 300) ?? GroundMentionAudience(item.Audience, notice);
        var originalDetails = Ground(item.Details, quote, 1600);
        var details = IsText(item.Summary, 1600, multiline: true) ? item.Summary.Trim() :
            IsText(item.Details, 1600, multiline: true) ? item.Details.Trim() : null;
        if (details is null && titleGrounded && approximatePeriod is not null && date is null && options is null && unrepresentableRange is null)
            details = $"{approximatePeriod}举行，具体日期和时刻未注明。";
        var addsGroundedSupplement = supplement && target is not null &&
            (date is not null && target.Item.Value.Date is null || time is not null && target.Item.Value.Time is null ||
                location is not null && location != target.Item.Value.Location ||
                details is not null && details != target.Item.Value.Details && originalDetails is not null);
        var newSchedule = newTiming.Clause[newTiming.Offset..];
        var noticeHasForbiddenDeadline = kind == AcademicItemKind.Notice &&
            (item.DateRole == "deadline" || time == AcademicClockTime.EndOfDay);
        if (noticeHasForbiddenDeadline && time == AcademicClockTime.EndOfDay)
            time = null;
        // Whether a date is a start or a cutoff is the model's call. The local wording rules only fill in a role the model
        // left open, or one for an item without a date; 24:00 is always a cutoff.
        var role = kind == AcademicItemKind.Notice || unrepresentableRange is not null ? AcademicDateRole.Unspecified :
            time == AcademicClockTime.EndOfDay || kind == AcademicItemKind.Task && registration is not null && item.DateRole == "deadline"
                ? AcademicDateRole.Deadline : (date is null ? null : item.DateRole) switch
            {
                "deadline" => AcademicDateRole.Deadline,
                "start" => AcademicDateRole.Start,
                _ => ReadDateRole(kind, change, date, source.Clause, contextEvidence?.Quote)
            };
        if (restated.Date is not null && role == AcademicDateRole.Unspecified) role = AcademicDateRole.Start;
        var optionsMismatch = item.DateOptions is { Length: > 0 } &&
            (options is null || !DateOptionsMatch(item.DateOptions, options));
        // A new message whose cited schedule differs from the saved item the model matched it to is a change, whether or
        // not it says "改到" or "推迟". The cited date passed the local check; whether this message really moves that item
        // (and is not a mere proposal) is left to the independent review, which sees the saved item next to the message.
        var reviewedChange = change == AcademicChange.Update && target is not null && !update.Success && titleGrounded &&
            date is not null && (date != target.Item.Value.Date || time is not null && time != target.Item.Value.Time);
        if (reviewedChange) { awaitsScheduleReview = true; onlyClockAwaitsReview = false; }
        // A cancellation the model reads without an explicit cancel word goes to the review with the saved item, unless the
        // user requires the word.
        var reviewedCancel = change == AcademicChange.Cancel && target is not null && titleGrounded &&
            advanced.Cancellation == AcademicCancellationJudgement.ModelThenReview && !Cancellation.IsMatch(quote);
        var resolvedSameSavedItemId = ResolveCatalogItemId(notice, item.SameSavedItem);
        var explicitCorrection = notice.Source.IsCommunity && item.ScheduleCorrection && date is not null &&
            resolvedSameSavedItemId is not null &&
            (contextEvidence is null || contextEvidence.Source == notice.Source);
        // Whether a message is tentative, a proposal or a change is the model's call (needs_review). The program holds a
        // change only where its new content cannot be checked against the original, and a cancellation without a cancel
        // word that cannot go to the review (the user requires the word, or there is no saved item to show the review).
        var changeNeedsReview = !reviewedChange && !reviewedCancel && change switch
        {
            AcademicChange.Update => update.Success
                ? date is null || ScheduleDateTokens(newSchedule).Length != 1 ||
                    (time is null && TimeToken.IsMatch(source.Clause.AsSpan(0, newTiming.Offset)))
                : !addsGroundedSupplement,
            AcademicChange.Cancel => !Cancellation.IsMatch(quote),
            // Kept: a change or cancellation returned as a new item is marked as an unresolved schedule change, which the
            // store uses to attach it to the matched card instead of creating a second, active card with the new time.
            _ => kind != AcademicItemKind.Notice && (Cancellation.IsMatch(source.Clause) ||
                !explicitCorrection && (PriorSchedule.IsMatch(source.Clause) || Reschedule.IsMatch(source.Clause)))
        };
        string? reviewRule = null;
        if (invalidScheduleReference)
            reviewRule = UnverifiedScheduleReferenceReviewReason;
        else if (noticeHasForbiddenDeadline)
            reviewRule = "纯知晓通知（notice）不应包含截止时间；若有明确截止请改判为待办（task）并核对原文。";
        else if (unrepresentableRange is not null)
            reviewRule = UnrepresentableRangeReviewReason;
        else if (!titleGrounded)
            reviewRule = UngroundedTitleReviewReason;
        else if ((target is not null && !MatchesTargetTitle(target.Item, item.Title, notice.Source.GroupId)) ||
            (target?.Source?.IsBackgroundOnlyContext == true && !titleInNotice) ||
            (change != AcademicChange.Create && target is null && course is null && GenericTitle.IsMatch(item.Title)))
            reviewRule = "这条消息没有明确说明要变更的是哪一项安排。";
        else if (changeNeedsReview)
            reviewRule = change switch
            {
                AcademicChange.Update => UngroundedUpdateReviewReason,
                AcademicChange.Cancel => "原文不足以确认这项安排已经取消。",
                _ => AcademicCandidate.UnresolvedScheduleChangeReviewReason
            };
        else if (contextNeedsReview)
            reviewRule = "日期或时刻来自关联消息，需要核对它是否适用于这项安排。";
        else if (optionsMismatch || item.Date is not null && date is null)
            reviewRule = "模型给出的日期或可选日期无法在原文中核实。";
        else if (InstructionLikeText.IsMatch(source.Clause))
            reviewRule = "原文含有类似指令的文字，请核对这项安排是否属实。";
        // Doubt words ("暂定", "如果") and a date before the message are no longer held by the program: whether the
        // arrangement is tentative or misdated is the model's call (needs_review with a concrete reason).
        else if (item.EndTime is not null && endTime is null || time is null && (item.Time is not null ||
            !item.TimeWasLeftBlank && change != AcademicChange.Cancel && (TimeToken.IsMatch(newSchedule) ||
                date is not null && date == inferred.Date && inferred.HasTimeClue)))
            reviewRule = AcademicCandidate.UngroundedTimeReviewReason;
        else if (item.DisplayTitleSources is not null && titleCitations is null)
            reviewRule = "模型给出的标题引用无法定位，请对照原文。";
        else if (IsText(item.Course, 64) && course is null || IsText(item.Audience, 96) && audience is null)
            reviewRule = "课程或适用对象未能从引用的原文直接核实，请确认。";
        else if (details is not null && HasUnverifiedSummaryTiming(details, notice.Text, contextEvidence?.Quote, approximatePeriod,
            target?.Item ?? (resolvedSameSavedItemId is { } referencedId
                ? notice.CatalogSavedItems.Concat(notice.ExistingItems ?? []).FirstOrDefault(saved => saved.Id == referencedId) : null),
            resolvedSameSavedItemId is { } comparedId
                ? notice.SavedItemsForComparison.FirstOrDefault(saved => saved.ItemId == comparedId) : null,
            localDate))
            reviewRule = "模型摘要中的时间表述未能从引用的原文直接核实，请确认。";
        // Keep the identity of the referenced event, but preserve the model's wording for display.
        var title = titleGrounded ? replySubject?.Title ?? sourcedTaskTitle ?? item.Title : item.Title;
        var wording = unrepresentableRange is null && time is null && options is null
            ? contextWording ?? (date == inferred.Date ? inferred.Wording : null) : null;
        var evidence = options?.Evidence ?? (inferred.UnrepresentableRange is not null || date == inferred.Date && (date is not null || wording is not null)
            ? inferred.Evidence : null) ?? quote;
        var displayTitle = modelDisplayTitle ?? item.Title;
        var scheduleEvidence = contextEvidence ?? (time is not null && (item.TimeQuote is not null || restated.Time is not null)
            ? new AcademicScheduleEvidence(notice.Source, evidence) : null);
        var candidate = new AcademicCandidate(title, kind, evidence, IsText(item.Course, 64) ? item.Course.Trim() : null, date,
            time, location, item.NeedsReview, change, details, endTime, IsText(item.Audience, 96) ? item.Audience.Trim() : null,
            scheduleEvidence, displayTitle == title ? null : displayTitle, target is not null && date is null ? null : role, options?.Dates)
        {
            SubjectEvidence = replySubject?.Evidence,
            LocationEvidence = locationEvidence,
            ConflictingSavedLocation = locationEvidence is not null && IsText(item.ConflictingSavedLocation, 200)
                ? item.ConflictingSavedLocation : null,
            SameSavedItemId = change == AcademicChange.Create ? resolvedSameSavedItemId : null,
            RequiredAfterDecline = titleGrounded && IsRequiredAfterDecline(item, notice, resolvedSameSavedItemId, quote),
            UnresolvedRescheduledRegistrationSession = NeedsSessionTarget(item, notice, target?.Item),
            ExplicitScheduleCorrection = explicitCorrection,
            ScheduleChangeAffectsPlans = item.ScheduleChangeAffectsPlans && date is not null &&
                (explicitCorrection || change == AcademicChange.Update && target is not null),
            // A first reading whose mark fails the fact check is sent back once; the re-read keeps the card visible.
            ModelUnrelated = ReadModelUnrelated(item, notice, repairable: !notice.Source.IsCommunity && notice.RepairFeedback is null),
            GroupCourse = GroundGroupCourse(item.GroupCourse, notice),
            ScheduleWording = wording,
            UnrepresentableRange = unrepresentableRange,
            TargetItemId = target?.Item.Id
        };
        candidate = ReadLayeredModel(item, candidate, notice, context, sourceAlias);
        if (reviewRule is null || date is null && options is null && reviewRule == UngroundedDateReviewReason)
            candidate = candidate with { LearnedRelevance = ReadLearnedRelevance(item, notice, candidate, relevanceRules) };
        // "中午前" as 12:00 where the user chose so; the wording is otherwise kept as written.
        if (advanced.NoonWording == AcademicNoonWording.Noon && candidate is { Date: not null, Time: null, ScheduleWording: { } noonWording } &&
            noonWording.Contains("中午", StringComparison.Ordinal))
            candidate = candidate with { Time = new TimeOnly(12, 0), ScheduleWording = null };
        candidate = AttachModelScheduleProposals(item, candidate, registration, notice, context, localDate, titleGrounded, invalidScheduleReference, reviewRule, advanced.EveningClock, sourceAlias, target?.Item);
        if (candidate.ReviewReasonOrigin == AcademicReviewReasonOrigin.Rule)
            candidate = candidate with { ExtractionClaim = OriginalClaim(item) };
        if (reviewedCancel)
        {
            candidate = candidate with { AwaitsScheduleReview = true };
            if (reviewRule is null && !item.NeedsReview) return candidate.RequireReview(PendingCancellationReviewReason);
        }
        if (awaitsScheduleReview && candidate.Date is not null)
        {
            // Until the independent review answers, the claim is held for review; the review clears this reason only.
            candidate = candidate with
            {
                AwaitsScheduleReview = true, OnlyClockAwaitsReview = onlyClockAwaitsReview,
                // Where the local reader read the date or clock differently, the review is shown both readings.
                ScheduleReadings = localReading is null ? null : new(
                    new(candidate.Date.Value, candidate.Time, candidate.EndTime,
                        IsText(item.DateQuote, 48) ? item.DateQuote.Trim() : null,
                        candidate.Time is not null && IsText(item.TimeQuote, 48) ? item.TimeQuote.Trim() : null),
                    localReading)
            };
            if (reviewRule is null && !item.NeedsReview) return candidate.RequireReview(PendingScheduleReviewReason);
        }
        if (ExtractionModelReason(item) is { } modelReason)
            candidate = candidate.ReviewReasonOrigin == AcademicReviewReasonOrigin.Rule
                ? candidate with { PendingModelReason = modelReason }
                : candidate.RequireModelReview(modelReason);
        if (reviewRule is not null) return candidate.RequireReview(reviewRule) with { ExtractionClaim = OriginalClaim(item) };
        if (candidate.ReviewReason is not null) return candidate;
        return item.NeedsReview ? candidate.RequireReview("模型将这项安排标为待确认，但没有给出可用的具体原因，请核对原文。") : candidate;
    }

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

    /// <summary>
    /// Lightweight structural parser used when the rule group disables local program verification: accepts the model's
    /// extracted title, dates, times and summary without strict verbatim-quote or regex rejections while preserving
    /// storage invariants and source-mode authority fences.
    /// </summary>
    private static string? FindMainQuote(AcademicNotice notice, string quote)
    {
        var text = AcademicMediaText.WithoutVisualOnlyStatus(notice.Text);
        return text is null ? null : AcademicQuoteGrounding.Find(text, quote, 2400) ??
            (notice.IsImageText ? AcademicQuoteGrounding.FindInRecognizedText(text, quote, 2400) : null);
    }

    private static AcademicCandidate? ParseUnverifiedCandidate(ReplyItem? item, AcademicNotice notice,
        IReadOnlyDictionary<string, AcademicNotice>? context, IReadOnlyDictionary<string, ExistingTarget>? targets,
        IReadOnlyDictionary<string, string> relevanceRules, bool communityOnly,
        AcademicAdvancedOptions? advanced = null, string? sourceAlias = null)
    {
        advanced ??= AcademicAdvancedOptions.Default;
        if (item is null) return null;
        if (ReadCalendarCancellation(item, notice, targets, communityOnly) is { } cancellation)
            return ReadLayeredModel(item!, cancellation, notice, context, sourceAlias);
        item = NormalizeSavedSessionUpdate(item, notice, targets);
        if (item.SourceOnly) return ReadMaterialFollowUp(item, notice);
        var title = AcademicProcessingLedgerBuilder.CleanSingleLine(item.Title, 200);
        if (string.IsNullOrWhiteSpace(title)) return null;
        var kind = item.Kind switch
        {
            "event" => AcademicItemKind.Event,
            "notice" => AcademicItemKind.Notice,
            "task" => AcademicItemKind.Task,
            _ => AcademicItemKind.Task
        };
        var change = communityOnly ? AcademicChange.Create : item.Change switch
        {
            "update" => AcademicChange.Update,
            "cancel" => AcademicChange.Cancel,
            _ => AcademicChange.Create
        };
        var target = !communityOnly && change != AcademicChange.Create && item.TargetItem is { } targetAlias
            ? targets?.GetValueOrDefault(targetAlias) : null;
        if (target is not null && target.Item.Value.Kind != kind) target = null;

        var sourceText = AcademicMediaText.WithoutVisualOnlyStatus(notice.Text);
        var modelEvidence = CleanMultilineCap(AcademicMediaText.WithoutVisualOnlyStatus(item.Evidence), 2400);
        var groundedEvidence = sourceText is not null && IsText(item.Evidence, 2400, multiline: true)
            ? AcademicQuoteGrounding.Find(sourceText, item.Evidence, 2400) ??
                (notice.IsImageText ? AcademicQuoteGrounding.FindInRecognizedText(sourceText, item.Evidence, 2400) : null)
            : null;
        // Where the model's quote is not in the message, the evidence follows the user's choice: the model's quote as
        // written, the whole message instead, or the model's quote marked as not found in the original.
        var evidence = groundedEvidence ?? (advanced.UnverifiedQuoteDisplay == AcademicUnverifiedQuoteDisplay.WholeMessage
            ? CleanMultilineCap(sourceText, 2400) ?? modelEvidence
            : modelEvidence ?? CleanMultilineCap(sourceText, 2400)) ?? title;
        var visualOnly = sourceText is null && (notice.IsImageText || notice.IsFileText) && notice.VisualImages.Count > 0;
        var evidenceUnverified = visualOnly || groundedEvidence is null &&
            advanced.UnverifiedQuoteDisplay == AcademicUnverifiedQuoteDisplay.MarkUnverified &&
            !notice.Text.Contains(evidence, StringComparison.Ordinal);

        DateOnly? date = !string.IsNullOrWhiteSpace(item.Date) &&
            DateOnly.TryParseExact(item.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate)
            ? parsedDate : null;
        var time = date is null ? null : ParseModelTime(item.Time, allowEndOfDay: kind == AcademicItemKind.Task);
        if (kind == AcademicItemKind.Notice && time == AcademicClockTime.EndOfDay) time = null;
        var endTime = time is null || time == AcademicClockTime.EndOfDay ? null : ParseModelTime(item.EndTime, allowEndOfDay: false);
        if (endTime <= time) endTime = null;

        ImmutableArray<DateOnly>? dateOptions = null;
        if (date is null && item.DateOptions is { Length: >= 2 } rawOptions)
        {
            var parsedOptions = rawOptions
                .Select(option => !string.IsNullOrWhiteSpace(option?.Date) &&
                    DateOnly.TryParseExact(option.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                    ? d : (DateOnly?)null)
                .OfType<DateOnly>()
                .Distinct()
                .Order()
                .Take(MaximumDateOptions)
                .ToImmutableArray();
            if (parsedOptions.Length >= 2) dateOptions = parsedOptions;
        }

        var role = kind == AcademicItemKind.Notice ? AcademicDateRole.Unspecified : item.DateRole switch
        {
            "deadline" => AcademicDateRole.Deadline,
            "start" => AcademicDateRole.Start,
            "unspecified" => AcademicDateRole.Unspecified,
            _ when date is not null && kind == AcademicItemKind.Task => AcademicDateRole.Deadline,
            _ when date is not null && kind == AcademicItemKind.Event => AcademicDateRole.Start,
            _ => AcademicDateRole.Unspecified
        };

        var displayTitle = AcademicProcessingLedgerBuilder.CleanSingleLine(item.DisplayTitle, 180);
        if (displayTitle == title) displayTitle = null;
        var course = AcademicProcessingLedgerBuilder.CleanSingleLine(item.Course, 150);
        var location = AcademicProcessingLedgerBuilder.CleanSingleLine(item.Location, 200);
        var audience = AcademicProcessingLedgerBuilder.CleanSingleLine(item.Audience, 300);
        var details = CleanMultilineCap(AcademicMediaText.WithoutVisualOnlyStatus(item.Summary), 1600) ??
            CleanMultilineCap(AcademicMediaText.WithoutVisualOnlyStatus(item.Details), 1600) ??
            (visualOnly ? CleanMultilineCap(modelEvidence, 1600) : null);

        AcademicScheduleEvidence? scheduleEvidence = null;
        if (date is not null || dateOptions is not null)
        {
            if (item.ScheduleSource is { } scheduleAlias && context?.GetValueOrDefault(scheduleAlias) is { } linked &&
                linked.Source.GroupId == notice.Source.GroupId && !linked.IsBackgroundOnlyContext && !linked.LinkedMaterialUnread &&
                IsText(item.ScheduleEvidence, 2400, multiline: true) &&
                AcademicQuoteGrounding.Find(linked.Text, item.ScheduleEvidence, 2400) is { } linkedQuote)
            {
                scheduleEvidence = new AcademicScheduleEvidence(linked.Source, linkedQuote) { LinkedMaterial = linked.LinkedMaterial };
            }
            else if (sourceText?.Contains(evidence, StringComparison.Ordinal) == true)
            {
                scheduleEvidence = new AcademicScheduleEvidence(notice.Source, evidence);
            }
        }

        AcademicScheduleEvidence? locationEvidence = null;
        if (location is not null)
        {
            if (item.LocationSource is { } locationAlias && context?.GetValueOrDefault(locationAlias) is { } linkedLoc &&
                linkedLoc.Source.GroupId == notice.Source.GroupId && !linkedLoc.IsBackgroundOnlyContext && !linkedLoc.LinkedMaterialUnread &&
                IsText(item.LocationQuote, 600, multiline: true) &&
                AcademicQuoteGrounding.Find(linkedLoc.Text, item.LocationQuote, 600) is { } locQuote &&
                locQuote.Contains(location, StringComparison.Ordinal))
            {
                locationEvidence = new AcademicScheduleEvidence(linkedLoc.Source, locQuote) { LinkedMaterial = linkedLoc.LinkedMaterial };
            }
            else if (IsText(item.LocationQuote, 600, multiline: true) &&
                AcademicQuoteGrounding.Find(notice.Text, item.LocationQuote, 600) is { } ownLocQuote &&
                ownLocQuote.Contains(location, StringComparison.Ordinal))
            {
                locationEvidence = new AcademicScheduleEvidence(notice.Source, ownLocQuote);
            }
        }

        string? reviewReason = null;
        AcademicReviewReasonOrigin? reviewOrigin = null;
        if (item.NeedsReview)
        {
            var cleanedReason = AcademicProcessingLedgerBuilder.CleanSingleLine(item.ReviewReason, AcademicCandidate.MaximumReviewReasonLength);
            reviewReason = !string.IsNullOrWhiteSpace(cleanedReason) && !ContainsCitation(cleanedReason)
                ? cleanedReason
                : "模型将这项安排标为待确认，请核对原文。";
            reviewOrigin = AcademicReviewReasonOrigin.Model;
        }

        var resolvedSameSavedItemId = ResolveCatalogItemId(notice, item.SameSavedItem);
        var candidate = new AcademicCandidate(title, kind, evidence, course, date, time, location,
            NeedsReview: item.NeedsReview, change, details, endTime, audience, scheduleEvidence, displayTitle,
            target is not null && date is null ? null : role, dateOptions)
        {
            LocationEvidence = locationEvidence,
            ConflictingSavedLocation = locationEvidence is not null && IsText(item.ConflictingSavedLocation, 200)
                ? item.ConflictingSavedLocation : null,
            SameSavedItemId = change == AcademicChange.Create ? resolvedSameSavedItemId : null,
            RequiredAfterDecline = IsRequiredAfterDecline(item, notice, resolvedSameSavedItemId, groundedEvidence),
            UnresolvedRescheduledRegistrationSession = NeedsSessionTarget(item, notice, target?.Item),
            ExplicitScheduleCorrection = communityOnly && item.Change == "update" && item.TargetItem is null &&
                date is not null && groundedEvidence is not null && (scheduleEvidence is null || scheduleEvidence.Source == notice.Source),
            ScheduleChangeAffectsPlans = item.ScheduleChangeAffectsPlans && item.Change == "update" &&
                date is not null && groundedEvidence is not null && (target is not null ||
                    communityOnly && item.TargetItem is null && ResolveCatalogItemId(notice, item.SameSavedItem) is not null),
            ModelUnrelated = ReadModelUnrelated(item, notice, repairable: false),
            GroupCourse = GroundGroupCourse(item.GroupCourse, notice),
            TargetItemId = target?.Item.Id,
            ReviewReason = reviewReason,
            ReviewReasonOrigin = reviewOrigin,
            EvidenceUnverified = evidenceUnverified
        };
        candidate = ReadLayeredModel(item, candidate, notice, context, sourceAlias);
        candidate = candidate with { LearnedRelevance = ReadLearnedRelevance(item, notice, candidate, relevanceRules) };
        if (item.Registration is not null && sourceAlias is not null)
        {
            var proposals = new List<AcademicScheduleProposal>();
            var registration = ReadRegistration(ReadRegistrationReply(item, notice, context, sourceAlias, target?.Item), candidate, notice, context,
                DateOnly.FromDateTime(notice.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime), proposals, advanced.EveningClock, sourceAlias, target?.Item.Value.Registration);
            candidate = candidate with { Registration = registration,
                ScheduleProposals = proposals.Count == 0 ? null : proposals.ToImmutableArray() };
        }
        if (item.Date is not null && date is null || item.Time is not null && time is null || item.EndTime is not null && endTime is null)
            candidate = candidate.RequireReview("提取的时间无法直接写入日程，请结合原文核实。") with { ExtractionClaim = OriginalClaim(item) };
        return candidate;
    }

    private static string? CleanMultilineCap(string? raw, int max)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var cleaned = string.Concat(raw.Trim().Where(ch => ch != '\0' && (!char.IsControl(ch) || ch is '\r' or '\n' or '\t'))).Trim();
        if (cleaned.Length == 0) return null;
        var cut = cleaned.Length <= max ? cleaned.Length : char.IsHighSurrogate(cleaned[max - 1]) ? max - 1 : max;
        return cleaned[..cut];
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

    private static bool HasUnverifiedSummaryTiming(string summary, string original, string? context, string? approximatePeriod,
        AcademicItem? referencedSavedItem = null, AcademicSavedItemComparison? referencedComparison = null, DateOnly localDate = default)
    {
        var preciseTokens = DateToken.Matches(summary).Concat(TimeToken.Matches(summary)).Select(match => match.Value);
        var broadTokens = BroadSchedulePeriod.Matches(DateToken.Replace(summary, "")).Select(match => match.Value);
        return preciseTokens.Any(token => AcademicQuoteGrounding.Find(original, token, 64) is null &&
                   (context is null || AcademicQuoteGrounding.Find(context, token, 64) is null) &&
                   !MatchesReferencedSavedTiming(token, referencedSavedItem, referencedComparison, localDate)) ||
            broadTokens.Any(token => !original.Contains(token, StringComparison.Ordinal) &&
                context?.Contains(token, StringComparison.Ordinal) != true &&
                approximatePeriod?.Contains(token, StringComparison.Ordinal) != true &&
                !MatchesReferencedSavedBroadTiming(token, referencedSavedItem, referencedComparison));
    }

    private static bool MatchesReferencedSavedTiming(string token, AcademicItem? savedItem,
        AcademicSavedItemComparison? comparison, DateOnly localDate)
    {
        if (savedItem is null && comparison is null) return false;
        if (savedItem is not null)
        {
            var value = savedItem.Value;
            foreach (var text in SavedItemTimingTexts(value))
                if (AcademicQuoteGrounding.Find(text, token, 64) is not null)
                    return true;
        }
        var anchorDay = localDate == default && savedItem?.Sources.FirstOrDefault() is { } firstSource
            ? DateOnly.FromDateTime(firstSource.SentAtUtc.ToOffset(BeijingOffset).DateTime)
            : localDate;
        if (anchorDay != default && AbsoluteDate.IsMatch(token) && ParseDate(token, anchorDay) is { } parsedDate)
        {
            if (savedItem is not null && SavedItemHasDate(savedItem, parsedDate)) return true;
            if (comparison is not null && (comparison.Date == parsedDate || comparison.Session?.Date == parsedDate ||
                    comparison.UserTimedSessions.Any(session => session.Date == parsedDate)))
                return true;
        }
        if (ParseTime(token, allowEndOfDay: true) is { } parsedTime)
        {
            if (savedItem is not null && SavedItemHasTime(savedItem, parsedTime)) return true;
            if (comparison is not null && (comparison.Time == parsedTime || comparison.EndTime == parsedTime ||
                    comparison.Session is { } session && (session.Time == parsedTime || session.EndTime == parsedTime) ||
                    comparison.UserTimedSessions.Any(s => s.Time == parsedTime || s.EndTime == parsedTime)))
                return true;
        }
        return false;
    }

    private static bool MatchesReferencedSavedBroadTiming(string token, AcademicItem? savedItem,
        AcademicSavedItemComparison? comparison)
    {
        if (savedItem is not null)
        {
            foreach (var text in SavedItemTimingTexts(savedItem.Value))
                if (text.Contains(token, StringComparison.Ordinal))
                    return true;
        }
        return comparison?.TimeWording?.Contains(token, StringComparison.Ordinal) == true;
    }

    private static IEnumerable<string> SavedItemTimingTexts(AcademicCandidate value)
    {
        if (!value.EvidenceUnverified && !string.IsNullOrWhiteSpace(value.Evidence)) yield return value.Evidence;
        if (value.ScheduleEvidence is { Quote.Length: > 0 } scheduleEvidence) yield return scheduleEvidence.Quote;
        if (!string.IsNullOrWhiteSpace(value.Details)) yield return value.Details;
        if (!string.IsNullOrWhiteSpace(value.ScheduleWording)) yield return value.ScheduleWording;
        if (value.Registration is { } registration)
        {
            foreach (var session in registration.GetSessions())
            {
                if (!string.IsNullOrWhiteSpace(session.Evidence.Quote)) yield return session.Evidence.Quote;
                if (!string.IsNullOrWhiteSpace(session.ScheduleWording)) yield return session.ScheduleWording;
            }
        }
    }

    private static bool SavedItemHasDate(AcademicItem item, DateOnly date)
    {
        var value = item.Value;
        if (value.Date == date) return true;
        if (value.DateOptions is { IsDefaultOrEmpty: false } options && options.Contains(date)) return true;
        if (value.LayeredText is { KeyDates.IsDefaultOrEmpty: false } layered &&
            layered.KeyDates.Any(entry => entry.Date == date)) return true;
        return item.GetRegistrationSessions().Any(session => session.Date == date);
    }

    private static bool SavedItemHasTime(AcademicItem item, TimeOnly time)
    {
        var value = item.Value;
        if (value.Time == time || value.EndTime == time) return true;
        return item.GetRegistrationSessions().Any(session => session.Time == time || session.EndTime == time);
    }

    private static ContextSchedule? ReadContextSchedule(ReplyItem item, AcademicNotice notice,
        IReadOnlyDictionary<string, AcademicNotice>? context, AcademicItemKind kind, DateOnly? existingDate,
        RegistrationReply? registration = null, string? replySubject = null)
    {
        if (context is null || FindScheduleContext(item, context) is not { } linked) return null;
        var quote = item.ScheduleEvidence!;
        var currentLocation = Ground(item.Location, item.Evidence, 200);
        var subject = linked.IsHistoricalReferenceContext ? HistoricalSubject(item) :
            linked.LinkedMaterial is not null ? registration?.ActivityTitle ?? replySubject ?? item.Title :
            linked.IsExplicitReplyContext && replySubject is not null ? replySubject : item.Title;
        if (replySubject is not null && linked.IsExplicitReplyContext && currentLocation is not null &&
            !linked.Text.Contains(currentLocation, StringComparison.Ordinal)) return null;
        // In a verified reply to a registration notice, the deadline clause can omit the activity's name.
        // Keep the reply's session time separate and only accept a uniquely identified cutoff in the original notice.
        var schedule = kind == AcademicItemKind.Task && item.DateRole == "deadline" && linked == registration?.ReplyOriginal &&
            ScheduleDateTokens(linked.Text).Where(token => IsTaskDeadline(linked.Text, token)).Take(2).ToArray() is [var cutoff] &&
            quote.Contains(cutoff.Value, StringComparison.Ordinal) && DeadlineStatement.IsMatch(quote)
            ? ReadSchedule(quote, quote, kind, AcademicChange.Create,
                DateOnly.FromDateTime(linked.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime))
            : ReadLinkedSchedule(notice, linked, subject, quote, kind, existingDate, currentLocation, item.Evidence,
                fromReply: replySubject is not null);
        if (schedule.Date is null || existingDate is not null && schedule.Date != existingDate) return null;
        var anchorDay = DateOnly.FromDateTime(notice.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime);
        if (schedule.Date < anchorDay || existingDate is null &&
            UseInferredDate(item.Date, item.DateQuote, schedule) != schedule.Date) return null;
        if (schedule.UnrepresentableRange is not null)
            return new(schedule, new(linked.Source, schedule.Evidence ?? quote) { LinkedMaterial = linked.LinkedMaterial }, true);

        foreach (var other in context.Values)
        {
            if (ReferenceEquals(linked, other)) continue;
            if (replySubject is not null && currentLocation is not null && other.LinkedMaterial is not null &&
                !other.LinkedMaterialUnread && other.Source == linked.Source &&
                HasCompetingVenueSchedule(other.Text, currentLocation, schedule, anchorDay)) return null;
            if (linked.IsHistoricalReferenceContext && other.IsHistoricalReferenceContext)
            {
                var alternatives = HistoricalSchedules(notice, other, subject, kind, existingDate, currentLocation, item.Evidence);
                if (alternatives.Any(competing => competing.Time != schedule.Time || competing.EndTime != schedule.EndTime ||
                    currentLocation is null && item.Location is { Length: > 0 } location &&
                    competing.Evidence?.Contains(location, StringComparison.Ordinal) != true)) return null;
                continue;
            }
            var alternative = FindQuoteContext(subject, other.Text, 0).Clause.Trim();
            if (alternative.Length == 0) alternative = other.Text.Trim();
            if (!IsText(alternative, 2400, multiline: true)) continue;
            var competing = ReadLinkedSchedule(notice, other, subject, alternative, kind, existingDate, currentLocation,
                fromReply: replySubject is not null);
            if (competing.Date is not null && (competing.Date != schedule.Date ||
                competing.Time is not null && schedule.Time is not null && competing.Time != schedule.Time)) return null;
        }

        var time = UseInferredTime(item.Time, item.TimeQuote, schedule.Time, schedule.TimeSource);
        var endTime = time is null ? null : UseInferredTime(item.EndTime, item.EndTimeQuote, schedule.EndTime, schedule.EndTimeSource);
        var evidence = schedule.Evidence ?? quote;
        return new(schedule with { Time = time, EndTime = endTime },
            new(linked.Source, evidence) { LinkedMaterial = linked.LinkedMaterial },
            IsUncertainQuote(quote, linked.Text) || Uncertain.IsMatch(evidence) || time is null && schedule.HasTimeClue);
    }

    private static AcademicNotice? FindScheduleContext(ReplyItem item, IReadOnlyDictionary<string, AcademicNotice>? context) =>
        context is not null && item.ScheduleSource is { } id && context.TryGetValue(id, out var linked) &&
        !linked.IsBackgroundOnlyContext && !linked.LinkedMaterialUnread &&
        IsText(item.ScheduleEvidence, 2400, multiline: true) && linked.Text.Contains(item.ScheduleEvidence, StringComparison.Ordinal)
            ? linked : null;

    private static ScheduleEvidence ReadLinkedSchedule(AcademicNotice notice, AcademicNotice linked, string title,
        string quote, AcademicItemKind kind, DateOnly? existingDate, string? currentLocation = null, string? currentEvidence = null,
        bool fromReply = false)
    {
        if (linked.IsBackgroundOnlyContext) return default;
        if (linked.LinkedMaterial is not null)
            return ReadLinkedMaterialSchedule(notice, linked, title, quote, kind, fromReply, currentLocation);
        if (linked.IsHistoricalReferenceContext)
        {
            var choices = HistoricalSchedules(notice, linked, title, kind, existingDate, currentLocation, currentEvidence);
            // The model cannot select one of several equally plausible sessions by quoting just its clock.
            return choices is [var only] && only.Evidence?.Contains(quote, StringComparison.Ordinal) == true ? only : default;
        }
        if (linked.IsExpandedContext)
            return ReadExpandedSameGroupSchedule(notice, linked, title, quote, kind, existingDate, currentLocation);
        var samePublisher = notice.Source.PublisherKey is { Length: > 0 } publisher && publisher == linked.Source.PublisherKey;
        var separation = linked.Source.SentAtUtc - notice.Source.SentAtUtc;
        var closeContinuation = separation >= TimeSpan.Zero && separation <= TimeSpan.FromMinutes(2);
        var linkedTopic = linked.Source.GroupId == notice.Source.GroupId
            ? AcademicQuoteGrounding.Find(quote, title, 200) ?? title : title;
        var named = title.Length >= 4 && !GenericTitle.IsMatch(title) && !ProceduralTitle.IsMatch(title) &&
            ContainsTopic(quote, linkedTopic);
        var bare = IsTimingPhrase(linked.Text);
        if (!linked.IsExplicitReplyContext && (!samePublisher || separation.Duration() > TimeSpan.FromMinutes(15) ||
            !named && !closeContinuation) || !named && !bare)
            return default;

        var topicQuote = named ? linkedTopic : quote;
        var topic = FindQuoteContext(topicQuote, linked.Text, 0);
        var clause = topic.Clause;
        if (SeparateItem.IsMatch(clause) || PriorSchedule.IsMatch(clause) || Reschedule.IsMatch(clause) || Cancellation.IsMatch(clause))
            return default;
        var localDate = DateOnly.FromDateTime(linked.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime);
        var schedule = ReadSchedule(topicQuote, linked.Text, kind, AcademicChange.Create, localDate);
        if (schedule.Date is not null)
            return !named || HasConnectedTopicTiming(schedule.Evidence ?? topicQuote, topicQuote, schedule) ? schedule : default;
        if (existingDate is null) return default;

        var timing = named ? IncludeLabeledScheduleLines(topic, linked.Text).Clause : quote;
        var clock = TimeToken.Matches(timing);
        if (clock.Count != 1 || DateToken.IsMatch(timing) || kind == AcademicItemKind.Task &&
            !DeadlinePrefix.IsMatch(timing.AsSpan(0, clock[0].Index)) && !DeadlineSuffix.IsMatch(timing.AsSpan(clock[0].Index + clock[0].Length)))
            return default;
        schedule = new(existingDate, null, ParseTime(clock[0].Value), clock[0].Value, null, null, timing.Trim(), true);
        return !named || HasConnectedTopicTiming(timing, topicQuote, schedule) ? schedule : default;
    }

    private static bool HasConnectedTopicTiming(string evidence, string title, ScheduleEvidence schedule)
    {
        var topic = evidence.IndexOf(title, StringComparison.Ordinal);
        if (topic < 0) return false;
        var start = topic;
        var end = topic + title.Length;
        foreach (var token in new[] { schedule.DateSource, schedule.TimeSource, schedule.EndTimeSource })
        {
            if (token is null) continue;
            var offset = evidence.IndexOf(token, StringComparison.Ordinal);
            if (offset < 0) return false;
            start = Math.Min(start, offset);
            end = Math.Max(end, offset + token.Length);
        }
        return IsTimingPhrase(evidence[start..end].Remove(topic - start, title.Length));
    }

    private static bool IsTimingPhrase(string text) => ContextScheduleWords.IsMatch(
        DayPeriod.Replace(DateToken.Replace(TimeToken.Replace(text, " "), " "), " "));

    private static bool ContainsTopic(string quote, string title)
    {
        var index = quote.IndexOf(title, StringComparison.Ordinal);
        if (index < 0) return false;
        var end = index + title.Length;
        return !(index > 0 && char.IsAsciiLetterOrDigit(title[0]) && char.IsAsciiLetterOrDigit(quote[index - 1])) &&
            !(end < quote.Length && char.IsAsciiLetterOrDigit(title[^1]) && char.IsAsciiLetterOrDigit(quote[end]));
    }

    private readonly record struct ContextSchedule(ScheduleEvidence Schedule, AcademicScheduleEvidence Evidence, bool NeedsReview);

    internal static bool HasUnrepresentableScheduleRange(AcademicCandidate candidate, DateTimeOffset sourceSentAtUtc)
    {
        if (!IsText(candidate.Evidence, 2400, multiline: true)) return false;
        var day = DateOnly.FromDateTime(sourceSentAtUtc.ToOffset(BeijingOffset).DateTime);
        return ReadSchedule(candidate.Evidence, candidate.Evidence, candidate.Kind, candidate.Change, day, candidate.Title)
            .UnrepresentableRange is not null;
    }

    // A supplement may restate the saved start while adding a venue. Read only a passage
    // naming that occurrence. Another activity in the same notice cannot supply its clock.
    private static ScheduleEvidence ReadRestatedOccurrence(string quote, string message, DateOnly localDate, AcademicCandidate? previous)
    {
        if (previous is not { Kind: AcademicItemKind.Event, Date: { } date, Time: { } time } ||
            previous.DateOptions is not null || previous.UnrepresentableRange is not null) return default;
        var clause = FindQuoteContext(quote, message, 0).Clause;
        if (PriorSchedule.IsMatch(clause) || Reschedule.IsMatch(VenueChange.Replace(clause, "")) || Cancellation.IsMatch(clause) ||
            ProposedChange.IsMatch(clause) || HasDoubtfulSchedule(clause) || SeparateItem.IsMatch(clause)) return default;
        var schedule = ReadSchedule(quote, message, AcademicItemKind.Event, AcademicChange.Create, localDate, previous.Title);
        if (schedule.Date != date || schedule.Time != time || schedule.UnrepresentableRange is not null ||
            schedule.DateSource is null || schedule.TimeSource is null ||
            schedule.EndTime is { } end && previous.EndTime is { } oldEnd && end != oldEnd) return default;
        foreach (var segment in quote.Split(SegmentBreaks, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            if ((ContainsTopic(segment, previous.Title) || previous.DisplayTitle is { Length: > 0 } display && ContainsTopic(segment, display)) &&
                segment.Contains(schedule.DateSource, StringComparison.Ordinal) && segment.Contains(schedule.TimeSource, StringComparison.Ordinal))
                return schedule with { Evidence = quote };
        return default;
    }

    /// <summary>Recovers scheduling data from the original notice. The caller protects user decisions.</summary>
    public static AcademicCandidate RecoverGroundedSchedule(AcademicCandidate candidate, AcademicNotice notice) =>
        RecoverGroundedSchedule(candidate, notice, null);

    internal static AcademicCandidate RecoverGroundedSchedule(AcademicCandidate candidate, AcademicNotice notice,
        AcademicCandidate? previous)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(notice);
        if (!IsText(candidate.Evidence, 2400, multiline: true) || candidate.Change == AcademicChange.Cancel ||
            candidate is { Kind: AcademicItemKind.Task, Registration: not null, Date: null } ||
            !notice.Text.Contains(candidate.Evidence, StringComparison.Ordinal)) return candidate;
        var localDate = DateOnly.FromDateTime(notice.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime);
        if (candidate is { Kind: AcademicItemKind.Event, Change: AcademicChange.Update, Time: null,
            ReviewReasonOrigin: AcademicReviewReasonOrigin.Rule, ReviewReason: UngroundedUpdateReviewReason } &&
            ReadRestatedOccurrence(candidate.Evidence, notice.Text, localDate, previous) is { Date: { } day, Time: { } start } restated &&
            (candidate.Date is null || candidate.Date == day) && candidate.DateOptions is null && candidate.UnrepresentableRange is null)
            return candidate with { Date = day, Time = start, EndTime = restated.EndTime, DateRole = AcademicDateRole.Start,
                ScheduleWording = null, ScheduleEvidence = new(notice.Source, candidate.Evidence),
                ReviewReason = "本条通知重申了原事项的开始时间，请核对补充内容。" };
        var schedule = ReadSchedule(candidate.Evidence, notice.Text, candidate.Kind, candidate.Change, localDate, candidate.Title);
        if (schedule.UnrepresentableRange is { } range)
        {
            return (candidate with
            {
                Date = null, Time = null, EndTime = null, DateOptions = null, ScheduleWording = null,
                DateRole = AcademicDateRole.Unspecified, Evidence = schedule.Evidence ?? candidate.Evidence,
                UnrepresentableRange = range
            }).RequireReview(UnrepresentableRangeReviewReason);
        }
        if (candidate.UnrepresentableRange is not null) return candidate;
        if (candidate.Kind == AcademicItemKind.Event && candidate.Change == AcademicChange.Create &&
            candidate.Date is null && candidate.DateOptions is null && ReadDateOptions(candidate.Evidence, notice.Text, localDate) is { } options)
            return candidate with { DateOptions = options.Dates, DateRole = AcademicDateRole.Unspecified,
                Evidence = options.Evidence, ScheduleWording = null };
        if (candidate.DateOptions is not null || schedule.Date is null && schedule.Wording is null ||
            candidate.Date is not null && schedule.Date is not null && candidate.Date != schedule.Date)
            return candidate;
        var time = candidate.Time ?? schedule.Time;
        var recoveredTime = candidate.Time is null && schedule.Time is not null ||
            candidate.EndTime is null && schedule.EndTime is not null && time == schedule.Time;
        return candidate with
        {
            Title = candidate.Title == "待核对的学业事项" && IsText(candidate.Evidence.TrimEnd('。', '！', '!'), 200)
                ? candidate.Evidence.TrimEnd('。', '！', '!')
                : candidate.Title,
            Date = candidate.Date ?? schedule.Date,
            Time = time,
            EndTime = candidate.EndTime ?? (time == schedule.Time ? schedule.EndTime : null),
            DateRole = time == AcademicClockTime.EndOfDay ? AcademicDateRole.Deadline :
                candidate.DateRole is null or AcademicDateRole.Unspecified
                ? ReadDateRole(candidate.Kind, candidate.Change, candidate.Date ?? schedule.Date, schedule.Evidence ?? candidate.Evidence, null)
                : candidate.DateRole,
            ScheduleWording = time is null ? candidate.ScheduleWording ?? schedule.Wording : null,
            Evidence = schedule.Evidence ?? candidate.Evidence,
            ReviewReason = recoveredTime && candidate.ReviewReasonOrigin == AcademicReviewReasonOrigin.Rule &&
                candidate.ReviewReason == AcademicCandidate.UngroundedTimeReviewReason
                ? "已依据原文补齐时刻，仍请核对事项后采用。" : candidate.ReviewReason
        };
    }

    private static DateChoiceEvidence? ReadDateOptions(string quote, string message, DateOnly localDate)
    {
        var context = FindQuoteContext(quote, message, 0);
        var repeated = message.IndexOf(quote, context.AbsoluteStart + quote.Length, StringComparison.Ordinal) >= 0;
        var evidence = repeated ? quote : IncludeLabeledScheduleLines(context, message).Clause;
        if (!IsText(evidence, 2400, multiline: true) || SeparateItem.IsMatch(evidence)) return null;

        var options = new Dictionary<DateOnly, string>();
        var seenSchedule = false;
        foreach (var line in evidence.Split(ClauseBreaks, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!ScheduleLine.IsMatch(line) || PriorSchedule.IsMatch(line) || Reschedule.IsMatch(line) || Cancellation.IsMatch(line))
                continue;
            var withoutWeekdays = DateAnnotation.Replace(line, "");
            var dates = ScheduleDateTokens(withoutWeekdays, OptionDateToken);
            if (dates.Length == 0 || IsTaskDeadline(withoutWeekdays, dates[0])) continue;
            // A list in one schedule field can represent a multi-day arrangement. Dates spread over
            // unrelated clauses, independent deadlines or a range have different semantics.
            if (seenSchedule || dates.Length > MaximumDateOptions) return null;
            seenSchedule = true;
            if (dates.Length < 2) continue;
            DateOnly? previous = null;
            var previousEnd = 0;
            foreach (Match match in dates)
            {
                if (IsTaskDeadline(withoutWeekdays, match) || previous is not null &&
                    !DateListSeparator.IsMatch(withoutWeekdays.AsSpan(previousEnd, match.Index - previousEnd))) return null;
                var date = ParseDate(match.Value, localDate);
                if (date is null && match.Groups["listDay"].Success && previous is { } prior)
                {
                    var day = ReadNumber(match, "listDay");
                    if (day >= prior.Day && day <= DateTime.DaysInMonth(prior.Year, prior.Month))
                        date = new(prior.Year, prior.Month, day);
                }
                if (date is null || date < localDate || !options.TryAdd(date.Value, match.Value)) return null;
                previous = date;
                previousEnd = match.Index + match.Length;
            }
        }
        return options.Count > 1 ? new(options.Keys.Order().ToImmutableArray(), options, evidence.Trim()) : null;
    }

    private static bool DateOptionsMatch(DateOptionReply?[] proposed, DateChoiceEvidence grounded)
    {
        if (proposed.Length != grounded.Dates.Length) return false;
        var matched = new HashSet<DateOnly>();
        foreach (var option in proposed)
        {
            if (option is null || !DateOnly.TryParseExact(option.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date) || !grounded.Quotes.TryGetValue(date, out var quote) ||
                option.DateQuote != quote || !matched.Add(date)) return false;
        }
        return true;
    }

    private sealed record DateChoiceEvidence(ImmutableArray<DateOnly> Dates, IReadOnlyDictionary<DateOnly, string> Quotes, string Evidence);

    private static ScheduleEvidence ReadSchedule(string quote, string message, AcademicItemKind kind,
        AcademicChange change, DateOnly localDate, string? topic = null)
    {
        if (change == AcademicChange.Cancel) return default;
        var context = FindQuoteContext(quote, message, 0);
        var repeated = message.IndexOf(quote, context.AbsoluteStart + quote.Length, StringComparison.Ordinal) >= 0;
        // A model may include a later, separate instruction with the deadline-bearing
        // action. Re-anchor on the first action instead of widening across that instruction.
        if (!repeated && kind == AcademicItemKind.Task && change == AcademicChange.Create &&
            quote.IndexOfAny(ClauseBreaks) is > 0 and var split && SeparateItem.IsMatch(quote.AsSpan(split + 1)))
        {
            var firstAction = quote[..split].TrimEnd();
            if (firstAction.Length != 0 && (topic is null || firstAction.Contains(topic, StringComparison.Ordinal) ||
                !quote.Contains(topic, StringComparison.Ordinal)))
            {
                var bounded = ReadSchedule(firstAction, message, kind, change, localDate, topic);
                if (bounded.Time == AcademicClockTime.EndOfDay)
                    return bounded with { Evidence = bounded.Evidence ?? firstAction };
            }
        }
        if (!repeated) context = IncludeLabeledScheduleLines(context, message);
        if (!repeated && kind == AcademicItemKind.Event && change == AcademicChange.Create)
            context = IncludeAnnouncementScheduleFields(context, message, topic, localDate);
        var clause = context.Clause;
        var update = change == AcademicChange.Update ? Reschedule.Match(quote) : Match.Empty;
        if (change == AcademicChange.Update && !update.Success) return default;
        var allDates = ScheduleDateTokens(clause);
        if (change == AcademicChange.Create && allDates.Length > 1 && clause.IndexOfAny(SegmentBreaks) >= 0 &&
            topic is { Length: >= 2 } && quote.IndexOf(topic, StringComparison.Ordinal) is var subject && subject >= 0 &&
            quote.IndexOf(topic, subject + topic.Length, StringComparison.Ordinal) < 0)
        {
            var offset = context.Offset + subject;
            var narrowed = context with { Offset = offset, EndOffset = offset + topic.Length, AbsoluteStart = context.AbsoluteStart + subject };
            // A multi-sentence signup notice often puts the event title + event date in sentence 1 and an explicit
            // "报名截止到..." deadline in a later sentence of the same quote. Do not narrow onto the title when doing
            // so drops the quote's only explicit deadline statement.
            var keepMultiSentenceDeadline = kind == AcademicItemKind.Task &&
                DeadlineStatement.IsMatch(quote) &&
                quote.IndexOfAny(['。', '！', '!', '；', ';', '\r', '\n']) >= 0 &&
                !allDates.Any(match => IsDateConnectedToQuote(clause, narrowed, match) && IsTaskDeadline(clause, match)) &&
                allDates.Where(match => IsWithin(match, context.Offset, context.EndOffset) && IsTaskDeadline(clause, match))
                    .Select(match => ParseDate(match.Value, localDate)).OfType<DateOnly>().Distinct().Take(2).Count() == 1;
            if (!keepMultiSentenceDeadline) context = narrowed;
        }
        var canWiden = !repeated && clause.Length <= 2400 && !SeparateItem.IsMatch(clause);
        var from = update.Success ? context.Offset + update.Index + update.Length : canWiden ? 0 : context.Offset;
        var to = canWiden ? clause.Length : context.EndOffset;
        var dates = allDates.Where(match => IsWithin(match, from, to) && (IsDateConnectedToQuote(clause, context, match) ||
                kind == AcademicItemKind.Task && allDates.Length == 1 && IsWrappedDeadlineConnectedToQuote(clause, context, match)))
            .Select(match => (Match: match, Date: ParseDate(match.Value, localDate),
                Deadline: IsTaskDeadline(clause, match)))
            .Where(item => item.Date is not null)
            .ToArray();
        if (dates.Length > 0)
        {
            var possibleRangeEnds = ScheduleDateTokens(clause, OptionDateToken);
            foreach (var (match, day, _) in dates)
            {
                if (day is not { } rangeStart || FindDateRangeEnd(clause, match, rangeStart, localDate, to, possibleRangeEnds) is not { } rangeEnd)
                    continue;
                var endsAt = rangeEnd.Day <= rangeStart ? null : rangeEnd.HasStartClock
                    ? ReadDateRangeBoundary(clause, rangeEnd.Token, rangeEnd.Day, to)
                    : NextDayBoundary(rangeEnd.Day, TimeOnly.MinValue);
                return new(day, match.Value, null, null, null, null, clause.Trim(), false, UnrepresentableRange: new(endsAt));
            }
        }
        dates = dates.Where(item => item.Date >= localDate).ToArray();
        var scheduleRoleMatches = true;
        if (change == AcademicChange.Create)
        {
            var roleDates = dates.Where(item => item.Deadline == (kind == AcademicItemKind.Task)).ToArray();
            scheduleRoleMatches = roleDates.Length > 0;
            if (scheduleRoleMatches) dates = roleDates;
        }
        if (dates.Length == 0)
            return change == AcademicChange.Create && allDates.Length == 0 ? ReadUndatedWording(context) : default;
        if (dates.Select(item => item.Date).Distinct().Skip(1).Any()) return default;
        var selected = dates.FirstOrDefault(item => IsWithin(item.Match, context.Offset, context.EndOffset));
        if (selected.Match is null) selected = dates[0];
        if (HasConflictingDateAnnotation(clause, selected.Match, selected.Date!.Value, localDate)) return default;

        var otherDates = allDates.Where(match => IsWithin(match, from, to) && ParseDate(match.Value, localDate) != selected.Date)
            .ToArray();
        var after = selected.Match.Index + selected.Match.Length;
        var nearestNextDate = otherDates.FirstOrDefault(match => match.Index > selected.Match.Index);
        if (otherDates.Length != 0) from = after;
        if (nearestNextDate is not null) to = nearestNextDate.Index;
        var times = new List<Match>();
        foreach (Match clock in TimeToken.Matches(clause))
        {
            if (!IsWithin(clock, from, to)) continue;
            if (IsClockConnectedToDate(clause, selected.Match, clock) ||
                times.Count > 0 && HasClockRangeSeparator(clause, times[^1], clock)) times.Add(clock);
        }
        var implicitPeriod = times.Count > 0 && IsClockImmediatelyAfterDate(clause, selected.Match, times[0])
            ? ImplicitPeriodOfDate(selected.Match.Value) : null;
        var time = times.Count == 1
            ? ParseTimeWithImplicitPeriod(times[0].Value, implicitPeriod, allowEndOfDay: kind == AcademicItemKind.Task && selected.Deadline)
            : null;
        TimeOnly? endTime = null;
        if (times is [var start, var end])
        {
            var afterStart = start.Index + start.Length;
            var separator = clause.AsSpan(afterStart, end.Index - afterStart);
            var overnight = OvernightTimeRange.IsMatch(separator);
            if (overnight || TimeRange.IsMatch(separator))
            {
                var startText = implicitPeriod is not null && !ClockTime.Match(start.Value).Groups["period"].Success
                    ? implicitPeriod + start.Value : start.Value;
                var possibleStart = ParseTimeWithImplicitPeriod(start.Value, implicitPeriod);
                var possibleEnd = ParseRangeEnd(startText, end.Value);
                // EndTime has no date of its own. Keep incomplete or overnight ranges for review.
                if (overnight || possibleStart is null || possibleEnd is null || possibleEnd <= possibleStart)
                {
                    var endsAt = ReadClockRangeBoundary(selected.Date!.Value, start.Value, end.Value, overnight, possibleStart, possibleEnd);
                    return new(selected.Date, selected.Match.Value, null, start.Value, null, end.Value, clause.Trim(), true,
                        UnrepresentableRange: new(endsAt));
                }
                time = possibleStart;
                endTime = possibleEnd;
            }
        }
        // A misclassified legacy item can still be corrected to review when the exact interval is unrepresentable.
        if (!scheduleRoleMatches) return default;
        var wording = times.Count == 0 ? ReadDatedWording(clause, selected.Match, to) : null;
        var extendsQuote = !IsWithin(selected.Match, context.Offset, context.EndOffset) ||
            times.Any(match => !IsWithin(match, context.Offset, context.EndOffset)) ||
            wording is not null && !quote.Contains(wording, StringComparison.Ordinal);
        return new(selected.Date, selected.Match.Value, time, time is null ? null : times[0].Value,
            endTime, endTime is null ? null : times[1].Value, extendsQuote ? clause.Trim() : null, times.Count > 0, wording);
    }

    private static (DateOnly Day, Match Token, bool HasStartClock)? FindDateRangeEnd(string clause, Match start,
        DateOnly startDay, DateOnly localDate, int limit, IReadOnlyList<Match> possibleEnds)
    {
        var afterStart = SkipDateAnnotation(clause, start.Index + start.Length);
        var clock = TimeToken.Match(clause, afterStart);
        var hasStartClock = IsAdjacent(clause, afterStart, clock);
        if (hasStartClock) afterStart = clock.Index + clock.Length;
        var end = possibleEnds.FirstOrDefault(match => match.Index >= afterStart);
        if (end is null || end.Index + end.Length > limit ||
            !TimeRange.IsMatch(clause.AsSpan(afterStart, end.Index - afterStart))) return null;
        var endDay = ParseDate(end.Value, localDate);
        if (endDay is null && end.Groups["listDay"].Success)
        {
            var day = ReadNumber(end, "listDay");
            if (day >= 1 && day <= DateTime.DaysInMonth(startDay.Year, startDay.Month))
                endDay = new(startDay.Year, startDay.Month, day);
        }
        return endDay is { } dayAtEnd && dayAtEnd != startDay ? (dayAtEnd, end, hasStartClock) : null;
    }

    private static DateTimeOffset? ReadDateRangeBoundary(string clause, Match endDate, DateOnly day, int limit)
    {
        var afterDate = SkipDateAnnotation(clause, endDate.Index + endDate.Length);
        var clock = TimeToken.Match(clause, afterDate);
        if (IsAdjacent(clause, afterDate, clock) && IsWithin(clock, afterDate, limit))
        {
            var following = TimeToken.Match(clause, clock.Index + clock.Length);
            // A daily interval can extend through the last stated date. Do not use its opening clock as the end.
            if (!following.Success || !IsWithin(following, clock.Index + clock.Length, limit) ||
                !HasClockRangeSeparator(clause, clock, following))
            {
                if (ParseTime(clock.Value) is { } time) return BeijingUtc(day, time);
            }
        }
        return NextDayBoundary(day, TimeOnly.MinValue);
    }

    private static DateTimeOffset? ReadClockRangeBoundary(DateOnly day, string start, string end, bool overnight,
        TimeOnly? startTime, TimeOnly? endTime)
    {
        var endClock = ClockTime.Match(end);
        if (IsBareColonClock(endClock) && ReadClockNumber(endClock, "hour") == 24 && ReadClockNumber(endClock, "minute") == 0)
            return day == DateOnly.MaxValue ? null : NextDayBoundary(overnight ? day.AddDays(1) : day, TimeOnly.MinValue);
        if (endTime is not { } finish) return null;
        if (overnight || startTime is { Hour: 23 } && finish.Hour == 0 &&
            IsBareColonClock(ClockTime.Match(start)) && IsBareColonClock(endClock))
            return NextDayBoundary(day, finish);
        return null;
    }

    private static bool IsBareColonClock(Match clock) => clock.Groups["colon"].Success && !clock.Groups["period"].Success;

    private static DateTimeOffset? NextDayBoundary(DateOnly day, TimeOnly time) =>
        day == DateOnly.MaxValue ? null : BeijingUtc(day.AddDays(1), time);

    private static DateTimeOffset? BeijingUtc(DateOnly day, TimeOnly time) =>
        day == DateOnly.MinValue && time.ToTimeSpan() < BeijingOffset ? null : new DateTimeOffset(day.ToDateTime(time), BeijingOffset).ToUniversalTime();

    private static bool HasClockRangeSeparator(string clause, Match start, Match end)
    {
        var after = start.Index + start.Length;
        var separator = clause.AsSpan(after, end.Index - after);
        return TimeRange.IsMatch(separator) || OvernightTimeRange.IsMatch(separator);
    }

    private static Match[] ScheduleDateTokens(string clause, Regex? datePattern = null)
    {
        var dates = new List<Match>();
        var clocks = TimeToken.Matches(clause);
        var clockIndex = 0;
        foreach (Match match in (datePattern ?? DateToken).Matches(clause))
        {
            // A hyphenated clock range can contain a false short date, e.g. 30-14 in 10:30-14:00.
            while (clockIndex < clocks.Count && clocks[clockIndex].Index + clocks[clockIndex].Length <= match.Index)
                clockIndex++;
            if (clockIndex < clocks.Count && clocks[clockIndex].Index < match.Index + match.Length) continue;
            if (dates.Count > 0 && AbsoluteDate.IsMatch(dates[^1].Value) &&
                match.Index < SkipDateAnnotation(clause, dates[^1].Index + dates[^1].Length)) continue;
            dates.Add(match);
        }
        return dates.ToArray();
    }

    private static int SkipDateAnnotation(string clause, int after)
    {
        var annotation = DateAnnotation.Match(clause, after);
        return IsAdjacent(clause, after, annotation) ? annotation.Index + annotation.Length : after;
    }

    private static bool IsAdjacent(string clause, int after, Match match) =>
        match.Success && clause.AsSpan(after, match.Index - after).Trim().IsEmpty;

    private static bool IsClockConnectedToDate(string clause, Match date, Match clock)
    {
        var from = date.Index < clock.Index ? date.Index + date.Length : clock.Index + clock.Length;
        var to = Math.Max(date.Index, clock.Index);
        var gap = clause.AsSpan(from, to - from);
        var lastSeparator = gap.LastIndexOfAny(SegmentBreaks);
        return lastSeparator < 0 || clock.Index > date.Index && (gap[(lastSeparator + 1)..].Trim().IsEmpty ||
            ScheduleLink.IsMatch(gap[(lastSeparator + 1)..]));
    }

    private static string? ReadDatedWording(string clause, Match date, int limit)
    {
        var afterDate = date.Index + date.Length;
        var after = SkipDateAnnotation(clause, afterDate);
        var allDay = AllDayWording.Match(clause, after);
        if (allDay.Success && allDay.Index + allDay.Length <= limit &&
            AllDayScheduleGap.IsMatch(clause.AsSpan(after, allDay.Index - after)) &&
            !BeforeTime.IsMatch(clause.AsSpan(allDay.Index + allDay.Length)))
            return allDay.Value;
        var period = DayPeriod.Match(clause, after);
        var hasPeriod = IsAdjacent(clause, after, period) && period.Index + period.Length <= limit;
        if (hasPeriod) after = period.Index + period.Length;
        var before = ReadBeforeTime(clause, after);
        if (before > after && before <= limit && afterDate == SkipDateAnnotation(clause, afterDate))
            return clause[date.Index..before];
        return hasPeriod ? clause[period.Index..Math.Min(before, limit)] : null;
    }

    private static ScheduleEvidence ReadUndatedWording(QuoteContext context)
    {
        var clause = context.Clause;
        if (TimeToken.IsMatch(clause) || SeparateItem.IsMatch(clause)) return default;
        var words = DayPeriod.Matches(clause).Where(match => IsDateConnectedToQuote(clause, context, match)).ToArray();
        if (words is not [var period]) return default;
        var end = ReadBeforeTime(clause, period.Index + period.Length);
        var expanded = period.Index < context.Offset || end > context.EndOffset;
        return new(null, null, null, null, null, null, expanded ? clause.Trim() : null, false, clause[period.Index..end]);
    }

    private static int ReadBeforeTime(string clause, int after)
    {
        var bound = BeforeTime.Match(clause[after..]);
        return bound.Success && DeadlineSuffix.IsMatch(clause.AsSpan(after)) ? after + bound.Length : after;
    }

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

    internal static bool IsGroundedScheduleWording(string wording, string evidence) =>
        IsText(wording, 24, multiline: true) && ScheduleWordingPattern.IsMatch(wording) && evidence.Contains(wording, StringComparison.Ordinal);

    internal static string? ReadCitedDayPeriod(DateOnly date, AcademicScheduleEvidence evidence)
    {
        var sentDay = DateOnly.FromDateTime(evidence.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime);
        var schedule = ReadSchedule(evidence.Quote, evidence.Quote, AcademicItemKind.Event, AcademicChange.Create, sentDay);
        return schedule.Date == date && !schedule.HasTimeClue && schedule.Wording is { } wording &&
            DayPeriod.Match(wording).Value == wording ? wording : null;
    }

    internal static (TimeOnly Start, TimeOnly End)[] ReadDisplayTimeRanges(AcademicCandidate candidate, AcademicSource? source)
    {
        if (candidate is not
            {
                Kind: AcademicItemKind.Event, Date: { } day, Time: null, EndTime: null, ScheduleWording: null,
                DateOptions: null, UnrepresentableRange: null, NeedsReview: false, EvidenceUnverified: false,
                Details: { Length: > 0 } details
            } || candidate.DateRole is not (AcademicDateRole.Start or null))
            return [];

        if (candidate.ScheduleEvidence is { } scheduleEvidence)
        {
            var cited = ReadSameDayRanges(scheduleEvidence.Quote, scheduleEvidence.Source.SentAtUtc);
            if (cited.Length >= 2) return cited;
        }
        return source is null ? [] : ReadSameDayRanges(candidate.Evidence, source.SentAtUtc);

        (TimeOnly Start, TimeOnly End)[] ReadSameDayRanges(string quote, DateTimeOffset sentAt)
        {
            var localDay = DateOnly.FromDateTime(sentAt.ToOffset(BeijingOffset).DateTime);
            var dates = ScheduleDateTokens(quote);
            if (dates.Length == 0 || dates.Any(match => ParseDate(match.Value, localDay) != day)) return [];
            var citedRanges = ReadClockRanges(quote).ToHashSet();
            // Only surface ranges the saved summary kept and the same-day source confirms.
            // They remain display text because the summary may limit a range to some attendees.
            return ReadClockRanges(details).Distinct().Where(citedRanges.Contains).ToArray();
        }
    }

    private static IEnumerable<(TimeOnly Start, TimeOnly End)> ReadClockRanges(string text)
    {
        var clocks = TimeToken.Matches(text);
        for (var index = 1; index < clocks.Count; index++)
        {
            var start = clocks[index - 1];
            var end = clocks[index];
            var afterStart = start.Index + start.Length;
            if (!TimeRange.IsMatch(text.AsSpan(afterStart, end.Index - afterStart)) ||
                ParseTime(start.Value) is not { } startTime || ParseRangeEnd(start.Value, end.Value) is not { } endTime ||
                endTime <= startTime) continue;
            yield return (startTime, endTime);
            index++;
        }
    }

    internal static TimeOnly? ReadSingleQuotedClock(string quote, bool allowEndOfDay)
    {
        var matches = TimeToken.Matches(quote);
        return matches.Count == 1 ? ParseTime(matches[0].Value, allowEndOfDay) : null;
    }

    internal static string? ReadStoredAllDayWording(AcademicCandidate candidate, string quote, DateTimeOffset sentAt)
    {
        if (candidate.Date is not { } date || candidate.Time is not null || candidate.ScheduleWording is not null ||
            candidate.DateOptions is not null || candidate.UnrepresentableRange is not null || !AllDayWording.IsMatch(quote)) return null;
        var sentDay = DateOnly.FromDateTime(sentAt.ToOffset(BeijingOffset).DateTime);
        var schedule = ReadSchedule(quote, quote, candidate.Kind, candidate.Change, sentDay, candidate.Title);
        return schedule.Date == date && schedule.Time is null && schedule.Wording is "全天" or "整天" or "全日"
            ? schedule.Wording : null;
    }

    internal static bool IsBeforeDateBoundary(string wording) => BareDateBoundary.IsMatch(wording) &&
        !wording.StartsWith("今早", StringComparison.Ordinal) && !wording.StartsWith("今晚", StringComparison.Ordinal) &&
        !wording.StartsWith("明早", StringComparison.Ordinal) && !wording.StartsWith("明晚", StringComparison.Ordinal) &&
        !wording.StartsWith("后晚", StringComparison.Ordinal);

    internal static bool HasProvisionalSchedule(AcademicCandidate candidate)
    {
        return IsProvisional(candidate.Evidence) || candidate.ScheduleEvidence is { } linked && IsProvisional(linked.Quote);

        bool IsProvisional(string text)
        {
            if (candidate.ScheduleWording is { Length: > 0 } wording &&
                text.IndexOf(wording, StringComparison.Ordinal) is var start && start >= 0 &&
                HasProvisionalQualifier(text, start, wording.Length)) return true;
            foreach (Match clock in TimeToken.Matches(text))
            {
                if (ParseTime(clock.Value, allowEndOfDay: candidate.Time == AcademicClockTime.EndOfDay) is { } time &&
                    (time == candidate.Time || time == candidate.EndTime) &&
                    HasProvisionalQualifier(text, clock.Index, clock.Length)) return true;
            }
            return candidate.Date is { } day && ScheduleDateTokens(text) is [var date] &&
                (!AbsoluteDate.IsMatch(date.Value) || ParseDate(date.Value, day) == day) &&
                HasProvisionalQualifier(text, date.Index, date.Length);
        }
    }

    private static bool HasProvisionalQualifier(string text, int start, int length) =>
        ProvisionalTimePrefix.IsMatch(text.AsSpan(0, start)) || ProvisionalTimeSuffix.IsMatch(text.AsSpan(start + length));

    private static QuoteContext IncludeLabeledScheduleLines(QuoteContext context, string message)
    {
        var hasDate = ScheduleDateTokens(context.Clause).Length > 0;
        var hasTime = TimeToken.IsMatch(context.Clause);
        for (var field = 0; field < 2 && !(hasDate && hasTime); field++)
        {
            var end = context.AbsoluteStart - context.Offset + context.Clause.Length;
            var next = end;
            if (next < message.Length && message[next] is '。' or '；' or ';') next++;
            while (next < message.Length && message[next] is ' ' or '\t') next++;
            if (next >= message.Length || message[next] is not ('\r' or '\n')) break;
            next += message[next] == '\r' && next + 1 < message.Length && message[next + 1] == '\n' ? 2 : 1;
            var lineEnd = message.IndexOfAny(ClauseBreaks, next);
            var line = message[next..(lineEnd < 0 ? message.Length : lineEnd)];
            if (!ScheduleLine.IsMatch(line)) break;
            var lineHasDate = ScheduleDateTokens(line).Length > 0;
            var lineHasTime = TimeToken.IsMatch(line);
            if (!(lineHasDate || lineHasTime) || hasDate && lineHasDate || hasTime && lineHasTime) break;
            context = context with { Clause = context.Clause + message[end..next] + line };
            hasDate |= lineHasDate;
            hasTime |= lineHasTime;
        }
        return context;
    }

    private static bool IsTaskDeadline(string clause, Match date)
    {
        var before = date.Index == 0 ? 0 : clause.LastIndexOfAny(SegmentBreaks, date.Index - 1) + 1;
        if (DeadlinePrefix.IsMatch(clause.AsSpan(before, date.Index - before))) return true;
        var after = SkipDateAnnotation(clause, date.Index + date.Length);
        var clock = TimeToken.Match(clause, after);
        if (IsAdjacent(clause, after, clock))
        {
            after = clock.Index + clock.Length;
            var end = TimeToken.Match(clause, after);
            if (end.Success && (TimeRange.IsMatch(clause.AsSpan(after, end.Index - after)) ||
                OvernightTimeRange.IsMatch(clause.AsSpan(after, end.Index - after)))) after = end.Index + end.Length;
        }
        else
        {
            var period = DayPeriod.Match(clause, after);
            if (IsAdjacent(clause, after, period)) after = period.Index + period.Length;
        }
        return DeadlineSuffix.IsMatch(clause.AsSpan(after));
    }

    private static bool IsDateConnectedToQuote(string clause, QuoteContext context, Match date)
    {
        if (IsWithin(date, context.Offset, context.EndOffset)) return true;
        var end = date.Index + date.Length;
        if (end <= context.Offset)
        {
            var beforeQuote = clause.AsSpan(end, context.Offset - end);
            if (beforeQuote.IndexOfAny(SegmentBreaks) < 0) return true;
            var segmentStart = date.Index == 0 ? 0 : clause.LastIndexOfAny(SegmentBreaks, date.Index - 1) + 1;
            return clause.AsSpan(segmentStart, date.Index - segmentStart).Trim().IsEmpty &&
                (beforeQuote.Trim().SequenceEqual("，") || beforeQuote.Trim().SequenceEqual(","));
        }
        if (date.Index < context.EndOffset) return false;
        var afterQuote = clause.AsSpan(context.EndOffset, date.Index - context.EndOffset);
        var separator = afterQuote.LastIndexOfAny(SegmentBreaks);
        return separator < 0 || ScheduleLink.IsMatch(afterQuote[(separator + 1)..]);
    }

    private static bool IsWrappedDeadlineConnectedToQuote(string clause, QuoteContext context, Match date)
    {
        var afterDate = SkipDateAnnotation(clause, date.Index + date.Length);
        var clock = TimeToken.Match(clause, afterDate);
        if (!IsAdjacent(clause, afterDate, clock) || ParseTime(clock.Value, allowEndOfDay: true) != AcademicClockTime.EndOfDay)
            return false;

        var afterClock = clock.Index + clock.Length;
        var action = WrappedDeadlineAction.Match(clause[afterClock..]);
        if (!action.Success || !TaskLanguage.IsMatch(action.Groups["action"].ValueSpan)) return false;

        // A comma before "于【日期…前】" can join a request to its deadline. A comma inside
        // the action's own brackets can also separate parts of that same request.
        if (context.EndOffset <= date.Index)
        {
            var lead = clause.AsSpan(context.EndOffset, date.Index - context.EndOffset);
            return WrappedDeadlineLead.IsMatch(lead[(lead.LastIndexOfAny(SegmentBreaks) + 1)..]) &&
                TaskLanguage.IsMatch(clause.AsSpan(context.Offset, context.EndOffset - context.Offset));
        }
        var actionStart = afterClock + action.Length;
        var actionVerb = afterClock + action.Groups["action"].Index;
        if (context.Offset < actionVerb) return false;
        var actionEnd = clause.IndexOfAny(ClosingScheduleBrackets, actionStart);
        return actionEnd >= context.Offset && (actionEnd >= context.EndOffset ||
            clause.AsSpan(actionEnd + 1, context.EndOffset - actionEnd - 1).IndexOfAny(SegmentBreaks) < 0);
    }

    private static bool IsWithin(Match match, int from, int to) => match.Index >= from && match.Index + match.Length <= to;

    private static bool IsVerifiedEndOfDayDeadline(ReplyItem item, ScheduleEvidence inferred, string original)
    {
        if (item.DateWasLeftBlank || item.TimeWasLeftBlank ||
            inferred.Time != AcademicClockTime.EndOfDay || inferred.Date is not { } day ||
            !IsQuotedToken(item.DateQuote, inferred.DateSource) || !IsQuotedToken(item.TimeQuote, inferred.TimeSource))
            return false;

        // The inferred date and clock come from one verified deadline in the original.
        // Accept verbatim quotes with surrounding labels and restore the day boundary commonly normalized by a model.
        if (item.Date is null || item.Date == day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            return item.Time is null or AcademicClockTime.EndOfDayText;

        return item.Time == "00:00" && day != DateOnly.MaxValue &&
            item.Date == day.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        bool IsQuotedToken(string? quote, string? token) => quote is null ||
            token is not null && quote.Contains(token, StringComparison.Ordinal) && original.Contains(quote, StringComparison.Ordinal);
    }

    private static DateOnly? UseInferredDate(string? value, string? quote, ScheduleEvidence inferred) =>
        (quote is null || MatchesDateQuote(quote, inferred.DateSource, inferred.Wording)) &&
        (value is null || DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expected) &&
            expected == inferred.Date) ? inferred.Date : null;

    private static bool MatchesDateQuote(string quote, string? source, string? wording)
    {
        if (quote == source || quote == wording) return true;
        if (source is null || !quote.StartsWith(source, StringComparison.Ordinal)) return false;
        var rest = quote[source.Length..].Trim();
        return rest.Length > 0 && DateAnnotation.Match(rest) is { Success: true, Index: 0 } match && match.Length == rest.Length;
    }

    private static bool HasConflictingDateAnnotation(string clause, Match dateToken, DateOnly date, DateOnly localDate)
    {
        var after = dateToken.Index + dateToken.Length;
        var annotation = DateAnnotation.Match(clause, after);
        if (!IsAdjacent(clause, after, annotation) || !annotation.Groups["relative"].Success) return false;
        var relative = ParseDate(annotation.Groups["relative"].Value, localDate);
        return relative is { } annotatedDay && annotatedDay != date;
    }

    private static TimeOnly? UseInferredTime(string? value, string? quote, TimeOnly? time, string? source) =>
        (quote is null || MatchesInferredClockQuote(quote, source)) &&
        (value is null || ParseModelTime(value, allowEndOfDay: time == AcademicClockTime.EndOfDay) is { } expected &&
            expected == time) ? time : null;

    private static bool MatchesInferredClockQuote(string quote, string? source)
    {
        if (source is null) return false;
        if (quote == source) return true;
        if (quote.Length > 2 && ImplicitPeriodOfDate(quote[..2]) is not null &&
            quote.AsSpan(2).TrimStart().SequenceEqual(source.AsSpan()))
            return true;
        // The cited clock may omit its day period. Compare the complete clock body, while
        // the inferred value above still comes from the full source (e.g. 下午4:10 = 16:10).
        var clock = ClockTime.Match(source);
        return clock.Success && clock.Groups["period"].Success &&
            source.AsSpan(clock.Groups["hour"].Index).SequenceEqual(quote.AsSpan());
    }

    private readonly record struct ScheduleEvidence(DateOnly? Date, string? DateSource, TimeOnly? Time, string? TimeSource,
        TimeOnly? EndTime, string? EndTimeSource, string? Evidence, bool HasTimeClue, string? Wording = null,
        AcademicUnrepresentableRange? UnrepresentableRange = null);

    private static DateOnly? GroundedDate(string? value, string? dateQuote, QuoteContext context, DateOnly localDate)
    {
        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expected) ||
            !IsText(dateQuote, 48)) return null;
        var matched = ScheduleDateTokens(context.Clause).FirstOrDefault(match =>
            IsWithin(match, context.Offset, context.EndOffset) &&
            MatchesDateQuote(dateQuote, match.Value, null) &&
            context.Clause.AsSpan(match.Index).StartsWith(dateQuote, StringComparison.Ordinal));
        if (matched is null || ParseDate(matched.Value, localDate) != expected) return null;
        return HasConflictingDateAnnotation(context.Clause, matched, expected, localDate) ? null : expected;
    }

    private static DateOnly? ParseDate(string source, DateOnly localDate)
    {
        var explicitDate = AbsoluteDate.Match(source);
        if (explicitDate.Success)
        {
            var year = explicitDate.Groups["year"].Success ? ReadNumber(explicitDate, "year") :
                localDate.Year + (explicitDate.Groups["relativeYear"].Value switch { "明年" or "来年" => 1, "后年" => 2, _ => 0 });
            var formatted = FormattableString.Invariant($"{year:D4}-{ReadNumber(explicitDate, "month"):D2}-{ReadNumber(explicitDate, "day"):D2}");
            if (!DateOnly.TryParseExact(formatted, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return null;
            // "1月5日" written in late December means next January, not eleven months ago.
            if (!explicitDate.Groups["year"].Success && explicitDate.Groups["relativeYear"].Value.Length == 0 &&
                date.DayNumber < localDate.DayNumber - 183 && year < DateOnly.MaxValue.Year &&
                DateOnly.TryParseExact(FormattableString.Invariant($"{year + 1:D4}{formatted[4..]}"), "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var nextYear))
                return nextYear;
            return date;
        }
        var delta = source switch
        {
            "今天" or "今日" or "今早" or "今晚" => 0,
            "明天" or "明日" or "明早" or "明晚" => 1,
            "后天" or "后晚" => 2,
            "大后天" => 3,
            _ => int.MinValue
        };
        if (delta == int.MinValue)
        {
            var week = WeekDate.Match(source);
            if (!week.Success) return null;
            var dayIndex = "一二三四五六日天".IndexOf(week.Groups["day"].Value[0]);
            var todayIndex = ((int)localDate.DayOfWeek + 6) % 7;
            var weekdayDifference = Math.Min(6, dayIndex) - todayIndex;
            delta = week.Groups["week"].Value switch
            {
                "上上" => weekdayDifference - 14,
                "上" => weekdayDifference - 7,
                "下下" => weekdayDifference + 14,
                "下" => weekdayDifference + 7,
                "" => (weekdayDifference + 7) % 7,
                _ => weekdayDifference
            };
        }
        var dayNumber = localDate.DayNumber + delta;
        return dayNumber >= DateOnly.MinValue.DayNumber && dayNumber <= DateOnly.MaxValue.DayNumber
            ? DateOnly.FromDayNumber(dayNumber) : null;
    }

    private static TimeOnly? ParseModelTime(string? value, bool allowEndOfDay) =>
        allowEndOfDay && value == AcademicClockTime.EndOfDayText ? AcademicClockTime.EndOfDay :
        TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;

    private static TimeOnly? GroundedTime(string? value, string? timeQuote, QuoteContext context, bool allowEndOfDay = false)
    {
        if (ParseModelTime(value, allowEndOfDay) is not { } expected || !IsText(timeQuote, 48)) return null;
        string? prefixedDay = timeQuote.Length > 2 && ImplicitPeriodOfDate(timeQuote[..2]) is not null ? timeQuote[..2] : null;
        var strippedQuote = prefixedDay is not null ? timeQuote[2..].TrimStart() : timeQuote;
        foreach (Match match in TimeToken.Matches(context.Clause))
        {
            if (match.Index < context.Offset || match.Index + match.Length > context.EndOffset) continue;
            if (match.Value == timeQuote)
            {
                if (ParseTime(match.Value, allowEndOfDay) == expected) return expected;
                var implicitPeriod = ImplicitPeriodPreceding(context.Clause, match.Index);
                if (implicitPeriod is not null && ParseTimeWithImplicitPeriod(match.Value, implicitPeriod, allowEndOfDay) == expected)
                    return expected;
            }
            else if (prefixedDay is not null && match.Value == strippedQuote)
            {
                var implicitPeriod = ImplicitPeriodPreceding(context.Clause, match.Index);
                if (implicitPeriod == ImplicitPeriodOfDate(prefixedDay) &&
                    ParseTimeWithImplicitPeriod(match.Value, implicitPeriod, allowEndOfDay) == expected)
                    return expected;
            }
        }
        return null;
    }

    private static string? ImplicitPeriodOfDate(string? dateToken) => dateToken switch
    {
        "今晚" or "明晚" or "后晚" => "晚上",
        "今早" or "明早" => "早上",
        _ => null
    };

    private static bool IsClockImmediatelyAfterDate(string clause, Match date, Match clock) =>
        clock.Index >= date.Index + date.Length &&
        IsAdjacent(clause, SkipDateAnnotation(clause, date.Index + date.Length), clock);

    private static string? ImplicitPeriodPreceding(string clause, int clockIndex)
    {
        var end = clockIndex;
        while (end > 0 && char.IsWhiteSpace(clause[end - 1])) end--;
        if (end < 2) return null;
        return ImplicitPeriodOfDate(clause.Substring(end - 2, 2));
    }

    private static TimeOnly? ParseTimeWithImplicitPeriod(string source, string? implicitPeriod, bool allowEndOfDay = false)
    {
        if (ParseTime(source, allowEndOfDay) is { } direct) return direct;
        if (implicitPeriod is null) return null;
        var clock = ClockTime.Match(source);
        return clock.Success && !clock.Groups["period"].Success && !clock.Groups["meridiem"].Success
            ? ParseTime(implicitPeriod + source, allowEndOfDay)
            : null;
    }

    internal static string? BuildBatchExtraRules(
        IEnumerable<AcademicNotice> notices,
        IReadOnlyList<AiEvidence> evidence,
        IReadOnlyList<QqAiAssistant.App.Services.Harness.HarnessImageAsset> academicImages,
        IReadOnlyDictionary<string, string> relevanceRules,
        string? dynamicContextMemory,
        bool hasOpenFragments,
        bool recheckExisting)
    {
        var batch = notices as IReadOnlyList<AcademicNotice> ?? notices.ToArray();
        var hasLinkedOrImage = academicImages.Count > 0 ||
            evidence.Any(item => item.AcademicLinkedMaterial is not null) ||
            batch.Any(notice => notice.IsImageText);
        var hasRelevance = relevanceRules.Count > 0;
        var hasRepairOrLookup = batch.Any(notice => notice.RepairFeedback is not null || notice.LookupStatus is not null);
        var groupBackgroundIds = batch.Select(notice => AcademicExtractionWire.BackgroundGroupId(notice.Source.GroupId))
            .ToHashSet(StringComparer.Ordinal);
        var hasPendingQuestions = HasPendingQuestionRegistry(dynamicContextMemory, groupBackgroundIds);
        var hasUserReadingRule = HasUserAcademicReadingRule(dynamicContextMemory);
        var rules = AcademicExtractionPrompt.BuildBatchExtraRules(
            hasLinkedOrImageMaterial: hasLinkedOrImage,
            hasRelevanceRules: hasRelevance,
            hasRepairOrLookup: hasRepairOrLookup,
            hasPendingQuestions: hasPendingQuestions,
            hasOpenFragments: hasOpenFragments,
            hasUserReadingRule: hasUserReadingRule,
            recheckExisting: recheckExisting);
        if (!batch.Any(notice => notice.SavedItemsForComparison.Any(item => IsDeclinedRegistrationActions(item.RegistrationActions)) ||
                notice.ExpandedSavedItems.Any(item => IsDeclinedRegistrationActions(item.RegistrationActions)))) return rules;
        return string.IsNullOrEmpty(rules) ? DeclinedRegistrationRules : rules + "\n\n" + DeclinedRegistrationRules;
    }

    private const string DeclinedRegistrationRules = """
        已选不参加的报名卡：同一期的延期、重开、取消、结果、入选者手续和补发资料仅以 same_saved_item 关联原卡。只有原文明确要求即使未报名或不参加也须完成、且适用于用户的独立事项，才另报 create + task（无 registration），同样填 same_saved_item，并在 required_after_decline_quote 逐字引述该要求在当前消息 evidence 中的原话；具体截止只填独立事项自己的截止。
        """;

    private static bool IsDeclinedRegistrationActions(string? actions) =>
        actions?.StartsWith("已选不参加；", StringComparison.Ordinal) == true;

    private static bool IsRequiredAfterDecline(ReplyItem item, AcademicNotice notice, string? savedId, string? evidence) =>
        item is { Kind: "task", Change: "create", Registration: null, SourceOnly: false,
            RequiredAfterDeclineQuote: { Length: > 0 and <= 600 } quote } && savedId is not null && evidence is not null &&
        AcademicQuoteGrounding.Find(evidence, quote, 600) is { } grounded &&
        AcademicQuoteGrounding.Find(notice.Text, grounded, 600) is not null &&
        (notice.SavedItemsForComparison.Any(saved => saved.ItemId == savedId && IsDeclinedRegistrationActions(saved.RegistrationActions)) ||
            notice.ExpandedSavedItems.Any(saved => saved.ItemId == savedId && IsDeclinedRegistrationActions(saved.RegistrationActions)));

    private static bool HasPendingQuestionRegistry(string? dynamicContextMemory, HashSet<string> batchBackgroundGroupIds)
    {
        if (string.IsNullOrEmpty(dynamicContextMemory) ||
            !dynamicContextMemory.Contains("\"question_registry\"", StringComparison.Ordinal))
            return false;
        foreach (var line in dynamicContextMemory.Split('\n'))
        {
            if (!line.Contains("\"question_registry\"", StringComparison.Ordinal)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("question_registry", out var registry) &&
                    registry.ValueKind == JsonValueKind.Object &&
                    registry.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String &&
                    status.GetString() == "pending" &&
                    registry.TryGetProperty("group_id", out var group) && group.ValueKind == JsonValueKind.String &&
                    group.GetString() is { } groupId && batchBackgroundGroupIds.Contains(groupId))
                    return true;
            }
            catch (JsonException) { }
        }
        return false;
    }

    private static bool HasUserAcademicReadingRule(string? dynamicContextMemory)
    {
        if (string.IsNullOrEmpty(dynamicContextMemory) ||
            !dynamicContextMemory.Contains("\"user_academic_reading_rule\"", StringComparison.Ordinal))
            return false;
        foreach (var line in dynamicContextMemory.Split('\n'))
        {
            if (!line.Contains("\"user_academic_reading_rule\"", StringComparison.Ordinal)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("user_academic_reading_rule", out var rule) &&
                    rule.ValueKind == JsonValueKind.Object)
                    return true;
            }
            catch (JsonException) { }
        }
        return false;
    }

    private static bool IsShortEvening(string? clock) => clock is not null && ClockTime.Match(clock).Groups["period"].Value == "晚";

    private static TimeOnly? ParseTime(string source, bool allowEndOfDay = false)
    {
        var clock = ClockTime.Match(source);
        if (!clock.Success) return null;
        var hour = ReadClockNumber(clock, "hour");
        var minute = clock.Groups["minute"].Success ? ReadClockNumber(clock, "minute") : clock.Groups["half"].Success ? 30 :
            clock.Groups["quarter"].Success ? (clock.Groups["quarter"].Value == "一刻" ? 15 : 45) : 0;
        if (allowEndOfDay && IsBareColonClock(clock) && hour == 24 && minute == 0) return AcademicClockTime.EndOfDay;
        var period = clock.Groups["period"].Value switch
        {
            "清晨" or "早晨" => "早上",
            "午后" => "下午",
            "晚间" or "夜间" or "夜里" or "晚" => "晚上",
            var other => other
        };
        if (clock.Groups["meridiem"].Success)
        {
            // "7pm", "12 a.m.": a twelve-hour clock with its own half of the day; a day period must agree with it.
            var afternoon = clock.Groups["meridiem"].Value is "p" or "P";
            if (hour is < 1 or > 12 || period.Length != 0 && (period is "下午" or "傍晚" or "晚上") != afternoon) return null;
            hour = afternoon ? hour % 12 + 12 : hour % 12;
            return minute is >= 0 and < 60 ? new TimeOnly(hour, minute) : null;
        }
        if (period == "中午")
        {
            if (hour is < 1 or > 23) return null;
            // "中午11:10" is 11:10 before noon, never 23:10 at night; only 1..9 after "中午" shift to PM.
            if (hour < 10) hour += 12;
        }
        else if (period is "下午" or "傍晚" or "晚上")
        {
            if (hour is < 1 or > 23) return null;
            // "晚上12点" is midnight, never noon; it is ambiguous about the day, so it is not taken as a time.
            if (hour == 12 && period is "晚上" or "傍晚") return null;
            if (hour < 12) hour += 12;
        }
        else if (period is "凌晨" or "早上" or "上午")
        {
            if (hour == 12 && period == "凌晨") hour = 0;
            if (hour >= 12) return null;
        }
        else if (hour is > 0 and < 12 && !clock.Groups["colon"].Success)
            return null;
        return hour is >= 0 and < 24 && minute is >= 0 and < 60 ? new TimeOnly(hour, minute) : null;
    }

    private static TimeOnly? ParseRangeEnd(string start, string end)
    {
        var period = ClockTime.Match(start).Groups["period"].Value;
        var clock = ClockTime.Match(end);
        if (period.Length != 0 && clock.Success && !clock.Groups["period"].Success && ReadClockNumber(clock, "hour") is > 0 and < 12)
            return ParseTime(period + end);
        return ParseTime(end);
    }

    private static int ReadClockNumber(Match clock, string group)
    {
        var digits = clock.Groups[group].ValueSpan;
        if (digits[0] is >= '0' and <= '9' or >= '０' and <= '９') return ReadNumber(clock, group);
        if (digits.Length == 1) return digits[0] == '十' ? 10 : ChineseDigit(digits[0]);
        if (digits.Length == 2 && digits[0] is '零' or '〇') return ChineseDigit(digits[1]);
        var tens = digits.IndexOf('十');
        if (tens is not (0 or 1) || digits.Length > tens + 2) return -1;
        var high = tens == 0 ? 1 : ChineseDigit(digits[0]);
        var low = digits.Length == tens + 1 ? 0 : ChineseDigit(digits[^1]);
        return high > 0 && low >= 0 ? high * 10 + low : -1;
    }

    private static int ChineseDigit(char digit) => digit switch
    {
        '〇' => 0,
        '两' => 2,
        _ => "零一二三四五六七八九".IndexOf(digit)
    };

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

    private static int ReadNumber(Match match, string group)
    {
        var number = 0;
        foreach (var character in match.Groups[group].ValueSpan)
            number = number * 10 + (character >= '０' ? character - '０' : character - '0');
        return number;
    }

    private static Regex Pattern(string pattern) =>
        new(pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));

    // InvalidDataException is sealed, and callers already retry on it, so the rule travels in Data
    // instead of in a new exception type. Any bounded raw output stays in a side table so Exception.Data
    // carries only the diagnostic failure code.
    private static InvalidDataException Rejected(DiagnosticFailure reason, string? rawOutput = null)
    {
        var error = new InvalidDataException("Academic notice extraction response could not be verified.") { Data = { [RejectionKey] = reason } };
        if (AcademicProcessingLedgerBuilder.TruncateRawOutput(rawOutput) is { } bounded)
            RejectedRawOutputs.Add(error, bounded);
        return WithReplyUsage(error);
    }

    private static LocalAiException InvalidMemory() => new("workspace_memory_unreadable", "无法读取学业整理的记忆文档。");

    private sealed class Reply
    {
        public required string Source { get; init; }
        public string? Disposition { get; init; }
        public string? DecisionReason { get; init; }
        public string? RejectedRuleId { get; init; }
        public string? ExcludeEvidence { get; init; }
        public required ReplyItem[] Items { get; init; }
        public string[]? LookupTerms { get; init; }
        public JsonElement? Lookup { get; init; }
        public JsonElement? RequestRuleModules { get; init; }
        public JsonElement? Questions { get; init; }
        public JsonElement? Knowledge { get; init; }
        public FragmentReply? Fragment { get; init; }
        public string?[]? ResolvesFragments { get; init; }
    }

    /// <summary>{"quote":"verbatim part of the message","missing":"what is still unknown"}; both optional on the wire.</summary>
    private sealed class FragmentReply
    {
        public string? Quote { get; init; }
        public string? Missing { get; init; }
    }

    /// <summary>{"complete":false,"missing":["date"],"direction":"earlier","terms":["…"],"expand_items":["…"]}; every member is optional.</summary>
    private sealed class LookupReply
    {
        public bool? Complete { get; init; }
        public string?[]? Missing { get; init; }
        public int? WindowMinutes { get; init; }
        public int? MaxMessages { get; init; }
        public string? Direction { get; init; }
        public string?[]? Terms { get; init; }
        public string?[]? ExpandItems { get; init; }
    }

    private static bool ValidDisposition(Reply row) => row.Disposition switch
    {
        null => true, // Existing clients may still return the earlier JSON shape.
        "background" => row.Items.Length == 0,
        "actionable" => row.Items.Length > 0,
        _ => false
    };

    private static void ReadBackgroundEvidence(AcademicExtractionResult result, Reply row, AcademicNotice notice)
    {
        if (row.Disposition == "background" && IsText(row.DecisionReason, 160) &&
            IsText(row.ExcludeEvidence, 1200, multiline: true) &&
            notice.Text.Contains(row.ExcludeEvidence, StringComparison.Ordinal))
            result.BackgroundQuotes[notice.Source.MessageId] = row.ExcludeEvidence;
    }

    private sealed record ReplyItem
    {
        private string? _date;
        private string? _time;
        private string? _endTime;

        public required string Title { get; init; }
        public string? DisplayTitle { get; init; }
        public DisplayTitleSourceReply?[]? DisplayTitleSources { get; init; }
        public required string Kind { get; init; }
        public string? Summary { get; init; }
        public required string Evidence { get; init; }
        public required string Change { get; init; }
        public string? TargetItem { get; init; }
        public string? SameSavedItem { get; init; }
        public string? RequiredAfterDeclineQuote { get; init; }
        public bool SourceOnly { get; init; }
        [JsonIgnore]
        public bool ScheduleCorrection { get; init; }
        public bool ScheduleChangeAffectsPlans { get; init; }
        public bool NeedsReview { get; init; }
        public string? ReviewReason { get; init; }
        public string? Course { get; init; }
        public string? GroupCourse { get; init; }
        public string? Audience { get; init; }
        // Retired relevance marker. Still accepted on the wire so an answer in the earlier shape is not rejected; ignored.
        public JsonElement? Relevance { get; init; }
        public JsonElement? AudienceQuote { get; init; }
        public JsonElement? MemoryQuote { get; init; }
        public JsonElement? RelevanceReason { get; init; }
        public UnrelatedReply? Unrelated { get; init; }
        public LearnedRelevanceReply? LearnedRelevance { get; init; }
        public string? Location { get; init; }
        public string? LocationSource { get; init; }
        public string? LocationQuote { get; init; }
        public string? ConflictingSavedLocation { get; init; }
        public string? Details { get; init; }
        public JsonElement? CardText { get; init; }
        public string? DateRole { get; init; }
        public DateOptionReply?[]? DateOptions { get; init; }
        public string? Date { get => _date; init { _date = value; DateWasLeftBlank = value is null; } }
        internal bool DateWasLeftBlank { get; private set; }
        public string? DateQuote { get; init; }
        public string? Time { get => _time; init { _time = value; TimeWasLeftBlank = value is null; } }
        internal bool TimeWasLeftBlank { get; private set; }
        public string? TimeQuote { get; init; }
        public string? EndTime { get => _endTime; init { _endTime = value; EndTimeWasLeftBlank = value is null; } }
        internal bool EndTimeWasLeftBlank { get; private set; }
        public string? EndTimeQuote { get; init; }
        public string? ScheduleSource { get; init; }
        public string? ScheduleEvidence { get; init; }
        public JsonElement? Registration { get; init; }
    }

    private sealed class DateOptionReply
    {
        public string? Date { get; init; }
        public string? DateQuote { get; init; }
    }

    private sealed class DisplayTitleSourceReply
    {
        public required string Source { get; init; }
        public required string Quote { get; init; }
    }
}
