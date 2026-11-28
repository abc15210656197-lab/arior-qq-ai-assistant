using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using QqAiAssistant.App.ViewModels;
using static QqAiAssistant.App.Presentation.AcademicDrawer;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicRelatedEvidence : UserControl
{
    public static readonly DependencyProperty MessagesProperty = DependencyProperty.Register(
        nameof(Messages), typeof(IReadOnlyList<RelatedMessage>), typeof(AcademicRelatedEvidence),
        new PropertyMetadata(null, OnPresentationChanged));
    public static readonly DependencyProperty IsExpandedProperty = DependencyProperty.Register(
        nameof(IsExpanded), typeof(bool), typeof(AcademicRelatedEvidence), new PropertyMetadata(false, OnPresentationChanged));

    private IReadOnlyList<RelatedMessage>? _displayedMessages;
    private CancellationTokenSource? _panelLifetime;

    public AcademicRelatedEvidence()
    {
        InitializeComponent();
        Loaded += (_, _) => RefreshMessages();
        Unloaded += (_, _) => DismissMessages();
    }

    public IReadOnlyList<RelatedMessage>? Messages
    {
        get => (IReadOnlyList<RelatedMessage>?)GetValue(MessagesProperty);
        set => SetValue(MessagesProperty, value);
    }

    public bool IsExpanded
    {
        get => (bool)GetValue(IsExpandedProperty);
        set => SetValue(IsExpandedProperty, value);
    }

    private static void OnPresentationChanged(DependencyObject control, DependencyPropertyChangedEventArgs args) =>
        ((AcademicRelatedEvidence)control).RefreshMessages();

    private void RefreshMessages()
    {
        if (!IsLoaded || !IsExpanded || Messages is not { Count: > 0 } messages || FindDrawer() is not { } drawer)
        {
            DismissMessages();
            return;
        }
        if (ReferenceEquals(messages, _displayedMessages)) return;
        DismissMessages();
        _displayedMessages = messages;
        _panelLifetime = new CancellationTokenSource();
        var owner = DataContext as AcademicDrawerRow;
        var documentedQuotes = owner?.DistinctFieldEvidence
            .Select(evidence => (EvidenceSourceKey(evidence.Source), Quote: evidence.Quote?.Trim())).ToHashSet();
        var documentedOrigins = owner?.DistinctEvidenceOriginals
            .Select(evidence => EvidenceSourceKey(evidence.Source)).ToHashSet();
        var rows = messages.Select(message =>
        {
            var source = EvidenceSourceKey(message.Original.Source);
            var quote = message.Quote?.Trim();
            var hasQuote = quote is not (null or "" or "[图片]" or "［图片］" or "【图片】");
            return new MessageRow(message,
                hasQuote && documentedQuotes?.Contains((source, quote)) != true,
                documentedOrigins?.Contains(source) != true);
        }).ToArray();
        MessageItems.ItemsSource = rows;
        foreach (var row in rows) _ = PopulatePicturesAsync(drawer, row, _panelLifetime.Token);
    }

    private void DismissMessages()
    {
        _panelLifetime?.Cancel();
        _panelLifetime?.Dispose();
        _panelLifetime = null;
        _displayedMessages = null;
        MessageItems.ItemsSource = null;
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

    internal sealed record MessagePicture(MessageRow Row, int Position, string Caption);

    internal sealed class MessageRow(RelatedMessage message, bool showsText, bool showsSourceAction) : ObservableObject
    {
        private IReadOnlyList<MessagePicture> _pictures = [];
        private bool _canOpenPicture = true;
        private string? _imageNotice;

        public RelatedMessage Message => message;
        public string Source => $"{(showsText || showsSourceAction ? Message.Heading : "补充原图")} · {Message.SourceLabel} · {Message.SentAtLabel}";
        public bool ShowsSourceAction => showsSourceAction;
        public bool IsVisible => showsText || showsSourceAction || Pictures.Count > 0;
        public bool HasText => showsText;
        public bool HasImageNotice => !string.IsNullOrWhiteSpace(ImageNotice);

        public IReadOnlyList<MessagePicture> Pictures
        {
            get => _pictures;
            set
            {
                if (SetProperty(ref _pictures, value)) OnPropertyChanged(nameof(IsVisible));
            }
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

internal partial class AcademicDrawer
{
    private void OpenRelatedCard_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: RelatedCard card }) OpenRelatedCard(card);
    }
}
