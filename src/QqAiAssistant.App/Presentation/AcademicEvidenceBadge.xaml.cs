using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicEvidenceBadge : UserControl
{
    public static readonly DependencyProperty EntryProperty = DependencyProperty.Register(
        nameof(Entry), typeof(AcademicEvidenceBadgeEntry), typeof(AcademicEvidenceBadge),
        new PropertyMetadata(null, OnEntryChanged));
    public static readonly DependencyProperty CaptionProperty = DependencyProperty.Register(
        nameof(Caption), typeof(string), typeof(AcademicEvidenceBadge), new PropertyMetadata(null, OnCaptionChanged));

    private Popup? _popup;
    private AcademicDrawer? _popupDrawer;
    private long _openRequest;

    public AcademicEvidenceBadge()
    {
        InitializeComponent();
        RefreshBadge();
        Unloaded += (_, _) => ClosePopup();
        DataContextChanged += (_, _) => ClosePopup();
        IsVisibleChanged += (_, _) => { if (!IsVisible) ClosePopup(); };
    }

    public AcademicEvidenceBadgeEntry? Entry
    {
        get => (AcademicEvidenceBadgeEntry?)GetValue(EntryProperty);
        set => SetValue(EntryProperty, value);
    }

    public string? Caption
    {
        get => (string?)GetValue(CaptionProperty);
        set => SetValue(CaptionProperty, value);
    }

    internal Popup? OpenPopup => _popup?.IsOpen == true ? _popup : null;

    private static void OnEntryChanged(DependencyObject control, DependencyPropertyChangedEventArgs args)
    {
        var badge = (AcademicEvidenceBadge)control;
        badge.ClosePopup();
        badge.RefreshBadge();
    }

    private static void OnCaptionChanged(DependencyObject control, DependencyPropertyChangedEventArgs args) =>
        ((AcademicEvidenceBadge)control).RefreshBadge();

    private void RefreshBadge()
    {
        if (BadgeButton is null) return;
        BadgeButton.Content = Entry is null ? null : string.IsNullOrWhiteSpace(Caption) ? Entry.Label : Caption;
        Visibility = Entry is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void Badge_OnClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Entry is not { } entry || FindDrawer() is not { } drawer) return;
        if (_popup?.IsOpen == true)
        {
            ClosePopup(restoreFocus: true);
            return;
        }
        await OpenAtAsync(drawer, entry, BadgeButton);
    }

    internal async Task OpenAtAsync(AcademicDrawer drawer, AcademicEvidenceBadgeEntry entry, FrameworkElement placementTarget)
    {
        ClosePopup();
        var request = ++_openRequest;
        var context = placementTarget.DataContext;
        var authorized = await drawer.AuthorizedEvidenceExcerptsAsync(entry.Excerpts);
        if (request != _openRequest || !placementTarget.IsLoaded || !placementTarget.IsVisible ||
            !ReferenceEquals(placementTarget.DataContext, context)) return;
        var originals = new HashSet<(string Group, string Message, DateTimeOffset SentAt, bool IsCommunity)>();
        var excerpts = authorized.Select(excerpt => new PopupExcerpt(excerpt,
            excerpt.Source is { } source && originals.Add(AcademicDrawer.EvidenceSourceKey(source)))).ToArray();
        if (excerpts.Length == 0) return;

        var document = new PopupDocument(entry.Field, excerpts);
        var popup = _popup = CreatePopup(placementTarget);
        _popupDrawer = drawer;
        var host = (ContentControl)popup.Child;
        host.Content = document;
        popup.IsOpen = true;
        await Task.WhenAll(excerpts.Where(row => row.CanOpenOriginal).Select(async row =>
        {
            var media = await drawer.ReadEvidenceExcerptAttachmentsAsync(row.Excerpt);
            if (popup.IsOpen && ReferenceEquals(host.Content, document) && drawer.CanShowEvidenceExcerpt(row.Excerpt))
                row.Apply(media);
        }));
    }

    private Popup CreatePopup(FrameworkElement placementTarget)
    {
        var host = new ContentControl { ContentTemplate = (DataTemplate)Resources["EvidencePopupContent"], Focusable = false };
        var popup = new Popup
        {
            StaysOpen = false,
            AllowsTransparency = true,
            Placement = PlacementMode.Bottom,
            PlacementTarget = placementTarget,
            PopupAnimation = SystemParameters.ClientAreaAnimation ? PopupAnimation.Fade : PopupAnimation.None,
            Child = host
        };
        placementTarget.Unloaded += OnUnloaded;
        placementTarget.DataContextChanged += OnContextChanged;
        placementTarget.IsVisibleChanged += OnVisibilityChanged;
        popup.Closed += (_, _) =>
        {
            host.Content = null;
            placementTarget.Unloaded -= OnUnloaded;
            placementTarget.DataContextChanged -= OnContextChanged;
            placementTarget.IsVisibleChanged -= OnVisibilityChanged;
            popup.PlacementTarget = null;
            if (!ReferenceEquals(_popup, popup)) return;
            _popup = null;
            _popupDrawer = null;
        };
        return popup;

        void OnUnloaded(object sender, RoutedEventArgs e) => popup.IsOpen = false;
        void OnContextChanged(object sender, DependencyPropertyChangedEventArgs e) => popup.IsOpen = false;
        void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (!placementTarget.IsVisible) popup.IsOpen = false;
        }
    }

    private void ClosePopup(bool restoreFocus = false)
    {
        _openRequest++;
        if (_popup is not { IsOpen: true } popup) return;
        var target = popup.PlacementTarget;
        popup.IsOpen = false;
        if (restoreFocus) target?.Focus();
    }

    private void Close_OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_popup?.IsOpen == true && sender is Button button) button.Focus();
    }

    private void Close_OnClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        ClosePopup(restoreFocus: true);
    }

    private void Popup_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        ClosePopup(restoreFocus: true);
    }

    private async void OpenOriginal_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: PopupExcerpt row } || _popupDrawer is not { } drawer) return;
        e.Handled = true;
        ClosePopup(restoreFocus: true);
        await drawer.OpenEvidenceExcerptAsync(row.Excerpt);
    }

    private async void OpenMaterial_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: PopupExcerpt { Excerpt: { MaterialUri: { } uri } excerpt } } ||
            _popupDrawer is not { } drawer) return;
        e.Handled = true;
        if (await drawer.CanShowEvidenceExcerptAsync(excerpt)) LinkDisplayFormatter.OpenSafeWebUri(uri);
    }

    private async void Attachment_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not AcademicAttachmentStrip { DataContext: PopupExcerpt row } ||
            e is not AcademicAttachmentClickEventArgs { Attachment: { } attachment } || _popupDrawer is not { } drawer) return;
        e.Handled = true;
        if (!attachment.IsImage) ClosePopup(restoreFocus: true);
        await drawer.OpenEvidenceExcerptAttachmentAsync(row.Excerpt, attachment);
    }

    private AcademicDrawer? FindDrawer()
    {
        for (DependencyObject? parent = this; parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is AcademicDrawer drawer) return drawer;
        return null;
    }

    private sealed record PopupDocument(string Field, IReadOnlyList<PopupExcerpt> Excerpts);

    private sealed class PopupExcerpt(AcademicEvidenceExcerpt excerpt, bool canOpenOriginal) : INotifyPropertyChanged
    {
        public AcademicEvidenceExcerpt Excerpt { get; } = excerpt;
        public bool CanOpenOriginal { get; } = canOpenOriginal;
        public AcademicCardAttachmentsModel Attachments { get; } = new(excerpt.Source, []);
        public bool IsRecognizedText { get; private set; }
        public event PropertyChangedEventHandler? PropertyChanged;

        internal void Apply(IReadOnlyList<AcademicEvidenceMediaItem> media)
        {
            Attachments.MergeArchiveMedia(media);
            IsRecognizedText = !string.IsNullOrWhiteSpace(Excerpt.Quote) &&
                media.Any(item => item.Kind == AcademicMediaKind.Image && item.ImageOnlyMessage);
            if (IsRecognizedText) PropertyChanged?.Invoke(this, new(nameof(IsRecognizedText)));
        }
    }
}
