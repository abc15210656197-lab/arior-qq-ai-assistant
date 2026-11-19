using System.Net;
using System.Net.Http;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using QqAiAssistant.App.Services;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.OneBotGateway;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Storage;
using Xunit.Abstractions;

namespace QqAiAssistant.App.Tests.Services;

public sealed class VisibleQqImageFactAttribute : FactAttribute
{
    public VisibleQqImageFactAttribute()
    { if (Environment.GetEnvironmentVariable("QQAI_RUN_VISIBLE_IMAGE_DIAGNOSTIC") != "1") Skip = "Explicit user-visible QQ image diagnostic only."; }
}

/// <summary>At most two recent images in the reported conversation, no archive/AI/send or private output.</summary>
public sealed class QqVisibleImageLiveDiagnosticTests(ITestOutputHelper output)
{
    [VisibleQqImageFact]
    public async Task ClassifyTheTwoVisibleImageDownloadResponsesWithoutExposingTheirAddresses()
    {
        var stage = "runtime";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try
        {
            var runtime = WindowsStorageProbe.RunForManagedApplication(AppContext.BaseDirectory, timeout.Token);
            using var client = new LoopbackOneBotClient(new(new("http://127.0.0.1:3000/"), new("ws://127.0.0.1:3001/"),
                LocalOneBotCredentials.ReadToken(runtime)));
            stage = "verified_directory";
            var login = await client.GetLoginInfoAsync(timeout.Token);
            var exactReport = Environment.GetEnvironmentVariable("QQAI_VISIBLE_IMAGE_CASE") == "reported_180953";
            var latestReport = Environment.GetEnvironmentVariable("QQAI_VISIBLE_IMAGE_CASE") == "latest_missing_url";
            var group = (await client.GetGroupsAsync(timeout.Token)).Single(item => exactReport || latestReport
                ? item.GroupName.EndsWith("2026级本科新生咨询①群", StringComparison.Ordinal)
                : item.GroupName == "2026南苏大合集迎新民间群");
            var conversation = new ConversationRef(login.UserId, ConversationKind.Group, group.GroupId);
            stage = "bounded_visible_page";
            var sourcePage = await client.GetConversationHistoryPageAsync(new(conversation, group.GroupName), null, 100, timeout.Token);
            var page = sourcePage.Messages;
            var earliestReported = DateTimeOffset.Parse("2026-10-29T05:16:00Z");
            var exactTimestamp = DateTimeOffset.Parse("2026-10-29T10:09:53Z");
            var visible = page.Where(item => exactReport ? item.Message.ServerTimestampUtc == exactTimestamp
                    : latestReport ? true
                    : item.Message.ServerTimestampUtc >= earliestReported && item.Message.ServerTimestampUtc <= DateTimeOffset.UtcNow)
                .OrderByDescending(item => item.Message.ServerTimestampUtc)
                .SelectMany(item => item.Message.Elements.Where(element => element.Kind == MessageElementKind.Image)
                    .Select(element => (Envelope: item, Element: element))).Take(latestReport ? 1 : 2).ToArray();
            Assert.InRange(visible.Length, 1, 2);
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, UseCookies = false,
                AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None }) { Timeout = TimeSpan.FromSeconds(12) };
            var ordinal = 0;
            foreach (var item in visible)
            {
                stage = "exact_image_refresh";
                var native = item.Envelope.Observation.ExternalId ?? throw new InvalidOperationException();
                Uri? uri = null;
                try { uri = LiveDesktopSession.ValidateQqDownload((await client.GetMessageImageUrlAsync(
                    item.Envelope.Message, native, item.Element.Position, timeout.Token)).AbsoluteUri); }
                catch (OneBotGatewayException failure) when (latestReport && failure.Failure == OneBotGatewayFailure.InvalidShape) { }
                stage = "download_headers";
                using var request = uri is not null ? new HttpRequestMessage(HttpMethod.Get, uri) : null;
                using var response = request is not null ? await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token) : null;
                var file = item.Element.Attributes.GetValueOrDefault("file") ?? "";
                var md5 = Regex.Match(file, @"\A([0-9a-fA-F]{32})(?:\.[A-Za-z0-9]{1,8})?\z", RegexOptions.CultureInvariant);
                int? alternateStatus = null; bool? alternateImageType = null; var pixelsDecoded = false; var nativeReads = 0;
                {
                    stage = "production_image_download";
                    using var fallback = await QqImageDownload.ReadAsync(http, async cancellation =>
                    {
                        try { return await client.GetMessageImageUrlAsync(item.Envelope.Message, native, item.Element.Position, cancellation); }
                        catch (OneBotGatewayException failure) { throw QqAttachmentFailures.Source(failure); }
                    }, item.Element,
                        () => QqImageDownload.VerifySameSource(item.Envelope.Message, item.Element, item.Envelope.Message), timeout.Token,
                        exactReport || latestReport ? async cancellation => { nativeReads++; return await client.ReadMessageImageStreamAsync(item.Envelope.Message, native, item.Element.Position, cancellation); } : null);
                    alternateStatus = (int)fallback.StatusCode;
                    alternateImageType = fallback.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true;
                    output.WriteLine(JsonSerializer.Serialize(new { ExactReportedImage = exactReport,
                        PrimaryStatus = response is null ? (int?)null : (int)response.StatusCode, FallbackStatus = (int)fallback.StatusCode,
                        NativeMd5Reference = md5.Success, NativeFileReferenceLength = file.Length,
                        SourceAttributes = item.Element.Attributes.Keys.Order().ToArray(),
                        NativePathsOpened = false, UrlsOrCredentialsLogged = false }));
                    Assert.True(fallback.IsSuccessStatusCode);
                    byte[]? original = null;
                    try
                    {
                        stage = "decode_actual_pixels";
                        await using var imageStream = await fallback.Content.ReadAsStreamAsync(timeout.Token);
                        using var buffer = new MemoryStream();
                        var block = new byte[32768];
                        try
                        {
                            while (true)
                            {
                                var count = await imageStream.ReadAsync(block, timeout.Token); if (count == 0) break;
                                Assert.True(buffer.Length + count <= QqImagePreviewService.MaximumDownloadBytes);
                                await buffer.WriteAsync(block.AsMemory(0, count), timeout.Token);
                            }
                            original = buffer.ToArray();
                        }
                        finally { CryptographicOperations.ZeroMemory(block); if (buffer.TryGetBuffer(out var raw)) CryptographicOperations.ZeroMemory(raw.AsSpan()); }
                        var preview = await QqImagePreviewEncoder.EncodeAsync(original, timeout.Token);
                        try { Assert.Equal(QqImagePreviewState.Ready, preview.State); Assert.NotEmpty(preview.JpegBytes); pixelsDecoded = true; }
                        finally { CryptographicOperations.ZeroMemory(preview.JpegBytes); }
                    }
                    finally { if (original is not null) CryptographicOperations.ZeroMemory(original); }
                }
                output.WriteLine(JsonSerializer.Serialize(new
                {
                    ImageOrdinal = ++ordinal, ExactMessageRefreshed = true,
                    HostKind = uri is null ? "no_web_url" : uri.IdnHost == "multimedia.nt.qq.com.cn" ? "qq_multimedia" : uri.IdnHost.EndsWith("qpic.cn", StringComparison.Ordinal) ? "qq_picture" : "other_allowed_qq",
                    PrimaryStatus = response is null ? (int?)null : (int)response.StatusCode,
                    PrimaryImageType = response?.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true,
                    RkeyPresent = uri is not null && Regex.IsMatch(uri.Query, @"(?:^\?|&)rkey=[^&]+", RegexOptions.CultureInvariant),
                    SavedAndRefreshedUrlEqual = uri is not null && item.Element.Attributes.GetValueOrDefault("url") == uri.AbsoluteUri,
                    NativeMd5Reference = md5.Success, AlternateStatus = alternateStatus, AlternateImageType = alternateImageType,
                    ProductionHelperPixelsDecoded = pixelsDecoded,
                    NativeFallbackUsed = nativeReads == 1,
                    ArchiveOpened = false, ModelCalled = false, QqMessageSent = false, CredentialsLogged = false,
                    UrlsLogged = false, ImageBytesPersisted = false
                }));
            }
        }
        catch (Exception failure)
        {
            var category = failure is OperationCanceledException ? "cancelled" : failure is OneBotGatewayException source
                ? source.Failure.ToString() : failure is HttpRequestException ? "transport" : "local_validation";
            throw new Xunit.Sdk.XunitException("Visible image diagnostic failed; stage=" + stage + "; category=" + category);
        }
    }
}
