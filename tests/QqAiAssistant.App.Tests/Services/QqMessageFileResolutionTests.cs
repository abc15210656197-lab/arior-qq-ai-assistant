using System.Net.Http;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.OneBotGateway;

namespace QqAiAssistant.App.Tests.Services;

public sealed class QqMessageFileResolutionTests
{
    private const string Native = "-48132";
    private const string FileId = "synthetic-stable-file-uuid";
    private static readonly Uri SafeUrl = new("https://gzc-download.ftn.qq.com/synthetic-file");
    private static readonly DateTimeOffset At = new(2026, 8, 20, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ExactMessageRefreshPrecedesTheBoundedGroupFileEndpoint()
    {
        var calls = new List<string>(); var source = Source();
        var result = await Resolve(source,
            refresh: (expected, native, position, _) =>
            {
                Assert.Same(source, expected); Assert.Equal(Native, native); Assert.Equal(1, position);
                calls.Add("get_msg"); return Task.FromResult(new OneBotMessageFileReference(FileId, null));
            },
            group: (group, file, _) =>
            {
                Assert.Equal("20002", group); Assert.Equal(FileId, file);
                calls.Add("group_file_url"); return Task.FromResult(SafeUrl);
            });

        Assert.Equal(SafeUrl, result);
        Assert.Equal(new[] { "get_msg", "group_file_url" }, calls);
    }

    [Fact]
    public async Task SafeFreshMessageUrlSkipsTheAdditionalFileEndpoint()
    {
        var groupCalls = 0;
        var result = await Resolve(Source(), refresh: (_, _, _, _) => Task.FromResult(new OneBotMessageFileReference(FileId, SafeUrl)),
            group: (_, _, _) => { groupCalls++; throw new InvalidOperationException("must not request twice"); });

        Assert.Equal(SafeUrl, result);
        Assert.Equal(0, groupCalls);
    }

    [Fact]
    public async Task RefreshTransportFailureMayStillUseTheRetainedFileIdEndpoint()
    {
        var calls = new List<string>();
        var result = await Resolve(Source(), refresh: (_, _, _, _) =>
            { calls.Add("refresh"); throw new OneBotGatewayException("synthetic transport", OneBotGatewayFailure.Transport); },
            group: (_, file, _) => { Assert.Equal(FileId, file); calls.Add("group"); return Task.FromResult(SafeUrl); });

        Assert.Equal(SafeUrl, result);
        Assert.Equal(new[] { "refresh", "group" }, calls);
    }

    [Theory]
    [InlineData("file:///D:/synthetic-private/file.pdf")]
    [InlineData("https://unrelated.example/synthetic-file")]
    [InlineData("https://user:secret@gzc-download.ftn.qq.com/file")]
    public async Task UnsafeFreshUrlFallsBackOnlyToTheVerifiedFileIdEndpoint(string freshUrl)
    {
        var groupCalls = 0;
        var result = await Resolve(Source(), refresh: (_, _, _, _) => Task.FromResult(new OneBotMessageFileReference(FileId, new(freshUrl))),
            group: (_, file, _) => { Assert.Equal(FileId, file); groupCalls++; return Task.FromResult(SafeUrl); });

        Assert.Equal(SafeUrl, result);
        Assert.Equal(1, groupCalls);
    }

    [Fact]
    public async Task PrivateSourceUsesOnlyThePrivateFileEndpoint()
    {
        var privateCalls = 0;
        var result = await Resolve(Source(isPrivate: true),
            refresh: (_, _, _, _) => Task.FromResult(new OneBotMessageFileReference(FileId, null)),
            group: (_, _, _) => throw new InvalidOperationException("wrong endpoint"),
            privateUrl: (file, hash, _) => { Assert.Equal(FileId, file); Assert.Null(hash); privateCalls++; return Task.FromResult(SafeUrl); });

        Assert.Equal(SafeUrl, result);
        Assert.Equal(1, privateCalls);
    }

    [Fact]
    public async Task SnowLumaPrivateFileHashFromTheExactRefreshReachesThePrivateEndpoint()
    {
        // SnowLuma builds a private-file URL only from the hash; it is never invented or taken from elsewhere.
        string? sentHash = null;
        var result = await Resolve(Source(isPrivate: true),
            refresh: (_, _, _, _) => Task.FromResult(new OneBotMessageFileReference(FileId, null, "0a1b2c3d4e5f")),
            group: (_, _, _) => throw new InvalidOperationException("wrong endpoint"),
            privateUrl: (file, hash, _) => { Assert.Equal(FileId, file); sentHash = hash; return Task.FromResult(SafeUrl); });

        Assert.Equal(SafeUrl, result);
        Assert.Equal("0a1b2c3d4e5f", sentHash);
    }

    [Fact]
    public async Task LegacyGroupGetsTemporaryVerifiedContextWithoutChangingTheArchiveMessage()
    {
        var source = Source(legacy: true);
        var result = await Resolve(source, refresh: (expected, _, _, _) =>
        {
            Assert.NotSame(source, expected); Assert.NotNull(expected.Conversation);
            Assert.Equal("10001", expected.Conversation.AccountId);
            Assert.Equal(ConversationKind.Group, expected.Conversation.Kind);
            Assert.Equal(source.GroupId, expected.Conversation.ScopeKey);
            Assert.Equal(source.MessageId, expected.MessageId);
            Assert.Equal(source.Elements, expected.Elements);
            return Task.FromResult(new OneBotMessageFileReference(FileId, SafeUrl));
        });

        Assert.Equal(SafeUrl, result);
        Assert.Null(source.Conversation);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("10002")]
    public async Task MissingOrForeignVerifiedAccountIsRejectedBeforeAnySourceCall(string? account)
    {
        var calls = 0;
        var failure = await Assert.ThrowsAsync<AttachmentReadException>(() => Resolve(Source(),
            refresh: (_, _, _, _) => { calls++; throw new InvalidOperationException(); },
            group: (_, _, _) => { calls++; throw new InvalidOperationException(); }, account: account));

        Assert.Equal("outside_scope", failure.Code);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task MessageIdentityMismatchNeverUsesFileEndpointOrSavedUrl()
    {
        var calls = 0;
        var failure = await Assert.ThrowsAsync<AttachmentReadException>(() => Resolve(Source(savedUrl: SafeUrl.AbsoluteUri),
            refresh: (_, _, _, _) => throw new OneBotGatewayException("synthetic mismatch", OneBotGatewayFailure.IdentityMismatch),
            group: (_, _, _) => { calls++; return Task.FromResult(SafeUrl); }));

        Assert.Equal("source_changed", failure.Code);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task ChangedFreshFileIdNeverUsesEndpointOrSavedUrl()
    {
        var calls = 0;
        var failure = await Assert.ThrowsAsync<AttachmentReadException>(() => Resolve(Source(savedUrl: SafeUrl.AbsoluteUri),
            refresh: (_, _, _, _) => Task.FromResult(new OneBotMessageFileReference("different-file-uuid", SafeUrl)),
            group: (_, _, _) => { calls++; return Task.FromResult(SafeUrl); }));

        Assert.Equal("source_changed", failure.Code);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task FileEndpointIdentityMismatchNeverFallsBackToSavedUrl()
    {
        var failure = await Assert.ThrowsAsync<AttachmentReadException>(() => Resolve(Source(savedUrl: SafeUrl.AbsoluteUri),
            group: (_, _, _) => throw new OneBotGatewayException("synthetic mismatch", OneBotGatewayFailure.IdentityMismatch), native: null));

        Assert.Equal("source_changed", failure.Code);
    }

    [Fact]
    public async Task CallerCancellationPropagatesBeforeAndAfterRefreshWithoutFallback()
    {
        using var before = new CancellationTokenSource(); before.Cancel(); var calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Resolve(Source(),
            refresh: (_, _, _, _) => { calls++; return Task.FromResult(new OneBotMessageFileReference(FileId, SafeUrl)); }, token: before.Token));
        Assert.Equal(0, calls);
        using var during = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Resolve(Source(savedUrl: SafeUrl.AbsoluteUri),
            refresh: (_, _, _, _) => { during.Cancel(); return Task.FromResult(new OneBotMessageFileReference(FileId, SafeUrl)); },
            group: (_, _, _) => { calls++; return Task.FromResult(SafeUrl); }, token: during.Token));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task FailedFileEndpointMayUseAnIndependentlyValidatedSavedQqUrl()
    {
        var result = await Resolve(Source(savedUrl: "http://gzc-download.ftn.qq.com/synthetic-saved"),
            group: (_, _, _) => throw new OneBotGatewayException("synthetic refusal", OneBotGatewayFailure.ApiRejected), native: null);

        Assert.Equal("https://gzc-download.ftn.qq.com/synthetic-saved", result.AbsoluteUri);
    }

    [Theory]
    [InlineData("D:/synthetic-private/file.pdf")]
    [InlineData("https://unrelated.example/synthetic-file")]
    [InlineData("https://user:secret@gzc-download.ftn.qq.com/file")]
    public async Task FailedFileEndpointCannotUseAnUnsafeSavedCapability(string saved)
    {
        var failure = await Assert.ThrowsAsync<AttachmentReadException>(() => Resolve(Source(savedUrl: saved),
            group: (_, _, _) => throw new HttpRequestException("synthetic transport"), native: null));

        Assert.Equal("qq_source_transport", failure.Code);
        Assert.DoesNotContain(saved, failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoRetainedNativeReferenceDoesNotInventAGetMessageRequest()
    {
        var refreshCalls = 0;
        var result = await Resolve(Source(),
            refresh: (_, _, _, _) => { refreshCalls++; throw new InvalidOperationException(); }, native: null);

        Assert.Equal(SafeUrl, result);
        Assert.Equal(0, refreshCalls);
    }

    [Fact]
    public async Task AnElementFromAnotherMessageCannotAuthorizeResolution()
    {
        var source = Source(); var other = Source();
        var failure = await Assert.ThrowsAsync<AttachmentReadException>(() => LiveDesktopSession.ResolveQqMessageFileUrlAsync(
            source, other.Elements[1], Native, "10001", null, (_, _, _) => Task.FromResult(SafeUrl), null, default));

        Assert.Equal("qq_source_invalid_reference", failure.Code);
    }

    private static Task<Uri> Resolve(CanonicalMessage source,
        Func<CanonicalMessage, string, int, CancellationToken, Task<OneBotMessageFileReference>>? refresh = null,
        Func<string, string, CancellationToken, Task<Uri>>? group = null,
        Func<string, string?, CancellationToken, Task<Uri>>? privateUrl = null,
        string? native = Native, string? account = "10001", CancellationToken token = default) =>
        LiveDesktopSession.ResolveQqMessageFileUrlAsync(source, source.Elements[1], native, account, refresh,
            group ?? ((_, _, _) => Task.FromResult(SafeUrl)), privateUrl, token);

    private static CanonicalMessage Source(bool isPrivate = false, bool legacy = false, string? savedUrl = null)
    {
        var conversation = new ConversationRef("10001", isPrivate ? ConversationKind.Private : ConversationKind.Group,
            isPrivate ? "30003" : "20002");
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal) { ["file_id"] = FileId, ["size"] = "1234" };
        if (savedUrl is not null) attributes["url"] = savedUrl;
        return new CanonicalMessage(MessageIdentity.CreateStableNative(conversation.ScopeKey, "napcat:" + Native),
            conversation.ScopeKey, "synthetic conversation", "30003", "synthetic sender", At, At, At,
            [new MessageElement(0, MessageElementKind.Text, "synthetic text"),
                new MessageElement(1, MessageElementKind.File, "[文件 synthetic.pdf]", attributes)], legacy ? null : conversation);
    }
}
