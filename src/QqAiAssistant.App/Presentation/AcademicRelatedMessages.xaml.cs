using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using QqAiAssistant.App.ViewModels;
using static QqAiAssistant.App.Presentation.AcademicDrawer;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicRelatedMessages : UserControl
{
    public static readonly DependencyProperty ThreadProperty = DependencyProperty.Register(
        nameof(Thread), typeof(RelatedThread), typeof(AcademicRelatedMessages),
        new PropertyMetadata(null, OnThreadChanged));
    public static readonly DependencyProperty IsExpandedProperty = DependencyProperty.Register(
        nameof(IsExpanded), typeof(bool), typeof(AcademicRelatedMessages),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));
    private static readonly DependencyPropertyKey PreviewPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(Preview), typeof(string), typeof(AcademicRelatedMessages), new PropertyMetadata(string.Empty));
    public static readonly DependencyProperty PreviewProperty = PreviewPropertyKey.DependencyProperty;

    private RelatedThread? _displayedThread;
    private CancellationTokenSource? _panelLifetime;

    public AcademicRelatedMessages()
    {
        InitializeComponent();
        Loaded += (_, _) => RefreshMessages();
        Unloaded += (_, _) => DismissMessages();
    }

    public RelatedThread? Thread
    {
        get => (RelatedThread?)GetValue(ThreadProperty);
        set => SetValue(ThreadProperty, value);
    }

    public bool IsExpanded
    {
        get => (bool)GetValue(IsExpandedProperty);
        set => SetValue(IsExpandedProperty, value);
    }

    public string Preview => (string)GetValue(PreviewProperty);

    private static void OnThreadChanged(DependencyObject control, DependencyPropertyChangedEventArgs args)
    {
        var view = (AcademicRelatedMessages)control;
        var preview = view.Thread?.Supplements.LastOrDefault()?.Text;
        view.SetValue(PreviewPropertyKey, string.IsNullOrWhiteSpace(preview)
            ? string.Empty : $"最新补充　{preview}");
        view.RefreshMessages();
    }

    private void Messages_OnExpanded(object sender, RoutedEventArgs args)
    {
        if (ReferenceEquals(sender, args.OriginalSource)) RefreshMessages();
    }

    private void Messages_OnCollapsed(object sender, RoutedEventArgs args)
    {
        if (ReferenceEquals(sender, args.OriginalSource)) DismissMessages();
    }

    private void RefreshMessages()
    {
        if (!IsLoaded || !MessagesExpander.IsExpanded || Thread is not { } thread || FindDrawer() is not { } drawer)
        {
            DismissMessages();
            return;
        }
        if (ReferenceEquals(thread, _displayedThread)) return;
        DismissMessages();
        _displayedThread = thread;
        _panelLifetime = new CancellationTokenSource();
        var rows = thread.Messages.Select(message => new MessageRow(message)).ToArray();
        MessageItems.ItemsSource = rows;
        QuestionItems.ItemsSource = thread.Questions;
        foreach (var row in rows) _ = PopulatePicturesAsync(drawer, row, _panelLifetime.Token);
    }

    private void DismissMessages()
    {
        _panelLifetime?.Cancel();
        _panelLifetime?.Dispose();
        _panelLifetime = null;
        _displayedThread = null;
        MessageItems.ItemsSource = null;
        QuestionItems.ItemsSource = null;
    }

    private AcademicDrawer? FindDrawer()
    {
        for (DependencyObject? parent = this; parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is AcademicDrawer drawer) return drawer;
        return null;
    }

    private static async Task PopulatePicturesAsync(AcademicDrawer drawer, MessageRow row, CancellationToken cancellationToken)
    {
        var attachments = await drawer.GetRelatedPictureAttachmentsAsync(row.Message);
        if (cancellationToken.IsCancellationRequested || attachments is not { Count: > 0 }) return;
        var photos = attachments.OrderBy(attachment => attachment.Position).ToArray();
        var caption = row.Message.Quote is { } quote && QueryCodeMention().IsMatch(quote)
            ? "查看查询码" : "查看原图";
        row.Pictures = photos.Select((photo, index) =>
            new MessagePicture(row, photo.Position, photos.Length == 1 ? caption : $"{caption} {index + 1}")).ToArray();
    }

    [GeneratedRegex(@"查询(?:入选|录取|报名)?(?:结果|名单)?的?二维码|二维码[ \t]*(?:即可|可以|可|用于|用来|供)?查询")]
    private static partial Regex QueryCodeMention();

    private async void Source_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: MessageRow row } && FindDrawer() is { } drawer)
            await drawer.OpenRelatedEvidenceAsync(row.Message);
    }

    private async void Picture_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: MessagePicture picture } || FindDrawer() is not { } drawer ||
            _panelLifetime is not { } lifetime || !picture.Row.CanOpenPicture)
            return;

        var row = picture.Row;
        var token = lifetime.Token;
        row.CanOpenPicture = false;
        row.ImageNotice = null;
        try
        {
            row.ImageNotice = await drawer.OpenRelatedPictureAsync(row.Message, picture.Position, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { row.ImageNotice = "暂时无法使用默认图片查看器打开原图。"; }
        finally { row.CanOpenPicture = true; }
    }

    private void Signup_OnClick(object sender, RoutedEventArgs args)
    {
        if (Thread is { } thread) FindDrawer()?.OpenRelatedSignup(thread);
    }

    private void Question_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: RelatedQuestion question }) FindDrawer()?.OpenRelatedQuestion(question);
    }

    internal sealed record MessagePicture(MessageRow Row, int Position, string Caption);

    internal sealed class MessageRow(RelatedMessage message) : ObservableObject
    {
        private IReadOnlyList<MessagePicture> _pictures = [];
        private bool _canOpenPicture = true;
        private string? _imageNotice;

        public RelatedMessage Message => message;
        public string Source => $"{Message.SourceLabel} · {Message.SentAtLabel}";
        public bool HasText => !string.IsNullOrWhiteSpace(Message.Text);
        public bool HasDistinctQuote => !string.IsNullOrWhiteSpace(Message.Quote) &&
            !string.Equals(Message.Text, Message.Quote.Trim(), StringComparison.Ordinal);
        public bool HasImageNotice => !string.IsNullOrWhiteSpace(ImageNotice);

        public IReadOnlyList<MessagePicture> Pictures
        {
            get => _pictures;
            set => SetProperty(ref _pictures, value);
        }

        public bool CanOpenPicture
        {
            get => _canOpenPicture;
            set => SetProperty(ref _canOpenPicture, value);
        }

        public string? ImageNotice
        {
            get => _imageNotice;
            set
            {
                if (SetProperty(ref _imageNotice, value)) OnPropertyChanged(nameof(HasImageNotice));
            }
        }
    }
}
