using System.Net;
using System.Net.Http;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.OneBotGateway;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Tests.Services;

public sealed class QqImagePreviewServiceTests
{
    private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-10-27T00:00:00Z");
    private const string Conversation = "synthetic-preview-conversation";

    [Fact]
    public async Task OnlyAlreadyDisplayedCurrentConversationMessagesCanBeReadWithoutAiAuthorization()
    {
        var message = Message("one");
        var other = Message("other", "another-synthetic-conversation");
        var scopes = new ActiveQueryScopeManager();
        var proposal = scopes.Propose(new(["ai-reference-other"], At, At.AddMinutes(1)));
        var active = scopes.Apply(proposal, scopes.Confirm(proposal));
        using var fixture = new Fixture([message, other]);
        Assert.Equal(QqImagePreviewState.OutsideView, (await fixture.Service.ReadAsync(Conversation, message.MessageId, 0)).State);
        fixture.Show(message);
        Assert.Equal(QqImagePreviewState.OutsideView, (await fixture.Service.ReadAsync(other.GroupId, other.MessageId, 0)).State);
        var result = await fixture.Service.ReadAsync(Conversation, message.MessageId, 0);
        Assert.Equal(QqImagePreviewState.Ready, result.State);
        Assert.Equal(active.Generation, scopes.GetCurrent()!.Generation);
        Assert.Same(active.Scope, scopes.GetCurrent()!.Scope);
        Assert.Equal(1, fixture.Transport.Calls);
        Assert.All(fixture.ReadScopes, scope =>
        {
            Assert.Equal(Conversation, Assert.Single(scope.GroupIds));
            Assert.Equal(At, scope.StartUtcInclusive);
            Assert.Equal(At.AddTicks(1), scope.EndUtcExclusive);
            Assert.False(scope.AllowContext);
        });
    }

    [Fact]
    public async Task OlderPagesRemainAvailableWhileSwitchingConversationOrLeavingRevokesPreviews()
    {
        var first = Message("first"); var older = Message("older"); var other = Message("other", "another-synthetic-conversation");
        using var fixture = new Fixture([first, older, other]);
        fixture.Show(first); fixture.Show(older);
        Assert.Equal(QqImagePreviewState.Ready, (await fixture.Service.ReadAsync(Conversation, first.MessageId, 0)).State);
        Assert.Equal(QqImagePreviewState.Ready, (await fixture.Service.ReadAsync(Conversation, older.MessageId, 0)).State);
        fixture.Show(other);
        Assert.Equal(QqImagePreviewState.OutsideView, (await fixture.Service.ReadAsync(Conversation, first.MessageId, 0)).State);
        Assert.Equal((0, 0), fixture.Service.CacheSize);
        fixture.Service.Clear();
        Assert.Equal(QqImagePreviewState.OutsideView, (await fixture.Service.ReadAsync(other.GroupId, other.MessageId, 0)).State);
        Assert.Equal(2, fixture.Transport.Calls);
    }

    [Fact]
    public async Task FailedPreviewIsNotFetchedAgainWithinTheRetryDelay()
    {
        var message = Message("failing");
        using var fixture = new Fixture([message], response: (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        fixture.Show(message);
        var first = await fixture.Service.ReadAsync(Conversation, message.MessageId, 0);
        var calls = fixture.Transport.Calls;
        Assert.Equal(QqImagePreviewState.Unavailable, first.State);
        // Window activation re-requests visible previews; the remembered failure answers without a request.
        var again = await fixture.Service.ReadAsync(Conversation, message.MessageId, 0);
        Assert.Equal(QqImagePreviewState.Unavailable, again.State);
        Assert.Equal(first.Notice, again.Notice);
        Assert.Equal(calls, fixture.Transport.Calls);
    }

    [Fact]
    public async Task PausingDropsCachedAndInflightPreviewsButKeepsAlreadyDisplayedOlderPages()
    {
        var entered = NewSignal(); var calls = 0;
        var first = Message("pause-first"); var older = Message("pause-older");
        using var fixture = new Fixture([first, older], response: async (_, token) =>
        {
            if (Interlocked.Increment(ref calls) == 2)
            { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, token); }
            return Ok([1, 2, 3]);
        });
        fixture.Show(first); fixture.Show(older);
        Assert.Equal(QqImagePreviewState.Ready, (await fixture.Service.ReadAsync(Conversation, first.MessageId, 0)).State);
        var pendingOlder = fixture.Service.ReadAsync(Conversation, older.MessageId, 0);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Service.Pause();
        Assert.Equal((0, 0), fixture.Service.CacheSize);
        Assert.Equal(QqImagePreviewState.OutsideView, (await pendingOlder).State);
        // No new page read is required for retained old rows after foreground restoration.
        Assert.Equal(QqImagePreviewState.Ready, (await fixture.Service.ReadAsync(Conversation, older.MessageId, 0)).State);
        Assert.Equal(QqImagePreviewState.Ready, (await fixture.Service.ReadAsync(Conversation, first.MessageId, 0)).State);
        Assert.Equal(4, fixture.Transport.Calls);
        fixture.Service.Clear();
        Assert.Equal(QqImagePreviewState.OutsideView, (await fixture.Service.ReadAsync(Conversation, older.MessageId, 0)).State);
    }

    [Fact]
    public async Task RealWindowsDecoderReturnsBoundedJpegAndDoesNotChangeTheOriginal()
    {
        var raw = CreatePng(2400, 1200);
        var original = raw.ToArray();
        var message = Message("real-decoder");
        using var fixture = new Fixture([message], response: (_, _) => Task.FromResult(Ok(raw)), realDecoder: true);
        fixture.Show(message);
        var result = await fixture.Service.ReadAsync(Conversation, message.MessageId, 0);
        Assert.Equal(QqImagePreviewState.Ready, result.State);
        Assert.InRange(result.JpegBytes.Length, 1, QqImagePreviewService.MaximumPreviewBytes);
        Assert.Equal(0xff, result.JpegBytes[0]); Assert.Equal(0xd8, result.JpegBytes[1]);
        using var input = new MemoryStream(result.JpegBytes);
        var frame = BitmapDecoder.Create(input, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        Assert.Equal(1024, frame.PixelWidth); Assert.Equal(512, frame.PixelHeight);
        Assert.Equal(original, raw);
        Assert.Contains("预览已缩小", result.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NativeReferenceIsRefreshedBeforePreviewAndReturnedLocalPathIsNeverUsed()
    {
        const string reference = "0123456789abcdef0123456789abcdef.jpg";
        var element = new MessageElement(0, MessageElementKind.Image, "[图片]", new Dictionary<string, string>
        { ["file"] = reference, ["url"] = "https://gchat.qpic.cn/expired-synthetic" });
        var calls = 0;
        var uri = await LiveDesktopSession.ResolveQqImagePreviewUrlAsync(element, (file, token) =>
        { calls++; Assert.Equal(reference, file); return Task.FromResult(new Uri("https://gchat.qpic.cn/refreshed-synthetic")); }, CancellationToken.None);
        Assert.Equal(1, calls);
        Assert.Equal("https://gchat.qpic.cn/refreshed-synthetic", uri.AbsoluteUri);
        var pathElement = new MessageElement(0, MessageElementKind.Image, "[图片]", new Dictionary<string, string>
        { ["file"] = "C:/private-synthetic-image.png", ["url"] = "https://gchat.qpic.cn/synthetic-fallback" });
        await LiveDesktopSession.ResolveQqImagePreviewUrlAsync(pathElement, (_, _) =>
            throw new InvalidOperationException("A local path must never be sent as a native image reference."), CancellationToken.None);
    }

    [Theory]
    [InlineData("file:///D:/private-synthetic-image.png")]
    [InlineData("https://unapproved.invalid/synthetic-image")]
    [InlineData("https://gchat.qpic.cn:8443/synthetic-image")]
    [InlineData("https://gchat.qpic.cn/synthetic-image#fragment")]
    public async Task UnusableNativeRefreshFallsBackOnlyToTheValidatedSourceWebUrl(string refreshed)
    {
        var element = ResolutionElement("https://gchat.qpic.cn/retained-synthetic");
        var uri = await LiveDesktopSession.ResolveQqImagePreviewUrlAsync(element,
            (_, _) => Task.FromResult(new Uri(refreshed)), CancellationToken.None);
        Assert.Equal("https://gchat.qpic.cn/retained-synthetic", uri.AbsoluteUri);
    }

    [Fact]
    public async Task NativeLookupFailureDoesNotDiscardAnExistingValidatedImageAddress()
    {
        var uri = await LiveDesktopSession.ResolveQqImagePreviewUrlAsync(ResolutionElement("http://gchat.qpic.cn/retained-synthetic"),
            (_, _) => Task.FromException<Uri>(new OneBotGatewayException("Synthetic image lookup unavailable.")), CancellationToken.None);
        Assert.Equal("https://gchat.qpic.cn/retained-synthetic", uri.AbsoluteUri);
    }

    [Fact]
    public async Task NativeTransportFailureCanUseTheValidatedExistingImageAddress()
    {
        var uri = await LiveDesktopSession.ResolveQqImagePreviewUrlAsync(ResolutionElement("https://gchat.qpic.cn/retained-synthetic"),
            (_, _) => Task.FromException<Uri>(new HttpRequestException("Synthetic transport failure.")), CancellationToken.None);
        Assert.Equal("https://gchat.qpic.cn/retained-synthetic", uri.AbsoluteUri);
    }

    [Fact]
    public async Task ARefreshedValidatedAddressCanReplaceUnusableSourceMetadata()
    {
        var uri = await LiveDesktopSession.ResolveQqImagePreviewUrlAsync(ResolutionElement("file:///D:/private-synthetic-source.png"),
            (_, _) => Task.FromResult(new Uri("https://gchat.qpic.cn/refreshed-synthetic")), CancellationToken.None);
        Assert.Equal("https://gchat.qpic.cn/refreshed-synthetic", uri.AbsoluteUri);
    }

    [Theory]
    [InlineData("file:///D:/private-synthetic-source.png")]
    [InlineData("https://qq.com.evil.invalid/synthetic-image")]
    [InlineData("https://gchat.qpic.cn:8443/synthetic-image")]
    [InlineData("https://gchat.qpic.cn/synthetic-image#fragment")]
    public async Task AFailedNativeLookupNeverAuthorizesAnUnsafeFallback(string source)
    {
        var failure = await Assert.ThrowsAsync<AttachmentReadException>(() => LiveDesktopSession.ResolveQqImagePreviewUrlAsync(
            ResolutionElement(source), (_, _) => Task.FromException<Uri>(new OneBotGatewayException("Synthetic image lookup unavailable.")),
            CancellationToken.None));
        Assert.DoesNotContain(source, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancellationIsNotConvertedIntoAFallbackImageDownload()
    {
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LiveDesktopSession.ResolveQqImagePreviewUrlAsync(
            ResolutionElement("https://gchat.qpic.cn/retained-synthetic"), (_, _) =>
            {
                cancellation.Cancel();
                return Task.FromResult(new Uri("https://gchat.qpic.cn/refreshed-synthetic"));
            }, cancellation.Token));
    }

    [Fact]
    public async Task AlreadyCancelledResolutionDoesNotInvokeNativeLookup()
    {
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        var called = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LiveDesktopSession.ResolveQqImagePreviewUrlAsync(
            ResolutionElement("https://gchat.qpic.cn/retained-synthetic"), (_, _) =>
            { called = true; return Task.FromResult(new Uri("https://gchat.qpic.cn/refreshed-synthetic")); }, cancellation.Token));
        Assert.False(called);
    }

    [Fact]
    public async Task NativeLookupOwnTimeoutCanUseFallbackWhenCallerHasNotCancelled()
    {
        var uri = await LiveDesktopSession.ResolveQqImagePreviewUrlAsync(ResolutionElement("https://gchat.qpic.cn/retained-synthetic"),
            (_, _) => Task.FromException<Uri>(new OperationCanceledException()), CancellationToken.None);
        Assert.Equal("https://gchat.qpic.cn/retained-synthetic", uri.AbsoluteUri);
    }

    private static MessageElement ResolutionElement(string sourceUrl) => new(0, MessageElementKind.Image, "[图片]",
        new Dictionary<string, string>
        { ["file"] = "0123456789abcdef0123456789abcdef.jpg", ["url"] = sourceUrl });

    [Theory]
    [InlineData("http://127.0.0.1/image")]
    [InlineData("https://qq.com.evil.invalid/image")]
    [InlineData("https://gchat.qpic.cn:8443/image")]
    [InlineData("file:///C:/private-synthetic.png")]
    [InlineData("https://gchat.qpic.cn/image#fragment")]
    public async Task InvalidDownloadAddressIsRejectedWithoutNetworkOrUrlDisclosure(string url)
    {
        var message = Message("invalid-url", url: url);
        using var fixture = new Fixture([message]); fixture.Show(message);
        var result = await fixture.Service.ReadAsync(Conversation, message.MessageId, 0);
        Assert.Equal(QqImagePreviewState.Unavailable, result.State);
        Assert.Empty(result.JpegBytes); Assert.DoesNotContain(url, result.Notice, StringComparison.Ordinal);
        Assert.Equal(0, fixture.Transport.Calls);
    }

    [Fact]
    public async Task RedirectsAreNotFollowedAndLegacyQqHttpLinkIsUpgradedToHttps()
    {
        var message = Message("redirect", url: "http://gchat.qpic.cn/synthetic");
        using var fixture = new Fixture([message], response: (request, _) =>
        {
            Assert.Equal("https", request.RequestUri!.Scheme);
            Assert.Null(request.Headers.Authorization); Assert.False(request.Headers.Contains("Cookie"));
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new("https://unapproved.invalid/synthetic");
            return Task.FromResult(response);
        });
        fixture.Show(message);
        Assert.Equal(QqImagePreviewState.Unavailable, (await fixture.Service.ReadAsync(Conversation, message.MessageId, 0)).State);
        Assert.Equal(1, fixture.Transport.Calls);
    }

    [Fact]
    public async Task WrongElementAndForgedArchiveMessageCannotReachTheDownloader()
    {
        var message = Message("text", kind: MessageElementKind.Text);
        using var fixture = new Fixture([message]); fixture.Show(message);
        Assert.Equal(QqImagePreviewState.OutsideView, (await fixture.Service.ReadAsync(Conversation, message.MessageId, 0)).State);
        Assert.Equal(QqImagePreviewState.OutsideView, (await fixture.Service.ReadAsync(Conversation, message.MessageId, 1)).State);
        fixture.ArchiveResult = Message("different-id");
        Assert.Equal(QqImagePreviewState.OutsideView, (await fixture.Service.ReadAsync(Conversation, message.MessageId, 0)).State);
        Assert.Equal(0, fixture.Transport.Calls);
    }

    [Fact]
    public async Task DeclaredAndStreamingDownloadLimitsStopBeforeDecode()
    {
        var message = Message("huge", declaredSize: QqImagePreviewService.MaximumDownloadBytes + 1);
        using (var fixture = new Fixture([message]))
        {
            fixture.Show(message);
            Assert.Equal(QqImagePreviewState.Unavailable, (await fixture.Service.ReadAsync(Conversation, message.MessageId, 0)).State);
            Assert.Equal(0, fixture.Transport.Calls);
        }
        var unknown = new GeneratedStream(QqImagePreviewService.MaximumDownloadBytes + 65536L);
        var streamed = Message("huge-stream");
        using var streamedFixture = new Fixture([streamed], response: (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StreamContent(unknown) }));
        streamedFixture.Show(streamed);
        var result = await streamedFixture.Service.ReadAsync(Conversation, streamed.MessageId, 0);
        Assert.Equal(QqImagePreviewState.Unavailable, result.State);
        Assert.InRange(unknown.Returned, QqImagePreviewService.MaximumDownloadBytes + 1L, QqImagePreviewService.MaximumDownloadBytes + 32768L);
        Assert.Equal(0, streamedFixture.Encodes);
    }

    [Fact]
    public async Task ConcurrentRequestsAreDeduplicatedAndOneCancelledWaiterDoesNotCancelAnother()
    {
        var entered = NewSignal(); var release = NewSignal();
        var message = Message("shared");
        using var fixture = new Fixture([message], response: async (_, token) =>
        { entered.TrySetResult(); await release.Task.WaitAsync(token); return Ok([1, 2, 3]); });
        fixture.Show(message);
        using var cancellation = new CancellationTokenSource();
        var first = fixture.Service.ReadAsync(Conversation, message.MessageId, 0, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = fixture.Service.ReadAsync(Conversation, message.MessageId, 0);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        release.TrySetResult();
        Assert.Equal(QqImagePreviewState.Ready, (await second).State);
        Assert.Equal(1, fixture.Transport.Calls);
    }

    [Fact]
    public async Task BusyArchiveDoesNotBlockTheCallingUiThread()
    {
        var entered = NewSignal();
        var returned = new TaskCompletionSource<Task<QqImagePreview>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var message = Message("busy-archive");
        var readerThread = 0;
        using var fixture = new Fixture([message], beforeRead: () =>
        {
            readerThread = Environment.CurrentManagedThreadId;
            entered.TrySetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)), "The test must release the simulated archive transaction.");
        });
        fixture.Show(message);
        var caller = new Thread(() =>
        {
            try { returned.TrySetResult(fixture.Service.ReadAsync(Conversation, message.MessageId, 0)); }
            catch (Exception exception) { returned.TrySetException(exception); }
        });
        caller.SetApartmentState(ApartmentState.STA);
        caller.Start();
        Task<QqImagePreview> read;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            read = await returned.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotEqual(caller.ManagedThreadId, readerThread);
            Assert.False(read.IsCompleted);
        }
        finally { release.Set(); caller.Join(TimeSpan.FromSeconds(5)); }
        Assert.Equal(QqImagePreviewState.Ready, (await read).State);
    }

    [Fact]
    public async Task LastCancelledWaiterStopsThePendingDownloadAndLeavesNoCache()
    {
        var entered = NewSignal(); var cancelled = NewSignal();
        var message = Message("cancelled");
        using var fixture = new Fixture([message], response: async (_, token) =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
            return Ok([1]);
        });
        fixture.Show(message);
        using var cancellation = new CancellationTokenSource();
        var task = fixture.Service.ReadAsync(Conversation, message.MessageId, 0, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((0, 0), fixture.Service.CacheSize);
    }

    [Fact]
    public async Task OldReadFinishingCannotClearNewPagePermissionOrItsPendingRequest()
    {
        var firstEntered = NewSignal(); var secondEntered = NewSignal(); var firstRelease = NewSignal(); var secondRelease = NewSignal();
        var call = 0;
        var message = Message("generation");
        using var fixture = new Fixture([message], response: async (_, _) =>
        {
            var number = Interlocked.Increment(ref call);
            if (number == 1) { firstEntered.TrySetResult(); await firstRelease.Task; }
            else { secondEntered.TrySetResult(); await secondRelease.Task; }
            return Ok([1, 2, 3]);
        });
        fixture.Show(message);
        var old = fixture.Service.ReadAsync(Conversation, message.MessageId, 0);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Service.Clear(); fixture.Show(message);
        var current = fixture.Service.ReadAsync(Conversation, message.MessageId, 0);
        await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        firstRelease.TrySetResult();
        Assert.Equal(QqImagePreviewState.OutsideView, (await old).State);
        var another = fixture.Service.ReadAsync(Conversation, message.MessageId, 0);
        secondRelease.TrySetResult();
        Assert.Equal(QqImagePreviewState.Ready, (await current).State);
        Assert.Equal(QqImagePreviewState.Ready, (await another).State);
        Assert.Equal(2, fixture.Transport.Calls);
    }

    [Fact]
    public async Task DownloaderConcurrencyIsAtMostTwo()
    {
        var twoEntered = NewSignal(); var release = NewSignal(); var active = 0; var maximum = 0;
        var messages = Enumerable.Range(0, 3).Select(index => Message("parallel-" + index)).ToArray();
        using var fixture = new Fixture(messages, response: async (_, token) =>
        {
            var now = Interlocked.Increment(ref active);
            int old;
            do { old = Volatile.Read(ref maximum); } while (now > old && Interlocked.CompareExchange(ref maximum, now, old) != old);
            if (now == 2) twoEntered.TrySetResult();
            try { await release.Task.WaitAsync(token); return Ok([1, 2, 3]); }
            finally { Interlocked.Decrement(ref active); }
        });
        fixture.Show(messages);
        var tasks = messages.Select(message => fixture.Service.ReadAsync(Conversation, message.MessageId, 0)).ToArray();
        await twoEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, fixture.Transport.Calls);
        release.TrySetResult();
        Assert.All(await Task.WhenAll(tasks), result => Assert.Equal(QqImagePreviewState.Ready, result.State));
        Assert.Equal(2, maximum); Assert.Equal(3, fixture.Transport.Calls);
    }

    [Fact]
    public async Task CachedCopiesAreIndependentAndLruRemainsBounded()
    {
        var messages = Enumerable.Range(0, 6).Select(index => Message("cache-" + index)).ToArray();
        using var fixture = new Fixture(messages, encodedBytes: QqImagePreviewService.MaximumPreviewBytes);
        fixture.Show(messages);
        var first = await fixture.Service.ReadAsync(Conversation, messages[0].MessageId, 0);
        first.JpegBytes[0] = 0;
        Assert.Equal(0xff, (await fixture.Service.ReadAsync(Conversation, messages[0].MessageId, 0)).JpegBytes[0]);
        Assert.Equal(1, fixture.Transport.Calls);
        foreach (var message in messages.Skip(1)) await fixture.Service.ReadAsync(Conversation, message.MessageId, 0);
        Assert.InRange(fixture.Service.CacheSize.Bytes, 1, QqImagePreviewService.MaximumCachedBytes);
        Assert.InRange(fixture.Service.CacheSize.Entries, 1, QqImagePreviewService.MaximumCacheEntries);
        await fixture.Service.ReadAsync(Conversation, messages[0].MessageId, 0);
        Assert.Equal(7, fixture.Transport.Calls);
    }

    [Fact]
    public async Task LoadedPageRegistryAndLateOldPageAreBoundedAndDoNotReopenClearedView()
    {
        var messages = Enumerable.Range(0, QqImagePreviewService.MaximumLoadedMessages + 1).Select(index => Message("loaded-" + index)).ToArray();
        using var fixture = new Fixture(messages);
        fixture.Show(messages);
        Assert.Equal(QqImagePreviewState.OutsideView, (await fixture.Service.ReadAsync(Conversation, messages[0].MessageId, 0)).State);
        Assert.Equal(QqImagePreviewState.Ready, (await fixture.Service.ReadAsync(Conversation, messages[^1].MessageId, 0)).State);
        var generation = fixture.Service.BeginPage(Conversation);
        fixture.Service.Clear();
        fixture.Service.RegisterPage(Conversation, generation, [messages[0]]);
        Assert.Equal(QqImagePreviewState.OutsideView, (await fixture.Service.ReadAsync(Conversation, messages[0].MessageId, 0)).State);
        Assert.Equal(1, fixture.Transport.Calls);
    }

    [Fact]
    public async Task TextPagesDoNotEvictAlreadyLoadedImageMessages()
    {
        var image = Message("earlier-image");
        var textMessages = Enumerable.Range(0, QqImagePreviewService.MaximumLoadedMessages + 1)
            .Select(index => Message("text-" + index, kind: MessageElementKind.Text)).ToArray();
        using var fixture = new Fixture([image, ..textMessages]);
        fixture.Show(image);
        fixture.Show(textMessages);

        var text = await fixture.Service.ReadAsync(Conversation, textMessages[^1].MessageId, 0);
        var preview = await fixture.Service.ReadAsync(Conversation, image.MessageId, 0);

        Assert.Equal(QqImagePreviewState.OutsideView, text.State);
        Assert.Equal(QqImagePreviewState.Ready, preview.State);
        Assert.Equal(1, fixture.Transport.Calls);
    }

    [Fact]
    public async Task CorruptImageIsUnavailableWithSafeFixedNoticeAndNoDiskOrAiSideEffect()
    {
        var message = Message("corrupt");
        using var fixture = new Fixture([message], realDecoder: true); fixture.Show(message);
        var result = await fixture.Service.ReadAsync(Conversation, message.MessageId, 0);
        Assert.Equal(QqImagePreviewState.Unavailable, result.State);
        Assert.Empty(result.JpegBytes); Assert.Equal((0, 0), fixture.Service.CacheSize);
        Assert.DoesNotContain("gchat.qpic.cn", result.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServerRejectedFreshUrlUsesTheSameNativeImageFallbackAndTheRealDecoder()
    {
        const string file = "0123456789abcdef0123456789abcdef.jpg";
        var message = Message("expired-native-url", file: file); var png = CreatePng(64, 32);
        var calls = 0;
        using var fixture = new Fixture([message], response: (request, _) =>
        {
            if (++calls == 1) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new ByteArrayContent([]) });
            Assert.Equal("gchat.qpic.cn", request.RequestUri!.IdnHost);
            Assert.Equal("/gchatpic_new/0/0-0-0123456789ABCDEF0123456789ABCDEF/0", request.RequestUri.AbsolutePath);
            return Task.FromResult(Ok(png));
        }, realDecoder: true);
        fixture.Show(message);
        var result = await fixture.Service.ReadAsync(Conversation, message.MessageId, 0);
        Assert.Equal(QqImagePreviewState.Ready, result.State); Assert.Equal(2, fixture.Transport.Calls);
        Assert.InRange(result.JpegBytes.Length, 1, QqImagePreviewService.MaximumPreviewBytes);
        Assert.Equal(0xff, result.JpegBytes[0]); Assert.Equal(0xd8, result.JpegBytes[1]);
    }

    [Fact]
    public async Task ChangedArchiveImageAfterRejectionCannotAuthorizeTheFallback()
    {
        var message = Message("changed-file", file: "0123456789abcdef0123456789abcdef.jpg");
        Fixture? current = null;
        using var fixture = current = new Fixture([message], response: (_, _) =>
        {
            current!.ArchiveResult = Message("changed-file", file: "fedcba9876543210fedcba9876543210.jpg");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new ByteArrayContent([]) });
        });
        fixture.Show(message);
        var result = await fixture.Service.ReadAsync(Conversation, message.MessageId, 0);
        Assert.Equal(QqImagePreviewState.Unavailable, result.State); Assert.Equal(1, fixture.Transport.Calls);
        Assert.Equal(0, fixture.Encodes); Assert.Equal((0, 0), fixture.Service.CacheSize);
    }

    [Fact]
    public async Task NativeFallbackRetainsThePreviewDownloadSizeLimit()
    {
        var message = Message("fallback-size", file: "0123456789abcdef0123456789abcdef.jpg"); var calls = 0;
        using var fixture = new Fixture([message], response: (_, _) =>
        {
            if (++calls == 1) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new ByteArrayContent([]) });
            var result = Ok([1]); result.Content.Headers.ContentLength = QqImagePreviewService.MaximumDownloadBytes + 1;
            return Task.FromResult(result);
        });
        fixture.Show(message);
        var preview = await fixture.Service.ReadAsync(Conversation, message.MessageId, 0);
        Assert.Equal(QqImagePreviewState.Unavailable, preview.State); Assert.Equal(2, fixture.Transport.Calls);
        Assert.Equal(0, fixture.Encodes); Assert.Equal((0, 0), fixture.Service.CacheSize);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static CanonicalMessage Message(string id, string conversation = Conversation, string url = "https://gchat.qpic.cn/synthetic-preview",
        MessageElementKind kind = MessageElementKind.Image, int? declaredSize = null, string? file = null)
    {
        var attributes = new Dictionary<string, string> { ["url"] = url };
        if (file is not null) attributes["file"] = file;
        if (declaredSize is { } size) attributes["size"] = size.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new(MessageIdentity.CreateStableNative(conversation, id), conversation, "合成会话", "synthetic-sender", "合成成员",
            At, At, At, [new(0, kind, kind == MessageElementKind.Image ? "[图片]" : "合成文字", attributes)]);
    }
    private static HttpResponseMessage Ok(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private sealed class Fixture : IDisposable
    {
        internal QqImagePreviewService Service { get; }
        internal Handler Transport { get; }
        internal CanonicalMessage? ArchiveResult;
        internal List<QueryScope> ReadScopes { get; } = [];
        internal int Encodes;
        internal Fixture(IReadOnlyList<CanonicalMessage> messages,
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? response = null,
            bool realDecoder = false, int encodedBytes = 3, Action? beforeRead = null)
        {
            var store = messages.ToDictionary(message => message.MessageId, StringComparer.Ordinal);
            Transport = new(response ?? ((_, _) => Task.FromResult(Ok([1, 2, 3]))));
            Service = new((scope, id) =>
            { beforeRead?.Invoke(); lock (ReadScopes) ReadScopes.Add(scope); return ArchiveResult ?? store.GetValueOrDefault(id); },
                (element, token) => LiveDesktopSession.ResolveQqImagePreviewUrlAsync(element, null, token), testTransport: Transport,
                testEncoder: realDecoder ? null : (_, _) =>
                {
                    Interlocked.Increment(ref Encodes);
                    var bytes = new byte[encodedBytes]; bytes[0] = 0xff;
                    return Task.FromResult(new QqImagePreview(bytes, QqImagePreviewState.Ready, "合成编码器"));
                });
        }
        internal void Show(params CanonicalMessage[] messages)
        { var conversation = messages[0].GroupId; Service.RegisterPage(conversation, Service.BeginPage(conversation), messages); }
        public void Dispose() => Service.Dispose();
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) : HttpMessageHandler
    {
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        { Interlocked.Increment(ref _calls); return response(request, token); }
    }
    private sealed class GeneratedStream(long bytes) : Stream
    {
        internal long Returned;
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        { var length = (int)Math.Min(count, bytes - Returned); buffer.AsSpan(offset, length).Fill(1); Returned += length; return length; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); var length = (int)Math.Min(buffer.Length, bytes - Returned); buffer.Span[..length].Fill(1); Returned += length; return ValueTask.FromResult(length); }
        public override void Flush() => throw new NotSupportedException(); public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException(); public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
    private static byte[] CreatePng(int width, int height)
    {
        byte[]? bytes = null; Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var pixels = new byte[width * height * 4];
                for (var i = 0; i < pixels.Length; i += 4) { pixels[i + 2] = 150; pixels[i + 3] = 255; }
                var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = new MemoryStream(); encoder.Save(output); bytes = output.ToArray();
            }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        if (failure is not null) throw failure;
        return bytes!;
    }
}
