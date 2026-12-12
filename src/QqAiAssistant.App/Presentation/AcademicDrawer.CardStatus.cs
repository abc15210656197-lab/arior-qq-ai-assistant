using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal sealed record AcademicLayeredKeyPoint(string Text, AcademicEvidenceBadgeEntry? EvidenceBadge);

internal partial class AcademicDrawer
{
    private void CardDetails_OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.WidthChanged && sender is TextBlock { DataContext: AcademicDrawerRow row } text)
            UpdateCardDetailsOverflow(text, row);
    }

    private void CardDetails_OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        // A recycled card can receive a different summary at the same width.
        if (sender is TextBlock text && args.NewValue is AcademicDrawerRow row)
            UpdateCardDetailsOverflow(text, row);
    }

    private static void UpdateCardDetailsOverflow(TextBlock text, AcademicDrawerRow row)
    {
        if (row.CardDetails is not { } details || text.ActualWidth <= 0) return;
        var probe = new TextBlock
        {
            FontFamily = text.FontFamily,
            FontSize = text.FontSize,
            FontStyle = text.FontStyle,
            FontWeight = text.FontWeight,
            FontStretch = text.FontStretch,
            LineHeight = text.LineHeight,
            LineStackingStrategy = text.LineStackingStrategy,
            TextWrapping = text.TextWrapping
        };
        // Registration URLs and Markdown link targets are shortened in the actual summary.
        TextOptions.SetTextFormattingMode(probe, TextOptions.GetTextFormattingMode(text));
        LinkText.PopulateInlines(probe, details, LinkText.GetLinkForeground(text), LinkText.GetCompactProseLinks(text));
        probe.Measure(new Size(text.ActualWidth, double.PositiveInfinity));
        row.CardDetailsOverflows = probe.DesiredSize.Height > AcademicDrawerRow.CollapsedDetailsHeight + 1;
    }

    internal sealed partial class AcademicDrawerRow
    {
        internal const double CollapsedDetailsHeight = 40;
        private bool _cardDetailsOverflows;
        private AcademicCardStatus? _status;
        private IReadOnlyList<AcademicStatusChip>? _statusChips;
        private IReadOnlyList<AcademicLayeredKeyPoint>? _layeredCardKeyPoints;
        private AcademicSessionOverview? _sessionOverview;
        private bool _sessionOverviewRead;
        private bool _isSessionListExpanded;
        private bool _isDetailsTextExpanded;

        /// <summary>The current card names the item. A historical card can describe its own update.</summary>
        public string CardTitle
        {
            get
            {
                if (HistoricalNoticeHeading is { } noticeHeading) return noticeHeading;
                if (LatestIsGroupedSupplement) return AcademicItemTitle.Display(Item);
                if (CanUseLayeredCardText && AcademicMediaText.WithoutVisualOnlyStatus(Item.Value.LayeredText?.Headline) is { } headline)
                    return headline;
                var title = AcademicItemTitle.Display(Item).Trim();
                var details = ReadCardSummary(Item.Value);
                if (Item.Timetable is not null || string.IsNullOrEmpty(details)) return title;
                return title.Length == 0 || !Item.IsManual && AcademicItemTitle.IsLegacyPlaceholder(title) ? details : title;
            }
        }

        public string? CardDetails
        {
            get
            {
                if (Item.Timetable is not null) return null;
                var details = IsDetailsStaleAfterLayeredFollowUp(Item)
                    ? string.Join("\n", LayeredCardKeyPoints.Select(point => point.Text))
                    : ReadOriginalCardDetails(Item.Value) ?? ReadCardSummary(Item.Value);
                if (details is null && HasLayeredCardKeyPoints)
                    details = string.Join("\n", LayeredCardKeyPoints.Select(point => point.Text));
                return string.IsNullOrWhiteSpace(details) || CardTitle.Contains(details, StringComparison.Ordinal)
                    ? null : details;
            }
        }

        private bool IsDetailsStaleAfterLayeredFollowUp(AcademicItem item) =>
            CanUseLayeredCardText &&
            ReadOriginalCardDetails(item.Value) is null &&
            HasLayeredCardKeyPoints &&
            item.PreviousValues is { Count: > 0 } revisions &&
            revisions.Any(revision => revision.FollowUp is not null &&
                revision.ResultValue?.LayeredText == item.Value.LayeredText &&
                revision.Value.LayeredText != item.Value.LayeredText &&
                revision.Value.Details == item.Value.Details);

        public bool HasCardDetails => CardDetails is not null;

        private bool CanUseLayeredCardText => Item.Timetable is null && !Item.IsManual;

        private string? ReadOriginalCardDetails(AcademicCandidate value) => CanUseLayeredCardText
            ? AcademicMediaText.WithoutVisualOnlyStatus(value.OriginalDetails) : null;
        private string? ReadCardSummary(AcademicCandidate value) => CanUseLayeredCardText
            ? AcademicMediaText.WithoutVisualOnlyStatus(value.Details) : Clean(value.Details);

        public bool HasLayeredCardKeyPoints => LayeredCardKeyPoints.Count > 0;

        public IReadOnlyList<AcademicLayeredKeyPoint> LayeredCardKeyPoints => _layeredCardKeyPoints ??=
            CanUseLayeredCardText && Item.Value.LayeredText is { KeyPoints.IsDefaultOrEmpty: false } text
            ? text.KeyPoints.Select(AcademicMediaText.WithoutVisualOnlyStatus).OfType<string>()
                .Select(point => new AcademicLayeredKeyPoint(point, KeyPointEvidenceBadge(point))).ToArray() : [];

        /// <summary>Set from the laid-out width: whether the details need more than the two folded lines.</summary>
        internal bool CardDetailsOverflows
        {
            get => _cardDetailsOverflows;
            set
            {
                if (_cardDetailsOverflows == value) return;
                _cardDetailsOverflows = value;
                PropertyChanged?.Invoke(this, new(nameof(CardDetailsCanExpand)));
            }
        }

        public bool CardDetailsCanExpand => CardDetailsOverflows || IsDetailsTextExpanded;

        public bool IsDetailsTextExpanded
        {
            get => _isDetailsTextExpanded;
            set
            {
                if (_isDetailsTextExpanded == value) return;
                _isDetailsTextExpanded = value;
                PropertyChanged?.Invoke(this, new(nameof(IsDetailsTextExpanded)));
                PropertyChanged?.Invoke(this, new(nameof(CardDetailsMaxHeight)));
                PropertyChanged?.Invoke(this, new(nameof(CardDetailsCanExpand)));
            }
        }

        public double CardDetailsMaxHeight => IsDetailsTextExpanded ? double.PositiveInfinity : CollapsedDetailsHeight;

        // A replay can freeze every row at one instant without changing the live clock.
        internal DateTimeOffset? SnapshotInstant { get; init; }

        /// <summary>Computed once per snapshot row; the drawer rebuilds rows whenever the workflow changes.</summary>
        public AcademicCardStatus Status => _status ??= ShowsStatus
            ? AcademicCardStatus.For(Item.Value, SnapshotInstant ?? DateTimeOffset.UtcNow, includeKeyDates: CanUseLayeredCardText)
            : AcademicCardStatus.None;

        // An earlier version drawn in the update history shows how the card then read, not where it stands now.
        private bool ShowsStatus => Item.Timetable is null && !Item.IsCompleted && Item.Status != AcademicItemStatus.Cancelled &&
            Item.Value.Change != AcademicChange.Cancel && !IsHistoricalActivity;

        public IReadOnlyList<AcademicStatusChip> StatusChips => _statusChips ??= Status.Chips.Select(chip => chip with
        {
            EvidenceBadge = chip.KeyDate is { } keyDate ? KeyDateEvidenceBadge(keyDate) :
                chip.Session is { } session ? SessionEvidenceBadge(session) : ScheduleEvidenceBadge
        }).ToArray();
        public bool HasStatusChips => Status.Chips.Count > 0;

        public AcademicSessionOverview? SessionOverview
        {
            get
            {
                if (_sessionOverviewRead) return _sessionOverview;
                _sessionOverviewRead = true;
                return _sessionOverview = AcademicSessionOverview.For(Item.Value.Registration, SessionEvidenceBadge);
            }
        }

        public bool ShowsSessionOverview => SessionOverview is not null;
        public bool ShowsSessionLabelOnly => SessionOverview is null;
        public bool ShowsSessionSummary => SessionOverview?.StartsCollapsed == true;

        public bool IsSessionListExpanded
        {
            get => _isSessionListExpanded;
            set
            {
                if (_isSessionListExpanded == value) return;
                _isSessionListExpanded = value;
                PropertyChanged?.Invoke(this, new(nameof(IsSessionListExpanded)));
                PropertyChanged?.Invoke(this, new(nameof(ShowsSessionSlots)));
            }
        }

        public bool ShowsSessionSlots => SessionOverview is { } overview && (!overview.StartsCollapsed || IsSessionListExpanded);
    }
}
