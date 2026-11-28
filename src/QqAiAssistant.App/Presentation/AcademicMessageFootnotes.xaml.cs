using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using QqAiAssistant.App.Services;
using static QqAiAssistant.App.Presentation.AcademicDrawer;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicMessageFootnotes : UserControl
{
    public static readonly DependencyProperty ThreadProperty = DependencyProperty.Register(
        nameof(Thread), typeof(RelatedThread), typeof(AcademicMessageFootnotes),
        new PropertyMetadata(null, OnThreadChanged));
    public static readonly DependencyProperty TitleTargetProperty = DependencyProperty.Register(
        nameof(TitleTarget), typeof(TextBlock), typeof(AcademicMessageFootnotes),
        new PropertyMetadata(null, OnTitleChanged));
    public static readonly DependencyProperty TitleTextProperty = DependencyProperty.Register(
        nameof(TitleText), typeof(string), typeof(AcademicMessageFootnotes),
        new PropertyMetadata(null, OnTitleChanged));
    public static readonly DependencyProperty TitleLinkBrushProperty = DependencyProperty.Register(
        nameof(TitleLinkBrush), typeof(Brush), typeof(AcademicMessageFootnotes),
        new PropertyMetadata(null, OnTitleChanged));

    private Button? _opener;
    private AcademicDrawer? _drawer;
    private Window? _window;
    private bool _restoreFocus = true;
    private int _noteIndex;
    private int _noteVersion;
    private IReadOnlyList<AcademicEvidenceMediaItem>? _attachments;
    private int _pictureIndex;
    private CancellationTokenSource? _pictureLoad;

    public AcademicMessageFootnotes()
    {
        InitializeComponent();
        FootnotePopup.CustomPopupPlacementCallback = PlaceFootnote;
        Loaded += (_, _) => RenderReferences();
        DataContextChanged += (_, _) => RenderReferences();
        Unloaded += (_, _) => Close(restoreFocus: false);
        IsVisibleChanged += (_, _) => { if (!IsVisible) Close(restoreFocus: false); };
    }

    public RelatedThread? Thread
    {
        get => (RelatedThread?)GetValue(ThreadProperty);
        set => SetValue(ThreadProperty, value);
    }

    public TextBlock? TitleTarget
    {
        get => (TextBlock?)GetValue(TitleTargetProperty);
        set => SetValue(TitleTargetProperty, value);
    }

    public string? TitleText
    {
        get => (string?)GetValue(TitleTextProperty);
        set => SetValue(TitleTextProperty, value);
    }

    public Brush? TitleLinkBrush
    {
        get => (Brush?)GetValue(TitleLinkBrushProperty);
        set => SetValue(TitleLinkBrushProperty, value);
    }

    private static void OnThreadChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        var control = (AcademicMessageFootnotes)element;
        control.Close(restoreFocus: false);
        control.RelatedQuestions.IsExpanded = false;
        control.RenderReferences();
    }

    private static void OnTitleChanged(DependencyObject element, DependencyPropertyChangedEventArgs args) =>
        ((AcademicMessageFootnotes)element).RenderReferences();

    private void RenderReferences()
    {
        var original = Thread?.OriginalNotice;
        var titleHasOriginal = TitleTarget is not null && original is not null &&
            DataContext is AcademicDrawerRow row && row.Item.Id == Thread?.RootItemId;

        if (TitleTarget is { } title)
        {
            title.Inlines.Clear();
            LinkText.PopulateInlines(title, TitleText, TitleLinkBrush ?? title.Foreground);
            if (titleHasOriginal && original is not null) AppendMarker(title, original);
        }

        var recent = Thread?.Supplements.TakeLast(2).Reverse().ToArray() ?? [];
        var related = titleHasOriginal ? null : original;
        if (related is null && !titleHasOriginal && recent.Length == 0)
            related = Thread?.Messages.FirstOrDefault();
        RelatedReferenceLine.Inlines.Clear();
        RelatedReferenceLine.Visibility = Visible(related is not null);
        if (related is not null)
        {
            RelatedReferenceLine.Inlines.Add(new Run(related.Heading));
            AppendMarker(RelatedReferenceLine, related);
        }

        SupplementLines.Children.Clear();
        LatestSupplementStrip.Visibility = Visible(recent.Length > 0);
        for (var index = 0; index < recent.Length; index++)
        {
            var message = recent[index];
            var line = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.SaddleBrown,
                FontSize = 11.5,
                LineHeight = 18,
                Margin = new Thickness(0, index == 0 ? 0 : 2, 0, 0)
            };
            if (index == 0)
                line.Inlines.Add(new Run("最新补充  ") { FontWeight = FontWeights.SemiBold });
            line.Inlines.Add(new Run(Excerpt(message.Text) ?? message.Heading));
            AppendMarker(line, message);
            SupplementLines.Children.Add(line);
        }

        OriginalSignupButton.Visibility = Visible(Thread?.CanOpenOriginalSignup == true);
        QuestionItems.ItemsSource = Thread?.Questions;
        RelatedQuestions.Visibility = Visible(Thread?.Questions.Count > 0);
    }

    private static string? Excerpt(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var compact = string.Join(" ", value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        const int limit = 96;
        if (compact.Length <= limit) return compact;
        var text = new StringInfo(compact);
        return text.LengthInTextElements > limit ? text.SubstringByTextElements(0, limit) + "…" : compact;
    }

    private void AppendMarker(TextBlock line, RelatedMessage message)
    {
        var button = new Button
        {
            Content = message.ReferenceNumber,
            Tag = message,
            Style = (Style)Resources["FootnoteMarker"]
        };
        var label = $"查看引用 {message.ReferenceNumber}，{message.Heading}";
        AutomationProperties.SetName(button, label);
        button.ToolTip = label;
        button.Click += Marker_OnClick;
        line.Inlines.Add(new InlineUIContainer(button) { BaselineAlignment = BaselineAlignment.Center });
    }

    private void Marker_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: RelatedMessage message } marker) return;
        args.Handled = true;
        OpenNote(marker, message.ReferenceNumber - 1);
    }

    internal void OpenLatest(Button opener)
    {
        if (Thread is not { } thread) return;
        var recent = thread.Supplements.LastOrDefault() ?? thread.Messages.LastOrDefault();
        if (recent is not null) OpenNote(opener, recent.ReferenceNumber - 1);
    }

    private void OpenNote(Button marker, int index)
    {
        if (Thread is not { } thread || index < 0 || index >= thread.Messages.Count ||
            FindDrawer() is not { } drawer) return;
        if (FootnotePopup.IsOpen)
        {
            Close();
            return;
        }

        _opener = marker;
        _drawer = drawer;
        _restoreFocus = true;
        _window = Window.GetWindow(drawer);
        if (_window is not null) _window.Deactivated += OwnerWindow_Deactivated;
        PopupFrame.Width = drawer.ActualWidth > 0 ? Math.Min(350, Math.Max(180, drawer.ActualWidth - 24)) : 350;
        PopupFrame.MaxHeight = drawer.ActualHeight > 0 ? Math.Min(520, Math.Max(160, drawer.ActualHeight - 24)) : 520;
        FootnotePopup.PlacementTarget = marker;
        ShowNote(index);
        FootnotePopup.IsOpen = true;
    }

    private AcademicDrawer? FindDrawer()
    {
        for (DependencyObject? parent = this; parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is AcademicDrawer drawer) return drawer;
        return null;
    }

    private static CustomPopupPlacement[] PlaceFootnote(Size popup, Size target, Point offset)
    {
        var left = (target.Width - popup.Width) / 2;
        return
        [
            new(new Point(left, target.Height + 6), PopupPrimaryAxis.Horizontal),
            new(new Point(left, -popup.Height - 6), PopupPrimaryAxis.Horizontal)
        ];
    }

    private async void ShowNote(int index)
    {
        if (Thread is not { } thread || _drawer is not { } drawer) return;
        var message = thread.Messages[index];
        _noteIndex = index;
        var version = ++_noteVersion;
        NotePanel.DataContext = message;
        NoteCounter.Text = $"引用 {message.ReferenceNumber} / {thread.Messages.Count}";
        var summary = string.Equals(message.Text, message.Quote, StringComparison.Ordinal) ? null : Excerpt(message.Text);
        NoteSummary.Text = summary;
        NoteSummary.Visibility = Visible(summary is not null);
        SetQuoteVisibility(false);
        ToggleQuote.Visibility = Visible(!string.IsNullOrWhiteSpace(message.Quote));
        PreviousNote.IsEnabled = index > 0;
        NextNote.IsEnabled = index + 1 < thread.Messages.Count;
        NoteScroll.ScrollToTop();

        ViewPictures.Visibility = Visibility.Collapsed;
        ViewPictures.Content = message.Quote is { } quote && QueryCodeMention().IsMatch(quote)
            ? "查看查询码" : "查看图片";
        _attachments = null;
        var attachments = await drawer.GetRelatedPictureAttachmentsAsync(message);
        if (version != _noteVersion) return;
        _attachments = attachments;
        ViewPictures.Visibility = Visible(attachments is null || attachments.Count > 0);
    }

    [GeneratedRegex(@"查询(?:入选|录取|报名)?(?:结果|名单)?的?二维码|二维码[ \t]*(?:即可|可以|可|用于|用来|供)?查询")]
    private static partial Regex QueryCodeMention();

    private void PreviousNote_OnClick(object sender, RoutedEventArgs args) => MoveNote(-1);
    private void NextNote_OnClick(object sender, RoutedEventArgs args) => MoveNote(1);

    private void MoveNote(int step)
    {
        var index = _noteIndex + step;
        if (Thread is not { } thread || index < 0 || index >= thread.Messages.Count) return;
        ShowNote(index);
        var sameDirection = step < 0 ? PreviousNote : NextNote;
        var otherDirection = step < 0 ? NextNote : PreviousNote;
        Keyboard.Focus(sameDirection.IsEnabled ? sameDirection : otherDirection);
    }

    private void Quote_OnClick(object sender, RoutedEventArgs args) => SetQuoteVisibility(QuoteBody.Visibility != Visibility.Visible);

    private void SetQuoteVisibility(bool show)
    {
        QuoteBody.Visibility = Visible(show);
        ToggleQuote.Content = show ? "收起原文" : "看原文";
    }

    private async void OpenQQ_OnClick(object sender, RoutedEventArgs args)
    {
        if (_drawer is not { } drawer || NotePanel.DataContext is not RelatedMessage message) return;
        Close();
        await drawer.OpenRelatedEvidenceAsync(message);
    }

    private void Signup_OnClick(object sender, RoutedEventArgs args)
    {
        if (Thread is { } thread) FindDrawer()?.OpenRelatedSignup(thread);
    }

    private void Question_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: RelatedQuestion question }) FindDrawer()?.OpenRelatedQuestion(question);
    }

    private async void Pictures_OnClick(object sender, RoutedEventArgs args)
    {
        if (_drawer is not { } drawer || NotePanel.DataContext is not RelatedMessage message) return;
        var version = _noteVersion;
        _pictureIndex = 0;
        NotePanel.Visibility = Visibility.Collapsed;
        PicturePanel.Visibility = Visibility.Visible;
        Keyboard.Focus(ClosePicture);
        ShowPictureStatus("正在读取原图…", null);
        var attachments = _attachments ?? await drawer.GetRelatedPictureAttachmentsAsync(message);
        if (version != _noteVersion || PicturePanel.Visibility != Visibility.Visible) return;
        _attachments = attachments;
        if (attachments is not { Count: > 0 })
        {
            ShowPictureStatus(attachments is null ? "暂时无法确认原图，请打开 QQ 原消息。" : "这条消息没有可查看的原图。", null);
            return;
        }
        await ShowPictureAsync(0);
    }

    private async Task ShowPictureAsync(int index)
    {
        if (_drawer is not { } drawer || NotePanel.DataContext is not RelatedMessage message ||
            _attachments is not { } attachments || index < 0 || index >= attachments.Count) return;
        _pictureLoad?.Cancel();
        using var cancellation = new CancellationTokenSource();
        _pictureLoad = cancellation;
        _pictureIndex = index;
        ShowPictureStatus("正在读取原图…", null);
        try
        {
            var result = await drawer.ReadRelatedPictureAsync(message, attachments[index].Position, cancellation.Token);
            if (cancellation.IsCancellationRequested) return;
            var jpeg = result.Jpegs.FirstOrDefault();
            var image = jpeg is null ? null : AcademicEvidencePictures.Decode(jpeg);
            ShowPictureStatus(image is null ? result.Notice ?? "暂时无法查看这张原图。" : null, image);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!cancellation.IsCancellationRequested) ShowPictureStatus("暂时无法查看这张原图。", null);
        }
        finally
        {
            if (ReferenceEquals(_pictureLoad, cancellation)) _pictureLoad = null;
        }
    }

    private void ShowPictureStatus(string? notice, ImageSource? picture)
    {
        CurrentPicture.Source = picture;
        PictureNotice.Text = notice;
        PictureNotice.Visibility = Visible(notice is not null);
        var count = _attachments?.Count ?? 0;
        PictureCounter.Text = count > 1 ? $"{_pictureIndex + 1} / {count}" : string.Empty;
        PreviousPicture.Visibility = NextPicture.Visibility = Visible(count > 1);
        PreviousPicture.IsEnabled = _pictureIndex > 0;
        NextPicture.IsEnabled = _pictureIndex + 1 < count;
    }

    private async void PreviousPicture_OnClick(object sender, RoutedEventArgs args) => await MovePictureAsync(-1);
    private async void NextPicture_OnClick(object sender, RoutedEventArgs args) => await MovePictureAsync(1);

    private async Task MovePictureAsync(int step)
    {
        var load = ShowPictureAsync(_pictureIndex + step);
        var sameDirection = step < 0 ? PreviousPicture : NextPicture;
        var otherDirection = step < 0 ? NextPicture : PreviousPicture;
        Keyboard.Focus(sameDirection.IsEnabled ? sameDirection : otherDirection);
        await load;
    }

    private void ClosePicture_OnClick(object sender, RoutedEventArgs args) => ClosePicturePanel();

    private void ClosePicturePanel()
    {
        _pictureLoad?.Cancel();
        PicturePanel.Visibility = Visibility.Collapsed;
        NotePanel.Visibility = Visibility.Visible;
        CurrentPicture.Source = null;
        if (FootnotePopup.IsOpen) Keyboard.Focus(ViewPictures.Visibility == Visibility.Visible ? ViewPictures : CloseNote);
    }

    private void Popup_OnOpened(object sender, EventArgs args) => Keyboard.Focus(CloseNote);

    private void Popup_OnPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape) return;
        args.Handled = true;
        if (PicturePanel.Visibility == Visibility.Visible) ClosePicturePanel();
        else if (QuoteBody.Visibility == Visibility.Visible)
        {
            SetQuoteVisibility(false);
            Keyboard.Focus(ToggleQuote);
        }
        else Close();
    }

    private void CloseNote_OnClick(object sender, RoutedEventArgs args) => Close();

    private void OwnerWindow_Deactivated(object? sender, EventArgs args) => Close(restoreFocus: false);

    private void Close(bool restoreFocus = true)
    {
        if (!FootnotePopup.IsOpen) return;
        _restoreFocus = restoreFocus;
        FootnotePopup.IsOpen = false;
    }

    private void Popup_OnClosed(object sender, EventArgs args)
    {
        ++_noteVersion;
        ClosePicturePanel();
        _attachments = null;
        NotePanel.DataContext = null;
        FootnotePopup.PlacementTarget = null;
        if (_window is not null) _window.Deactivated -= OwnerWindow_Deactivated;
        _window = null;
        _drawer = null;
        if (_restoreFocus && _opener is { IsVisible: true } opener) Keyboard.Focus(opener);
        _opener = null;
    }

    private static Visibility Visible(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
}

internal partial class AcademicDrawer
{
    private void OpenLatestReference_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: AcademicMessageFootnotes footnotes } opener)
            footnotes.OpenLatest(opener);
    }
}
