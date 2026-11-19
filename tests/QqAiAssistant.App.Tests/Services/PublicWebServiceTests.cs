using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class PublicWebServiceTests
{
    [Fact]
    public async Task ReadsFinalPublicPageAndKeepsOnlyReadableContent()
    {
        var handler = new WebFixture
        {
            Respond = (request, _) => request.RequestUri!.AbsolutePath == "/start"
                ? Redirect("/public#section")
                : Reply("""
                    <!doctype html><html><head><title>公开通知 &amp; 安排</title></head>
                    <body><nav>旧站导航</nav><main><h1>报名开放</h1><p>请于 11 月 22 日 24:00 前提交&nbsp;材料。</p>
                    <script>alert("不该进入正文");</script>
                    <p>详细要求：一份承诺书 &amp; 正式名单。</p></main><footer>页脚</footer></body></html>
                    """, "text/html")
        };
        using var client = new HttpClient(handler);
        var result = await new PublicWebService(client).ReadAsync("https://example.com/start#intro", CancellationToken.None);

        Assert.Equal("公开通知 & 安排", result.Title);
        Assert.Equal("https://example.com/public", result.Url);
        Assert.Contains("请于 11 月 22 日 24:00 前提交 材料。", result.Text);
        Assert.Contains("详细要求：一份承诺书 & 正式名单。", result.Text);
        Assert.DoesNotContain("旧站导航", result.Text);
        Assert.DoesNotContain("不该进入正文", result.Text);
        Assert.DoesNotContain("页脚", result.Text);
        Assert.Equal(new[] { "https://example.com/start", "https://example.com/public" }, handler.Calls.Select(call => call.Url));
        Assert.All(handler.Calls, call => Assert.False(call.HasCookieOrReferer));
    }

    [Fact]
    public async Task DeniesRedirectToPrivateDestinationBeforeSecondRequest()
    {
        var handler = new WebFixture { Respond = (_, _) => Redirect("http://169.254.169.254/latest/metadata") };
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<PublicWebException>(() =>
            new PublicWebService(client).ReadAsync("https://example.com/initial", CancellationToken.None));
        Assert.Equal("web_invalid_url", error.Code);
        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task NoticeReaderUsesThePublicDesktopArticleFormatAndRejectsVerificationScreens()
    {
        var markup = "<html><script>" + new string(' ', 2 * 1024 * 1024) + "</script>" +
            "<h1 id='activity-name'>公开活动</h1><div id='js_content'>活动说明<img data-src='https://mmbiz.qpic.cn/poster.png'></div></html>";
        var handler = new WebFixture
        {
            Respond = (request, _) =>
            {
                Assert.Contains("Chrome/", request.Headers.UserAgent.ToString());
                Assert.Contains(request.Headers.AcceptLanguage, language => language.Value == "zh-CN");
                return Reply(request.RequestUri!.AbsolutePath == "/blocked"
                    ? "<p>环境异常</p><p>当前环境异常，完成验证后即可继续访问。</p><button>去验证</button>"
                    : markup, "text/html");
            }
        };
        using var client = new HttpClient(handler);
        var service = new PublicWebService(client);
        var page = await service.ReadNoticeArticleAsync("https://mp.weixin.qq.com/article", CancellationToken.None);
        Assert.Equal("公开活动", page.Title);
        Assert.Equal("活动说明", page.Text);
        Assert.Single(page.ImageUrls);
        var blocked = await Assert.ThrowsAsync<PublicWebException>(() =>
            service.ReadNoticeArticleAsync("https://mp.weixin.qq.com/blocked", CancellationToken.None));
        Assert.Equal("web_verification_required", blocked.Code);
        Assert.All(handler.Calls, call => Assert.False(call.HasCookieOrReferer));
    }

    [Theory]
    [InlineData("file:///C:/Users/user/example.txt")]
    [InlineData("https://login:password@example.com/")]
    [InlineData("http://localhost/")]
    [InlineData("http://127.0.0.1/")]
    [InlineData("http://2130706433/")]
    [InlineData("http://[::ffff:7f00:1]/")]
    [InlineData("http://[fe80::1%25ethernet]/")]
    [InlineData("http://198.18.2.3/")]
    [InlineData("https://printer.internal/")]
    [InlineData("https://example.com:8443/")]
    public void InvalidOrLocalUrlsFailBeforeNetwork(string url) =>
        Assert.False(PublicWebService.TryNormalizeUrl(url, out _));

    [Theory]
    [InlineData("9.9.9.9", true)]
    [InlineData("10.12.0.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("172.31.1.5", false)]
    [InlineData("192.168.2.3", false)]
    [InlineData("198.19.1.2", false)]
    [InlineData("203.0.113.7", false)]
    [InlineData("2400:3200::1", true)]
    [InlineData("64:ff9b::7f00:1", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("2002:7f00:1::1", false)]
    [InlineData("ff02::1", false)]
    public void DnsAddressSelectionRejectsReservedRanges(string address, bool accepted) =>
        Assert.Equal(accepted, PublicWebService.IsPublicAddress(IPAddress.Parse(address)));

    [Fact]
    public void SecureDnsFallbackBindsRepliesToRequestedHostnameAndRecordType()
    {
        var synthetic = Encoding.UTF8.GetBytes("""
            {"Status":0,"Question":[{"name":"example.com.","type":1}],"Answer":[
              {"name":"example.com.","type":5,"data":"cname.example.net."},
              {"name":"cname.example.net.","type":1,"data":"9.9.9.9"},
              {"name":"cname.example.net.","type":1,"data":"10.0.0.1"}
            ]}
            """);
        var result = PublicWebService.ReadDnsAnswer(synthetic, "example.com", 1);
        Assert.Equal(new[] { IPAddress.Parse("9.9.9.9"), IPAddress.Parse("10.0.0.1") }, result);
        Assert.Contains(result, answer => !PublicWebService.IsPublicAddress(answer));
        Assert.Empty(PublicWebService.ReadDnsAnswer(synthetic, "another.example.com", 1));
        Assert.Empty(PublicWebService.ReadDnsAnswer(synthetic, "example.com", 28));
    }

    [Fact]
    public async Task SearchSendsOnlyAuthorizedQueryAndReturnsDeduplicatedPublicLinks()
    {
        const string providerResults = """
          Title: 第一条结果
          URL: https://example.com/result
          Published: N/A
          Author: N/A
          Highlights:
          第一条摘要。

          Title: 重复结果
          URL: https://example.com/result#anchor
          第二条摘要。

          Title: 内部地址
          URL: http://127.0.0.1/
          不返回。

          Title: 另一个结果
          URL: https://example.net/other
          公开结果摘要。
          """;
        var response = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            result = new { content = new[] { new { type = "text", text = providerResults } } }
        });
        var handler = new WebFixture { Respond = (_, _) => Reply($"event: message\ndata: {response}\n\n", "text/event-stream") };
        using var client = new HttpClient(handler);
        var results = await new PublicWebService(client).SearchAsync(" 南京公开报名 ", CancellationToken.None);

        var call = Assert.Single(handler.Calls);
        Assert.Equal("https://mcp.exa.ai/mcp", call.Url);
        Assert.Equal(HttpMethod.Post, call.Method);
        using var json = JsonDocument.Parse(call.Body!);
        var payload = json.RootElement.GetProperty("params");
        Assert.Equal("web_search_exa", payload.GetProperty("name").GetString());
        Assert.Equal("南京公开报名", payload.GetProperty("arguments").GetProperty("query").GetString());
        Assert.Equal(new[] { "https://example.com/result", "https://example.net/other" }, results.Select(item => item.Url));
        Assert.Equal("第一条结果", results[0].Title);
        Assert.Contains("第一条摘要。", results[0].Text);
    }

    [Fact]
    public async Task RejectsBinaryAndOversizedResponses()
    {
        var handler = new WebFixture
        {
            Respond = (request, _) => request.RequestUri!.AbsolutePath == "/binary"
                ? Reply("fake bytes", "application/octet-stream")
                : new HttpResponseMessage(HttpStatusCode.OK)
                  {
                      Content = new StreamContent(new MemoryStream(new byte[2 * 1024 * 1024 + 1]))
                  }
        };
        using var client = new HttpClient(handler);
        var service = new PublicWebService(client);
        Assert.Equal("web_unsupported_content", (await Assert.ThrowsAsync<PublicWebException>(() =>
            service.ReadAsync("https://example.com/binary", CancellationToken.None))).Code);
        Assert.Equal("web_response_too_large", (await Assert.ThrowsAsync<PublicWebException>(() =>
            service.ReadAsync("https://example.com/large", CancellationToken.None))).Code);
    }

    [Fact]
    public async Task ReportsSearchFailureAndPreservesCallerCancellation()
    {
        var handler = new WebFixture
        {
            Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        };
        using var client = new HttpClient(handler);
        var service = new PublicWebService(client);
        Assert.Equal("web_rate_limited", (await Assert.ThrowsAsync<PublicWebException>(() =>
            service.SearchAsync("public results", CancellationToken.None))).Code);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.SearchAsync("public results", new CancellationToken(canceled: true)));
    }

    [Fact]
    public void SearchDistinguishesEmptyProviderResultsFromAMalformedReply()
    {
        Assert.Empty(PublicWebText.ReadSearchResults("""{"id":1,"result":{"content":[]}}""", 5));
        Assert.Equal("web_search_unavailable", Assert.Throws<PublicWebException>(() =>
            PublicWebText.ReadSearchResults("data: []", 5)).Code);
        Assert.Equal("web_search_unavailable", Assert.Throws<PublicWebException>(() =>
            PublicWebText.ReadSearchResults("""{"id":2,"result":{"content":[]}}""", 5)).Code);
    }

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Redirect);
        response.Headers.Location = new(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    private static HttpResponseMessage Reply(string text, string mediaType) =>
        new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, mediaType) };

    private sealed record RecordedRequest(string Url, HttpMethod Method, string? Body, bool HasCookieOrReferer);

    private sealed class WebFixture : HttpMessageHandler
    {
        public required Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> Respond { get; init; }
        public List<RecordedRequest> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Calls.Add(new(request.RequestUri!.AbsoluteUri, request.Method, body,
                request.Headers.Contains("Cookie") || request.Headers.Referrer is not null));
            return Respond(request, cancellationToken);
        }
    }
}
