using System.Net;
using System.Net.Http;
using System.IO;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.Tests.Services;

public sealed class QqImageDownloadTests
{
    private const string Hash = "0123456789abcdef0123456789abcdef";
    private static readonly Uri Primary = new("https://multimedia.nt.qq.com.cn/download?fileid=synthetic&rkey=synthetic");
    private static readonly Uri Fallback = new("https://gchat.qpic.cn/gchatpic_new/0/0-0-" + Hash.ToUpperInvariant() + "/0");

    [Fact]
    public async Task SuccessReturnsTheOriginalResponseWithoutFallbackOrAddedCredentials()
    {
        using var transport = new Handler((_, _) => Task.FromResult(Response(HttpStatusCode.OK)));
        using var client = new HttpClient(transport); var checks = 0;
        using var result = await QqImageDownload.SendAsync(client, Primary, Image(), () => checks++, default);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode); Assert.Single(transport.Requests);
        Assert.True(checks >= 2); Assert.All(transport.CredentialHeadersPresent, Assert.False);
    }

    [Theory]
    [InlineData(400)] [InlineData(401)] [InlineData(403)] [InlineData(404)] [InlineData(410)]
    [InlineData(301)] [InlineData(302)] [InlineData(303)] [InlineData(307)] [InlineData(308)]
    public async Task RejectedOrExpiredPrimaryRetriesOnlyTheExactFixedNativeMd5Address(int status)
    {
        var rejected = new TrackingContent();
        using var transport = new Handler((_, index) => Task.FromResult(index == 1
            ? new HttpResponseMessage((HttpStatusCode)status) { Content = rejected } : Response(HttpStatusCode.OK)));
        using var client = new HttpClient(transport); var checks = 0;
        using var result = await QqImageDownload.SendAsync(client, Primary, Image(Hash + ".PnG"), () => checks++, default);
        Assert.Equal(new[] { Primary, Fallback }, transport.Requests);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode); Assert.True(rejected.IsDisposed);
        Assert.True(checks >= 4); Assert.All(transport.CredentialHeadersPresent, Assert.False);
    }

    [Theory]
    [InlineData(429)] [InlineData(500)] [InlineData(502)] [InlineData(503)]
    public async Task RateLimitsAndServerFailuresAreNeverRetried(int status)
    {
        using var transport = new Handler((_, _) => Task.FromResult(Response((HttpStatusCode)status)));
        using var client = new HttpClient(transport);
        using var result = await QqImageDownload.SendAsync(client, Primary, Image(), () => { }, default);
        Assert.Equal((HttpStatusCode)status, result.StatusCode); Assert.Single(transport.Requests);
    }

    [Theory]
    [InlineData("https://example.invalid/0123456789abcdef0123456789abcdef.jpg")]
    [InlineData("file:///D:/synthetic/0123456789abcdef0123456789abcdef.jpg")]
    [InlineData("D:\\synthetic\\0123456789abcdef0123456789abcdef.jpg")]
    [InlineData("../0123456789abcdef0123456789abcdef.jpg")]
    [InlineData("0123456789abcdef0123456789abcdef.svg")]
    [InlineData("0123456789abcdef0123456789abcdef.jpg?x=1")]
    [InlineData("")]
    public async Task APathUrlOrUnsupportedFileReferenceCannotAuthorizeAnyFallback(string file)
    {
        using var transport = new Handler((_, _) => Task.FromResult(Response(HttpStatusCode.BadRequest)));
        using var client = new HttpClient(transport);
        using var result = await QqImageDownload.SendAsync(client, Primary, Image(file), () => { }, default);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode); Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task UnapprovedPrimaryAddressIsRejectedBeforeAnyRequest()
    {
        using var transport = new Handler((_, _) => throw new InvalidOperationException("must not send"));
        using var client = new HttpClient(transport);
        var error = await Assert.ThrowsAsync<AttachmentReadException>(() => QqImageDownload.SendAsync(client,
            new Uri("https://example.invalid/synthetic"), Image(), () => { }, default));
        Assert.Equal("qq_download_address_rejected", error.Code); Assert.Empty(transport.Requests);
    }

    [Fact]
    public async Task AnAlreadyIdenticalFallbackAddressIsNotRepeated()
    {
        using var transport = new Handler((_, _) => Task.FromResult(Response(HttpStatusCode.BadRequest)));
        using var client = new HttpClient(transport);
        using var result = await QqImageDownload.SendAsync(client, Fallback, Image(), () => { }, default);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode); Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task ARejectedFallbackIsReturnedWithoutAnyThirdRequest()
    {
        var first = new TrackingContent(); var final = new TrackingContent();
        using var transport = new Handler((_, index) => Task.FromResult(new HttpResponseMessage(index == 1
            ? HttpStatusCode.BadRequest : HttpStatusCode.Forbidden) { Content = index == 1 ? first : final }));
        using var client = new HttpClient(transport);
        using (var result = await QqImageDownload.SendAsync(client, Primary, Image(), () => { }, default))
        { Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode); Assert.True(first.IsDisposed); Assert.False(final.IsDisposed); }
        Assert.True(final.IsDisposed); Assert.Equal(2, transport.Requests.Count);
    }

    [Fact]
    public async Task CancellationAfterPrimaryHeadersDisposesTheResponseAndDoesNotRetry()
    {
        using var cancellation = new CancellationTokenSource(); var content = new TrackingContent();
        using var transport = new Handler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = content }));
        using var client = new HttpClient(transport); var checks = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => QqImageDownload.SendAsync(client, Primary, Image(),
            () => { if (++checks == 2) cancellation.Cancel(); }, cancellation.Token));
        Assert.Single(transport.Requests); Assert.True(content.IsDisposed);
    }

    [Fact]
    public async Task RevocationAfterPrimaryHeadersDisposesTheResponseAndDoesNotRetry()
    {
        var content = new TrackingContent(); var checks = 0;
        using var transport = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = content }));
        using var client = new HttpClient(transport);
        var error = await Assert.ThrowsAsync<AttachmentReadException>(() => QqImageDownload.SendAsync(client, Primary, Image(), () =>
        { if (++checks > 1) throw new AttachmentReadException("outside_scope", "synthetic revoked scope"); }, default));
        Assert.Equal("outside_scope", error.Code); Assert.Single(transport.Requests); Assert.True(content.IsDisposed);
    }

    [Fact]
    public async Task CancellationAfterFallbackHeadersDisposesBothResponses()
    {
        using var cancellation = new CancellationTokenSource(); var first = new TrackingContent(); var second = new TrackingContent();
        using var transport = new Handler((_, index) =>
        {
            return Task.FromResult(new HttpResponseMessage(index == 1 ? HttpStatusCode.BadRequest : HttpStatusCode.OK)
            { Content = index == 1 ? first : second });
        });
        using var client = new HttpClient(transport); var checks = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => QqImageDownload.SendAsync(client, Primary, Image(),
            () => { if (++checks == 4) cancellation.Cancel(); }, cancellation.Token));
        Assert.Equal(2, transport.Requests.Count); Assert.True(first.IsDisposed); Assert.True(second.IsDisposed);
    }

    [Fact]
    public async Task TwoExpiredAddressesUseTheExactNativeSnapshotAndClearItWhenDisposed()
    {
        var calls = 0; var snapshot = new MemoryStream(); snapshot.Write([7, 8, 9]); var raw = snapshot.GetBuffer();
        using var transport = new Handler((_, index) => Task.FromResult(Response(index == 1 ? HttpStatusCode.BadRequest : HttpStatusCode.NotFound)));
        using var client = new HttpClient(transport);
        using (var result = await QqImageDownload.SendAsync(client, Primary, Image(), () => { }, default,
            _ => { calls++; return Task.FromResult(snapshot); }))
        { Assert.True(result.IsSuccessStatusCode); Assert.Equal(new byte[] { 7, 8, 9 }, await result.Content.ReadAsByteArrayAsync()); }
        Assert.Equal(1, calls); Assert.Equal(2, transport.Requests.Count); Assert.All(raw, value => Assert.Equal(0, value));
        Assert.Throws<ObjectDisposedException>(() => snapshot.ReadByte());
    }

    [Theory]
    [InlineData(200)] [InlineData(429)] [InlineData(503)]
    public async Task SuccessRateLimitOrServerFailureDoesNotInvokeTheNativeCapability(int status)
    {
        var calls = 0;
        using var transport = new Handler((_, _) => Task.FromResult(Response((HttpStatusCode)status)));
        using var client = new HttpClient(transport);
        using var result = await QqImageDownload.SendAsync(client, Primary, Image(), () => { }, default,
            _ => { calls++; return Task.FromResult(new MemoryStream([1])); });
        Assert.Equal(0, calls); Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task InvalidNativeImageReferenceCannotInvokeACapturedCapability()
    {
        var calls = 0;
        using var transport = new Handler((_, _) => Task.FromResult(Response(HttpStatusCode.NotFound)));
        using var client = new HttpClient(transport);
        using var result = await QqImageDownload.SendAsync(client, Primary, Image("../synthetic.jpg"), () => { }, default,
            _ => { calls++; return Task.FromResult(new MemoryStream([1])); });
        Assert.Equal(0, calls); Assert.Single(transport.Requests);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task RevocationOrCancellationAfterNativeDownloadClearsItWithoutReturningAnImage(bool cancel)
    {
        using var cancellation = new CancellationTokenSource(); var returned = false;
        var snapshot = new MemoryStream(); snapshot.Write([7, 8, 9]); var raw = snapshot.GetBuffer();
        using var transport = new Handler((_, _) => Task.FromResult(Response(HttpStatusCode.NotFound)));
        using var client = new HttpClient(transport);
        var error = await Record.ExceptionAsync(() => QqImageDownload.SendAsync(client, Primary, Image(), () =>
        { if (returned && !cancel) throw new AttachmentReadException("outside_scope", "synthetic"); }, cancellation.Token,
            _ => { returned = true; if (cancel) cancellation.Cancel(); return Task.FromResult(snapshot); }));
        Assert.NotNull(error);
        if (cancel) Assert.IsAssignableFrom<OperationCanceledException>(error);
        else Assert.Equal("outside_scope", Assert.IsType<AttachmentReadException>(error).Code);
        Assert.All(raw, value => Assert.Equal(0, value)); Assert.Throws<ObjectDisposedException>(() => snapshot.ReadByte());
    }

    [Theory]
    [InlineData(0)] [InlineData(12582913)]
    public async Task EmptyOrOversizedNativeSnapshotCannotBecomeAResponse(int size)
    {
        var snapshot = new MemoryStream(); snapshot.SetLength(size); var raw = snapshot.GetBuffer();
        using var transport = new Handler((_, _) => Task.FromResult(Response(HttpStatusCode.NotFound)));
        using var client = new HttpClient(transport);
        var error = await Assert.ThrowsAsync<AttachmentReadException>(() => QqImageDownload.SendAsync(client, Primary, Image(), () => { }, default,
            _ => Task.FromResult(snapshot)));
        Assert.Equal("file_size", error.Code); Assert.All(raw, value => Assert.Equal(0, value));
        Assert.Throws<ObjectDisposedException>(() => snapshot.ReadByte());
    }

    [Fact]
    public async Task InboxPreviewDecodesTheNativeImageAfterBothCdnAddressesFail()
    {
        var at = DateTimeOffset.UnixEpoch.AddDays(20000);
        var source = new CanonicalMessage(MessageIdentity.CreateStableNative("20001", "napcat:1"),
            "20001", "合成群", "30001", "合成用户", at, at, at, [Image()]);
        var calls = 0; var snapshot = new MemoryStream(); snapshot.Write([7, 8, 9]); var raw = snapshot.GetBuffer();
        using var transport = new Handler((_, _) => Task.FromResult(Response(HttpStatusCode.NotFound)));
        using var previews = new QqImagePreviewService((_, _) => source, (_, _, _) => Task.FromResult(Primary),
            testTransport: transport, testEncoder: (bytes, _) =>
            { Assert.Equal(new byte[] { 7, 8, 9 }, bytes); return Task.FromResult(new QqImagePreview([255, 216, 255], QqImagePreviewState.Ready, "synthetic")); },
            readNative: (message, image, _) =>
            { Assert.Same(source, message); Assert.Same(source.Elements[0], image); calls++; return Task.FromResult(snapshot); });
        var generation = previews.BeginPage(source.GroupId); previews.RegisterPage(source.GroupId, generation, [source]);
        var result = await previews.ReadAsync(source.GroupId, source.MessageId, 0);
        Assert.Equal(QqImagePreviewState.Ready, result.State); Assert.Equal(1, calls); Assert.All(raw, value => Assert.Equal(0, value));
    }

    private static MessageElement Image(string file = Hash + ".jpg") =>
        new(0, MessageElementKind.Image, "[图片]", file.Length == 0
            ? new Dictionary<string, string>() : new Dictionary<string, string> { ["file"] = file });
    private static HttpResponseMessage Response(HttpStatusCode status) => new(status) { Content = new TrackingContent() };
    private sealed class TrackingContent() : ByteArrayContent([1, 2, 3])
    {
        internal bool IsDisposed;
        protected override void Dispose(bool disposing) { if (disposing) IsDisposed = true; base.Dispose(disposing); }
    }
    private sealed class Handler(Func<HttpRequestMessage, int, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        internal List<Uri> Requests { get; } = [];
        internal List<bool> CredentialHeadersPresent { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests.Add(request.RequestUri!);
            CredentialHeadersPresent.Add(request.Headers.Any(header => header.Key is "Authorization" or "Cookie" or "Referer" or "User-Agent"));
            return send(request, Requests.Count);
        }
    }
}
