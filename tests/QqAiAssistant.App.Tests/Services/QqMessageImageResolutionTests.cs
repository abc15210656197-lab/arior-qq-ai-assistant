using System.Net;
using System.Net.Http;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.OneBotGateway;

namespace QqAiAssistant.App.Tests.Services;

public sealed class QqMessageImageResolutionTests
{
    private const string Account = "10001";
    private const string Group = "20001";
    private const string Native = "-1234567";
    private const string FreshUrl = "https://multimedia.nt.qq.com.cn/synthetic-current-image";
    private const string SavedUrl = "https://gchat.qpic.cn/synthetic-saved-image";
    private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-10-28T00:00:00Z");

    [Fact]
    public async Task ExactMessageRefreshReplacesAHistoricalLocalPathWithoutOpeningThatPath()
    {
        var source = Source("D:/synthetic/old-cache.png"); var image = source.Elements[1]; var calls = 0;
        var url = await Resolve(source, image, (expected, native, position, token) =>
        {
            calls++;
            Assert.Same(source, expected); Assert.Equal(Native, native); Assert.Equal(1, position);
            Assert.Same(image, expected.Elements[position]); Assert.False(token.IsCancellationRequested);
            return Task.FromResult(new Uri(FreshUrl));
        });
        Assert.Equal(FreshUrl, url.AbsoluteUri); Assert.Equal(1, calls);
        Assert.Equal("D:/synthetic/old-cache.png", source.Elements[1].Attributes["url"]);
    }

    [Fact]
    public async Task LegacyGroupReceivesOnlyATemporaryVerifiedAccountContextAndOriginalRemainsUnchanged()
    {
        var source = Source("file:///D:/synthetic/old-cache.png", legacy: true); CanonicalMessage? captured = null;
        var url = await Resolve(source, source.Elements[1], (expected, _, position, _) =>
        { captured = expected; Assert.Equal(1, position); return Task.FromResult(new Uri(FreshUrl)); });
        Assert.Equal(FreshUrl, url.AbsoluteUri);
        Assert.NotNull(captured); Assert.NotSame(source, captured);
        Assert.Equal(Account, captured.Conversation!.AccountId); Assert.Equal(Group, captured.Conversation.PeerId);
        Assert.Equal(ConversationKind.Group, captured.Conversation.Kind);
        Assert.Equal(source.MessageId, captured.MessageId); Assert.Same(source.Elements[1], captured.Elements[1]);
        Assert.Null(source.Conversation);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task AForeignExistingAccountIsRejectedBeforeRefreshOrSavedUrlFallback(bool hasRefresh, bool hasNative)
    {
        var source = Source(SavedUrl, conversation: new("10002", ConversationKind.Group, Group)); var calls = 0;
        Func<CanonicalMessage, string, int, CancellationToken, Task<Uri>>? refresh = hasRefresh
            ? (_, _, _, _) => { calls++; return Task.FromResult(new Uri(FreshUrl)); } : null;
        var failure = await Assert.ThrowsAsync<AttachmentReadException>(() => LiveDesktopSession.ResolveQqMessageImageUrlAsync(
            source, source.Elements[1], hasNative ? Native : null, Account, refresh, CancellationToken.None));
        Assert.Equal("outside_scope", failure.Code); Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingNativeReferenceOrVerifiedAccountDoesNotIssueAnExactMessageRequest(bool missingNative)
    {
        var source = Source(SavedUrl); var calls = 0;
        var url = await LiveDesktopSession.ResolveQqMessageImageUrlAsync(source, source.Elements[1],
            missingNative ? null : Native, missingNative ? Account : null,
            (_, _, _, _) => { calls++; return Task.FromResult(new Uri(FreshUrl)); }, CancellationToken.None);
        Assert.Equal(SavedUrl, url.AbsoluteUri); Assert.Equal(0, calls);
    }

    [Fact]
    public async Task IdentityMismatchNeverFallsBackToEvenAValidSavedImageUrl()
    {
        var source = Source(SavedUrl);
        var failure = await Assert.ThrowsAsync<AttachmentReadException>(() => Resolve(source, source.Elements[1],
            (_, _, _, _) => Task.FromException<Uri>(new OneBotGatewayException("Synthetic identity mismatch.", OneBotGatewayFailure.IdentityMismatch))));
        Assert.Equal("source_changed", failure.Code);
        Assert.DoesNotContain(SavedUrl, failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("onebot")]
    [InlineData("http")]
    [InlineData("timeout")]
    public async Task ExpectedRefreshFailuresCanUseOnlyAnIndependentlyValidatedSavedUrl(string failureKind)
    {
        var source = Source("http://gchat.qpic.cn/synthetic-saved-image");
        Exception failure = failureKind switch
        {
            "onebot" => new OneBotGatewayException("Synthetic transport unavailable.", OneBotGatewayFailure.Transport),
            "http" => new HttpRequestException("Synthetic transport unavailable."),
            _ => new OperationCanceledException("Synthetic refresh timeout.")
        };
        var url = await Resolve(source, source.Elements[1], (_, _, _, _) => Task.FromException<Uri>(failure));
        Assert.Equal(SavedUrl, url.AbsoluteUri);
    }

    [Theory]
    [InlineData("file:///D:/synthetic/returned-cache.png")]
    [InlineData("data:image/png;base64,AA==")]
    [InlineData("https://unapproved.invalid/synthetic-image")]
    [InlineData("https://multimedia.nt.qq.com.cn.evil.invalid/synthetic-image")]
    [InlineData("https://multimedia.nt.qq.com.cn:8443/synthetic-image")]
    [InlineData("https://multimedia.nt.qq.com.cn/synthetic-image#fragment")]
    [InlineData("relative-image")]
    public async Task UnusableFreshReferencesNeverBecomeDownloadsAndMayOnlyUseASafeSavedUrl(string fresh)
    {
        var source = Source(SavedUrl);
        var uri = new Uri(fresh, UriKind.RelativeOrAbsolute);
        var url = await Resolve(source, source.Elements[1], (_, _, _, _) => Task.FromResult(uri));
        Assert.Equal(SavedUrl, url.AbsoluteUri);
    }

    [Theory]
    [InlineData("file:///D:/synthetic/retained-cache.png")]
    [InlineData("D:/synthetic/retained-cache.png")]
    [InlineData("data:image/png;base64,AA==")]
    [InlineData("https://multimedia.nt.qq.com.cn.evil.invalid/synthetic-image")]
    [InlineData("https://multimedia.nt.qq.com.cn:8443/synthetic-image")]
    [InlineData("https://multimedia.nt.qq.com.cn/synthetic-image#fragment")]
    [InlineData("https://user:password@multimedia.nt.qq.com.cn/synthetic-image")]
    [InlineData("https://other.qq.com.cn/synthetic-image")]
    public async Task AFailedRefreshCannotPromoteAnUnsafeSavedReferenceToAFileOrNetworkCapability(string saved)
    {
        var source = Source(saved);
        var error = await Assert.ThrowsAsync<AttachmentReadException>(() => Resolve(source, source.Elements[1],
            (_, _, _, _) => Task.FromException<Uri>(new HttpRequestException("Synthetic transport unavailable."))));
        Assert.Equal("qq_source_transport", error.Code);
        Assert.DoesNotContain(saved, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALocalFreshAndLocalSavedPathBothFailClosed()
    {
        var source = Source("D:/synthetic/retained-cache.png");
        await Assert.ThrowsAsync<AttachmentReadException>(() => Resolve(source, source.Elements[1],
            (_, _, _, _) => Task.FromResult(new Uri("file:///D:/synthetic/returned-cache.png"))));
    }

    [Fact]
    public async Task APreCancelledCallDoesNotRefreshOrDownloadEvenWhenSavedUrlIsValid()
    {
        var source = Source(SavedUrl); var calls = 0; using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Resolve(source, source.Elements[1],
            (_, _, _, _) => { calls++; return Task.FromResult(new Uri(FreshUrl)); }, cancellation.Token));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task CancellationAfterRefreshDoesNotFallBackToSavedUrl()
    {
        var source = Source(SavedUrl); using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Resolve(source, source.Elements[1],
            (_, _, _, _) => { cancellation.Cancel(); return Task.FromResult(new Uri(FreshUrl)); }, cancellation.Token));
    }

    [Fact]
    public async Task UnexpectedResolverFailureIsNotDisguisedAsASavedImageFallback()
    {
        var source = Source(SavedUrl);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Resolve(source, source.Elements[1],
            (_, _, _, _) => Task.FromException<Uri>(new InvalidOperationException("Synthetic programming failure."))));
    }

    [Fact]
    public async Task ImagePositionAndObjectIdentityMustBelongToTheExactCanonicalSource()
    {
        var source = Source(SavedUrl); var calls = 0;
        var copied = new MessageElement(1, MessageElementKind.Image, "[图片]", source.Elements[1].Attributes);
        foreach (var wrong in new[] { copied, source.Elements[0], new MessageElement(0, MessageElementKind.Image, "[图片]") })
            await Assert.ThrowsAsync<AttachmentReadException>(() => Resolve(source, wrong,
                (_, _, _, _) => { calls++; return Task.FromResult(new Uri(FreshUrl)); }));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task PreviewUsesTheExactCanonicalSourceWhenResolvingAHistoricalImage()
    {
        var source = Source("D:/synthetic/old-cache.png"); var callbacks = 0;
        using var transport = new ImageHandler();
        using var previews = new QqImagePreviewService((scope, id) =>
        {
            Assert.Equal(source.MessageId, id); Assert.True(scope.Contains(source.GroupId, source.ServerTimestampUtc));
            Assert.Equal(source.ServerTimestampUtc, scope.StartUtcInclusive);
            Assert.Equal(source.ServerTimestampUtc.AddTicks(1), scope.EndUtcExclusive);
            return source;
        }, (canonical, element, token) =>
        {
            callbacks++; Assert.Same(source, canonical); Assert.Same(source.Elements[1], element);
            return Resolve(canonical, element, (expected, native, position, _) =>
            { Assert.Same(source, expected); Assert.Equal(Native, native); Assert.Equal(1, position); return Task.FromResult(new Uri(FreshUrl)); }, token);
        }, testTransport: transport, testEncoder: (_, _) => Task.FromResult(new QqImagePreview([255, 216, 255], QqImagePreviewState.Ready, "synthetic")));
        var generation = previews.BeginPage(source.GroupId); previews.RegisterPage(source.GroupId, generation, [source]);
        var preview = await previews.ReadAsync(source.GroupId, source.MessageId, 1);
        Assert.Equal(QqImagePreviewState.Ready, preview.State); Assert.Equal(1, callbacks);
        Assert.Equal(FreshUrl, Assert.Single(transport.Requests).AbsoluteUri);
        Assert.Equal("D:/synthetic/old-cache.png", source.Elements[1].Attributes["url"]);
    }

    private static Task<Uri> Resolve(CanonicalMessage source, MessageElement element,
        Func<CanonicalMessage, string, int, CancellationToken, Task<Uri>> refresh, CancellationToken token = default) =>
        LiveDesktopSession.ResolveQqMessageImageUrlAsync(source, element, Native, Account, refresh, token);

    private static CanonicalMessage Source(string saved, bool legacy = false, ConversationRef? conversation = null)
    {
        conversation ??= legacy ? null : new(Account, ConversationKind.Group, Group);
        return new(MessageIdentity.CreateStableNative(Group, "napcat:" + Native), Group, "合成图片会话", "synthetic-sender", "合成发送人",
            At, At, At, [new(0, MessageElementKind.Text, "合成前置文字"),
                new(1, MessageElementKind.Image, "[图片]", new Dictionary<string, string> { ["file"] = "synthetic.png", ["url"] = saved })], conversation);
    }

    private sealed class ImageHandler : HttpMessageHandler
    {
        internal List<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
        }
    }
}
