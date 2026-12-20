using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicEvidenceBadge : UserControl
{
    private AcademicDrawer? _drawer;

    public AcademicEvidenceBadge() => InitializeComponent();

    internal async Task ShowAsync(AcademicDrawer drawer, AcademicEvidenceBadgeEntry entry,
        IReadOnlyList<AcademicEvidenceExcerpt> authorized)
    {
        _drawer = drawer;
        var originals = new HashSet<(string Group, string Message, DateTimeOffset SentAt, bool IsCommunity)>();
        var distinct = authorized.GroupBy(excerpt =>
            (Source: excerpt.Source is { } source ? AcademicDrawer.EvidenceSourceKey(source) : default,
                Quote: excerpt.Quote?.Trim(), Material: excerpt.Material?.Url, excerpt.IsPrevious))
            .Select(group => group.First() with
            {
                Value = string.Join(Environment.NewLine, group.Where(excerpt => excerpt.HasValue).Select(excerpt => excerpt.Value).Distinct()),
                Annotation = group.FirstOrDefault(excerpt => excerpt.HasAnnotation)?.Annotation
            });
        var excerpts = distinct.Select(excerpt => new PopupExcerpt(excerpt,
            excerpt.Source is { } source && originals.Add(AcademicDrawer.EvidenceSourceKey(source)))).ToArray();
        var document = new PopupDocument(entry.Field, excerpts);
        EvidenceContent.Content = document;
        await Task.WhenAll(excerpts.Where(row => row.CanOpenOriginal).Select(async row =>
        {
            var media = await drawer.ReadEvidenceExcerptAttachmentsAsync(row.Excerpt);
            if (ReferenceEquals(EvidenceContent.Content, document) && drawer.CanShowEvidenceExcerpt(row.Excerpt))
                row.Apply(media);
        }));
    }

    internal void Clear()
    {
        _drawer = null;
        EvidenceContent.Content = null;
    }

    private void Close_OnClick(object sender, RoutedEventArgs e) => _drawer?.CloseEvidenceDialog();

    private async void OpenOriginal_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: PopupExcerpt row } || _drawer is not { } drawer) return;
        e.Handled = true;
        drawer.CloseEvidenceDialog();
        try { await drawer.OpenEvidenceExcerptAsync(row.Excerpt); }
        catch (Exception error) when (error is not OutOfMemoryException) { }
    }

    private async void OpenMaterial_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: PopupExcerpt { Excerpt: { MaterialUri: { } uri } excerpt } } ||
            _drawer is not { } drawer) return;
        e.Handled = true;
        try
        {
            if (await drawer.CanShowEvidenceExcerptAsync(excerpt)) LinkDisplayFormatter.OpenSafeWebUri(uri);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { }
    }

    private async void Attachment_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not AcademicAttachmentStrip { DataContext: PopupExcerpt row } ||
            e is not AcademicAttachmentClickEventArgs { Attachment: { } attachment } || _drawer is not { } drawer) return;
        e.Handled = true;
        if (!attachment.IsImage) drawer.CloseEvidenceDialog();
        try { await drawer.OpenEvidenceExcerptAttachmentAsync(row.Excerpt, attachment); }
        catch (Exception error) when (error is not OutOfMemoryException) { }
    }

    private sealed record PopupDocument(string Field, IReadOnlyList<PopupExcerpt> Excerpts)
    {
        public bool IsEmpty => Excerpts.Count == 0;
    }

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
