using System.IO;
using System.Windows.Media.Imaging;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly Dictionary<InboxAttachmentOption, CancellationTokenSource> _imagePreviewReads = [];
    private readonly Lock _imagePreviewGate = new();

    private void InitializeImagePreviews()
    {
        PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(ActiveConversation) ||
                change.PropertyName == nameof(IsInboxMode) && !IsInboxMode)
            {
                CancelImagePreviewReads();
                if (_liveSession is IDesktopQqImageSession images) images.ClearQqImagePreviews();
            }
            else if (change.PropertyName == nameof(IsInboxForeground) && !IsInboxForeground)
            {
                CancelImagePreviewReads();
                if (_liveSession is IDesktopQqImageSession images) images.PauseQqImagePreviews();
            }
        };
        _lifetime.Token.Register(CancelImagePreviewReads);
    }

    private void CancelImagePreviewReads()
    {
        // Local CTS owners dispose after their continuations finish. Never retain a disposed source.
        lock (_imagePreviewGate)
        {
            foreach (var read in _imagePreviewReads) { read.Value.Cancel(); read.Key.IsPreviewLoading = false; }
            _imagePreviewReads.Clear();
        }
    }

    private bool IsCurrentImagePreview(InboxAttachmentOption option) => !_disposed && IsInboxMode && IsInboxForeground && option.IsImage &&
        option.ConversationId is { } conversation && ActiveConversation?.GroupId == conversation &&
        InboxMessages.Any(message => message.MessageId == option.MessageId &&
            message.AttachmentOptions.Any(item => ReferenceEquals(item, option)));

    public async Task LoadInboxImagePreviewAsync(InboxAttachmentOption option)
    {
        if (!IsCurrentImagePreview(option) || option.HasPreview || option.IsPreviewLoading) return;
        if (_liveSession is not IDesktopQqImageSession session)
        { option.PreviewStatus = "图片预览服务尚未就绪，可连接 QQ 后重试。"; return; }
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        lock (_imagePreviewGate) _imagePreviewReads[option] = cancellation;
        option.IsPreviewLoading = true;
        option.PreviewStatus = string.Empty;
        try
        {
            var preview = await session.ReadQqImagePreviewAsync(option.ConversationId!, option.MessageId,
                option.Position, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (!IsCurrentImagePreview(option)) return;
            if (preview.State != QqImagePreviewState.Ready)
            { option.PreviewStatus = preview.Notice; return; }
            var bitmap = await Task.Run(() => DecodeInboxPreview(preview.JpegBytes), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (!IsCurrentImagePreview(option)) return;
            option.PreviewSource = bitmap;
            option.PreviewStatus = preview.Notice;
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (IsCurrentImagePreview(option) && !cancellation.IsCancellationRequested)
                option.PreviewStatus = "图片暂未加载，可重试；已有消息仍保留。";
        }
        finally
        {
            lock (_imagePreviewGate)
                if (_imagePreviewReads.TryGetValue(option, out var current) && ReferenceEquals(current, cancellation))
                { _imagePreviewReads.Remove(option); option.IsPreviewLoading = false; }
        }
    }

    public void ReleaseInboxImagePreview(InboxAttachmentOption option)
    {
        lock (_imagePreviewGate)
            if (_imagePreviewReads.Remove(option, out var read)) { read.Cancel(); option.IsPreviewLoading = false; }
        option.PreviewSource = null;
    }

    internal static BitmapSource DecodeInboxPreview(byte[] bytes)
    {
        if (bytes.Length is 0 or > 2 * 1024 * 1024) throw new InvalidDataException("Invalid preview size.");
        using var input = new MemoryStream(bytes, writable: false);
        var metadata = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None).Frames[0];
        if (metadata.PixelWidth is < 1 or > 1024 || metadata.PixelHeight is < 1 or > 1024)
            throw new InvalidDataException("Invalid preview dimensions.");
        input.Position = 0;
        var bitmap = new BitmapImage();
        bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = input;
        bitmap.EndInit(); bitmap.Freeze();
        return bitmap;
    }
}
