using System.Net;
using System.Text;
using System.Text.Json;
using QqAiAssistant.OneBotGateway;

namespace QqAiAssistant.OneBotGateway.Tests;

public sealed class LoopbackOneBotClientTests
{
    [Fact]
    public async Task LoginAndGroupListUseTypedReadRoutesAndHeaderAuthentication()
    {
        var handler = new QueueHandler(
            Ok("""{"user_id":10001000,"nickname":"本地样例"}"""),
            Ok("""[{"group_id":"123456","group_name":"课程群","member_count":40,"max_member_count":200}]"""));
        using var client = Client(handler);

        var login = await client.GetLoginInfoAsync();
        var groups = await client.GetGroupsAsync();

        Assert.Equal("10001000", login.UserId);
        Assert.Equal("123456", Assert.Single(groups).GroupId);
        Assert.Equal(new[] { "/get_login_info", "/get_group_list" }, handler.Requests.Select(request => request.Path));
        Assert.All(handler.Requests, request =>
        {
            Assert.Equal("Bearer local-test-token", request.Authorization);
            Assert.Equal("POST", request.Method);
            Assert.DoesNotContain("local-test-token", request.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("local-test-token", request.Path, StringComparison.Ordinal);
        });
        Assert.DoesNotContain(typeof(IReadOnlyOneBotClient).GetMethods(), method =>
            method.Name.Contains("Send", StringComparison.Ordinal) || method.Name.Contains("Invoke", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HistoryRequestsExplicitReverseDirectionAndChoosesOldestMessageId()
    {
        var older = OneBotMessageNormalizerTests.GroupMessage.Replace("-123456", "-123455", StringComparison.Ordinal)
            .Replace("1787209200", "1787209100", StringComparison.Ordinal);
        var handler = new QueueHandler(Ok("{\"messages\":[" + OneBotMessageNormalizerTests.GroupMessage + "," + older + "]}"));
        using var client = Client(handler);

        var page = await client.GetGroupHistoryPageAsync("123456", "课程群", "old-cursor", 50);

        Assert.Equal(2, page.Messages.Count);
        Assert.Equal("-123455", page.OlderCursor);
        using var parameters = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
        Assert.Equal("old-cursor", parameters.RootElement.GetProperty("message_seq").GetString());
        Assert.True(parameters.RootElement.GetProperty("reverse_order").GetBoolean());
        Assert.True(parameters.RootElement.GetProperty("disable_get_url").GetBoolean());
        Assert.False(parameters.RootElement.GetProperty("parse_mult_msg").GetBoolean());
    }

    [Fact]
    public async Task HistoryRejectsMessagesFromAnotherGroup()
    {
        var message = OneBotMessageNormalizerTests.GroupMessage.Replace("\"group_id\":123456", "\"group_id\":654321", StringComparison.Ordinal);
        using var client = Client(new QueueHandler(Ok("{\"messages\":[" + message + "]}")));
        await Assert.ThrowsAsync<OneBotGatewayException>(() => client.GetGroupHistoryPageAsync("123456", "课程群"));
    }

    [Fact]
    public async Task RepeatedHistoryPageStopsAndDeduplicatesRatherThanLooping()
    {
        var page = "{\"messages\":[" + OneBotMessageNormalizerTests.GroupMessage + "]}";
        var handler = new QueueHandler(Ok(page), Ok(page));
        using var client = Client(handler);

        var history = await client.ReadGroupHistoryAsync("123456", "课程群",
            DateTimeOffset.FromUnixTimeSeconds(1787209000), DateTimeOffset.FromUnixTimeSeconds(1787209300));

        Assert.Equal(2, history.PagesRead);
        Assert.Single(history.Messages);
        Assert.False(history.ReachedRequestedStart);
        Assert.Contains("未前进", history.StopReason, StringComparison.Ordinal);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task HistoryEnforcesPageCapAndHalfOpenEnd()
    {
        var options = Options(maximumHistoryPages: 1);
        var page = "{\"messages\":[" + OneBotMessageNormalizerTests.GroupMessage + "]}";
        using var client = new LoopbackOneBotClient(options, new QueueHandler(Ok(page)));

        var history = await client.ReadGroupHistoryAsync("123456", "课程群",
            DateTimeOffset.FromUnixTimeSeconds(1787209000), DateTimeOffset.FromUnixTimeSeconds(1787209200));

        Assert.True(history.PageLimitReached);
        Assert.Equal(1, history.PagesRead);
        Assert.Empty(history.Messages);
    }

    [Fact]
    public async Task ParsesNapCatAndOneBotForwardShapesWithoutInventingGroupIdentity()
    {
        var napcatNode = """
            {"messages":[{"time":1787209200,"sender":{"user_id":10001000,"nickname":"样例同学"},
             "message":[{"type":"text","data":{"text":"转发原文"}}]}]}
            """;
        var oneBotNode = """
            {"message":[{"type":"node","data":{"user_id":"10001000","nickname":"样例同学",
             "content":[{"type":"reply","data":{"id":"123"}}]}}]}
            """;
        var handler = new QueueHandler(Ok(napcatNode), Ok(oneBotNode));
        using var client = Client(handler);

        var a = Assert.Single(await client.GetForwardMessagesAsync("forward-test"));
        var b = Assert.Single(await client.GetForwardMessagesAsync("forward-test"));

        Assert.Equal("转发原文", Assert.Single(a.Elements).Text);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1787209200), a.ServerTimestampUtc);
        Assert.Null(b.ServerTimestampUtc);
        Assert.False(Assert.Single(b.Elements).Attributes.ContainsKey("message_id"));
    }

    [Fact]
    public async Task ReadsGroupFileMetadataAndReturnsUrlWithoutDownloading()
    {
        var handler = new QueueHandler(
            Ok("""{"files":[{"file_id":"uuid_1","file_name":"课件.pdf","file_size":2048,"busid":102}],"folders":[{"folder_id":"folder_1","folder_name":"课件"}]}"""),
            Ok("""{"url":"https://example.com/temporary-download"}"""));
        using var client = Client(handler);

        var files = await client.GetGroupRootFilesAsync("123456");
        var url = await client.GetGroupFileUrlAsync("123456", "uuid_1");

        Assert.Equal("课件.pdf", Assert.Single(files.Files).Name);
        Assert.Equal(2048, Assert.Single(files.Files).Size);
        Assert.Equal("课件", Assert.Single(files.Folders).Name);
        Assert.Equal("https", url.Scheme);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(new[] { "/get_group_root_files", "/get_group_file_url" }, handler.Requests.Select(request => request.Path));
    }

    [Fact]
    public async Task RefreshesNativeImageReferenceWithoutDownloadingOrReadingReturnedLocalPath()
    {
        var handler = new QueueHandler(Ok("""{"url":"https://gchat.qpic.cn/synthetic-image","file":"C:/private-do-not-read"}"""));
        using var client = Client(handler);
        var url = await client.GetImageUrlAsync("0123456789abcdef0123456789abcdef.jpg");
        Assert.Equal("https://gchat.qpic.cn/synthetic-image", url.AbsoluteUri);
        Assert.Equal("/get_image", Assert.Single(handler.Requests).Path);
    }

    [Theory]
    [InlineData("../0123456789abcdef0123456789abcdef.png")]
    [InlineData("C:/0123456789abcdef0123456789abcdef.png")]
    [InlineData("https://qpic.cn/image.jpg")]
    [InlineData("0123456789abcdef0123456789abcdef.exe")]
    [InlineData("0123456789abcdef0123456789abcdef.png?x")]
    public async Task ImageRefreshRejectsPathsUrlsAndUnknownReferencesBeforeSending(string fileReference)
    {
        var handler = new QueueHandler(); using var client = Client(handler);
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetImageUrlAsync(fileReference));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task FailedResponseCannotExposeTheTokenOrServerWording()
    {
        using var client = Client(new QueueHandler(JsonResponse("""
            {"status":"failed","retcode":100,"data":null,"wording":"local-test-token","message":"private-content"}
            """)));

        var error = await Assert.ThrowsAsync<OneBotGatewayException>(() => client.GetLoginInfoAsync());

        Assert.Equal(100, error.ReturnCode);
        Assert.DoesNotContain("local-test-token", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("private-content", error.ToString(), StringComparison.Ordinal);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task RedirectIsRejectedWithoutReadingItsTarget()
    {
        var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
        redirect.Headers.Location = new Uri("https://example.com/token-stealing-target");
        var handler = new QueueHandler(redirect);
        using var client = Client(handler);

        var error = await Assert.ThrowsAsync<OneBotGatewayException>(() => client.GetLoginInfoAsync());

        Assert.Equal(302, error.ReturnCode);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RejectsOversizedAndMalformedResponses()
    {
        using var huge = new LoopbackOneBotClient(Options(maximumPayloadBytes: 1024),
            new QueueHandler(JsonResponse(new string('x', 1025))));
        using var malformed = Client(new QueueHandler(JsonResponse("not-json")));

        await Assert.ThrowsAsync<OneBotGatewayException>(() => huge.GetLoginInfoAsync());
        await Assert.ThrowsAsync<OneBotGatewayException>(() => malformed.GetLoginInfoAsync());
    }

    [Fact]
    public async Task RequestTimeoutIsBoundedAndCallerCancellationRemainsCancellation()
    {
        using var timeoutClient = new LoopbackOneBotClient(Options(requestTimeout: TimeSpan.FromMilliseconds(100)),
            new BlockingHandler());
        await Assert.ThrowsAsync<OneBotGatewayException>(() => timeoutClient.GetLoginInfoAsync());

        using var cancelledClient = new LoopbackOneBotClient(Options(), new BlockingHandler());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledClient.GetLoginInfoAsync(cancellation.Token));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(404)]
    [InlineData(503)]
    public async Task HttpRejectionIsKeptSeparateFromAnApiReturnCode(int status)
    {
        using var client = Client(new QueueHandler(new HttpResponseMessage((HttpStatusCode)status)));
        var failure = await Assert.ThrowsAsync<OneBotGatewayException>(() => client.GetLoginInfoAsync());
        Assert.Equal(OneBotGatewayFailure.HttpRejected, failure.Failure);
        Assert.Equal(status, failure.HttpStatusCode);
        Assert.Null(failure.ApiReturnCode);
    }
    [Fact]
    public async Task ApiRejectionAndInvalidJsonHaveClosedDistinctReasons()
    {
        using var client = Client(new QueueHandler(JsonResponse("""{"status":"failed","retcode":1404,"data":null,"message":"private upstream text"}"""), JsonResponse("broken private response")));
        var denied = await Assert.ThrowsAsync<OneBotGatewayException>(() => client.GetLoginInfoAsync());
        Assert.Equal(OneBotGatewayFailure.ApiRejected, denied.Failure);
        Assert.Equal(1404, denied.ApiReturnCode);
        Assert.Null(denied.HttpStatusCode);
        Assert.DoesNotContain("private", denied.Message);
        var malformed = await Assert.ThrowsAsync<OneBotGatewayException>(() => client.GetLoginInfoAsync());
        Assert.Equal(OneBotGatewayFailure.InvalidJson, malformed.Failure);
        Assert.DoesNotContain("private", malformed.Message);
    }
    [Fact]
    public async Task BudgetTimeoutHasItsOwnCodeButUserCancellationStaysCancellation()
    {
        using var client = new LoopbackOneBotClient(Options(requestTimeout: TimeSpan.FromMilliseconds(100)), new BlockingHandler());
        var failure = await Assert.ThrowsAsync<OneBotGatewayException>(() => client.GetLoginInfoAsync());
        Assert.Equal(OneBotGatewayFailure.Timeout, failure.Failure);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetLoginInfoAsync(cancelled.Token));
    }

    private static LoopbackOneBotClient Client(QueueHandler handler) => new(Options(), handler);

    internal static LoopbackOneBotOptions Options(
        int maximumPayloadBytes = 2 * 1024 * 1024, int maximumHistoryPages = 20, TimeSpan? requestTimeout = null) => new(
        new Uri("http://127.0.0.1:3000/"), new Uri("ws://127.0.0.1:3001/event"), "local-test-token",
        requestTimeout: requestTimeout, maximumPayloadBytes: maximumPayloadBytes, maximumHistoryPages: maximumHistoryPages);

    private static HttpResponseMessage Ok(string data) => JsonResponse("{\"status\":\"ok\",\"retcode\":0,\"data\":" + data + "}");
    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed record CapturedRequest(string Method, string Path, string? Authorization, string Body);

    private sealed class QueueHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);
        public List<CapturedRequest> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new CapturedRequest(request.Method.Method, request.RequestUri!.AbsolutePath,
                request.Headers.Authorization?.ToString(), await request.Content!.ReadAsStringAsync(cancellationToken)));
            return _responses.Dequeue();
        }
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Unreachable.");
        }
    }
}
