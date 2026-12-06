using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial record AcademicCandidate
{
    /// <summary>
    /// The date or time rests on the model's verbatim citation alone and waits for the independent review in the
    /// same extraction. In memory only: a stored item never carries it.
    /// </summary>
    [JsonIgnore]
    internal bool AwaitsScheduleReview { get; init; }

    [JsonIgnore]
    internal AcademicExtractionClaim? ExtractionClaim { get; init; }

    /// <summary>
    /// The independent review agreed that this message gives a new schedule for the saved item the model matched it to.
    /// In memory only, like <see cref="AwaitsScheduleReview"/>.
    /// </summary>
    [JsonIgnore]
    internal bool ConfirmedScheduleChange { get; init; }

    /// <summary>The model judged that a confirmed change to this saved schedule affects the user's plans.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ScheduleChangeAffectsPlans { get; init; }

    /// <summary>The extraction identified an explicit correction in the current message. The store verifies its publisher.</summary>
    [JsonIgnore]
    internal bool ExplicitScheduleCorrection { get; init; }

    /// <summary>Only the clock waits for the review; the date was confirmed locally. In memory only.</summary>
    [JsonIgnore]
    internal bool OnlyClockAwaitsReview { get; init; }

    /// <summary>
    /// The model and the local reader read this item's date or clock differently, and the model cited its reading
    /// verbatim. The independent review is shown both, neutrally labelled, and picks one. In memory only.
    /// </summary>
    [JsonIgnore]
    internal AcademicScheduleReadings? ScheduleReadings { get; init; }

    /// <summary>
    /// The independent review confirmed that this message resolved the saved item's open review concern.
    /// In memory only: a stored item never carries it.
    /// </summary>
    [JsonIgnore]
    internal bool ResolvedSavedReviewConcern { get; init; }

    /// <summary>
    /// The evidence is the model's quote, which was not found in the message; set only when program verification is off and
    /// the user chose to mark such quotes. Saved with the item so the drawer can say so.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool EvidenceUnverified { get; init; }
}

internal sealed record AcademicExtractionClaim(string Title, string? Date, string? Time, string? EndTime,
    string? DateRole, string? Location, string? Course, string? Audience, string? Summary, string Evidence);

/// <summary>One reading of an item's date and clock, with the original wording it rests on.</summary>
internal sealed record AcademicScheduleReading(DateOnly Date, TimeOnly? Time, TimeOnly? EndTime, string? DateQuote, string? TimeQuote)
{
    /// <summary>The local reader's evidence and day-period wording, used when the review picks this reading.</summary>
    internal string? Evidence { get; init; }
    internal string? Wording { get; init; }
}

internal sealed record AcademicScheduleReadings(AcademicScheduleReading Model, AcademicScheduleReading Local)
{
    // The order shown to the review does not say which reading is whose: earlier date and clock first.
    internal (AcademicScheduleReading First, AcademicScheduleReading Second) Ordered =>
        (Model.Date, Model.Time ?? TimeOnly.MinValue).CompareTo((Local.Date, Local.Time ?? TimeOnly.MinValue)) <= 0
            ? (Model, Local) : (Local, Model);
}

/// <summary>
/// A second, separate model call checks each extracted date and time against the message it came from: whether the
/// message says the same, and whether another date in it fits the item better. It sees only the messages (with their
/// original images where those were read) and the extracted items, not the extraction's reasoning.
/// </summary>
public sealed partial class AcademicNoticeExtractor
{
    internal const string PendingScheduleReviewReason = "日期或时刻还没有经过独立复核，请对照原文。";
    internal const string PendingCancellationReviewReason = "取消这项安排还没有经过独立复核，请对照原文。";
    internal const string ScheduleReviewDisagreementPrefix = "独立复核认为与原文不符：";
    internal const string UngroundedTitleReviewReason = "引用的原文不足以核实事项名称。";
    internal const string UnverifiedScheduleReferenceReviewReason = "模型引用的时间上下文无法与这条通知核对。";
    internal const string TentativeScheduleReviewReason = "原文中的安排仍带有暂定或不确定的表述。";
    private const string UnverifiedScheduleCorrectionReason = "复核给出的日程订正未能通过原文核验，请对照来源。";
    private static readonly System.Text.RegularExpressions.Regex OtherScheduleUncertainty = Pattern(
        "估计|大约|左右|看情况|视情况|待确认|待公布|待安排|以通知为准|时间未定|具体时间另");
    // A cited clock: digits or Chinese numerals with 点/时/a colon, or a twelve-hour "7pm".
    private static readonly System.Text.RegularExpressions.Regex ClockLike = Pattern(
        @"[0-9０-９零〇一二两三四五六七八九十]{1,3}\s*(?:[点时:：]|[aApP]\.?[mM])");
    internal const int MaximumReviewItemsPerCall = 60;
    private const int MaximumReviewReasonLength = AcademicCandidate.MaximumReviewReasonLength;
    private static readonly JsonSerializerOptions ReviewReadOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, MaxDepth = 16 };
    private static readonly JsonSerializerOptions ReviewWireOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal const string ScheduleReviewQuestion =
        "你是日程核对员。下面是群消息原文（m1、m2……，含北京时间发信时间，以及归属该消息的上下文、网页/群文件正文和图片画面），" +
        "以及另一个模型提取的事项。提取结果未经核实，不要假定它正确。\n" +
        "请结合该消息的原文、图片画面（有图时以画面为准，本机识别文字可能有错）及附带的上下文和资料，自行判断每条事项的标题、日期、时刻以及开始或截止是否与原意一致。" +
        "带 previous 的事项要结合旧卡留存的原文摘录判断是否同一场。摘录是对照资料，不是当前通知的引文。比较同一用途的时间：开场与报到、签到、入座、领票、报名或联系截止分别处理。先核对原文各自指什么，再判断是否冲突。" +
        "如果是同一场、只是纯重申安排或纯补充说明，且未替换旧卡的地点、提交/参与方式、核心要求或任何报名场次时间，确认可并入旧卡时返回 consistent:true、supplement:true。发布方明确更改地点或提交方式（即使日期不变），或明确改期 previous.sessions 中的任一场次（即使报名截止不变），均属于实质变更，不得标 supplement:true（应 supplement:false）；子场次改期时在 rescheduled_session 填对应场次 id，并结合 selected:true 判断 schedule_change_affects_plans。活动时间已有依据时保留；如需更正提取字段，按下方格式引用当前材料。只有发布方确实用新安排取代旧安排时才确认改期。转述、传闻、其他场次不能确认改期。\n" +
        "若确认同一事项明确改期，结合新旧安排、适用对象和已知参与决定判断用户是否需要调整行动；确有影响时附 schedule_change_affects_plans:true。仅改写措辞或补齐原安排时不标，不能推定用户参加。\n" +
        "只输出一个 JSON 数组，每个事项一项：{\"id\":\"r1\",\"consistent\":true,\"reason\":\"\"}。" +
        "原始提取 original 和程序疑点 concern 仅供对照，对照消息自行判断当前事项是否完整。特别留意已明确但遗漏的信息。" +
        "若能据原文补齐或更正日程，返回 consistent:true，另给 schedule（完整日期 date YYYY-MM-DD、time/end_time HH:mm 或 null、date_role start/deadline/unspecified、source 本次消息编号、quote 原文逐字短句）。" +
        "报名主项的 schedule 只填有原文依据的报名截止。没有明确截止时保留未知，照常确认报名；举办时段属于报名场次，即使只有一场，也不能写到报名主项。" +
        "跨日范围（如某日至某日）或跨午夜时段不能截断为单日写入 schedule，应返回 consistent:false。" +
        "保留已确认的时段，未说明的字段留空。场次分别判断。事项本身的标题、地点、课程、对象或摘要如需补正，" +
        "可另给 fields，形如 {\"location\":\"新地点\",\"source\":\"m1\",\"quote\":\"含新地点的原文逐字短句\"}：只列需订正的 title/location/course/audience/summary，值直接写字符串，共用一组 source 和 quote；地点摘录原文。场次仅可订正 schedule。" +
        "consistent:true 表示核实当前事项或已给出有依据的订正。若也查清了初稿中单列的 model_concern 或旧卡 previous.review_reason 中的疑点（如已补齐此前待定的地点或时间），可附 model_concern_resolved:true。" +
        "按通知实际表达核对。发布方给出具体计划日程，日期、时段和用途相符就可返回 consistent:true；保留计划语气，不把计划理解成保证举行，也不要仅因这类措辞判不一致。若已有合理的计划标注且没有别的疑点，可附 model_concern_resolved:true。\n" +
        "材料不足或冲突仍无法消解则返回 consistent:false，reason 用160字以内说明具体是哪个字段、各来源怎么说或缺了哪条依据。reason 不写消息编号，不写笼统的「与原文不一致」。不要猜。\n";
    // Written after the fixed head only when a reviewed item carries the field they explain.
    internal const string RescheduledSessionRule = "旧卡有 previous.sessions 时，确认改期须指明新通知替代的原安排：rescheduled_session 填对应场次 id；若通知明确调整的是主活动本身，填 primary。根据通知所指对象、原安排及出处判断；无法区分时返回 consistent:false 并说明。";
    internal const string UserSetTimeRule = "user_set_time 表示用户自行设置的时间。判断发布方是否改期，应对照旧通知的依据与新通知；仅与用户时间不同不能证明群里改期，旧通知没有依据时不要补造。";
    internal const string ReadingsRule = "带 readings 的事项，原文的日期或时刻有两种读法（读法一、读法二），各附所据原话，事项本身不另给日期和时刻。请对照原文判断哪一种符合原意：" +
        "确认其中一种时返回 consistent:true 并附 reading:\"读法一\" 或 \"读法二\"，不另给 schedule；两种都不符合或无法确定时返回 consistent:false 并说明。";
    private const string AssignmentPartReviewRule =
        "同一 source 的 assignment_parts 行需要一起核对：同一次作业的一组要求，其他行返回 same_assignment_as 指向合并后保留的第一行 id；各行仍返回 consistent。按原文判断是否同一次布置的作业。同一份作业的预习、练习、提交等要求可合并，即使只有其中一项要上传。不同作业、独立截止或无法确认时省略 same_assignment_as。\n";
    internal const string FirstReadingLabel = "读法一";
    internal const string SecondReadingLabel = "读法二";

    // The rules the user chose under 高级选项, written after the fixed head of the review question.
    internal const string TentativeRule = "只有实质的不确定性影响用户行动时才提出疑点，并说明缺了哪一项安排或有哪些相互冲突的说法。";
    internal const string SingleOptionRule = "原文给出几个可选日期或时刻（例如“周六或周日”），而事项只取了其中一个，算不一致。";
    internal const string SeparateOccurrenceRule = "判断 previous 时，不同章节、不同周次或不同场次的作业和活动是两件事，不算同一件事改期或取消。";
    internal const string NoGuessedMinutesRule = "原文只说“中午”“下午”“晚上”这类时段时，时刻留空才算一致，猜成具体几点几分算不一致。";
    // Only where the user chose to record "中午" as 12:00 (the conversion runs before this review).
    internal const string NoonClockRule = "用户已选择把“中午”记成12:00，所以中午对应12:00也算一致。";
    internal const string CancellationRule = "change 为 cancel 时，独立核对发布方的当前通知与旧卡。永久取消填 calendar_change:\"cancel\"；原时段延期且新时间未定填 calendar_change:\"postpone\"。calendar_change_quote 逐字摘录当前通知中能说明判断的原话。遇到转述、猜测、给出具体新时间的改期或其他安排，返回 consistent:false。整项给 cancellation_scope:\"whole\"；仅涉及部分场次给 cancellation_scope:\"sessions\" 和 cancelled_sessions，使用 previous.sessions 中对应的 id。延期未定不填 schedule。材料无法确定类型或范围时返回 consistent:false 并说明。" +
        "带 authority_check 的取消，发消息的人或所在群与原通知不同（original_sender 为原通知发送者，未知时为空）：结合原通知与这条消息各自的发送者和原话，判断它是否是对该安排的权威取消或延期。班委、助教等转达发布方的通知算；“听说取消了”之类的传闻、猜测或玩笑不算。算则附 authoritative:true，不算或无法判断附 authoritative:false。";

    /// <summary>The review question head. Each conditional rule defaults to included; ReviewChunkAsync leaves out the
    /// ones no item in the chunk needs.</summary>
    internal static string ReviewQuestion(AcademicAdvancedOptions advanced, bool includeCancellationRule = true,
        bool includeRescheduledSessionRule = true, bool includeUserSetTimeRule = true, bool includeReadingsRule = true)
    {
        var rules = new List<string>();
        if (includeRescheduledSessionRule) rules.Add(RescheduledSessionRule);
        if (includeUserSetTimeRule) rules.Add(UserSetTimeRule);
        if (includeReadingsRule) rules.Add(ReadingsRule);
        if (advanced.ReviewTentativeDates) rules.Add(TentativeRule);
        if (advanced.ReviewSingleChosenOption) rules.Add(SingleOptionRule);
        if (advanced.ReviewSeparateOccurrences) rules.Add(SeparateOccurrenceRule);
        if (advanced.ReviewNoGuessedMinutes)
            rules.Add(advanced.NoonWording == AcademicNoonWording.Noon ? NoGuessedMinutesRule + NoonClockRule : NoGuessedMinutesRule);
        if (includeCancellationRule) rules.Add(CancellationRule);
        return ScheduleReviewQuestion + "判断时遵守：\n" +
            string.Concat(rules.Select((rule, index) => $"{index + 1}. {rule}\n")) + "待核对事项：\n";
    }

    /// <summary>
    /// Reviews items that local program verification could not settle (or dated/flagged items when program verification
    /// is disabled). A notice whose review could not be completed is held as failed (partial callers) or fails the whole
    /// batch; it is never taken as reviewed.
    /// </summary>
    private async Task ReviewSchedulesAsync(AcademicExtractionResult result, IEnumerable<AcademicNotice> notices,
        string? modelId, string? reasoningEffort, bool acceptPartial, CancellationToken cancellationToken,
        bool verifyWithProgram = true, IReadOnlyDictionary<string, IReadOnlyList<AcademicNotice>>? linkedMaterials = null,
        bool reviewRoutineItems = true)
    {
        var advanced = Options;
        (modelId, reasoningEffort) = ReviewModelFor(advanced, modelId, reasoningEffort);
        var byId = notices.Where(notice => !string.IsNullOrWhiteSpace(notice.Text))
            .DistinctBy(notice => notice.Source.MessageId, StringComparer.Ordinal)
            .ToDictionary(notice => notice.Source.MessageId, StringComparer.Ordinal);
        var targets = new List<ReviewTarget>();
        var assignmentMerges = new List<AssignmentPartMerge>();
        foreach (var (messageId, candidates) in result)
        {
            if (!byId.TryGetValue(messageId, out var notice) || result.Failures.ContainsKey(messageId)) continue;
            var assignmentParts = reviewRoutineItems ? AssignmentPartsToReview(candidates) : [];
            for (var index = 0; index < candidates.Count; index++)
            {
                var candidate = candidates[index];
                if (candidate.ReviewReasonOrigin == AcademicReviewReasonOrigin.Rule || candidate.AwaitsScheduleReview ||
                    candidate.UnresolvedRescheduledRegistrationSession ||
                    reviewRoutineItems && NeedsScheduleReview(candidate, notice, verifyWithProgram, advanced))
                    targets.Add(new(messageId, index));
                else if (assignmentParts.Contains(index))
                    targets.Add(new(messageId, index, AssignmentPart: true));
                foreach (var sessionProposal in (candidate.ScheduleProposals ?? []).Where(proposal => proposal.IsRegistrationSession &&
                    proposal.Evidence.Source.GroupId == notice.Source.GroupId))
                    targets.Add(new(messageId, index, sessionProposal.Id));
            }
        }
        if (targets.Count == 0) return;

        // The independent review request describes one group and uses only that group's original evidence.
        var chunks = targets.GroupBy(target => byId[target.MessageId].Source.GroupId, StringComparer.Ordinal).SelectMany(ReviewChunks);
        foreach (var chunk in chunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await ReviewChunkAsync(result, byId, chunk, modelId, reasoningEffort, linkedMaterials, advanced, acceptPartial,
                    assignmentMerges, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is InvalidDataException or LocalAiException)
            {
                result.TokenUsage = AcademicRunTokenUsage.Sum(result.TokenUsage, ReplyUsage(error));
                if (!acceptPartial && chunk.Any(target => !target.AssignmentPart))
                {
                    if (result.TokenUsage is { } total) ReplyUsages.AddOrUpdate(error, total);
                    throw;
                }
                foreach (var messageId in chunk.Where(target => !target.AssignmentPart).Select(target => target.MessageId).Distinct(StringComparer.Ordinal))
                {
                    MarkScheduleReviewUnavailable(result, messageId);
                }
            }
        }
        foreach (var messageId in targets.Where(target => target.AssignmentPart).Select(target => target.MessageId).Distinct(StringComparer.Ordinal))
        {
            if (result.TryGetValue(messageId, out var candidates) && !result.Failures.ContainsKey(messageId))
                result[messageId] = ApplyAssignmentPartReviews(candidates, byId[messageId],
                    assignmentMerges.Where(merge => merge.MessageId == messageId));
        }
    }

    internal sealed record ReviewTarget(string MessageId, int CandidateIndex, string? SessionProposalId = null,
        bool AssignmentPart = false);

    private static bool NeedsScheduleReview(AcademicCandidate candidate, AcademicNotice notice, bool verifyWithProgram,
        AcademicAdvancedOptions advanced) =>
        verifyWithProgram
            ? candidate.AwaitsScheduleReview ||
              (candidate.Change == AcademicChange.Create && PreviousOf(candidate, notice) is not null) ||
              // A date the local check confirmed: reviewed when the message names several dates, or always, as chosen.
              candidate.Kind != AcademicItemKind.Notice && candidate.Date is not null &&
              (advanced.VerifiedDateReview == AcademicVerifiedDateReview.All ||
               advanced.VerifiedDateReview == AcademicVerifiedDateReview.WhenSeveralDates && HasSeveralDates(notice))
            : candidate.Kind != AcademicItemKind.Notice && candidate.Date is not null ||
              candidate.NeedsReview ||
              (candidate.Change == AcademicChange.Create && PreviousOf(candidate, notice) is not null);

    // The single non-session suggestion that the hold itself created (same reason), even when sibling
    // registration-session proposals sit alongside it on the same activity.
    private static AcademicScheduleProposal? AdoptableProposal(AcademicCandidate candidate) =>
        candidate.ScheduleProposals is { IsDefaultOrEmpty: false } proposals &&
        proposals.Where(proposal => !proposal.IsRegistrationSession && proposal.Reason == candidate.ReviewReason)
            .Take(2).ToArray() is [var proposal] ? proposal : null;

    // The message's own image and the pictures or scanned pages attached to it that were actually read.
    private static IEnumerable<QqAiAssistant.App.Services.Harness.HarnessImageAsset> ReviewPictures(AcademicNotice notice,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicNotice>>? linkedMaterials = null) =>
        notice.VisualImages.Concat(SupportingLinkedMaterials(notice, linkedMaterials).SelectMany(material => material.VisualImages));

    private static IReadOnlyList<AcademicNotice> SupportingLinkedMaterials(AcademicNotice notice,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicNotice>>? linkedMaterials)
    {
        var source = linkedMaterials?.GetValueOrDefault(notice.Source.MessageId) ?? notice.AttachedMaterials;
        return source.Where(material => material.LinkedMaterial is not null && !material.LinkedMaterialUnread &&
            material.Source.GroupId == notice.Source.GroupId).ToArray();
    }

    internal static IEnumerable<List<ReviewTarget>> ReviewChunks(IEnumerable<ReviewTarget> targets)
    {
        var chunk = new List<ReviewTarget>();
        var messages = new HashSet<string>(StringComparer.Ordinal);
        foreach (var target in targets)
        {
            if (chunk.Count == MaximumReviewItemsPerCall || messages.Count == MaximumBatchSize && !messages.Contains(target.MessageId))
            {
                yield return chunk;
                chunk = [];
                messages.Clear();
            }
            messages.Add(target.MessageId);
            chunk.Add(target);
        }
        if (chunk.Count > 0) yield return chunk;
    }

    private async Task ReviewChunkAsync(AcademicExtractionResult result, IReadOnlyDictionary<string, AcademicNotice> byId,
        List<ReviewTarget> chunk, string? modelId, string? reasoningEffort,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicNotice>>? linkedMaterials, AcademicAdvancedOptions advanced,
        bool acceptPartial, List<AssignmentPartMerge> assignmentMerges, CancellationToken cancellationToken)
    {
        chunk = chunk.Where(target => !result.Failures.ContainsKey(target.MessageId)).ToList();
        if (chunk.Count == 0) return;
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var anchors = new Dictionary<string, AcademicNotice>(StringComparer.Ordinal);
        var evidence = new List<AiEvidence>();
        var sourcesByAnchor = new Dictionary<string, Dictionary<string, AcademicNotice>>(StringComparer.Ordinal);
        foreach (var messageId in chunk.Select(target => target.MessageId).Distinct(StringComparer.Ordinal))
        {
            var alias = AcademicExtractionWire.MessageId(evidence.Count + 1);
            aliases[messageId] = alias;
            anchors[alias] = byId[messageId];
            evidence.Add(BuildEvidence(alias, byId[messageId], AnchorRole(byId[messageId], "原文")));
        }
        var remainingCharacters = Math.Max(0, MaximumBatchCharacters - evidence.Sum(item => item.Text.Length));
        var remainingMaterials = Math.Min(MaximumLinkedMaterialCharacters, remainingCharacters);
        foreach (var (anchorAlias, notice) in anchors)
        {
            var sources = sourcesByAnchor[anchorAlias] = new(StringComparer.Ordinal) { [anchorAlias] = notice };
            var linked = SupportingLinkedMaterials(notice, linkedMaterials);
            if (linked.Count > 0 && remainingMaterials > 0)
            {
                var map = new Dictionary<string, IReadOnlyList<AcademicNotice>>(StringComparer.Ordinal) { [notice.Source.MessageId] = linked };
                remainingCharacters -= AppendLinkedMaterialEvidence(notice, anchorAlias, sources, evidence, map, ref remainingMaterials);
            }
            if (notice.Context is not { Count: > 0 } contextList || remainingCharacters <= 0) continue;
            var referencedIds = chunk.Where(target => target.MessageId == notice.Source.MessageId)
                .Select(target => result[target.MessageId][target.CandidateIndex])
                .SelectMany(candidate => new[]
                {
                    candidate.ScheduleEvidence?.Source.MessageId,
                    candidate.SubjectEvidence?.Source.MessageId,
                    candidate.LocationEvidence?.Source.MessageId
                })
                .Concat(chunk.Where(target => target.MessageId == notice.Source.MessageId)
                    .SelectMany(target => result[target.MessageId][target.CandidateIndex].ScheduleProposals ?? [])
                    .Select(proposal => proposal.Evidence.Source.MessageId))
                .OfType<string>()
                .ToHashSet(StringComparer.Ordinal);
            var orderedContext = contextList
                .Where(item => item.Source.GroupId == notice.Source.GroupId &&
                    item.Source.MessageId != notice.Source.MessageId &&
                    !string.IsNullOrWhiteSpace(item.Text))
                .DistinctBy(item => item.Source.MessageId, StringComparer.Ordinal)
                .OrderByDescending(item => referencedIds.Contains(item.Source.MessageId))
                .ThenByDescending(item => item.IsExplicitReplyContext)
                .ThenBy(item => item.IsBackgroundOnlyContext)
                .Take(MaximumContextNotices);
            foreach (var item in orderedContext)
            {
                if (item.Text.Length > remainingCharacters || evidence.Count >= LocalAiClient.MaximumEvidenceCount) continue;
                var contextAlias = AcademicExtractionWire.MessageId(evidence.Count + 1);
                sources[contextAlias] = item;
                var explicitReply = item.IsExplicitReplyContext && !item.IsBackgroundOnlyContext;
                evidence.Add(BuildEvidence(contextAlias, item, ContextRole(item)) with
                {
                    AcademicContextFor = anchorAlias,
                    AcademicBackgroundOnly = item.IsBackgroundOnlyContext && !explicitReply,
                    AcademicExplicitReplyContext = explicitReply
                });
                remainingCharacters -= item.Text.Length;
            }
        }
        var rows = chunk.Select((target, index) => (Id: "r" + (index + 1).ToString(CultureInfo.InvariantCulture), target.MessageId,
            target.CandidateIndex, target.SessionProposalId, target.AssignmentPart, Candidate: result[target.MessageId][target.CandidateIndex])).ToArray();
        var claims = rows.Select(row => row.SessionProposalId is { } sessionId &&
            row.Candidate.ScheduleProposals?.FirstOrDefault(proposal => proposal.Id == sessionId) is { } sessionProposal
                ? ReviewSessionClaim(row.Id, aliases[row.MessageId], sessionProposal)
                : ReviewClaim(row.Id, aliases[row.MessageId], row.Candidate, byId[row.MessageId]) with
                { AssignmentParts = row.AssignmentPart ? true : null }).ToArray();
        var assignmentInstructions = rows.Any(row => row.AssignmentPart) ? AssignmentPartReviewRule : "";
        var sessionInstructions = claims.Any(claim => claim.VerifiedOccurrence == true)
            ? "verified_occurrence 的原文可以核验场次。若判断有实质冲突，除 reason 外提供 conflict 对象，包含 source（消息编号）和 quote（指出冲突的原句）。计划语气本身不构成冲突。"
            : "";
        var question = ReviewQuestion(advanced,
            includeCancellationRule: claims.Any(claim => claim.Change == "cancel" || claim.AuthorityCheck is not null) ||
                rows.Any(row => row.Candidate.Change == AcademicChange.Cancel || row.Candidate.CalendarCancellationTargetId is not null),
            includeRescheduledSessionRule: claims.Any(claim => claim.Previous?.Sessions is { Length: > 0 }),
            includeUserSetTimeRule: claims.Any(claim => claim.Previous?.UserSetTime is not null),
            includeReadingsRule: claims.Any(claim => claim.Readings is { Count: > 0 })) + assignmentInstructions + sessionInstructions + JsonSerializer.Serialize(claims, ReviewWireOptions);

        if (question.Length > LocalAiClient.MaximumQuestionCharacters && chunk.Count > 1)
        {
            var half = chunk.Count / 2;
            await ReviewChunkAsync(result, byId, chunk.GetRange(0, half), modelId, reasoningEffort, linkedMaterials, advanced, acceptPartial, assignmentMerges, cancellationToken).ConfigureAwait(false);
            await ReviewChunkAsync(result, byId, chunk.GetRange(half, chunk.Count - half), modelId, reasoningEffort, linkedMaterials, advanced, acceptPartial, assignmentMerges, cancellationToken).ConfigureAwait(false);
            return;
        }
        var totalReviewImageBytes = anchors.Values.SelectMany(notice => ReviewPictures(notice, linkedMaterials))
            .Sum(image => (long)image.EncodedBytes.Length);
        if (totalReviewImageBytes > CodexCliAiClient.MaximumRequestImageBytes && anchors.Count > 1 && chunk.Count > 1)
        {
            var half = chunk.Count / 2;
            await ReviewChunkAsync(result, byId, chunk.GetRange(0, half), modelId, reasoningEffort, linkedMaterials, advanced, acceptPartial, assignmentMerges, cancellationToken).ConfigureAwait(false);
            await ReviewChunkAsync(result, byId, chunk.GetRange(half, chunk.Count - half), modelId, reasoningEffort, linkedMaterials, advanced, acceptPartial, assignmentMerges, cancellationToken).ConfigureAwait(false);
            return;
        }
        var reviewImages = new List<QqAiAssistant.App.Services.Harness.HarnessImageAsset>();
        long reviewImageBytes = 0;
        foreach (var pair in anchors)
            foreach (var image in ReviewPictures(pair.Value, linkedMaterials))
            {
                var nextBytes = reviewImageBytes + image.EncodedBytes.Length;
                if (nextBytes > CodexCliAiClient.MaximumRequestImageBytes) continue;
                reviewImageBytes = nextBytes;
                reviewImages.Add(image.WithAcademicAlias(pair.Key));
            }
        var request = new AiRequest(modelId ?? LocalAiDefaults.PreferredModelId, question, evidence)
        {
            IsAcademicExtraction = true,
            IsAcademicScheduleReview = true,
            AcademicGroupName = AcademicExtractionWire.CleanName(anchors.Values.First().Source.GroupName, 256),
            AcademicImages = reviewImages,
            ReasoningEffort = reasoningEffort ?? LocalAiDefaults.ReasoningEffort,
            MaximumOutputTokens = AiQuestionBudgetSettings.DefaultMaximumOutputTokens
        };
        result.Composition = AcademicRequestComposition.Sum(result.Composition, AcademicRequestComposition.Of(request));
        var completion = await _client.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        result.ReviewRequestCount++;
        var usage = AcademicRunTokenUsage.From(completion.Usage);
        InvalidDataException Unusable() => WithUsage(Rejected(DiagnosticFailure.ScheduleReviewUnavailable), usage);
        if (completion.Status != AiCompletionStatus.Completed || completion.FinishReason == "length") throw Unusable();

        JsonElement reply;
        try { reply = JsonSerializer.Deserialize<JsonElement>(AcademicJsonReply.Payload(completion.Answer), ReviewReadOptions); }
        catch (JsonException) { throw Unusable(); }
        if (reply.ValueKind != JsonValueKind.Array) throw Unusable();
        var requested = rows.ToDictionary(row => row.Id, StringComparer.Ordinal);
        var entriesById = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var byRow = new Dictionary<string, ReviewVerdict?>(StringComparer.Ordinal);
        foreach (var entry in reply.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) throw Unusable();
            if (IsReviewModuleRequest(entry, anchors)) continue;
            if (ReviewText(entry, "id") is not { } id || !requested.TryGetValue(id, out var row) ||
                entry.EnumerateObject().Count(property => property.NameEquals("id")) != 1)
                throw Unusable();
            if (!entriesById.TryAdd(id, entry))
            {
                // A conflict invalidates this ID even if another copy of the first verdict follows.
                if (!JsonElement.DeepEquals(entriesById[id], entry)) byRow[id] = null;
                continue;
            }
            var sources = sourcesByAnchor[aliases[row.MessageId]];
            var session = row.SessionProposalId is { } sessionId
                ? row.Candidate.ScheduleProposals?.FirstOrDefault(proposal => proposal.Id == sessionId) : null;
            byRow[id] = ReadReviewVerdict(entry, sources, row.Candidate, session);
        }
        if (!acceptPartial && rows.Any(row => !row.AssignmentPart && byRow.GetValueOrDefault(row.Id) is null)) throw Unusable();

        result.TokenUsage = AcademicRunTokenUsage.Sum(result.TokenUsage, usage);
        foreach (var group in rows.GroupBy(row => row.MessageId, StringComparer.Ordinal))
        {
            if (group.Any(row => !row.AssignmentPart && byRow.GetValueOrDefault(row.Id) is null))
            {
                MarkScheduleReviewUnavailable(result, group.Key);
                continue;
            }
            var notice = byId[group.Key];
            var updated = result[group.Key].ToArray();
            foreach (var row in group.Where(row => !row.AssignmentPart))
                updated[row.CandidateIndex] = row.SessionProposalId is { } sessionId
                    ? ApplyRegistrationSessionVerdict(updated[row.CandidateIndex], sessionId, byRow[row.Id]!, advanced)
                    : ApplyScheduleVerdict(updated[row.CandidateIndex], notice, byRow[row.Id]!, linkedMaterials, advanced);
            result[group.Key] = updated;
            foreach (var row in group.Where(row => row.AssignmentPart))
            {
                if (byRow.GetValueOrDefault(row.Id) is { Consistent: true, SameAssignmentAs: { } parentId } &&
                    requested.TryGetValue(parentId, out var parent) && parent.AssignmentPart &&
                    parent.MessageId == row.MessageId && parent.CandidateIndex < row.CandidateIndex &&
                    byRow.GetValueOrDefault(parentId) is { Consistent: true, SameAssignmentAs: null })
                    assignmentMerges.Add(new(row.MessageId, row.CandidateIndex, parent.CandidateIndex));
            }
        }
    }

    private static void MarkScheduleReviewUnavailable(AcademicExtractionResult result, string messageId)
    {
        result.Forget(messageId);
        result.Failures[messageId] = DiagnosticFailure.ScheduleReviewUnavailable;
    }

    private static bool IsReviewModuleRequest(JsonElement entry, IReadOnlyDictionary<string, AcademicNotice> anchors) =>
        entry.EnumerateObject().Count() == 2 && ReviewText(entry, "source") is { } source && anchors.ContainsKey(source) &&
        entry.TryGetProperty("request_rule_modules", out var modules) && modules.ValueKind == JsonValueKind.Array &&
        modules.GetArrayLength() > 0 && modules.EnumerateArray().All(module =>
            module.ValueKind == JsonValueKind.String && module.GetString() is { Length: > 0 and <= 32 });

    private static string? ReviewText(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static ReviewVerdict? ReadReviewVerdict(JsonElement entry, IReadOnlyDictionary<string, AcademicNotice> sources,
        AcademicCandidate candidate, AcademicScheduleProposal? session)
    {
        var isSession = session is not null;
        ReviewVerdict? verdict;
        try { verdict = entry.Deserialize<ReviewVerdict>(ReviewReadOptions); }
        catch (JsonException) { return null; }
        if (verdict?.Consistent is null || entry.EnumerateObject().Count(property => property.NameEquals("consistent")) != 1)
            return null;
        if (!verdict.Consistent.Value)
        {
            if (session is { LocallyVerifiedSession: true } &&
                (!entry.TryGetProperty("conflict", out var conflict) || conflict.ValueKind != JsonValueKind.Object ||
                 ReviewCitation(sources, ReviewText(conflict, "source"), ReviewText(conflict, "quote")) is not { } citation ||
                 citation.Source == session.Evidence.Source && session.Evidence.Quote.Contains(citation.Quote, StringComparison.Ordinal)))
                return verdict with { Consistent = true };
            return verdict;
        }

        var fields = isSession ? null : ReadReviewedFields(entry, sources);
        var scheduleCount = entry.EnumerateObject().Count(property => property.NameEquals("schedule"));
        if (scheduleCount == 0 || scheduleCount == 1 && entry.GetProperty("schedule").ValueKind == JsonValueKind.Null)
            return verdict with { Fields = fields };

        ReviewedSchedule? schedule = null;
        if (scheduleCount == 1)
        {
            try { schedule = entry.GetProperty("schedule").Deserialize<ReviewedSchedule>(ReviewReadOptions); }
            catch (JsonException) { }
        }
        if (schedule is not null && schedule.TryRead(sources, isSession ? AcademicItemKind.Event : candidate.Kind) &&
            (!isSession || schedule.Role == AcademicDateRole.Start) &&
            (isSession || candidate.Kind != AcademicItemKind.Task || candidate.Registration is null || schedule.Role == AcademicDateRole.Deadline))
            return verdict with { Schedule = schedule, Fields = fields };

        // The affirmative answer may rely on its correction. Dropping it must not approve the original timing.
        return verdict with { Consistent = false, ModelConcernResolved = null, ScheduleCorrectionRejected = true, Fields = fields };
    }

    private static InvalidDataException WithUsage(InvalidDataException error, AcademicRunTokenUsage? usage)
    {
        if (usage is not null) ReplyUsages.AddOrUpdate(error, usage);
        return error;
    }

    private static ReviewClaimWire ReviewClaim(string id, string source, AcademicCandidate candidate, AcademicNotice notice)
    {
        var proposal = AdoptableProposal(candidate) ??
            (candidate.Date is null ? candidate.ScheduleProposals?.FirstOrDefault(item => !item.IsRegistrationSession) : null);
        var date = proposal?.Date ?? candidate.Date;
        var timedProposal = proposal?.Time is not null && candidate.Time != proposal.Time;
        var time = timedProposal ? proposal!.Time : (candidate.Date is not null ? candidate.Time : proposal?.Time);
        var end = timedProposal ? proposal!.EndTime : (candidate.Date is not null ? candidate.EndTime : proposal?.EndTime);
        var role = proposal?.DateRole ?? candidate.DateRole;
        var previous = PreviousOf(candidate, notice, includeMatching: true);
        IReadOnlyList<ProposedSessionWire>? proposedSessions = candidate.Kind == AcademicItemKind.Task &&
            previous?.Sessions is not null && candidate.Registration?.GetSessions() is { Count: > 0 } sessions
            ? sessions.Select(session => new ProposedSessionWire(session.Title,
                session.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                FormatReviewClock(session.Time), FormatReviewClock(session.EndTime), session.Location)).ToArray()
            : null;
        var claim = new ReviewClaimWire(id, source, candidate.DisplayTitle ?? candidate.Title, candidate.Kind switch { AcademicItemKind.Task => "task", AcademicItemKind.Notice => "notice", _ => "event" },
            candidate.Change switch { AcademicChange.Update => "update", AcademicChange.Cancel => "cancel", _ => null },
            role switch { AcademicDateRole.Deadline => "deadline", AcademicDateRole.Start => "start", _ => null },
            date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), FormatReviewClock(time), FormatReviewClock(end),
            candidate.Evidence.Length <= 1200 ? candidate.Evidence : candidate.Evidence[..1200], previous, candidate.ReviewReason, candidate.ExtractionClaim,
            proposal?.Location ?? candidate.Location, candidate.Details, candidate.Audience, candidate.Course,
            ModelConcern: candidate.ModelReason, SignupActivity: candidate.Kind == AcademicItemKind.Task ? candidate.Registration?.ActivityTitle : null,
            AuthorityCheck: CancellationAuthorityCheck(candidate, notice), ProposedSessions: proposedSessions);
        if (candidate.ScheduleReadings is not { } readings) return claim;
        // Both readings, and neither marked as the item's own: the item's date, clock and original timing are left out.
        var (first, second) = readings.Ordered;
        return claim with
        {
            Date = null, Time = null, EndTime = null,
            Original = claim.Original is { } original ? original with { Date = null, Time = null, EndTime = null } : null,
            Readings = [ReadingWire(FirstReadingLabel, first), ReadingWire(SecondReadingLabel, second)]
        };
    }

    private static ReviewReadingWire ReadingWire(string label, AcademicScheduleReading reading) =>
        new(label, reading.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), FormatReviewClock(reading.Time),
            FormatReviewClock(reading.EndTime), reading.DateQuote, reading.TimeQuote);

    private static ReviewClaimWire ReviewSessionClaim(string id, string source, AcademicScheduleProposal proposal) =>
        new(id, source, proposal.Title, "event", null, "start",
            proposal.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            FormatReviewClock(proposal.Time), FormatReviewClock(proposal.EndTime),
            proposal.Evidence.Quote.Length <= 1200 ? proposal.Evidence.Quote : proposal.Evidence.Quote[..1200], null, proposal.Reason, Location: proposal.Location, OriginalTiming: proposal.UnparsedModelTiming,
            VerifiedOccurrence: proposal.LocallyVerifiedSession ? true : null);

    private static string? FormatReviewClock(TimeOnly? value) => value is null ? null :
        value == AcademicClockTime.EndOfDay ? AcademicClockTime.EndOfDayText : value.Value.ToString("HH:mm", CultureInfo.InvariantCulture);

    internal static AcademicCandidate ApplyScheduleVerdict(AcademicCandidate candidate, AcademicNotice notice, ReviewVerdict verdict,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicNotice>>? linkedMaterials = null, AcademicAdvancedOptions? advanced = null)
    {
        if (candidate.CalendarCancellationTargetId is not null)
            return ApplyCancellationVerdict(candidate, notice, verdict, advanced);
        var reviewed = ApplyScheduleDetails(candidate, notice, verdict, advanced);
        return BindRescheduledSession(candidate, reviewed, notice, verdict);
    }

    private static AcademicCandidate ApplyScheduleDetails(AcademicCandidate candidate, AcademicNotice notice,
        ReviewVerdict verdict, AcademicAdvancedOptions? advanced)
    {
        var resolvable = candidate.ReviewReasonOrigin == AcademicReviewReasonOrigin.Rule;
        var modelReason = verdict.ModelConcernResolved == true ? null : candidate.ModelReason;
        var waiting = candidate.AwaitsScheduleReview;
        var onlyClock = candidate.OnlyClockAwaitsReview;
        var previous = PreviousOf(candidate, notice);
        var savedTargetId = candidate.Change == AcademicChange.Update ? candidate.TargetItemId : candidate.SameSavedItemId;
        var savedTarget = savedTargetId is null ? null
            : notice.CatalogSavedItems.Concat(notice.ExistingItems ?? []).FirstOrDefault(item => item.Id == savedTargetId);
        candidate = candidate with
        {
            AwaitsScheduleReview = false, OnlyClockAwaitsReview = false, ExtractionClaim = null,
            ResolvedSavedReviewConcern = verdict.Consistent == true && verdict.ModelConcernResolved == true && previous is not null,
            ScheduleChangeAffectsPlans = verdict.Consistent == true && verdict.Supplement != true &&
                verdict.ScheduleChangeAffectsPlans == true && previous is not null && candidate.Change != AcademicChange.Cancel,
            ExplicitScheduleCorrection = candidate.ExplicitScheduleCorrection && verdict.Consistent == true && verdict.Supplement != true
        };
        if (candidate.ScheduleReadings is { } readings)
        {
            // The review was shown the model's and the local reader's reading. The one it confirms stands; where it
            // confirms neither, the card waits for the user with the model's reading as a suggestion, as before.
            candidate = candidate with { ScheduleReadings = null };
            var (first, second) = readings.Ordered;
            var chosen = verdict.Consistent != true ? null : verdict.Reading?.Trim() switch
            {
                FirstReadingLabel => first,
                SecondReadingLabel => second,
                _ => null
            };
            if (chosen is null)
                return HoldModelReading(candidate, notice, verdict.Consistent == true
                    ? "独立复核没有判断哪种读法符合原文，请对照原文。"
                    : ScheduleReviewDisagreement(verdict, "复核模型未给出具体疑点，请对照来源。"), onlyClock, byRule: false);
            if (ReferenceEquals(chosen, readings.Local)) candidate = WithLocalReading(candidate, readings.Local, notice);
            verdict = verdict with { Schedule = null };
        }
        if (verdict.Consistent == true)
        {
            // Shown the saved item, the review agrees this message is its new schedule: the store may apply it.
            var effectiveLocation = verdict.Fields?.Location ?? candidate.Location;
            var hasLocationEvidence = verdict.Fields?.Location is not null || candidate.LocationEvidence is not null;
            var replacesSavedLocation = previous?.Location is not null && effectiveLocation is not null && hasLocationEvidence &&
                !string.Equals(previous.Location, effectiveLocation, StringComparison.Ordinal);
            var hasSessionScheduleConflict = savedTarget?.Value.Registration is { } oldReg && candidate.Registration is { } newReg &&
                AcademicWorkflowStore.HasRegistrationSessionScheduleConflict(oldReg, newReg);
            var completesSessionFields = savedTarget?.Value.Registration is { } priorReg && candidate.Registration is { } incomingReg &&
                AcademicWorkflowStore.HasRegistrationSessionCompletion(priorReg, incomingReg);
            if (verdict.Supplement == true && candidate is { Change: AcademicChange.Update, TargetItemId: { } targetId } &&
                previous is not null && !replacesSavedLocation && !hasSessionScheduleConflict && !completesSessionFields)
                candidate = candidate with { Change = AcademicChange.Create, TargetItemId = null, SameSavedItemId = targetId };
            else if (verdict.Supplement != true && previous is not null && candidate.Change == AcademicChange.Create)
                candidate = candidate with { ConfirmedScheduleChange = true };
            var proposal = AdoptableProposal(candidate);
            if (proposal is not null && advanced?.ConflictResolution == AcademicConflictResolution.SuggestOnly)
            {
                const string verified = "复核模型已确认这项安排，按设置保留为建议。";
                return (candidate with { ScheduleProposals = candidate.ScheduleProposals!.Value.Replace(proposal,
                    proposal with { Reason = verified }) }).RequireModelReview(modelReason ?? verified);
            }
            var preservesMultiDayRange = candidate.UnrepresentableRange is not null &&
                verdict.Schedule?.CitedEvidence is { } citedSchedule &&
                ReadSchedule(citedSchedule.Quote, citedSchedule.Quote, candidate.Kind, candidate.Change,
                    DateOnly.FromDateTime(citedSchedule.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime), candidate.Title)
                    .UnrepresentableRange is not null;
            if (verdict.Schedule is { CitedEvidence: not null } schedule && !preservesMultiDayRange &&
                (candidate.Kind != AcademicItemKind.Task || candidate.Registration is null || schedule.Role == AcademicDateRole.Deadline))
            {
                if (proposal is not null) candidate = AdoptReviewedProposal(candidate, proposal);
                candidate = candidate with { Date = schedule.Day, Time = schedule.Start, EndTime = schedule.End,
                    DateRole = schedule.Role, ScheduleEvidence = schedule.CitedEvidence,
                    DateOptions = null, UnrepresentableRange = null,
                    ScheduleWording = schedule.Role == AcademicDateRole.Start && schedule.Start is null && schedule.Day is { } day
                        ? ReadCitedDayPeriod(day, schedule.CitedEvidence) : null };
            }
            if (resolvable && proposal is not null && verdict.Schedule is null) candidate = AdoptReviewedProposal(candidate, proposal);
            if (verdict.Fields is { } fields) candidate = ApplyReviewedFields(candidate, fields);
            if (resolvable || verdict.ModelConcernResolved == true && candidate.ModelReason is not null)
                return modelReason is null ? candidate.ClearReview() : candidate.RequireModelReview(modelReason);
            return waiting && candidate.ReviewReason is PendingScheduleReviewReason or PendingCancellationReviewReason
                ? candidate.ClearReview() : candidate;
        }

        if (verdict.Fields is { } groundedFields) candidate = ApplyReviewedFields(candidate, groundedFields);
        var reason = ScheduleReviewDisagreement(verdict, "复核模型未给出具体疑点，请对照来源。");
        if (AdoptableProposal(candidate) is { } disagreed)
            candidate = candidate with { ScheduleProposals = candidate.ScheduleProposals!.Value.Replace(disagreed,
                disagreed with { Reason = reason }) };
        if (candidate.HasUnresolvedScheduleChange)
            return candidate with { PendingModelReason = reason };
        if (!waiting || candidate.Change != AcademicChange.Create) return candidate.RequireModelReview(reason);
        return HoldModelReading(candidate, notice, reason, onlyClock, byRule: false);
    }

    /// <summary>
    /// A claim resting only on the model's citation becomes a suggestion beside the original, not a scheduled date. Where
    /// only the clock was in question, the locally confirmed date stays and only the clock is set aside.
    /// </summary>
    private static AcademicCandidate HoldModelReading(AcademicCandidate candidate, AcademicNotice notice, string reason,
        bool onlyClock, bool byRule)
    {
        var suggestion = new AcademicScheduleProposal(false, candidate.DisplayTitle ?? candidate.Title, candidate.Date,
            candidate.Time, candidate.EndTime, candidate.Location,
            candidate.ScheduleEvidence ?? new AcademicScheduleEvidence(notice.Source, candidate.Evidence), reason)
        { DateRole = candidate.DateRole is AcademicDateRole.Start or AcademicDateRole.Deadline ? candidate.DateRole : null };
        var proposals = (candidate.ScheduleProposals ?? ImmutableArray<AcademicScheduleProposal>.Empty).Add(suggestion);
        var held = onlyClock
            ? candidate with { Time = null, EndTime = null, ScheduleProposals = proposals }
            : candidate with { Date = null, Time = null, EndTime = null, DateRole = null, ScheduleEvidence = null, ScheduleProposals = proposals };
        return byRule ? held.RequireReview(reason) : held.RequireModelReview(reason);
    }

    /// <summary>The local reader's reading, which the review confirmed, replaces the model's.</summary>
    private static AcademicCandidate WithLocalReading(AcademicCandidate candidate, AcademicScheduleReading local, AcademicNotice notice)
    {
        var evidence = local.Evidence is { Length: > 0 } quote && notice.Text.Contains(quote, StringComparison.Ordinal)
            ? new AcademicScheduleEvidence(notice.Source, quote) : candidate.ScheduleEvidence;
        var wording = local.Time is null && local.Wording is { } spoken && (IsGroundedScheduleWording(spoken, candidate.Evidence) ||
            evidence is not null && IsGroundedScheduleWording(spoken, evidence.Quote)) ? spoken : null;
        return candidate with
        {
            Date = local.Date, Time = local.Time, EndTime = local.EndTime, ScheduleEvidence = evidence, ScheduleWording = wording
        };
    }

    /// <summary>
    /// Where no review answered (it is turned off), a conflict between the model's and the local reading is held as before
    /// the review existed for it: the card waits in 待核对 and the model's reading stays a suggestion.
    /// </summary>
    private static void SettleUnreviewedReadings(AcademicExtractionResult result, IEnumerable<AcademicNotice> notices)
    {
        var byId = notices.DistinctBy(notice => notice.Source.MessageId, StringComparer.Ordinal)
            .ToDictionary(notice => notice.Source.MessageId, StringComparer.Ordinal);
        foreach (var messageId in result.Keys.ToArray())
        {
            var candidates = result[messageId];
            if (!candidates.Any(candidate => candidate.ScheduleReadings is not null) ||
                !byId.TryGetValue(messageId, out var notice)) continue;
            result[messageId] = candidates.Select(candidate => candidate.ScheduleReadings is null ? candidate : HoldModelReading(
                candidate with { ScheduleReadings = null, AwaitsScheduleReview = false, OnlyClockAwaitsReview = false }, notice,
                candidate.OnlyClockAwaitsReview ? AcademicCandidate.UngroundedTimeReviewReason : "模型给出的日期或可选日期无法在原文中核实。",
                candidate.OnlyClockAwaitsReview, byRule: true)).ToArray();
        }
    }

    private static AcademicCandidate ApplyReviewedFields(AcademicCandidate candidate, ReviewedFields fields) => candidate with
    {
        DisplayTitle = fields.Title ?? candidate.DisplayTitle,
        Details = fields.Summary ?? candidate.Details,
        Course = fields.Course ?? candidate.Course,
        Audience = fields.Audience ?? candidate.Audience,
        Location = fields.Location ?? candidate.Location,
        LocationEvidence = fields.Location is null ? candidate.LocationEvidence : fields.CitedEvidence
    };

    private static string ScheduleReviewDisagreement(ReviewVerdict verdict, string fallback)
    {
        if (verdict.ScheduleCorrectionRejected) return UnverifiedScheduleCorrectionReason;
        var said = verdict.Reason?.Trim();
        return ScheduleReviewDisagreementPrefix + (IsText(said, MaximumReviewReasonLength) && !ContainsCitation(said) ? said : fallback);
    }

    // The review saw the same message and pictures and agrees with the model's reading: the reading the hold had set
    // aside becomes the item's schedule, cited as the local check recorded it. Keep any sibling proposals intact.
    private static AcademicCandidate AdoptReviewedProposal(AcademicCandidate candidate, AcademicScheduleProposal proposal)
    {
        var dated = proposal.Date is not null && candidate.Date != proposal.Date;
        var timed = proposal.Time is not null && candidate.Time != proposal.Time;
        var remaining = candidate.ScheduleProposals is { IsDefaultOrEmpty: false } existing
            ? existing.Remove(proposal)
            : ImmutableArray<AcademicScheduleProposal>.Empty;
        return (candidate with
        {
            Date = dated ? proposal.Date : candidate.Date,
            DateOptions = dated ? null : candidate.DateOptions,
            UnrepresentableRange = dated ? null : candidate.UnrepresentableRange,
            ScheduleWording = dated || timed ? null : candidate.ScheduleWording,
            Time = dated || timed ? proposal.Time : candidate.Time,
            EndTime = dated || timed ? proposal.EndTime : candidate.EndTime,
            DateRole = dated || proposal.DateRole is not null ? proposal.DateRole ?? candidate.DateRole : candidate.DateRole,
            Location = proposal.Location ?? candidate.Location,
            LocationEvidence = proposal.LocationEvidence ?? (proposal.Location is null || proposal.Location == candidate.Location
                ? candidate.LocationEvidence : null),
            ScheduleEvidence = dated || timed ? proposal.Evidence : candidate.ScheduleEvidence,
            ScheduleProposals = remaining.IsEmpty ? null : remaining
        }).ClearReview();
    }

    private static AcademicCandidate ApplyRegistrationSessionVerdict(AcademicCandidate candidate, string proposalId, ReviewVerdict verdict,
        AcademicAdvancedOptions advanced)
    {
        if (candidate.Registration is null || candidate.ScheduleProposals is not { IsDefaultOrEmpty: false } proposals)
            return candidate;
        var index = -1;
        for (var i = 0; i < proposals.Length; i++)
            if (proposals[i].Id == proposalId) { index = i; break; }
        if (index < 0) return candidate;
        var proposal = proposals[index];
        if (verdict.Consistent == true && verdict.Schedule is { CitedEvidence: not null } schedule)
            proposal = proposal with { Date = schedule.Day, Time = schedule.Start, EndTime = schedule.End,
                Evidence = schedule.CitedEvidence, UnparsedModelTiming = null };
        if (verdict.Consistent == true && advanced.ConflictResolution == AcademicConflictResolution.SuggestOnly)
            return candidate with { ScheduleProposals = proposals.SetItem(index,
                proposal with { Reason = "复核模型已确认这个场次，按设置保留为建议。" }) };
        if (verdict.Consistent == true && proposal.UnparsedModelTiming is null && proposal.Date is { } day)
        {
            var wording = proposal.Time is null ? ReadCitedDayPeriod(day, proposal.Evidence) : null;
            var promoted = new AcademicRegistrationSession(day, proposal.Time, proposal.EndTime, proposal.Location, wording, proposal.Evidence)
            {
                Title = string.Equals(proposal.Title, candidate.Registration.ActivityTitle, StringComparison.Ordinal)
                    ? null : proposal.Title,
                LocationEvidence = proposal.LocationEvidence
            };
            var activity = candidate.Registration.ActivityTitle;
            var merged = candidate.Registration.GetSessions().Append(promoted)
                .DistinctBy(session => (session.TitleIdentity(activity), session.Date, session.Time, session.Location))
                .ToImmutableArray();
            var registration = merged.Length == 1
                ? candidate.Registration with { Session = merged[0], Sessions = null }
                : candidate.Registration with { Session = null, Sessions = merged.Select(session =>
                    session.Title is null ? session with { Title = activity } : session).ToImmutableArray() };
            var remaining = proposals.RemoveAt(index);
            return candidate with
            {
                Registration = registration,
                ScheduleProposals = remaining.IsEmpty ? null : remaining
            };
        }

        var reason = ScheduleReviewDisagreement(verdict, "活动场次的日期或时刻与原文说法不一致，请核对。");
        return candidate with
        {
            ScheduleProposals = proposals.SetItem(index, proposal with { Reason = reason })
        };
    }

    private sealed record ProposedSessionWire(string? Title, string Date, string? Time, string? EndTime, string? Location);

    private sealed record ReviewClaimWire(string Id, string Source, string Title, string Kind, string? Change, string? DateRole, string? Date,
        string? Time, string? EndTime, string Evidence, PreviousWire? Previous, string? Concern,
        AcademicExtractionClaim? Original = null, string? Location = null, string? Summary = null, string? Audience = null,
        string? Course = null, string? OriginalTiming = null, string? ModelConcern = null, string? SignupActivity = null,
        IReadOnlyList<ReviewReadingWire>? Readings = null, AuthorityCheckWire? AuthorityCheck = null, bool? AssignmentParts = null, bool? VerifiedOccurrence = null,
        IReadOnlyList<ProposedSessionWire>? ProposedSessions = null);

    private sealed record ReviewReadingWire(string Reading, string Date, string? Time, string? EndTime, string? DateQuote,
        string? TimeQuote);

    private static AcademicExtractionClaim OriginalClaim(ReplyItem item) => new(item.DisplayTitle ?? item.Title,
        item.Date, item.Time, item.EndTime, item.DateRole, item.Location, item.Course, item.Audience,
        item.Summary ?? item.Details, item.Evidence);

    private sealed record PreviousEvidenceWire(string SentAt, string Quote);
    private sealed record UserTimeWire(string? Date, string? Time, string? EndTime);
    private static UserTimeWire? ReviewUserTime(AcademicUserTime? value) => value is null ? null :
        new(value.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), FormatReviewClock(value.Time), FormatReviewClock(value.EndTime));
    private sealed record PreviousWire(string Title, string? Date, string? Time, string? EndTime,
        string? DateRole, string? Location, IReadOnlyList<PreviousEvidenceWire>? Evidence = null, string? Participation = null)
    {
        public SavedSessionWire[]? Sessions { get; init; }
        public UserTimeWire? UserSetTime { get; init; }
        public string? ReviewReason { get; init; }
    }

    // The saved item the model said this message changes or repeats, as the review is shown it.
    private static PreviousWire? PreviousOf(AcademicCandidate candidate, AcademicNotice notice, bool includeMatching = false)
    {
        static string? Day(DateOnly? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        bool SameArrangement(DateOnly? date, TimeOnly? time, TimeOnly? end, string? location) =>
            date == candidate.Date && time == candidate.Time && end == candidate.EndTime &&
            (location is null || candidate.LocationEvidence is null || location == candidate.Location);
        static string? Role(AcademicDateRole? value) => value switch
        {
            AcademicDateRole.Start => "start",
            AcademicDateRole.Deadline => "deadline",
            _ => null
        };
        var id = candidate.CalendarCancellationTargetId ??
            (candidate.Change is AcademicChange.Update or AcademicChange.Cancel ? candidate.TargetItemId : candidate.SameSavedItemId);
        if (id is null) return null;
        var target = notice.CatalogSavedItems.Concat(notice.ExistingItems ?? []).FirstOrDefault(item => item.Id == id);
        if (target is not null)
        {
            var value = target.Value;
            var showSessions = candidate.CalendarCancellationTargetId is not null ||
                SavedSessionParent(candidate, notice) is not null ||
                (target.Value.Registration?.GetSessions().Count > 0 && candidate.Registration?.GetSessions().Count > 0);
            if (!showSessions && !includeMatching && candidate.Change == AcademicChange.Create &&
                SameArrangement(value.Date, value.Time, value.EndTime, value.Location)) return null;
            var evidence = EarlierEvidence(target, notice);
            return new(value.DisplayTitle ?? value.Title, Day(value.Date), FormatReviewClock(value.Time),
                FormatReviewClock(value.EndTime), Role(value.DateRole), value.Location, evidence.Length == 0 ? null : evidence,
                target.Participation switch { AcademicParticipationDecision.Participating => "participating", AcademicParticipationDecision.Declined => "declined", _ => null })
            {
                Sessions = showSessions ? SavedReviewSessions(target, notice) : null,
                UserSetTime = ReviewUserTime(target.UserTimeFor()),
                ReviewReason = target.Status == AcademicItemStatus.Review || value.NeedsReview ? value.ReviewReason : null
            };
        }
        if (notice.SavedItemsForComparison.FirstOrDefault(item => item.ItemId == id) is { } saved &&
            (includeMatching || candidate.Change != AcademicChange.Create || !SameArrangement(saved.Date, saved.Time, saved.EndTime, saved.Location)))
            return new(saved.Title, Day(saved.Date), FormatReviewClock(saved.Time), FormatReviewClock(saved.EndTime),
                Role(saved.DateRole), saved.Location);
        return null;
    }

    private static PreviousEvidenceWire[] EarlierEvidence(AcademicItem target, AcademicNotice notice)
    {
        var evidence = new[] { (target.Value, target.Sources.Count == 1 ? target.Sources[0] : null) }
            .Concat((target.PreviousValues ?? []).Select(revision => (revision.Value, revision.Source)))
            .SelectMany(entry => new AcademicScheduleEvidence?[]
            {
                entry.Item1.ScheduleEvidence,
                !entry.Item1.EvidenceUnverified && entry.Item2 is { } source ? new(source, entry.Item1.Evidence) : null
            });
        return evidence.OfType<AcademicScheduleEvidence>()
            .Where(entry => IsEarlierReviewEvidence(entry, notice))
            .DistinctBy(entry => entry.Quote, StringComparer.Ordinal).Take(5)
            .Select(ReviewEvidence).ToArray();
    }

    private static bool IsEarlierReviewEvidence(AcademicScheduleEvidence entry, AcademicNotice notice) =>
        entry.Source.GroupId == notice.Source.GroupId && entry.Source.SentAtUtc <= notice.Source.SentAtUtc &&
        entry.Source.MessageId != notice.Source.MessageId && !string.IsNullOrWhiteSpace(entry.Quote);

    private static PreviousEvidenceWire ReviewEvidence(AcademicScheduleEvidence entry) =>
        new(entry.Source.SentAtUtc.ToOffset(BeijingOffset).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            entry.Quote.Length <= 600 ? entry.Quote : entry.Quote[..600]);

    /// <summary>The model's clock, cited verbatim as a clock, when the local reader could not confirm it.</summary>
    private static TimeOnly? CitedClock(ReplyItem item, string timingEvidence, AcademicItemKind kind) =>
        ParseModelTime(item.Time, allowEndOfDay: kind == AcademicItemKind.Task) is { } claimed && IsText(item.TimeQuote, 48) &&
        ClockLike.IsMatch(item.TimeQuote) && AcademicQuoteGrounding.Find(timingEvidence, item.TimeQuote, 48) is not null &&
        // A cited clock the local reader does read must at least read as the claimed value on its own.
        (ParseTime(item.TimeQuote.Trim(), allowEndOfDay: kind == AcademicItemKind.Task) is not { } read || read == claimed)
            ? claimed : null;

    internal sealed record ReviewVerdict
    {
        public bool? Consistent { get; init; }
        public bool? ModelConcernResolved { get; init; }
        public bool? Supplement { get; init; }
        public string? SameAssignmentAs { get; init; }
        public bool? ScheduleChangeAffectsPlans { get; init; }
        public string? RescheduledSession { get; init; }
        public string? Reason { get; init; }
        /// <summary>For an item shown with two readings: the one the review confirms ("读法一" or "读法二").</summary>
        public string? Reading { get; init; }
        /// <summary>For a cancel with authority_check: the review judged the message an authoritative cancellation.</summary>
        public bool? Authoritative { get; init; }
        [JsonIgnore]
        public ReviewedSchedule? Schedule { get; init; }
        [JsonIgnore]
        public ReviewedFields? Fields { get; init; }
        [JsonIgnore]
        public bool ScheduleCorrectionRejected { get; init; }
        public string? CancellationScope { get; init; }
        public string? CalendarChange { get; init; }
        public string? CalendarChangeQuote { get; init; }
        public string[]? CancelledSessions { get; init; }
    }

    private static AcademicScheduleEvidence? ReviewCitation(IReadOnlyDictionary<string, AcademicNotice> sources, string? source, string? quote)
    {
        if (source is null || !sources.TryGetValue(source, out var original) || original.LinkedMaterialUnread ||
            !IsText(quote, 2400, multiline: true) || AcademicQuoteGrounding.Find(original.Text, quote, 2400) is not { } cited)
            return null;
        return new(original.Source, cited) { LinkedMaterial = original.LinkedMaterial };
    }

    private static ReviewedFields? ReadReviewedFields(JsonElement entry, IReadOnlyDictionary<string, AcademicNotice> sources)
    {
        if (!entry.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Object ||
            ReviewCitation(sources, ReviewText(fields, "source"), ReviewText(fields, "quote")) is not { } evidence)
            return null;

        string? Field(string name, int maxLength, bool multiline = false) =>
            ReviewText(fields, name) is { } value && IsText(value, maxLength, multiline) ? value : null;

        var location = Field("location", 200);
        if (location is not null && !evidence.Quote.Contains(location, StringComparison.Ordinal)) location = null;
        return new(evidence, Field("title", 180), location, Field("course", 150), Field("audience", 300),
            Field("summary", 1600, multiline: true));
    }

    internal sealed record ReviewedFields(AcademicScheduleEvidence CitedEvidence, string? Title, string? Location, string? Course,
        string? Audience, string? Summary);

    internal sealed record ReviewedSchedule(string? Date, string? Time, string? EndTime, string? DateRole, string? Source, string? Quote)
    {
        internal DateOnly Day { get; private set; }
        internal TimeOnly? Start { get; private set; }
        internal TimeOnly? End { get; private set; }
        internal AcademicDateRole Role { get; private set; }
        internal AcademicScheduleEvidence? CitedEvidence { get; private set; }

        internal bool TryRead(IReadOnlyDictionary<string, AcademicNotice> sources, AcademicItemKind kind)
        {
            CitedEvidence = ReviewCitation(sources, Source, Quote);
            if (CitedEvidence is null ||
                !DateOnly.TryParseExact(Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ||
                day == default || DateRole is not ("start" or "deadline" or "unspecified") ||
                kind == AcademicItemKind.Notice && DateRole == "deadline") return false;
            Role = DateRole switch { "start" => AcademicDateRole.Start, "deadline" => AcademicDateRole.Deadline, _ => AcademicDateRole.Unspecified };
            Start = ParseModelTime(Time, allowEndOfDay: kind == AcademicItemKind.Task && Role == AcademicDateRole.Deadline);
            End = ParseModelTime(EndTime, allowEndOfDay: false);
            if (Time is not null && Start is null || EndTime is not null && (Start is null || End is null || End <= Start))
                return false;
            Day = day;
            return true;
        }
    }

    /// <summary>A date the model cited verbatim in a wording the local reader cannot parse ("周天，22号").</summary>
    private static DateOnly? QuotedUnparsedDate(ReplyItem item, string timingEvidence, DateOnly localDate)
    {
        if (!DateOnly.TryParseExact(item.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var claimed) ||
            !IsText(item.DateQuote, 48) || !item.DateQuote.Any(character => char.IsDigit(character) || "周星期天日号".Contains(character)) ||
            AcademicQuoteGrounding.Find(timingEvidence, item.DateQuote, 48) is null)
            return null;
        // Only a wording the local reader cannot parse is deferred. One it does parse was already compared, in its full
        // context, and the outcome of that comparison stands.
        return ParseDate(item.DateQuote.Trim(), localDate) is null ? claimed : null;
    }

    /// <summary>
    /// The model and reasoning effort of the independent review, as the advanced option chose: the extraction's own, the
    /// same model one level lower, or another Codex model. Codex reviews retain at least low reasoning.
    /// </summary>
    internal static (string? ModelId, string? ReasoningEffort) ReviewModelFor(AcademicAdvancedOptions advanced,
        string? modelId, string? reasoningEffort)
    {
        // API model IDs are disjoint from the Codex catalog, including when the client is wrapped for background use.
        var usesApi = QwenAiDefaults.IsWorkspaceModel(modelId);
        if (advanced.ReviewModel == AcademicReviewModel.LowerEffort)
        {
            var levels = ReasoningEffortPolicy.GetOptions(usesApi, modelId ?? LocalAiDefaults.PreferredModelId)
                .Select(option => option.Value).Where(value => usesApi || value != "none").ToList();
            var index = reasoningEffort is null ? -1 : levels.IndexOf(reasoningEffort);
            return (modelId, index > 0 ? levels[index - 1] : reasoningEffort);
        }
        if (!usesApi && advanced is { ReviewModel: AcademicReviewModel.Separate, ReviewModelId: { } separate })
        {
            var levels = ReasoningEffortPolicy.GetOptions(false, separate).Select(option => option.Value).ToList();
            var effort = reasoningEffort is not null && levels.Contains(reasoningEffort) ? reasoningEffort
                : levels.Contains("high") ? "high" : levels.FirstOrDefault() ?? reasoningEffort;
            return (separate, effort);
        }
        return (modelId, reasoningEffort);
    }

    /// <summary>The message names more than one distinct date, so another date may fit the item better.</summary>
    private static bool HasSeveralDates(AcademicNotice notice)
    {
        var localDate = DateOnly.FromDateTime(notice.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime);
        return DateToken.Matches(notice.Text).Select(match => ParseDate(match.Value.Trim(), localDate))
            .OfType<DateOnly>().Distinct().Skip(1).Any();
    }

    /// <summary>The model's end time, cited verbatim as a clock after a known start.</summary>
    private static TimeOnly? CitedEndClock(ReplyItem item, string timingEvidence, TimeOnly? start) =>
        start is { } begin && begin != AcademicClockTime.EndOfDay && ParseModelTime(item.EndTime, allowEndOfDay: false) is { } end &&
        end > begin && IsText(item.EndTimeQuote, 48) && ClockLike.IsMatch(item.EndTimeQuote) &&
        AcademicQuoteGrounding.Find(timingEvidence, item.EndTimeQuote, 48) is not null &&
        (ParseTime(item.EndTimeQuote.Trim()) is not { } read || read == end)
            ? end : null;

    /// <summary>
    /// "晚7点" read as an evening clock, where the user chose so. A quote that only ever appears as part of "最晚" is a
    /// cutoff word, never an evening clock.
    /// </summary>
    private static TimeOnly? EveningClock(ReplyItem item, string timingEvidence)
    {
        if (!IsText(item.TimeQuote, 48)) return null;
        var quote = item.TimeQuote.Trim();
        if (quote.StartsWith("晚上", StringComparison.Ordinal) || quote.StartsWith("晚间", StringComparison.Ordinal))
            return null;
        if (quote.StartsWith('晚'))
        {
            var standalone = false;
            for (var index = timingEvidence.IndexOf(quote, StringComparison.Ordinal); index >= 0;
                 index = timingEvidence.IndexOf(quote, index + 1, StringComparison.Ordinal))
                if (index == 0 || timingEvidence[index - 1] != '最') standalone = true;
            if (!standalone) return null;
            return ParseTime("晚上" + quote[1..]) is { } evening && ParseModelTime(item.Time, allowEndOfDay: false) == evening ? evening : null;
        }
        // Also accept bare clock quote (e.g. "8点") immediately preceded by standalone "晚" (never "最晚") in timingEvidence.
        var prefixed = "晚" + quote;
        var standalonePrefixed = false;
        for (var index = timingEvidence.IndexOf(prefixed, StringComparison.Ordinal); index >= 0;
             index = timingEvidence.IndexOf(prefixed, index + 1, StringComparison.Ordinal))
            if (index == 0 || timingEvidence[index - 1] != '最') standalonePrefixed = true;
        if (!standalonePrefixed) return null;
        return ParseTime("晚上" + quote) is { } parsed && ParseModelTime(item.Time, allowEndOfDay: false) == parsed ? parsed : null;
    }
}
