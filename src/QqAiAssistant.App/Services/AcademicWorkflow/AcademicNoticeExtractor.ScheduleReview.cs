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

    /// <summary>
    /// The independent review agreed that this message gives a new schedule for the saved item the model matched it to.
    /// In memory only, like <see cref="AwaitsScheduleReview"/>.
    /// </summary>
    [JsonIgnore]
    internal bool ConfirmedScheduleChange { get; init; }

    /// <summary>Only the clock waits for the review; the date was confirmed locally. In memory only.</summary>
    [JsonIgnore]
    internal bool OnlyClockAwaitsReview { get; init; }
}

/// <summary>
/// A second, separate model call checks each extracted date and time against the message it came from: whether the
/// message says the same, and whether another date in it fits the item better. It sees only the messages (with their
/// original images where those were read) and the extracted items, not the extraction's reasoning.
/// </summary>
public sealed partial class AcademicNoticeExtractor
{
    internal const string PendingScheduleReviewReason = "日期或时刻还没有经过独立复核，请对照原文。";
    internal const string ScheduleReviewDisagreementPrefix = "独立复核认为与原文不符：";
    internal const string UngroundedTitleReviewReason = "引用的原文不足以核实事项名称。";
    internal const string UnverifiedScheduleReferenceReviewReason = "模型引用的时间上下文无法与这条通知核对。";
    internal const string TentativeScheduleReviewReason = "原文中的安排仍带有暂定或不确定的表述。";
    // Words that may make a date tentative, beyond the shared doubt list. A hit only holds a new item for the review.
    private static readonly System.Text.RegularExpressions.Regex TentativeWording = Pattern(
        "初定|拟定|拟于|拟在|预计|估计|大约|左右|暂时|有可能|看情况|视情况|待确认|待公布|待安排|另行安排|以通知为准|时间未定|具体时间另");
    // A cited clock: digits or Chinese numerals with 点/时/a colon, or a twelve-hour "7pm".
    private static readonly System.Text.RegularExpressions.Regex ClockLike = Pattern(
        @"[0-9０-９零〇一二两三四五六七八九十]{1,3}\s*(?:[点时:：]|[aApP]\.?[mM])");
    private const int MaximumReviewImages = 24;
    internal const int MaximumReviewItemsPerCall = 60;
    private const int MaximumReviewReasonLength = 80;
    private static readonly JsonSerializerOptions ReviewReadOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, MaxDepth = 4 };
    private static readonly JsonSerializerOptions ReviewWireOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal const string ScheduleReviewQuestion =
        "你是日程核对员。下面是若干条群消息原文（m1、m2……，每条标有北京时间的发信时间），以及另一个模型从这些消息中提取的事项。" +
        "提取结果未经核实，不要假定它正确。\n" +
        "逐条判断每个事项的标题、日期、时刻、开始或截止，是否与它所在消息原文的说法一致：\n" +
        "1. 按发信时间换算“今天”“本周日”“下周三”“22号”等相对说法；\n" +
        "2. 原文只说“中午”“下午”“晚上”这类时段时，只有通常对应的时刻（中午即12:00）算一致，具体到分钟的猜测算不一致；\n" +
        "3. 看同一条消息里是否有另一个日期或时刻更像这条事项的，例如活动日期和报名截止日期不同；" +
        "原文给出几个可选日期（“或”）而事项只取了其中一个，算不一致；\n" +
        "4. 消息附带的图片和文件页面画面都列在该消息下，以画面为准，本机识别的文字可能有错；没有附画面就只看文字；\n" +
        "5. 标题要确实是这条消息所说的那件事，可以概括，但不能张冠李戴或无中生有；\n" +
        "6. 原文表明这个日期或时刻只是暂定、待通知或可能变化的，算不一致；只是别的事情不确定（例如是否需要打印），不影响；\n" +
        "7. 带 previous 的事项：另一个模型认为这条消息是在给那个已存事项新的安排。还要判断这条消息是否确实在说同一件事" +
        "（不同章节、不同周次的作业或活动是两件事），并且给出的正是事项里写的新安排；两件事就算不一致。\n" +
        "只输出一个 JSON 数组，每个事项一项：{\"id\":\"r1\",\"consistent\":true,\"reason\":\"\"}。" +
        "不一致时 reason 用一句中文说明原文实际怎么说，不超过60字；一致时 reason 留空。不要输出其他内容。\n" +
        "待核对事项：\n";

    /// <summary>
    /// Reviews the dated items of an extraction result. A notice whose review could not be completed is held as
    /// failed (partial callers) or fails the whole batch; it is never taken as reviewed.
    /// </summary>
    private async Task ReviewSchedulesAsync(AcademicExtractionResult result, IEnumerable<AcademicNotice> notices,
        string? modelId, string? reasoningEffort, bool acceptPartial, CancellationToken cancellationToken)
    {
        var byId = notices.Where(notice => !string.IsNullOrWhiteSpace(notice.Text))
            .DistinctBy(notice => notice.Source.MessageId, StringComparer.Ordinal)
            .ToDictionary(notice => notice.Source.MessageId, StringComparer.Ordinal);
        var targets = new List<(string MessageId, int Index)>();
        foreach (var (messageId, candidates) in result)
        {
            if (!byId.TryGetValue(messageId, out var notice) || result.Failures.ContainsKey(messageId)) continue;
            for (var index = 0; index < candidates.Count; index++)
                if (NeedsScheduleReview(candidates[index], notice)) targets.Add((messageId, index));
        }
        if (targets.Count == 0) return;

        foreach (var chunk in ReviewChunks(targets))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await ReviewChunkAsync(result, byId, chunk, modelId, reasoningEffort, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is InvalidDataException or LocalAiException)
            {
                result.TokenUsage = AcademicRunTokenUsage.Sum(result.TokenUsage, ReplyUsage(error));
                if (!acceptPartial)
                {
                    if (result.TokenUsage is { } total) ReplyUsages.AddOrUpdate(error, total);
                    throw;
                }
                foreach (var messageId in chunk.Select(target => target.MessageId).Distinct(StringComparer.Ordinal))
                {
                    result.Forget(messageId);
                    result.Failures[messageId] = DiagnosticFailure.ScheduleReviewUnavailable;
                }
            }
        }
    }

    private static bool NeedsScheduleReview(AcademicCandidate candidate, AcademicNotice notice) =>
        candidate.AwaitsScheduleReview || ReviewResolves(candidate, notice) ||
        candidate.Kind != AcademicItemKind.Notice && candidate.Date is not null;

    /// <summary>
    /// A local check that could not decide, where the review can: a title the model worded itself, a quote the model
    /// read from an image that local recognition misread, or a time cited from an attached picture or scanned page.
    /// The review sees the same message and pictures; when it agrees, the hold is lifted.
    /// </summary>
    private static bool ReviewResolves(AcademicCandidate candidate, AcademicNotice notice)
    {
        if (candidate.ReviewReasonOrigin != AcademicReviewReasonOrigin.Rule) return false;
        if (candidate.ReviewReason == UngroundedTitleReviewReason) return true;
        if (candidate.ReviewReason == TentativeScheduleReviewReason) return candidate.Change == AcademicChange.Create;
        var dated = candidate.Date is null && AdoptableProposal(candidate) is { Date: not null };
        if (candidate.ReviewReason == AnchorQuoteReviewReason(notice))
            return (dated || candidate.ScheduleProposals is null or { Length: 0 }) && notice.IsImageText && notice.VisualImages.Count > 0;
        return candidate.ReviewReason == UnverifiedScheduleReferenceReviewReason && dated && ReviewPictures(notice).Any();
    }

    // The one suggestion that the hold itself created (same reason), which an agreeing review turns into the schedule.
    private static AcademicScheduleProposal? AdoptableProposal(AcademicCandidate candidate) =>
        candidate.ScheduleProposals is { Length: 1 } proposals &&
        proposals[0] is { IsRegistrationSession: false } proposal && proposal.Reason == candidate.ReviewReason ? proposal : null;

    // The message's own image and the pictures or scanned pages attached to it that were actually read.
    private static IEnumerable<QqAiAssistant.App.Services.Harness.HarnessImageAsset> ReviewPictures(AcademicNotice notice) =>
        notice.VisualImages.Concat(notice.AttachedMaterials.Where(material => !material.LinkedMaterialUnread &&
            material.Source.GroupId == notice.Source.GroupId).SelectMany(material => material.VisualImages));

    private static IEnumerable<List<(string MessageId, int Index)>> ReviewChunks(List<(string MessageId, int Index)> targets)
    {
        var chunk = new List<(string MessageId, int Index)>();
        var messages = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in targets.GroupBy(target => target.MessageId, StringComparer.Ordinal))
        {
            var items = group.ToArray();
            if (chunk.Count > 0 && (messages.Count == MaximumBatchSize || chunk.Count + items.Length > MaximumReviewItemsPerCall))
            {
                yield return chunk;
                chunk = [];
                messages.Clear();
            }
            messages.Add(group.Key);
            chunk.AddRange(items.Take(MaximumReviewItemsPerCall));
        }
        if (chunk.Count > 0) yield return chunk;
    }

    private async Task ReviewChunkAsync(AcademicExtractionResult result, IReadOnlyDictionary<string, AcademicNotice> byId,
        List<(string MessageId, int Index)> chunk, string? modelId, string? reasoningEffort, CancellationToken cancellationToken)
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var anchors = new Dictionary<string, AcademicNotice>(StringComparer.Ordinal);
        var evidence = new List<AiEvidence>();
        foreach (var messageId in chunk.Select(target => target.MessageId).Distinct(StringComparer.Ordinal))
        {
            var alias = AcademicExtractionWire.MessageId(evidence.Count + 1);
            aliases[messageId] = alias;
            anchors[alias] = byId[messageId];
            evidence.Add(BuildEvidence(alias, byId[messageId], AnchorRole(byId[messageId], "原文")));
        }
        var rows = chunk.Select((target, index) => (Id: "r" + (index + 1).ToString(CultureInfo.InvariantCulture), target.MessageId,
            target.Index, Candidate: result[target.MessageId][target.Index])).ToArray();
        var claims = rows.Select(row => ReviewClaim(row.Id, aliases[row.MessageId], row.Candidate, byId[row.MessageId])).ToArray();
        var question = ScheduleReviewQuestion + JsonSerializer.Serialize(claims, ReviewWireOptions);

        var completion = await _client.CompleteAsync(new AiRequest(modelId ?? LocalAiDefaults.PreferredModelId, question, evidence)
        {
            IsAcademicExtraction = true,
            AcademicGroupName = AcademicExtractionWire.CleanName(anchors.Values.First().Source.GroupName, 256),
            AcademicImages = anchors.SelectMany(pair => ReviewPictures(pair.Value).Select(image => image.WithAcademicAlias(pair.Key)))
                .Take(MaximumReviewImages).ToArray(),
            ReasoningEffort = reasoningEffort ?? LocalAiDefaults.ReasoningEffort,
            MaximumOutputTokens = 4096
        }, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var usage = AcademicRunTokenUsage.From(completion.Usage);
        InvalidDataException Unusable() => WithUsage(Rejected(DiagnosticFailure.ScheduleReviewUnavailable), usage);
        if (completion.Status != AiCompletionStatus.Completed || completion.FinishReason == "length") throw Unusable();

        ReviewVerdict[]? verdicts;
        try { verdicts = JsonSerializer.Deserialize<ReviewVerdict[]>(completion.Answer, ReviewReadOptions); }
        catch (JsonException) { throw Unusable(); }
        if (verdicts is null || verdicts.Length != rows.Length) throw Unusable();
        var byRow = new Dictionary<string, ReviewVerdict>(StringComparer.Ordinal);
        foreach (var verdict in verdicts)
            if (verdict?.Id is null || verdict.Consistent is null || !byRow.TryAdd(verdict.Id, verdict)) throw Unusable();
        if (rows.Any(row => !byRow.ContainsKey(row.Id))) throw Unusable();

        result.TokenUsage = AcademicRunTokenUsage.Sum(result.TokenUsage, usage);
        foreach (var group in rows.GroupBy(row => row.MessageId, StringComparer.Ordinal))
        {
            var notice = byId[group.Key];
            var updated = result[group.Key].ToArray();
            foreach (var row in group)
                updated[row.Index] = ApplyScheduleVerdict(row.Candidate, notice, byRow[row.Id]);
            result[group.Key] = updated;
        }
    }

    private static InvalidDataException WithUsage(InvalidDataException error, AcademicRunTokenUsage? usage)
    {
        if (usage is not null) ReplyUsages.AddOrUpdate(error, usage);
        return error;
    }

    private static ReviewClaimWire ReviewClaim(string id, string source, AcademicCandidate candidate, AcademicNotice notice)
    {
        var proposal = candidate.Date is null ? candidate.ScheduleProposals?.FirstOrDefault() : null;
        var date = candidate.Date ?? proposal?.Date;
        var time = candidate.Date is not null ? candidate.Time : proposal?.Time;
        var end = candidate.Date is not null ? candidate.EndTime : proposal?.EndTime;
        var role = candidate.Date is not null ? candidate.DateRole : proposal?.DateRole;
        return new(id, source, candidate.DisplayTitle ?? candidate.Title, candidate.Kind switch { AcademicItemKind.Task => "task", AcademicItemKind.Notice => "notice", _ => "event" },
            role switch { AcademicDateRole.Deadline => "deadline", AcademicDateRole.Start => "start", _ => null },
            date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), FormatClock(time), FormatClock(end),
            candidate.Evidence.Length <= 300 ? candidate.Evidence : candidate.Evidence[..300], PreviousOf(candidate, notice));

        static string? FormatClock(TimeOnly? value) => value is null ? null :
            value == AcademicClockTime.EndOfDay ? AcademicClockTime.EndOfDayText : value.Value.ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    internal static AcademicCandidate ApplyScheduleVerdict(AcademicCandidate candidate, AcademicNotice notice, ReviewVerdict verdict)
    {
        var resolvable = ReviewResolves(candidate, notice);
        var waiting = candidate.AwaitsScheduleReview;
        var onlyClock = candidate.OnlyClockAwaitsReview;
        var previous = PreviousOf(candidate, notice);
        candidate = candidate with { AwaitsScheduleReview = false, OnlyClockAwaitsReview = false };
        if (verdict.Consistent == true)
        {
            // Shown the saved item, the review agrees this message is its new schedule: the store may apply it.
            if (previous is not null && candidate.Change == AcademicChange.Create) candidate = candidate with { ConfirmedScheduleChange = true };
            if (resolvable) return AdoptableProposal(candidate) is { } proposal ? AdoptReviewedProposal(candidate, proposal) : candidate.ClearReview();
            return waiting && candidate.ReviewReason == PendingScheduleReviewReason ? candidate.ClearReview() : candidate;
        }

        var said = verdict.Reason?.Trim();
        var reason = ScheduleReviewDisagreementPrefix + (IsText(said, MaximumReviewReasonLength) && !ContainsCitation(said)
            ? said : "标题、日期或时刻与原文说法不一致，请核对。");
        if (resolvable || !waiting || candidate.Change != AcademicChange.Create) return candidate.RequireReview(reason);
        // A claim resting only on the model's citation becomes a suggestion beside the original, not a scheduled date.
        var suggestion = new AcademicScheduleProposal(false, candidate.DisplayTitle ?? candidate.Title, candidate.Date,
            candidate.Time, candidate.EndTime, candidate.Location,
            candidate.ScheduleEvidence ?? new AcademicScheduleEvidence(notice.Source, candidate.Evidence), reason)
        { DateRole = candidate.DateRole is AcademicDateRole.Start or AcademicDateRole.Deadline ? candidate.DateRole : null };
        // Where only the clock was in question, the locally confirmed date stays and only the clock is set aside.
        return (onlyClock ? candidate with
        {
            Time = null, EndTime = null,
            ScheduleProposals = (candidate.ScheduleProposals ?? System.Collections.Immutable.ImmutableArray<AcademicScheduleProposal>.Empty).Add(suggestion)
        } : candidate with
        {
            Date = null, Time = null, EndTime = null, DateRole = null, ScheduleEvidence = null,
            ScheduleProposals = (candidate.ScheduleProposals ?? System.Collections.Immutable.ImmutableArray<AcademicScheduleProposal>.Empty).Add(suggestion)
        }).RequireReview(reason);
    }

    // The review saw the same message and pictures and agrees with the model's reading: the reading the hold had set
    // aside becomes the item's schedule, cited as the local check recorded it.
    private static AcademicCandidate AdoptReviewedProposal(AcademicCandidate candidate, AcademicScheduleProposal proposal)
    {
        var dated = proposal.Date is not null && candidate.Date is null;
        return (candidate with
        {
            Date = dated ? proposal.Date : candidate.Date,
            Time = dated ? proposal.Time : candidate.Time,
            EndTime = dated ? proposal.EndTime : candidate.EndTime,
            DateRole = dated ? proposal.DateRole ?? candidate.DateRole : candidate.DateRole,
            Location = proposal.Location ?? candidate.Location,
            ScheduleEvidence = dated ? proposal.Evidence : candidate.ScheduleEvidence,
            ScheduleProposals = null
        }).ClearReview();
    }

    private sealed record ReviewClaimWire(string Id, string Source, string Title, string Kind, string? DateRole, string? Date,
        string? Time, string? EndTime, string Evidence, PreviousWire? Previous);

    private sealed record PreviousWire(string Title, string? Date, string? Time);

    // The saved item the model said this message changes or repeats, as the review is shown it.
    private static PreviousWire? PreviousOf(AcademicCandidate candidate, AcademicNotice notice)
    {
        static string? Day(DateOnly? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        static string? Clock(TimeOnly? value) => value is null ? null :
            value == AcademicClockTime.EndOfDay ? AcademicClockTime.EndOfDayText : value.Value.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (candidate.Change == AcademicChange.Update && candidate.TargetItemId is { } targetId &&
            notice.ExistingItems?.FirstOrDefault(item => item.Id == targetId) is { } target)
            return new(target.Value.DisplayTitle ?? target.Value.Title, Day(target.Value.Date), Clock(target.Value.Time));
        if (candidate.Change == AcademicChange.Create && candidate.SameSavedItemId is { } savedId &&
            notice.SavedItemsForComparison.FirstOrDefault(item => item.ItemId == savedId) is { } saved &&
            (saved.Date != candidate.Date || saved.Time != candidate.Time))
            return new(saved.Title, Day(saved.Date), Clock(saved.Time));
        return null;
    }

    /// <summary>The model's clock, cited verbatim as a clock, when the local reader could not confirm it.</summary>
    private static TimeOnly? CitedClock(ReplyItem item, string timingEvidence, AcademicItemKind kind) =>
        ParseModelTime(item.Time, allowEndOfDay: kind == AcademicItemKind.Task) is { } claimed && IsText(item.TimeQuote, 18) &&
        ClockLike.IsMatch(item.TimeQuote) && AcademicQuoteGrounding.Find(timingEvidence, item.TimeQuote, 18) is not null &&
        // A cited clock the local reader does read must at least read as the claimed value on its own.
        (ParseTime(item.TimeQuote.Trim(), allowEndOfDay: kind == AcademicItemKind.Task) is not { } read || read == claimed)
            ? claimed : null;

    internal sealed record ReviewVerdict
    {
        public string? Id { get; init; }
        public bool? Consistent { get; init; }
        public string? Reason { get; init; }
    }

    /// <summary>A date the model cited verbatim in a wording the local reader cannot parse ("周天，22号").</summary>
    private static DateOnly? QuotedUnparsedDate(ReplyItem item, string timingEvidence, DateOnly localDate)
    {
        if (!DateOnly.TryParseExact(item.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var claimed) ||
            !IsText(item.DateQuote, 24) || !item.DateQuote.Any(character => char.IsDigit(character) || "周星期天日号".Contains(character)) ||
            AcademicQuoteGrounding.Find(timingEvidence, item.DateQuote, 24) is null)
            return null;
        // Only a wording the local reader cannot parse is deferred. One it does parse was already compared, in its full
        // context, and the outcome of that comparison stands.
        return ParseDate(item.DateQuote.Trim(), localDate) is null ? claimed : null;
    }
}
