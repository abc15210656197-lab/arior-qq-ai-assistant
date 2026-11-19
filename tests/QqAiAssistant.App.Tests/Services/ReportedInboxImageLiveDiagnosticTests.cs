using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Media.Imaging;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.OneBotGateway;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using Xunit.Abstractions;

namespace QqAiAssistant.App.Tests.Services;

public sealed class ReportedInboxImageFactAttribute : FactAttribute
{
    public ReportedInboxImageFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("QQAI_RUN_REPORTED_INBOX_IMAGES") != "1")
            Skip = "Explicit opt-in is required for the two reported QQ inbox images.";
    }
}

/// <summary>Checks only the two reported archive positions without marking read, receiving messages or saving new originals.</summary>
public sealed class ReportedInboxImageLiveDiagnosticTests(ITestOutputHelper output)
{
    [ReportedInboxImageFact]
    public async Task TheTwoReportedArchivedImagesRenderActualInboxPreviewPixels()
    {
        var stage = "runtime";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try
        {
            var token = timeout.Token;
            var runtime = WindowsStorageProbe.RunForManagedApplication(AppContext.BaseDirectory, token);
            using var archive = EncryptedMessageArchive.Open(runtime);
            stage = "reported_conversation";
            var account = archive.BoundAccountId ?? throw new InvalidDataException();
            var conversation = archive.GetConversationDescriptors().Single(item =>
                item.Identity.Kind == ConversationKind.Group && item.Identity.AccountId == account &&
                item.DisplayName == "2026南苏大合集迎新民间群");
            var group = conversation.Identity.ScopeKey;
            var local = TimeSpan.FromHours(8);
            var times = new[] { new DateTimeOffset(2026, 11, 8, 20, 45, 50, local), new DateTimeOffset(2026, 11, 8, 20, 31, 31, local) };
            stage = "exact_archive_messages";
            var images = times.Select((stamp, index) =>
            {
                var records = archive.ReadMessages(new QueryScope([group], stamp, stamp.AddSeconds(1)), 8);
                var candidates = records.SelectMany(message => message.Elements.Where(element => element.Kind == MessageElementKind.Image)
                    .Select(element => (Message: message, Element: element))).ToArray();
                output.WriteLine(JsonSerializer.Serialize(new { Image = index + 1, ArchivedImageElements = candidates.Length }));
                if (candidates is not [var exact] || exact.Message.Conversation is { } owner && owner != conversation.Identity)
                    throw new InvalidDataException();
                return exact;
            }).ToArray();

            stage = "gateway_readiness";
            if (QqLoginSessions.Current != QqKernel.SnowLuma || !SnowLumaLoginSession.HasRecordedConsent())
                throw new InvalidOperationException();
            using var client = new LoopbackOneBotClient(new LoopbackOneBotOptions(new("http://127.0.0.1:3000/"),
                new("ws://127.0.0.1:3001/"), LocalOneBotCredentials.ReadToken(runtime), dialect: QqLoginSessions.Dialect)
            { ServerRequestSpacing = LiveDesktopSession.ServerRequestSpacing });
            var gateway = false;
            try
            {
                var login = await client.GetLoginInfoAsync(token);
                if (login.UserId != account) throw new InvalidOperationException();
                gateway = true;
            }
            catch (OneBotGatewayException failure)
            {
                output.WriteLine(JsonSerializer.Serialize(new { Gateway = "offline", Code = failure.Failure.ToString() }));
            }

            stage = "inbox_preview";
            using var nativeHttp = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = false, UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None
            }) { Timeout = TimeSpan.FromSeconds(25) };
            var originals = new ProtectedArtifactStore(runtime, ProtectedArtifactArea.OriginalAttachments);
            var results = new List<bool>(images.Length);
            foreach (var (message, element) in images)
            {
                var image = results.Count + 1;
                var retained = false;
                var refresh = 0;
                var native = 0;
                string? refreshFailure = null;
                string? nativeFailure = null;
                using var previews = new QqImagePreviewService(archive.ReadScopedMessage, Resolve, token,
                    readNative: gateway ? ReadNative : null, snapshot: ReadIntoMemoryAsync, openRetained: OpenRetained);
                previews.ReplacePage(group, [message]);
                var preview = await previews.ReadAsync(group, message.MessageId, element.Position, token);
                try
                {
                    var (width, height) = preview.State == QqImagePreviewState.Ready ? ReadJpegPixels(preview.JpegBytes) : (0, 0);
                    results.Add(preview.State == QqImagePreviewState.Ready && width > 0 && height > 0);
                    output.WriteLine(JsonSerializer.Serialize(new { Image = image, State = preview.State.ToString(), Width = width, Height = height,
                        RetainedOriginal = retained, GatewayVerified = gateway, RefreshCalls = refresh, NativeReads = native,
                        RefreshFailure = refreshFailure, NativeFailure = nativeFailure, PreviewFailure = PreviewFailure(preview) }));
                }
                catch (Exception failure) when (failure is not OperationCanceledException)
                {
                    results.Add(false);
                    output.WriteLine(JsonSerializer.Serialize(new { Image = image, State = "jpeg_decode_failed", Code = failure.GetType().Name }));
                }
                finally { CryptographicOperations.ZeroMemory(preview.JpegBytes); }

                QueryScope ExactScope(CanonicalMessage source) => new([source.GroupId], source.ServerTimestampUtc,
                    source.ServerTimestampUtc.AddTicks(1));

                async Task<Uri> Resolve(CanonicalMessage source, MessageElement selected, CancellationToken ct)
                {
                    var reference = archive.ReadScopedNativeMessageReference(ExactScope(source), source.MessageId, snowLuma: true);
                    return await LiveDesktopSession.ResolveQqMessageImageUrlAsync(source, selected, reference, account,
                        gateway ? RefreshExact : null, ct);
                }

                async Task<Uri> RefreshExact(CanonicalMessage source, string reference, int position, CancellationToken ct)
                {
                    refresh++;
                    try { return await client.GetMessageImageUrlAsync(source, reference, position, ct); }
                    catch (OneBotGatewayException failure) { refreshFailure = failure.Failure.ToString(); throw; }
                }

                async Task<Stream> ReadNative(CanonicalMessage source, MessageElement selected, CancellationToken ct)
                {
                    native++;
                    try
                    {
                        Verify();
                        if (!selected.Attributes.TryGetValue("file", out var reference) || !LoopbackOneBotClient.IsNativeImageReference(reference))
                            throw QqAttachmentFailures.Create("qq_source_invalid_reference");
                        var uri = LiveDesktopSession.ValidateQqDownload((await client.GetImageUrlAsync(reference, ct)).AbsoluteUri);
                        Verify();
                        using var response = await nativeHttp.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
                        if (!response.IsSuccessStatusCode) throw QqAttachmentFailures.Create("qq_download_rejected");
                        await using var body = await response.Content.ReadAsStreamAsync(ct);
                        var snapshot = await ReadIntoMemoryAsync(body, ct);
                        try { Verify(); return snapshot; }
                        catch { snapshot.Dispose(); throw; }
                    }
                    catch (OneBotGatewayException failure)
                    {
                        nativeFailure = failure.Failure.ToString();
                        throw QqAttachmentFailures.Source(failure);
                    }
                    catch (AttachmentReadException failure)
                    {
                        nativeFailure = failure.Code;
                        throw;
                    }
                    void Verify()
                    {
                        ct.ThrowIfCancellationRequested();
                        if (archive.BoundAccountId != account || source.Conversation?.AccountId != account)
                            throw QqAttachmentFailures.Create("outside_scope");
                        QqImageDownload.VerifySameSource(source, selected, archive.ReadScopedMessage(ExactScope(source), source.MessageId));
                    }
                }

                Stream? OpenRetained(CanonicalMessage source, MessageElement selected, CancellationToken ct)
                {
                    if (archive.BoundAccountId != account || source.Conversation?.AccountId != account ||
                        archive.ReadRetainedQqAttachment(account, source.MessageId, selected.Position) is not { BlobId: { } blob } ||
                        !originals.Contains(blob)) return null;
                    try
                    {
                        var stream = originals.OpenOriginal(blob, ct);
                        retained = true;
                        return stream;
                    }
                    catch (FileNotFoundException) { return null; }
                }
            }
            if (results.Count != 2 || results.Any(ready => !ready)) throw new InvalidDataException();
        }
        catch (Exception failure)
        {
            var category = failure is OneBotGatewayException source ? source.Failure.ToString() : failure.GetType().Name;
            throw new Xunit.Sdk.XunitException($"Reported inbox image diagnostic failed; stage={stage}; category={category}.");
        }
    }

    private static string? PreviewFailure(QqImagePreview preview)
    {
        if (preview.State == QqImagePreviewState.Ready) return null;
        foreach (var code in new[] { "qq_source_rejected", "qq_source_invalid_reference", "qq_source_transport", "qq_source_timeout",
                     "qq_download_address_rejected", "qq_download_rejected", "qq_download_timeout", "qq_download_transport", "qq_image_invalid", "source_changed" })
            if (preview.Notice == QqAttachmentFailures.Explain(code)) return code;
        return "local_preview_unavailable";
    }

    private static async Task<Stream> ReadIntoMemoryAsync(Stream input, CancellationToken token)
    {
        var snapshot = new ZeroingMemoryStream();
        var buffer = new byte[32 * 1024];
        try
        {
            while (await input.ReadAsync(buffer, token) is var read && read != 0)
            {
                if (snapshot.Length + read > ProtectedArtifactStore.MaximumPlaintextBytes)
                    throw QqAttachmentFailures.Create("qq_source_too_large");
                await snapshot.WriteAsync(buffer.AsMemory(0, read), token);
            }
            if (snapshot.Length == 0) throw QqAttachmentFailures.Create("file_size");
            snapshot.Position = 0;
            return snapshot;
        }
        catch { snapshot.Dispose(); throw; }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    private static (int Width, int Height) ReadJpegPixels(byte[] jpeg)
    {
        using var input = new MemoryStream(jpeg, writable: false);
        var frame = new JpegBitmapDecoder(input, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames.Single();
        var width = frame.PixelWidth;
        var height = frame.PixelHeight;
        if (width < 1 || height < 1 || width > QqImagePreviewEncoder.MaximumDimension || height > QqImagePreviewEncoder.MaximumDimension)
            throw new InvalidDataException();
        var stride = checked((width * frame.Format.BitsPerPixel + 7) / 8);
        var pixels = new byte[checked(stride * height)];
        try { frame.CopyPixels(pixels, stride, 0); return (width, height); }
        finally { CryptographicOperations.ZeroMemory(pixels); }
    }

    private sealed class ZeroingMemoryStream : MemoryStream
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing && TryGetBuffer(out var bytes)) CryptographicOperations.ZeroMemory(bytes.AsSpan());
            base.Dispose(disposing);
        }
    }
}
