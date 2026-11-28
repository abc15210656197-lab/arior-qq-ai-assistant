using System.Globalization;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Presentation;

/// <summary>The same message keeps its number in every field and in the update history.</summary>
internal sealed class AcademicEvidenceSourceNumbers(IEnumerable<AcademicSource> sources)
{
    private readonly Dictionary<(string Group, string Message, DateTimeOffset SentAt), int> _numbers = sources
        .DistinctBy(Key).OrderBy(source => source.SentAtUtc)
        .ThenBy(source => source.GroupId, StringComparer.Ordinal).ThenBy(source => source.MessageId, StringComparer.Ordinal)
        .Select((source, index) => (Key: Key(source), Number: index + 1))
        .ToDictionary(entry => entry.Key, entry => entry.Number);

    internal int? NumberFor(AcademicSource? source) => source is not null && _numbers.TryGetValue(Key(source), out var number)
        ? number : null;

    internal string? LabelFor(AcademicSource? source) => NumberFor(source) is { } number
        ? AcademicTimelineEntry.CircledNumber(number) : null;

    internal static (string Group, string Message, DateTimeOffset SentAt) Key(AcademicSource source) =>
        (source.GroupId, source.MessageId, source.SentAtUtc);
}

internal sealed record AcademicEvidenceExcerpt(string? NumberLabel, AcademicSource? Source, string? Quote,
    string? Value = null, bool IsPrevious = false, AcademicLinkedScheduleMaterial? Material = null,
    string? Annotation = null, bool IsRelated = false)
{
    public string Heading => string.Join(" · ", new[]
    {
        IsPrevious ? "原值" : null, NumberLabel, Source?.GroupName,
        Source is { SentAtUtc: var sent } && sent != default ? BeijingTime.DateTimeWithWeekday(sent) : null
    }.Where(part => !string.IsNullOrWhiteSpace(part)));

    public string DisplayQuote => !string.IsNullOrWhiteSpace(Quote) ? Quote : Source is null
        ? "未留存来源。" : "这条消息没有留存可显示的原话。";

    public bool CanOpenOriginal => Source is not null;
    public bool HasValue => !string.IsNullOrWhiteSpace(Value);
    public bool HasAnnotation => !string.IsNullOrWhiteSpace(Annotation);
    public Uri? MaterialUri => Material is { } material && AnswerLinkPolicy.TryGetWebUri(material.Url, out var uri) ? uri : null;
    public bool HasMaterialLink => MaterialUri is not null;
    public string MaterialLabel => Material?.IsImage == true ? "查看海报" : "查看资料";
    public string MaterialTitle => LinkDisplayFormatter.FormatCardTitle(Material?.Title, MaterialUri);
}

internal sealed record AcademicEvidenceBadgeEntry(string Label, string Field, IReadOnlyList<AcademicEvidenceExcerpt> Excerpts)
{
    public string AccessibleName => $"查看{Field}的依据 {Label}";

    public static AcademicEvidenceBadgeEntry Related(string field, AcademicSource source, string? quote) =>
        new("原文", field, [new(null, source, quote, IsRelated: true)]);
}

internal partial class AcademicDrawer
{
    internal sealed partial class AcademicDrawerRow
    {
        private AcademicEvidenceSourceNumbers? _evidenceNumbers;
        private IReadOnlyList<EvidenceSnapshot>? _evidenceHistory;
        private bool _observesRelatedEvidence;
        internal AcademicItem? EvidenceHistoryOwner { get; init; }
        internal AcademicCardVersion? EvidenceVersion { get; init; }
        private AcademicItem EvidenceOwner => EvidenceHistoryOwner ?? VersionOwner;

        internal AcademicEvidenceSourceNumbers EvidenceNumbers => _evidenceNumbers ??= new(EvidenceSources());

        public AcademicEvidenceBadgeEntry? TitleEvidenceBadge => HistoricalNoticeHeading is { } heading
            ? EvidenceVersion?.Evidence is { } notice
                ? new(EvidenceNumbers.LabelFor(notice.Source) ?? "原文", "本次更新", [Excerpt(notice, heading)])
                : null
            : FieldBadge("标题",
                value => (CanUseLayeredCardText ? Clean(value.LayeredText?.Headline) : null) ?? Clean(value.DisplayTitle) ?? Clean(value.Title),
                value => CanUseLayeredCardText && Clean(value.LayeredText?.Headline) is not null
                    ? value.LayeredTextEvidence ?? value.SubjectEvidence : value.SubjectEvidence);
        public AcademicEvidenceBadgeEntry? DetailsEvidenceBadge => FieldBadge("详情",
            value => (CanUseLayeredCardText ? Clean(value.OriginalDetails) : null) ?? Clean(value.Details),
            value => CanUseLayeredCardText && Clean(value.OriginalDetails) is not null ? value.LayeredTextEvidence : null);
        public AcademicEvidenceBadgeEntry? AudienceEvidenceBadge => FieldBadge("适用对象", value => Clean(value.Audience));
        public AcademicEvidenceBadgeEntry? CourseEvidenceBadge => FieldBadge("课程", value => Clean(value.Course) ?? Clean(value.GroupCourse));
        public AcademicEvidenceBadgeEntry? LocationEvidenceBadge => FieldBadge("地点", value => Clean(value.Location), value => value.LocationEvidence);
        public AcademicEvidenceBadgeEntry? ScheduleEvidenceBadge => FieldBadge(
            Item.Value.DateRole is AcademicDateRole.Deadline or AcademicDateRole.ExamStartCutoff or AcademicDateRole.PublishedDeadlinePending ||
            (Item.Value.DateRole is null && Item.Value.Kind == AcademicItemKind.Task) ? "截止时间" : "时间",
            ScheduleValue, value => value.ScheduleEvidence);

        private AcademicEvidenceBadgeEntry? KeyPointEvidenceBadge(string point) => FieldBadge("参加要点",
            value => value.LayeredText is { KeyPoints.IsDefaultOrEmpty: false } layer
                ? layer.KeyPoints.Contains(point, StringComparer.Ordinal) ? point : string.Join("\n", layer.KeyPoints) : null,
            value => value.LayeredTextEvidence);

        private AcademicEvidenceBadgeEntry? KeyDateEvidenceBadge(AcademicCardKeyDate keyDate) => FieldBadge(keyDate.Label,
            value => FindKeyDate(value, keyDate)?.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            value => FindKeyDate(value, keyDate)?.Evidence);

        private static AcademicCardKeyDate? FindKeyDate(AcademicCandidate value, AcademicCardKeyDate target)
        {
            if (value.LayeredText is not { KeyDates.IsDefaultOrEmpty: false } layer) return null;
            if (layer.KeyDates.Contains(target)) return target;
            return layer.KeyDates.Where(date => date.Label == target.Label).Take(2).ToArray() is [var match] ? match : null;
        }

        public AcademicEvidenceBadgeEntry? RelatedEvidenceBadge
        {
            get
            {
                if (!_observesRelatedEvidence)
                {
                    _observesRelatedEvidence = true;
                    Links.PropertyChanged += (_, args) =>
                    {
                        if (args.PropertyName == nameof(CardLinks.EvidenceMessages))
                            PropertyChanged?.Invoke(this, new(nameof(RelatedEvidenceBadge)));
                    };
                }
                var rows = DistinctFieldEvidence.Select(row => LinkedExcerpt(row))
                    .Concat(ScheduleNotices.SelectMany(notice => notice.PreviousCitation is { } previous
                        ? new[] { LinkedExcerpt(notice.Citation), LinkedExcerpt(previous, notice.PreviousSchedule, isPrevious: true) }
                        : [LinkedExcerpt(notice.Citation)]));
                var current = Item.Value;
                var originals = Item.Sources.Select(source => new AcademicEvidenceExcerpt(EvidenceNumbers.LabelFor(source), source,
                    EvidenceProvenance(current) is { } evidence && IsSameEvidenceMessage(evidence.Source, source)
                        ? evidence.Quote : null));
                if (Item.IsChatImported && Clean(current.Evidence) is { } imported)
                    originals = originals.Append(new(null, null, imported, Annotation: "导入原文"));
                var related = Links.EvidenceMessages.Select(message => new AcademicEvidenceExcerpt(
                    EvidenceNumbers.LabelFor(message.Original.Source), message.Original.Source, message.Quote,
                    IsRelated: true, Annotation: message.Heading));
                var excerpts = rows.Concat(originals).Concat(related)
                    .GroupBy(row => row.Source is { } source ? AcademicEvidenceSourceNumbers.Key(source) : default)
                    .SelectMany(group => group.Any(row => !string.IsNullOrWhiteSpace(row.Quote) || row.Material is not null)
                        ? group.Where(row => !string.IsNullOrWhiteSpace(row.Quote) || row.Material is not null) : group.Take(1))
                    .DistinctBy(row => (Source: row.Source is { } source ? AcademicEvidenceSourceNumbers.Key(source) : default,
                        Quote: row.Quote?.Trim(), row.Value, row.IsPrevious, Material: row.Material?.Url))
                    .OrderBy(row => row.Source?.SentAtUtc).ToArray();
                return excerpts.Length == 0 ? null : new("原文与资料", "关联原文与资料", excerpts);
            }
        }

        internal AcademicEvidenceBadgeEntry? SessionEvidenceBadge(AcademicRegistrationSession session)
        {
            var field = SessionTitle(session, Item.Value.Registration);
            var current = SessionArrangement(session, Item.Value.Registration);
            var excerpts = new List<AcademicEvidenceExcerpt>
            {
                Excerpt(session.Evidence, current)
            };
            if (session.LocationEvidence is { } venue && venue != session.Evidence)
                excerpts.Add(Excerpt(venue, Clean(session.Location), annotation: "场次地点依据"));
            if (Item.Value.Registration is { } registration)
            {
                var previousText = current;
                foreach (var previous in EvidenceHistory)
                {
                    if (previous.Value.Registration is not { } priorRegistration ||
                        MatchEarlierSession(registration, session, priorRegistration) is not { } prior) break;
                    var priorText = SessionArrangement(prior, priorRegistration);
                    if (priorText == previousText) continue;
                    excerpts.Add(Excerpt(prior.Evidence, priorText, true));
                    if (prior.LocationEvidence is { } priorVenue && priorVenue != prior.Evidence)
                        excerpts.Add(Excerpt(priorVenue, Clean(prior.Location), true, "场次地点依据"));
                    previousText = priorText;
                }
            }
            return new(excerpts[0].NumberLabel ?? "原文", field, excerpts);
        }

        private AcademicEvidenceBadgeEntry? FieldBadge(string field, Func<AcademicCandidate, string?> read,
            Func<AcademicCandidate, AcademicScheduleEvidence?>? cite = null)
        {
            if (read(Item.Value) is not { } current) return null;
            var direct = cite?.Invoke(Item.Value);
            var legacy = EvidenceProvenance(Item.Value);
            // An edit can retain the old raw notice even when the user supplied a new title or time.
            var userChanged = Item.IsManual && direct is null && EvidenceHistory.FirstOrDefault() is { } last &&
                read(last.Value) != current;
            var evidence = direct ?? (userChanged ? null : legacy);
            if (evidence is null)
                return Item.IsChatImported && Clean(Item.Value.Evidence) is { } imported
                    ? new("原文", field, [new(null, null, imported, current, Annotation: "导入原文")]) : null;
            var excerpts = new List<AcademicEvidenceExcerpt>
            {
                Excerpt(evidence, current, annotation: direct?.IsUserCorrected == true ? "用户核定 · 原始来源" :
                    direct is null && Item.Value.EvidenceUnverified ? "原话未逐字核对" : null)
            };
            var previousText = current;
            foreach (var revision in EvidenceHistory)
            {
                var earlier = read(revision.Value);
                if (earlier == previousText) continue;
                var old = cite?.Invoke(revision.Value) ?? EvidenceProvenance(revision.Value, revision.Source);
                if (earlier is not null)
                    excerpts.Add(old is null ? new(null, null, null, earlier, IsPrevious: true) : Excerpt(old, earlier, isPrevious: true));
                previousText = earlier;
            }
            return new(excerpts[0].NumberLabel ?? "原文", field, excerpts);
        }

        private AcademicEvidenceExcerpt LinkedExcerpt(LinkedScheduleRow row, string? value = null, bool isPrevious = false) =>
            Excerpt(new(row.Source, row.Quote) { LinkedMaterial = row.Material }, value, isPrevious,
                string.Join(" · ", new[] { row.Heading, row.EvidenceAnnotation }.Where(text => !string.IsNullOrWhiteSpace(text))));

        private AcademicEvidenceExcerpt Excerpt(AcademicScheduleEvidence evidence, string? value, bool isPrevious = false,
            string? annotation = null) => new(EvidenceNumbers.LabelFor(evidence.Source), evidence.Source, evidence.Quote, value,
                isPrevious, evidence.LinkedMaterial, annotation);

        private AcademicScheduleEvidence? EvidenceProvenance(AcademicCandidate value, AcademicSource? fallback = null)
        {
            var raw = value.Evidence;
            var owner = EvidenceOwner;
            // A stored field can keep its earlier evidence through later updates. Match the exact saved quote first.
            var matching = string.IsNullOrWhiteSpace(raw) ? null : CardHistoryVersions().Reverse().Where(version => !version.IsExactDuplicate)
                .Select(version => version.Evidence)
                .FirstOrDefault(evidence => evidence is not null && string.Equals(evidence.Quote.Trim(), raw.Trim(), StringComparison.Ordinal));
            var source = matching?.Source ?? owner.Sources.FirstOrDefault() ?? fallback;
            if (source is null) return null;
            return new(source, raw) { LinkedMaterial = matching?.LinkedMaterial };
        }

        private IReadOnlyList<AcademicCardVersion> CardHistoryVersions() => EvidenceHistoryOwner is null
            ? CardVersions : _evidenceVersions ??= AcademicCardUpdates.VersionsFor(EvidenceOwner);
        private IReadOnlyList<AcademicCardVersion>? _evidenceVersions;

        private IReadOnlyList<EvidenceSnapshot> EvidenceHistory => _evidenceHistory ??= ReadEvidenceHistory();

        private IReadOnlyList<EvidenceSnapshot> ReadEvidenceHistory()
        {
            var owner = EvidenceOwner;
            if (owner.IsUpdateHistoryRestricted || EvidenceVersion?.IsOriginal == true) return [];
            IEnumerable<AcademicRevision> revisions = owner.PreviousValues ?? [];
            if (EvidenceVersion is { Source: { } source } version)
                revisions = revisions.SkipWhile(revision => revision.FollowUp is not { } followUp ||
                    !IsSameEvidenceMessage(followUp.Current.Source, source) || version.AppliedAtUtc != revision.ChangedAtUtc);
            return revisions.Where(revision => !revision.IsExactDuplicate)
                .Select(revision => new EvidenceSnapshot(revision.Value, revision.Source)).ToArray();
        }

        private IEnumerable<AcademicSource> EvidenceSources()
        {
            var owner = EvidenceOwner;
            foreach (var source in owner.Sources) yield return source;
            foreach (var source in CandidateSources(owner.Value)) yield return source;
            foreach (var version in CardHistoryVersions())
            {
                if (version.Source is { } source) yield return source;
                if (version.Evidence is { } evidence) yield return evidence.Source;
                if (version.Value is { } value)
                    foreach (var citation in CandidateSources(value)) yield return citation;
            }
            if (!owner.IsUpdateHistoryRestricted)
                foreach (var revision in owner.PreviousValues ?? [])
                {
                    if (revision.Source is { } source) yield return source;
                    if (revision.FollowUp?.Previous is { } previous) yield return previous.Source;
                    foreach (var citation in CandidateSources(revision.Value)) yield return citation;
                }
            foreach (var row in ReferenceEquals(owner, Item) ? LinkedScheduleEvidence : BuildLinkedScheduleEvidence(owner))
                yield return row.Source;
            foreach (var notice in ReferenceEquals(owner, Item) ? ScheduleNotices : ScheduleNoticesFor(owner))
            {
                yield return notice.Citation.Source;
                if (notice.PreviousCitation is { } previous) yield return previous.Source;
            }
        }

        private static IEnumerable<AcademicSource> CandidateSources(AcademicCandidate value)
        {
            if (value.SubjectEvidence is { } subject) yield return subject.Source;
            if (value.ScheduleEvidence is { } schedule) yield return schedule.Source;
            if (value.LocationEvidence is { } location) yield return location.Source;
            if (value.LayeredTextEvidence is { } prose) yield return prose.Source;
            if (value.LayeredText is { KeyDates.IsDefaultOrEmpty: false } text)
                foreach (var keyDate in text.KeyDates) yield return keyDate.Evidence.Source;
            foreach (var session in value.Registration?.GetSessions() ?? [])
            {
                yield return session.Evidence.Source;
                if (session.LocationEvidence is { } venue) yield return venue.Source;
            }
            foreach (var proposal in value.ScheduleProposals ?? [])
            {
                yield return proposal.Evidence.Source;
                if (proposal.LocationEvidence is { } venue) yield return venue.Source;
            }
        }

        private static string? ScheduleValue(AcademicCandidate value)
        {
            if (value.DateOptions is { IsDefaultOrEmpty: false } dates)
                return string.Join("、", dates.Select(date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
            var day = value.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var timing = value.UnrepresentableRange is not null ? ScheduleTimeLabel(value) : Clean(value.ScheduleWording) ??
                Clean(AcademicCardStatus.Range(value.Time ?? value.UndatedTime, value.EndTime));
            if (day is null && timing is null) return null;
            return day is null ? timing : timing is null ? day : $"{day} {timing}";
        }

        private static AcademicRegistrationSession? MatchEarlierSession(AcademicRegistration registration,
            AcademicRegistrationSession current, AcademicRegistration previous)
        {
            var prior = previous.GetSessions();
            var currentValue = SessionArrangement(current, registration);
            if (prior.FirstOrDefault(session => SessionArrangement(session, previous) == currentValue) is { } unchanged) return unchanged;
            var title = SessionTitle(current, registration);
            if (registration.GetSessions().Count(session => SessionTitle(session, registration) == title) != 1) return null;
            return prior.Where(session => SessionTitle(session, previous) == title).Take(2).ToArray() is [var match] ? match : null;
        }

        private static string SessionTitle(AcademicRegistrationSession session, AcademicRegistration? registration) =>
            Clean(session.Title) ?? registration?.ActivityTitle.Trim() ?? "场次";

        private static string SessionArrangement(AcademicRegistrationSession session, AcademicRegistration? registration) =>
            string.Join(" · ", new[] { SessionTitle(session, registration),
                session.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Clean(session.ScheduleWording) ?? Clean(AcademicCardStatus.Range(session.Time, session.EndTime)),
                Clean(session.Location) }.Where(text => text is not null));

        private static bool IsSameEvidenceMessage(AcademicSource left, AcademicSource right) =>
            AcademicEvidenceSourceNumbers.Key(left) == AcademicEvidenceSourceNumbers.Key(right);

        private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        private sealed record EvidenceSnapshot(AcademicCandidate Value, AcademicSource? Source);
    }

    internal bool CanShowEvidenceExcerpt(AcademicEvidenceExcerpt excerpt) => !_detached &&
        (!excerpt.IsRelated || excerpt.Source is { } related && CanReadRelatedSource(related));

    internal async Task<IReadOnlyList<AcademicEvidenceExcerpt>> AuthorizedEvidenceExcerptsAsync(
        IReadOnlyList<AcademicEvidenceExcerpt> excerpts)
    {
        var candidates = excerpts.Where(CanShowEvidenceExcerpt).ToArray();
        if (_source is not AcademicWorkflowController controller) return candidates;

        var sources = candidates.Select(excerpt => excerpt.Source).OfType<AcademicSource>()
            .DistinctBy(source => (AcademicEvidenceSourceNumbers.Key(source), source.IsCommunity)).ToArray();
        if (sources.Length == 0) return candidates;
        var allowed = await Task.Run(() => sources.Where(controller.CanShowPopupEvidence)
            .Select(source => (AcademicEvidenceSourceNumbers.Key(source), source.IsCommunity)).ToHashSet());
        return candidates.Where(excerpt => CanShowEvidenceExcerpt(excerpt) && (excerpt.Source is not { } source ||
            allowed.Contains((AcademicEvidenceSourceNumbers.Key(source), source.IsCommunity)))).ToArray();
    }

    internal async Task<bool> CanShowEvidenceExcerptAsync(AcademicEvidenceExcerpt excerpt) =>
        CanShowEvidenceExcerpt(excerpt) && (excerpt.Source is not { } source || await CanOpenPopupOriginalAsync(source));

    private async Task<bool> CanOpenPopupOriginalAsync(AcademicSource source) => !_detached &&
        (_source is not AcademicWorkflowController controller || await Task.Run(() => controller.CanShowPopupEvidence(source))) && !_detached;

    internal Task OpenEvidenceExcerptAsync(AcademicEvidenceExcerpt excerpt) => excerpt.Source is { } source && CanShowEvidenceExcerpt(excerpt)
        ? OpenTimelineOriginalAsync(source) : Task.CompletedTask;

    internal async Task<IReadOnlyList<AcademicEvidenceMediaItem>> ReadEvidenceExcerptAttachmentsAsync(AcademicEvidenceExcerpt excerpt)
    {
        if (excerpt.Source is not { } source || !CanShowEvidenceExcerpt(excerpt)) return [];
        try
        {
            var media = await ReadEvidenceAttachmentsCachedAsync(source);
            return CanShowEvidenceExcerpt(excerpt) ? media : [];
        }
        catch (Exception) { return []; }
    }

    internal async Task OpenEvidenceExcerptAttachmentAsync(AcademicEvidenceExcerpt excerpt, AcademicCardAttachment attachment)
    {
        if (excerpt.Source is not { } source || attachment.Source is not { } attached ||
            AcademicEvidenceSourceNumbers.Key(source) != AcademicEvidenceSourceNumbers.Key(attached) ||
            !await CanShowEvidenceExcerptAsync(excerpt)) return;
        if (attachment.ImagePosition is not int position)
        {
            await OpenEvidenceExcerptAsync(excerpt);
            return;
        }
        SetActionError(null);
        var notice = await OpenArchivedImageAsync(source, position);
        if (!_detached) SetActionError(notice);
    }
}
