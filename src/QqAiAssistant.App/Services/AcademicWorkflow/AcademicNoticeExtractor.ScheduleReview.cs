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
        "你是日程核对员。下面是群消息原文（m1、m2……，含北京时间发信时间，以及归属该消息的上下文、网页/群文件正文和图片画面），" +
        "以及另一个模型提取的事项。提取结果未经核实，不要假定它正确。\n" +
        "请结合该消息的原文、图片画面（有图时以画面为准，本机识别文字可能有错）及附带的上下文和资料，自行判断每条事项的标题、日期、时刻以及开始或截止是否与原意一致。" +
        "带 previous 的事项还要判断这条消息是否确实在说同一件事并给出了该新安排。\n" +
        "只输出一个 JSON 数组，每个事项一项：{\"id\":\"r1\",\"consistent\":true,\"reason\":\"\"}。" +
        "不一致时 reason 用一句简明中文说明原文实际怎么说，不超过60字；一致时 reason 留空。不要输出其他内容。\n" +
        "待核对事项：\n";

    /// <summary>
    /// Reviews items that local program verification could not settle (or dated/flagged items when program verification
    /// is disabled). A notice whose review could not be completed is held as failed (partial callers) or fails the whole
    /// batch; it is never taken as reviewed.
    /// </summary>
    private async Task ReviewSchedulesAsync(AcademicExtractionResult result, IEnumerable<AcademicNotice> notices,
        string? modelId, string? reasoningEffort, bool acceptPartial, CancellationToken cancellationToken,
        bool verifyWithProgram = true, IReadOnlyDictionary<string, IReadOnlyList<AcademicNotice>>? linkedMaterials = null)
    {
        var byId = notices.Where(notice => !string.IsNullOrWhiteSpace(notice.Text))
            .DistinctBy(notice => notice.Source.MessageId, StringComparer.Ordinal)
            .ToDictionary(notice => notice.Source.MessageId, StringComparer.Ordinal);
        var targets = new List<(string MessageId, int Index)>();
        foreach (var (messageId, candidates) in result)
        {
            if (!byId.TryGetValue(messageId, out var notice) || result.Failures.ContainsKey(messageId)) continue;
            for (var index = 0; index < candidates.Count; index++)
                if (NeedsScheduleReview(candidates[index], notice, verifyWithProgram, linkedMaterials)) targets.Add((messageId, index));
        }
        if (targets.Count == 0) return;

        foreach (var chunk in ReviewChunks(targets))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await ReviewChunkAsync(result, byId, chunk, modelId, reasoningEffort, linkedMaterials, cancellationToken).ConfigureAwait(false);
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

    private static bool NeedsScheduleReview(AcademicCandidate candidate, AcademicNotice notice, bool verifyWithProgram,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicNotice>>? linkedMaterials = null) =>
        verifyWithProgram
            ? candidate.AwaitsScheduleReview || ReviewResolves(candidate, notice, linkedMaterials) ||
              (candidate.Change == AcademicChange.Create && PreviousOf(candidate, notice) is not null)
            : candidate.Kind != AcademicItemKind.Notice && candidate.Date is not null ||
              candidate.NeedsReview ||
              (candidate.Change == AcademicChange.Create && PreviousOf(candidate, notice) is not null);

    /// <summary>
    /// A local check that could not decide, where the review can: a title the model worded itself, a quote the model
    /// read from an image that local recognition misread, a date/time the local rule disputed, or a time cited from an
    /// attached picture, document, web page or context message. The review sees the same message, pictures and supporting
    /// materials; when it agrees, the hold is lifted.
    /// </summary>
    private static bool ReviewResolves(AcademicCandidate candidate, AcademicNotice notice,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicNotice>>? linkedMaterials = null)
    {
        if (candidate.ReviewReasonOrigin != AcademicReviewReasonOrigin.Rule) return false;
        if (candidate.ReviewReason == UngroundedTitleReviewReason) return true;
        if (candidate.ReviewReason == TentativeScheduleReviewReason) return candidate.Change == AcademicChange.Create;
        var proposal = AdoptableProposal(candidate);
        var dated = candidate.Date is null && proposal is { Date: not null };
        var timed = proposal is { Time: not null } && candidate.Time != proposal.Time;
        if (candidate.ReviewReason == AnchorQuoteReviewReason(notice))
            return (dated || candidate.ScheduleProposals is null or { Length: 0 }) && notice.IsImageText && notice.VisualImages.Count > 0;
        if (candidate.ReviewReason == UnverifiedScheduleReferenceReviewReason && (dated || timed))
            return ReviewPictures(notice, linkedMaterials).Any() || HasSupportingMaterials(notice, linkedMaterials);
        if (dated && candidate.ReviewReason == "模型给出的日期或可选日期无法在原文中核实。")
            return true;
        if ((dated || timed) && candidate.ReviewReason == AcademicCandidate.UngroundedTimeReviewReason)
            return true;
        if ((dated || proposal is not null || candidate.Date is not null) &&
            candidate.ReviewReason == "模型给出的时间用途与原文不符，请核对是开始时间还是截止时间。")
            return true;
        return false;
    }

    // The one suggestion that the hold itself created (same reason), which an agreeing review turns into the schedule.
    private static AcademicScheduleProposal? AdoptableProposal(AcademicCandidate candidate) =>
        candidate.ScheduleProposals is { Length: 1 } proposals &&
        proposals[0] is { IsRegistrationSession: false } proposal && proposal.Reason == candidate.ReviewReason ? proposal : null;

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

    private static bool HasSupportingMaterials(AcademicNotice notice,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicNotice>>? linkedMaterials) =>
        SupportingLinkedMaterials(notice, linkedMaterials).Any(material => !string.IsNullOrWhiteSpace(material.Text)) ||
        (notice.Context?.Any(item => item.Source.GroupId == notice.Source.GroupId && !string.IsNullOrWhiteSpace(item.Text)) == true);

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
        List<(string MessageId, int Index)> chunk, string? modelId, string? reasoningEffort,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicNotice>>? linkedMaterials, CancellationToken cancellationToken)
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
        var remainingCharacters = Math.Max(0, MaximumBatchCharacters - evidence.Sum(item => item.Text.Length));
        var remainingMaterials = Math.Min(MaximumLinkedMaterialCharacters, remainingCharacters);
        foreach (var (anchorAlias, notice) in anchors)
        {
            var linked = SupportingLinkedMaterials(notice, linkedMaterials);
            if (linked.Count > 0 && remainingMaterials > 0)
            {
                var dummyContext = new Dictionary<string, AcademicNotice>(StringComparer.Ordinal);
                var map = new Dictionary<string, IReadOnlyList<AcademicNotice>>(StringComparer.Ordinal) { [notice.Source.MessageId] = linked };
                remainingCharacters -= AppendLinkedMaterialEvidence(notice, anchorAlias, dummyContext, evidence, map, ref remainingMaterials);
            }
            if (notice.Context is not { Count: > 0 } contextList || remainingCharacters <= 0) continue;
            var referencedIds = chunk.Where(target => target.MessageId == notice.Source.MessageId)
                .Select(target => result[target.MessageId][target.Index])
                .SelectMany(candidate => new[]
                {
                    candidate.ScheduleEvidence?.Source.MessageId,
                    candidate.SubjectEvidence?.Source.MessageId,
                    candidate.LocationEvidence?.Source.MessageId
                })
                .Concat(chunk.Where(target => target.MessageId == notice.Source.MessageId)
                    .SelectMany(target => result[target.MessageId][target.Index].ScheduleProposals ?? [])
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
            target.Index, Candidate: result[target.MessageId][target.Index])).ToArray();
        var claims = rows.Select(row => ReviewClaim(row.Id, aliases[row.MessageId], row.Candidate, byId[row.MessageId])).ToArray();
        var question = ScheduleReviewQuestion + JsonSerializer.Serialize(claims, ReviewWireOptions);

        var completion = await _client.CompleteAsync(new AiRequest(modelId ?? LocalAiDefaults.PreferredModelId, question, evidence)
        {
            IsAcademicExtraction = true,
            AcademicGroupName = AcademicExtractionWire.CleanName(anchors.Values.First().Source.GroupName, 256),
            AcademicImages = anchors.SelectMany(pair => ReviewPictures(pair.Value, linkedMaterials).Select(image => image.WithAcademicAlias(pair.Key)))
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
                updated[row.Index] = ApplyScheduleVerdict(row.Candidate, notice, byRow[row.Id], linkedMaterials);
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
        var proposal = AdoptableProposal(candidate) ?? (candidate.Date is null ? candidate.ScheduleProposals?.FirstOrDefault() : null);
        var date = candidate.Date ?? proposal?.Date;
        var timedProposal = proposal?.Time is not null && candidate.Time != proposal.Time;
        var time = timedProposal ? proposal!.Time : (candidate.Date is not null ? candidate.Time : proposal?.Time);
        var end = timedProposal ? proposal!.EndTime : (candidate.Date is not null ? candidate.EndTime : proposal?.EndTime);
        var role = candidate.Date is not null ? (proposal?.DateRole ?? candidate.DateRole) : proposal?.DateRole;
        return new(id, source, candidate.DisplayTitle ?? candidate.Title, candidate.Kind switch { AcademicItemKind.Task => "task", AcademicItemKind.Notice => "notice", _ => "event" },
            role switch { AcademicDateRole.Deadline => "deadline", AcademicDateRole.Start => "start", _ => null },
            date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), FormatClock(time), FormatClock(end),
            candidate.Evidence.Length <= 300 ? candidate.Evidence : candidate.Evidence[..300], PreviousOf(candidate, notice));

        static string? FormatClock(TimeOnly? value) => value is null ? null :
            value == AcademicClockTime.EndOfDay ? AcademicClockTime.EndOfDayText : value.Value.ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    internal static AcademicCandidate ApplyScheduleVerdict(AcademicCandidate candidate, AcademicNotice notice, ReviewVerdict verdict,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicNotice>>? linkedMaterials = null)
    {
        var resolvable = ReviewResolves(candidate, notice, linkedMaterials);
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
        var timed = proposal.Time is not null && candidate.Time != proposal.Time;
        return (candidate with
        {
            Date = dated ? proposal.Date : candidate.Date,
            Time = dated || timed ? proposal.Time : candidate.Time,
            EndTime = dated || timed ? proposal.EndTime : candidate.EndTime,
            DateRole = dated || proposal.DateRole is not null ? proposal.DateRole ?? candidate.DateRole : candidate.DateRole,
            Location = proposal.Location ?? candidate.Location,
            ScheduleEvidence = dated || timed ? proposal.Evidence : candidate.ScheduleEvidence,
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
