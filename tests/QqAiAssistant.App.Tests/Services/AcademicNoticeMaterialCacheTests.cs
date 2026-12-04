using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicNoticeMaterialCacheTests
{
    private const string ArticleUrl = "https://mp.weixin.qq.com/notice";
    private const string ImageUrl = "https://static.example.com/poster.png";
    private const string ArticleBody = "校园活动说明";
    private const string PosterText = "报告厅二楼集合";
    private static readonly DateTimeOffset Sent = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task GifIsSkippedBeforeOcrAndCurrentFileBudgetAppliesToCachedPosterText()
    {
        const string namedGif = "https://static.example.com/animated.GIF?size=large";
        const string hiddenGif = "https://static.example.com/content";
        using var network = new Fixture((uri, _) =>
        {
            if (uri.AbsoluteUri == ArticleUrl)
                return Page(ArticleBody + $"<img src='{namedGif}'><img src='{hiddenGif}'><img src='{ImageUrl}'>");
            if (uri.AbsoluteUri == ImageUrl) return Image();
            var gif = new ByteArrayContent("GIF89a"u8.ToArray());
            gif.Headers.ContentType = new("image/gif");
            return new(HttpStatusCode.OK) { Content = gif };
        });
        using var http = new HttpClient(network);
        var options = new AttachmentAiReadingOptions();
        var calls = 0;
        var reader = new AcademicNoticeMaterialReader(new PublicWebService(http), (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult<string?>(new string('字', 512));
        }, readAttachmentOptions: () => options);
        var notice = Notice("notice", ArticleUrl);

        var initial = (await reader.ReadBatchAsync([notice], default))["notice"];
        Assert.Equal(2, initial.Count);
        Assert.Equal(ArticleBody, initial[0].Text);
        Assert.Equal(512, initial[1].Text.Length);
        Assert.Equal(1, calls);
        Assert.DoesNotContain(network.Calls, uri => uri.AbsoluteUri == namedGif);

        options = new(FileTokenLimit: 12);
        var limited = (await reader.ReadBatchAsync([notice], default))["notice"];
        Assert.Equal(ArticleBody, limited[0].Text);
        Assert.InRange(limited[1].Text.Length, 1, 511);
        Assert.Equal(1, calls);

        options = new(ReadGif: true);
        var optedIn = (await reader.ReadBatchAsync([notice], default))["notice"];
        Assert.Equal(4, optedIn.Count);
        Assert.Contains(network.Calls, uri => uri.AbsoluteUri == namedGif);
    }

    [Fact]
    public async Task CacheHitsRecheckTheRuleAndBindToTheCurrentAuthorizedMessage()
    {
        using var network = new Fixture((uri, _) => uri.AbsoluteUri == ImageUrl ? Image() :
            Page(ArticleBody + $"<img src='{ImageUrl}#caption'>"));
        using var http = new HttpClient(network);
        var ocrCalls = 0;
        var reader = new AcademicNoticeMaterialReader(new PublicWebService(http), (_, _) =>
        {
            Interlocked.Increment(ref ocrCalls);
            return Task.FromResult<string?>(PosterText);
        });

        var original = Notice("original", ArticleUrl + "#first");
        var warm = await reader.ReadBatchAsync([original], default);
        Assert.Equal(new[] { ArticleBody, PosterText }, warm["original"].Select(material => material.Text));
        var carrier = Notice("reply-target", "https://MP.WEIXIN.QQ.COM:443/notice#second") with
        {
            Source = new("reply-target", "group", "校园通知", Sent.AddMinutes(-1)),
            IsExplicitReplyContext = true,
            LinkedMaterialAnchorId = "reply"
        };
        var reply = Notice("reply", null) with { Context = [carrier] };
        var cached = await reader.ReadBatchAsync([reply], default);
        Assert.Equal(new[] { ArticleBody, PosterText }, cached["reply"].Select(material => material.Text));
        Assert.All(cached["reply"], material =>
        {
            Assert.Equal(carrier.Source, material.Source);
            Assert.Equal(reply.Source.MessageId, material.LinkedMaterialAnchorId);
        });

        Assert.Empty(await reader.ReadBatchAsync([reply with { ReadsWebLinks = false }], default));
        Assert.Empty(await reader.ReadBatchAsync([reply with
        {
            Context = [carrier with { Source = carrier.Source with { GroupId = "other-group" } }]
        }], default));
        Assert.Empty(await reader.ReadBatchAsync([reply with
        {
            Context = [carrier with { LinkedMaterialAnchorId = "other-reply" }]
        }], default));
        Assert.Equal(new[] { ArticleUrl, ImageUrl }, network.Calls.Select(uri => uri.AbsoluteUri));
        Assert.Equal(1, ocrCalls);
    }

    [Theory]
    [InlineData("http")]
    [InlineData("timeout")]
    [InlineData("verification")]
    [InlineData("verification-variant")]
    [InlineData("verification-only")]
    [InlineData("empty")]
    public async Task FailedOrBlockedPagesAreFetchedAgain(string failure)
    {
        var articleCalls = 0;
        using var network = new Fixture((_, _) => Interlocked.Increment(ref articleCalls) == 1
            ? failure switch
            {
                "http" => new(HttpStatusCode.Forbidden),
                "timeout" => throw new OperationCanceledException(),
                "verification" => Page("当前环境异常，完成验证后即可继续访问。"),
                "verification-variant" => Page($"当前环境异常，请验证后重试。<img src='{ImageUrl}'>"),
                "verification-only" => Page("完成验证后即可继续访问。"),
                _ => Page("")
            }
            : Page(ArticleBody));
        using var http = new HttpClient(network);
        var reader = new AcademicNoticeMaterialReader(new PublicWebService(http),
            (_, _) => throw new InvalidOperationException("A blocked page should not start OCR."));
        var notice = Notice("notice", ArticleUrl);

        var failed = await reader.ReadBatchAsync([notice], default);
        Assert.True(Assert.Single(failed["notice"]).LinkedMaterialUnread);
        if (failure.StartsWith("verification", StringComparison.Ordinal))
            Assert.Contains("微信要求验证", Assert.Single(failed["notice"]).Text, StringComparison.Ordinal);

        var recovered = await reader.ReadBatchAsync([notice], default);
        var material = Assert.Single(recovered["notice"]);
        Assert.False(material.LinkedMaterialUnread);
        Assert.Equal(ArticleBody, material.Text);
        Assert.Equal(new[] { ArticleUrl, ArticleUrl }, network.Calls.Select(uri => uri.AbsoluteUri));
    }

    [Theory]
    [InlineData("http", true)]
    [InlineData("blank", true)]
    [InlineData("timeout", true)]
    [InlineData("blank", false)]
    public async Task FailedImagesAreRetriedAndOnlySuccessfulArticleContentIsCached(string failure, bool hasBody)
    {
        var imageCalls = 0;
        using var network = new Fixture((uri, _) =>
        {
            if (uri.AbsoluteUri != ImageUrl) return Page((hasBody ? ArticleBody : "") + $"<img src='{ImageUrl}'>");
            return Interlocked.Increment(ref imageCalls) == 1 && failure == "http"
                ? new(HttpStatusCode.Forbidden) : Image();
        });
        using var http = new HttpClient(network);
        var reader = new AcademicNoticeMaterialReader(new PublicWebService(http), (_, _) =>
        {
            if (Volatile.Read(ref imageCalls) > 1) return Task.FromResult<string?>(PosterText);
            return failure == "timeout" ? throw new OperationCanceledException() : Task.FromResult<string?>("  ");
        });
        var notice = Notice("notice", ArticleUrl);

        var failed = await reader.ReadBatchAsync([notice], default);
        if (hasBody) Assert.False(failed["notice"][0].LinkedMaterialUnread);
        Assert.True(failed["notice"][^1].LinkedMaterialUnread);
        var recovered = await reader.ReadBatchAsync([notice], default);
        Assert.All(recovered["notice"], material => Assert.False(material.LinkedMaterialUnread));
        Assert.Equal(PosterText, recovered["notice"][^1].Text);
        await reader.ReadBatchAsync([notice], default);
        string[] expectedCalls = hasBody ? [ArticleUrl, ImageUrl, ImageUrl] : [ArticleUrl, ImageUrl, ArticleUrl, ImageUrl];
        Assert.Equal(expectedCalls, network.Calls.Select(uri => uri.AbsoluteUri));
    }

    [Fact]
    public async Task PosterOnlyPagesAndSharedImageTextKeepTheCurrentPageTitleUntilExpiry()
    {
        using var network = new Fixture((uri, _) => uri.AbsoluteUri == ImageUrl ? Image() :
            Page($"<img src='{ImageUrl}'>", uri.AbsolutePath == "/first" ? "安排一" : "安排二"));
        using var http = new HttpClient(network);
        var clock = new TestClock();
        var reader = new AcademicNoticeMaterialReader(new PublicWebService(http),
            (_, _) => Task.FromResult<string?>(PosterText), clock);
        var first = Notice("first", "https://example.com/first");
        var second = Notice("second", "https://example.com/second");

        var firstRead = await reader.ReadBatchAsync([first], default);
        Assert.Equal("安排一", Assert.Single(firstRead["first"]).LinkedMaterial?.Title);
        clock.Now = Sent.AddMinutes(4);
        var warm = await reader.ReadBatchAsync([first, second], default);
        Assert.Equal("安排二", Assert.Single(warm["second"]).LinkedMaterial?.Title);
        Assert.Equal(new[] { first.LinkedUrls[0], ImageUrl, second.LinkedUrls[0] },
            network.Calls.Select(uri => uri.AbsoluteUri));

        clock.Now = Sent.AddMinutes(5);
        await reader.ReadBatchAsync([first], default);
        Assert.Equal(new[] { first.LinkedUrls[0], ImageUrl, second.LinkedUrls[0], first.LinkedUrls[0], ImageUrl },
            network.Calls.Select(uri => uri.AbsoluteUri));
    }

    [Fact]
    public async Task TheArticleCacheEvictsItsOldestEntryAtCapacity()
    {
        using var network = new Fixture((_, _) => Page(ArticleBody));
        using var http = new HttpClient(network);
        var clock = new TestClock();
        var reader = new AcademicNoticeMaterialReader(new PublicWebService(http), (_, _) => Task.FromResult<string?>(null), clock);
        var first = Notice("first", ArticleUrl);
        await reader.ReadBatchAsync([first], default);
        clock.Now = Sent.AddSeconds(1);
        var remaining = Enumerable.Range(1, 128).Select(number => Notice($"new-{number}",
            $"https://example.com/notice/{number}")).ToArray();
        await reader.ReadBatchAsync(remaining, default);

        await reader.ReadBatchAsync([remaining[^1]], default);
        await reader.ReadBatchAsync([first], default);
        Assert.Equal(130, network.Calls.Count);
        Assert.Equal(ArticleUrl, network.Calls.Last().AbsoluteUri);
    }

    [Fact]
    public async Task AQueuedImageStartsItsOwnDeadlineOnlyAfterGettingASlot()
    {
        var body = string.Concat(Enumerable.Range(1, 5).Select(index => $"<img src='{ImageUrl}?n={index}'>"));
        using var network = new Fixture((uri, _) => uri.AbsoluteUri == ArticleUrl ? Page(body) : Image());
        using var http = new HttpClient(network);
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new TestClock();
        var firstFourInOcr = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ocrCalls = 0;
        var reader = new AcademicNoticeMaterialReader(new PublicWebService(http), async (_, token) =>
        {
            var started = Interlocked.Increment(ref ocrCalls);
            if (started == 4) firstFourInOcr.SetResult();
            if (started <= 4) await Task.Delay(Timeout.InfiniteTimeSpan, token);
            token.ThrowIfCancellationRequested();
            return PosterText;
        }, clock);
        var read = reader.ReadBatchAsync([Notice("notice", ArticleUrl)], request.Token);
        await firstFourInOcr.Task.WaitAsync(request.Token);
        var running = clock.Timers.ToArray();
        Assert.Equal(4, running.Length);
        Assert.All(running, timer => Assert.Equal(TimeSpan.FromSeconds(22), timer.DueTime));
        Assert.Equal(5, network.Calls.Count);
        foreach (var timer in running) timer.Expire();

        var material = (await read)["notice"];
        Assert.Equal(5, ocrCalls);
        Assert.Equal(5, clock.Timers.Count);
        Assert.All(material.Take(4), image => Assert.True(image.LinkedMaterialUnread));
        Assert.False(material[^1].LinkedMaterialUnread);
        Assert.Equal(PosterText, material[^1].Text);
        Assert.Equal(ImageUrl + "?n=5", material[^1].LinkedMaterial?.Url);
    }

    private static AcademicNotice Notice(string id, string? link) =>
        new(new(id, "group", "校园通知", Sent), "请查看通知。") { LinkedUrls = link is null ? [] : [link] };

    private static HttpResponseMessage Page(string body, string title = "官方详情") =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent($"<head><title>{title}</title></head><div id='js_content'>{body}</div>",
                Encoding.UTF8, "text/html")
        };

    private static HttpResponseMessage Image()
    {
        var content = new ByteArrayContent([7, 1, 8]);
        content.Headers.ContentType = new("image/png");
        return new(HttpStatusCode.OK) { Content = content };
    }

    private sealed class Fixture(Func<Uri, CancellationToken, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal ConcurrentQueue<Uri> Calls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Calls.Enqueue(uri);
            return Task.FromResult(respond(uri, cancellationToken));
        }
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = Sent;
        public ConcurrentQueue<TestTimer> Timers { get; } = new();
        public override DateTimeOffset GetUtcNow() => Now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new TestTimer(callback, state, dueTime);
            Timers.Enqueue(timer);
            return timer;
        }
    }

    private sealed class TestTimer(TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
    {
        private TimerCallback? _callback = callback;
        public TimeSpan DueTime { get; } = dueTime;
        public void Expire() => Interlocked.Exchange(ref _callback, null)?.Invoke(state);
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() => Interlocked.Exchange(ref _callback, null);
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
