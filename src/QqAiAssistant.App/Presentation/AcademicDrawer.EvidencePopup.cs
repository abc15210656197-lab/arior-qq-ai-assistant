using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Presentation;

internal sealed record AcademicEvidenceExcerpt(AcademicSource? Source, string? Quote,
    string? Value = null, bool IsPrevious = false, AcademicLinkedScheduleMaterial? Material = null,
    string? Annotation = null, bool IsRelated = false)
{
    public string Heading => string.Join(" · ", new[]
    {
        IsPrevious ? "原值" : null, Source?.GroupName,
        Source is { SentAtUtc: var sent } && sent != default ? BeijingTime.DateTimeWithWeekday(sent) : null
    }.Where(part => !string.IsNullOrWhiteSpace(part)));

    public string DisplayQuote => !string.IsNullOrWhiteSpace(Quote) ? Quote : Source is null
        ? "未留存来源。" : "没有可显示的文字摘录。";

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
    public string AccessibleName => $"查看{Label}";

    public static AcademicEvidenceBadgeEntry Related(string field, AcademicSource source, string? quote) =>
        new("原文", field, [new(source, quote, IsRelated: true)]);
}

internal partial class AcademicDrawer
{
    private Control? _evidenceAnchor;
    private int _evidenceRequest;
    private bool _evidenceClosing;
    private bool IsEvidenceOpen => EvidenceDialog.Visibility == Visibility.Visible;

    private async void OpenCardEvidence_OnClick(object sender, RoutedEventArgs args)
    {
        if (_detached || IsDrawerDialogOpen || sender is not Button { DataContext: { } row } anchor) return;
        var entry = row switch
        {
            AcademicDrawerRow card => card.RelatedEvidenceBadge,
            ProposalRow proposal => EvidenceDocument(ProposalExcerpts(proposal)),
            ProposalGroupRow group => EvidenceDocument(group.Rows.SelectMany(ProposalExcerpts)),
            ScheduleNoticeRow notice => EvidenceDocument(ScheduleNoticeExcerpts(notice)),
            AcademicCardVersionRow history when history.Original is { } original =>
                EvidenceDocument([new(original.Source, original.RawQuote, Material: history.Version.Evidence?.LinkedMaterial)]),
            ClarificationRow clarification => EvidenceDocument(ClarificationExcerpts(clarification)),
            _ => null
        };
        if (entry is null) return;
        args.Handled = true;
        var request = ++_evidenceRequest;
        try
        {
            var authorized = await AuthorizedEvidenceExcerptsAsync(entry.Excerpts);
            if (_detached || request != _evidenceRequest || IsDrawerDialogOpen || !anchor.IsLoaded ||
                !anchor.IsVisible || !ReferenceEquals(anchor.DataContext, row)) return;
            _evidenceAnchor = anchor;
            anchor.Unloaded += EvidenceAnchor_OnUnloaded;
            anchor.DataContextChanged += EvidenceAnchor_OnDataContextChanged;
            SetBehindDialog(DrawerContent, true);
            SetBehindDialog(AcademicSidebarVisual, true);
            EvidenceDialog.Visibility = Visibility.Visible;
            var animate = IsLoaded && SystemParameters.ClientAreaAnimation;
            OpenDialogBackdrop(EvidenceScrim, animate);
            if (animate)
            {
                var motion = BeginDialogMotion();
                var fade = DialogAnimation(0, 1, DialogEntranceMilliseconds);
                fade.Completed += (_, _) => EndDialogMotion(motion);
                EvidenceCard.BeginAnimation(OpacityProperty, fade);
            }
            var load = EvidenceCard.ShowAsync(this, entry, authorized);
            EvidenceCard.ApplyTemplate();
            EvidenceCard.UpdateLayout();
            EvidenceCard.MoveFocus(new(System.Windows.Input.FocusNavigationDirection.First));
            await load;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!_detached) SetActionError("暂时无法读取这条依据，请重试。");
        }
    }

    private void EvidenceScrim_OnMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs args)
    {
        args.Handled = true;
        CloseEvidenceDialog();
    }

    internal void CloseEvidenceDialog()
    {
        if (!IsEvidenceOpen || _evidenceClosing) return;
        var anchor = _evidenceAnchor;
        if (!HasDialogBackdrop || !IsLoaded || !SystemParameters.ClientAreaAnimation)
        {
            Finish();
            return;
        }
        _evidenceClosing = true;
        BeginDialogMotion();
        EvidenceDialog.IsEnabled = false;
        EvidenceCard.BeginAnimation(OpacityProperty, DialogAnimation(EvidenceCard.Opacity, 0,
            DialogExitMilliseconds, EasingMode.EaseIn));
        CloseDialogBackdrop(EvidenceScrim, Finish);

        void Finish()
        {
            HideDialog();
            if (anchor is { IsVisible: true, IsLoaded: true }) anchor.Focus();
            else FocusCloseButton();
        }
    }

    private void EvidenceAnchor_OnUnloaded(object sender, RoutedEventArgs args) => HideDialog();
    private void EvidenceAnchor_OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs args) => HideDialog();

    private void ResetEvidenceDialog()
    {
        _evidenceRequest++;
        if (!IsEvidenceOpen) return;
        if (_evidenceAnchor is { } anchor)
        {
            anchor.Unloaded -= EvidenceAnchor_OnUnloaded;
            anchor.DataContextChanged -= EvidenceAnchor_OnDataContextChanged;
        }
        _evidenceAnchor = null;
        _evidenceClosing = false;
        EvidenceDialog.Visibility = Visibility.Collapsed;
        EvidenceDialog.IsEnabled = true;
        EvidenceCard.BeginAnimation(OpacityProperty, null);
        EvidenceScrim.BeginAnimation(OpacityProperty, null);
        EvidenceCard.Clear();
        ClearDialogBackdrop();
    }

    private static AcademicEvidenceBadgeEntry? EvidenceDocument(IEnumerable<AcademicEvidenceExcerpt> rows)
    {
        var excerpts = rows
            .GroupBy(row => row.Source is { } source ? EvidenceSourceKey(source) : default)
            .SelectMany(group => group.Any(row => !string.IsNullOrWhiteSpace(row.Quote) || row.HasValue || row.Material is not null)
                ? group.Where(row => !string.IsNullOrWhiteSpace(row.Quote) || row.HasValue || row.Material is not null) : group.Take(1))
            .DistinctBy(row => (Source: row.Source is { } source ? EvidenceSourceKey(source) : default,
                Quote: row.Quote?.Trim(), row.Value, row.IsPrevious, Material: row.Material?.Url, row.IsRelated))
            .OrderBy(row => row.Source?.SentAtUtc).ToArray();
        return excerpts.Length == 0 ? null : new("依据", "依据", excerpts);
    }

    private static IEnumerable<AcademicEvidenceExcerpt> ProposalExcerpts(ProposalRow row)
    {
        yield return Excerpt(row.Proposal.Evidence, row.Heading);
        if (row.Proposal.LocationEvidence is { } location && location != row.Proposal.Evidence)
            yield return Excerpt(location, row.Location, annotation: "地点");
    }

    private static IEnumerable<AcademicEvidenceExcerpt> ScheduleNoticeExcerpts(ScheduleNoticeRow row)
    {
        yield return LinkedExcerpt(row.Citation);
        if (row.PreviousCitation is { } previous)
            yield return LinkedExcerpt(previous, row.PreviousSchedule, isPrevious: true);
    }

    private IEnumerable<AcademicEvidenceExcerpt> ClarificationExcerpts(ClarificationRow row)
    {
        yield return new(row.Source, row.Quote);
        if (row.CurrentReminder(_snapshot) is { } reminder)
            yield return new(reminder.Source, reminder.Quote, Annotation: "重新提醒");
    }

    private static AcademicEvidenceExcerpt LinkedExcerpt(LinkedScheduleRow row, string? value = null, bool isPrevious = false) =>
        Excerpt(new(row.Source, row.Quote) { LinkedMaterial = row.Material }, value, isPrevious,
            string.Join(" · ", new[] { row.Heading, row.EvidenceAnnotation }.Where(text => !string.IsNullOrWhiteSpace(text))));

    private static AcademicEvidenceExcerpt Excerpt(AcademicScheduleEvidence evidence, string? value,
        bool isPrevious = false, string? annotation = null) =>
        new(evidence.Source, evidence.Quote, value, isPrevious, evidence.LinkedMaterial, annotation);

    internal sealed partial class AcademicDrawerRow
    {
        private IReadOnlyList<EvidenceSnapshot>? _evidenceHistory;
        private bool _observesRelatedEvidence;
        private bool _hasCachedRelatedEvidence;
        private AcademicEvidenceBadgeEntry? _relatedEvidenceBadge;
        internal AcademicItem? EvidenceHistoryOwner { get; init; }
        internal AcademicCardVersion? EvidenceVersion { get; init; }
        private AcademicItem EvidenceOwner => EvidenceHistoryOwner ?? VersionOwner;

        public AcademicEvidenceBadgeEntry? TitleEvidenceBadge => HistoricalNoticeHeading is { } heading
            ? EvidenceVersion?.Evidence is { } notice
                ? new("更新原文", "本次更新", [Excerpt(notice, heading)])
                : null
            : FieldBadge("标题",
                value => (CanUseLayeredCardText ? Clean(value.LayeredText?.Headline) : null) ?? Clean(value.DisplayTitle) ?? Clean(value.Title),
                value => CanUseLayeredCardText && Clean(value.LayeredText?.Headline) is not null
                    ? value.LayeredTextEvidence ?? value.SubjectEvidence : value.SubjectEvidence);
        public AcademicEvidenceBadgeEntry? DetailsEvidenceBadge => FieldBadge("详情",
            value => ReadOriginalCardDetails(value) ?? ReadCardSummary(value),
            value => ReadOriginalCardDetails(value) is not null && value.LayeredTextEvidence is { } source &&
                !source.Quote.Contains(AcademicMediaText.VisualOnlyStatus, StringComparison.Ordinal) ? source : null);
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

        // EvidenceDocument always retains an entry for an original source, even without a quote.
        // Let the click assemble its field history and citations. A source-less card may still
        // have imported text, a linked message or a proposal, so keep the full check for those.
        public bool HasRelatedEvidence => !IsSupplementBatch && Item.Sources.Count > 0 || RelatedEvidenceBadge is not null;

        public AcademicEvidenceBadgeEntry? RelatedEvidenceBadge
        {
            get
            {
                if (!_observesRelatedEvidence)
                {
                    _observesRelatedEvidence = true;
                    Links.PropertyChanged += (_, args) =>
                    {
                        if (args.PropertyName != nameof(CardLinks.EvidenceMessages)) return;
                        InvalidateRelatedEvidence();
                    };
                }
                if (_hasCachedRelatedEvidence) return _relatedEvidenceBadge;
                if (IsSupplementBatch)
                {
                    _hasCachedRelatedEvidence = true;
                    return _relatedEvidenceBadge = EvidenceDocument(SupplementLines.SelectMany(line => line.Original.Excerpts));
                }

                var rows = CardFieldExcerpts().Concat(DistinctFieldEvidence.Select(row => LinkedExcerpt(row)))
                    .Concat(ScheduleNotices.SelectMany(ScheduleNoticeExcerpts));
                var current = Item.Value;
                var evidence = EvidenceProvenance(current);
                var originals = Item.Sources.Select(source => new AcademicEvidenceExcerpt(source,
                    evidence is not null && IsSameEvidenceMessage(evidence.Source, source) ? evidence.Quote : null,
                    Material: evidence is not null && IsSameEvidenceMessage(evidence.Source, source) ? evidence.LinkedMaterial : null));
                if (Item.IsChatImported && Clean(current.Evidence) is { } imported)
                    originals = originals.Append(new(null, imported, Annotation: "导入原文"));
                var related = Links.EvidenceMessages.Select(message => new AcademicEvidenceExcerpt(
                    message.Original.Source, message.Quote, IsRelated: true, Annotation: message.Heading));
                if (EvidenceVersion is null && !Item.IsUpdateHistoryRestricted)
                    originals = originals.Concat(UpdateTimeline.Concat(RepeatedUpdates)
                        .SelectMany(update => update.OriginalEvidenceBadge.Excerpts)
                        .Where(excerpt => excerpt.Source is not null));
                var proposals = AttachedProposals.SelectMany(ProposalExcerpts);
                _hasCachedRelatedEvidence = true;
                return _relatedEvidenceBadge = EvidenceDocument(rows.Concat(originals).Concat(related).Concat(proposals));
            }
        }

        private void InvalidateRelatedEvidence()
        {
            _hasCachedRelatedEvidence = false;
            PropertyChanged?.Invoke(this, new(nameof(RelatedEvidenceBadge)));
            PropertyChanged?.Invoke(this, new(nameof(HasRelatedEvidence)));
        }

        private IEnumerable<AcademicEvidenceExcerpt> CardFieldExcerpts()
        {
            var fields = new[] { TitleEvidenceBadge, DetailsEvidenceBadge, ScheduleEvidenceBadge, LocationEvidenceBadge,
                    CourseEvidenceBadge, AudienceEvidenceBadge }
                .Concat(LayeredCardKeyPoints.Select(point => point.EvidenceBadge));
            if (CanUseLayeredCardText && Item.Value.LayeredText is { KeyDates.IsDefaultOrEmpty: false } text)
                fields = fields.Concat(text.KeyDates.Select(KeyDateEvidenceBadge));
            return fields.Concat((Item.Value.Registration?.GetSessions() ?? []).Select(SessionEvidenceBadge))
                .OfType<AcademicEvidenceBadgeEntry>()
                .SelectMany(field => field.Excerpts.Select(excerpt => excerpt with { Annotation = excerpt.Annotation ?? field.Field }));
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
            return new("场次依据", field, excerpts);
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
                    ? new("原文", field, [new(null, imported, current, Annotation: "导入原文")]) : null;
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
                    excerpts.Add(old is null ? new(null, null, earlier, IsPrevious: true) : Excerpt(old, earlier, isPrevious: true));
                previousText = earlier;
            }
            return new(field + "依据", field, excerpts);
        }

        private AcademicScheduleEvidence? EvidenceProvenance(AcademicCandidate value, AcademicSource? fallback = null)
        {
            var raw = CanUseLayeredCardText ? AcademicMediaText.WithoutVisualOnlyStatus(value.Evidence) : value.Evidence;
            var owner = EvidenceOwner;
            // A stored field can keep its earlier evidence through later updates. Match the exact saved quote first.
            var matching = string.IsNullOrWhiteSpace(raw) ? null : CardHistoryVersions().Reverse().Where(version => !version.IsExactDuplicate)
                .Select(version => version.Evidence)
                .FirstOrDefault(evidence => evidence is not null && string.Equals(evidence.Quote.Trim(), raw.Trim(), StringComparison.Ordinal));
            var source = matching?.Source ?? owner.Sources.FirstOrDefault() ?? fallback;
            if (source is null || raw is null) return null;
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
            EvidenceSourceKey(left) == EvidenceSourceKey(right);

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
            .DistinctBy(EvidenceSourceKey).ToArray();
        if (sources.Length == 0) return candidates;
        var allowed = await Task.Run(() => sources.Where(controller.CanShowPopupEvidence)
            .Select(EvidenceSourceKey).ToHashSet());
        return candidates.Where(excerpt => CanShowEvidenceExcerpt(excerpt) && (excerpt.Source is not { } source ||
            allowed.Contains(EvidenceSourceKey(source)))).ToArray();
    }

    internal async Task<bool> CanShowEvidenceExcerptAsync(AcademicEvidenceExcerpt excerpt) =>
        CanShowEvidenceExcerpt(excerpt) && (excerpt.Source is not { } source || await CanOpenPopupOriginalAsync(source));

    private async Task<bool> CanOpenPopupOriginalAsync(AcademicSource source) => !_detached &&
        (_source is not AcademicWorkflowController controller || await Task.Run(() => controller.CanShowPopupEvidence(source))) && !_detached;

    internal async Task OpenEvidenceExcerptAsync(AcademicEvidenceExcerpt excerpt)
    {
        if (excerpt.Source is { } source && await CanShowEvidenceExcerptAsync(excerpt))
            await RunAsync(() => _source.OpenEvidenceAsync(source), "暂时无法打开原消息，请重试。");
    }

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
            EvidenceSourceKey(source) != EvidenceSourceKey(attached) ||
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
