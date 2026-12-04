using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace QqAiAssistant.App.Services.LocalAi;

internal interface IPublicWebService
{
    Task<IReadOnlyList<PublicWebResult>> SearchAsync(string query, CancellationToken token);
    Task<PublicWebResult> ReadAsync(string url, CancellationToken token);
}

internal sealed record PublicWebResult(string Url, string Title, string Text);
internal sealed record PublicWebArticle(string Url, string Title, string Text, IReadOnlyList<Uri> ImageUrls);

internal sealed class PublicWebException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>Retrieves explicitly requested public pages and independent public search results.</summary>
internal sealed class PublicWebService(HttpClient? client = null) : IPublicWebService
{
    private const int PageBytes = 2 * 1024 * 1024;
    private const int WeChatNoticePageBytes = 8 * 1024 * 1024;
    private const string DesktopArticleUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/157.0.0.0 Safari/537.36";
    private const int ImageBytes = 8 * 1024 * 1024;
    private const int SearchBytes = 192 * 1024;
    private const int DnsAnswerBytes = 16 * 1024;
    private const int MaxRedirects = 4;
    private const int SearchResults = 5;
    private static readonly Uri ExaEndpoint = new("https://mcp.exa.ai/mcp");
    private static readonly HttpClient PublicDns = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        MaxResponseHeadersLength = 16
    });
    private static readonly HttpClient NetworkClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        ConnectCallback = ConnectPublicAsync,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        MaxResponseHeadersLength = 32
    });
    private readonly HttpClient _client = client ?? NetworkClient;
    internal static PublicWebService Shared { get; } = new();

    public Task<PublicWebResult> ReadAsync(string url, CancellationToken token) =>
        WithDeadlineAsync(TimeSpan.FromSeconds(25), readToken => ReadPageAsync(url, readToken), token);

    public Task<IReadOnlyList<PublicWebResult>> SearchAsync(string query, CancellationToken token) =>
        WithDeadlineAsync(TimeSpan.FromSeconds(30), searchToken => SearchExaAsync(query, searchToken), token);

    private async Task<PublicWebResult> ReadPageAsync(string url, CancellationToken token)
    {
        var page = await ReadArticleAsync(url, includeImages: false, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(page.Text))
            throw new PublicWebException("web_no_text", "这个页面没有可读取的正文，可能需要在浏览器里登录或加载。");
        return new(page.Url, page.Title, page.Text);
    }

    internal Task<PublicWebArticle> ReadNoticeArticleAsync(string url, CancellationToken token) =>
        WithDeadlineAsync(TimeSpan.FromSeconds(15), readToken => ReadArticleAsync(url, includeImages: true, readToken), token);

    private async Task<PublicWebArticle> ReadArticleAsync(string url, bool includeImages, CancellationToken token)
    {
        var (current, response) = await OpenPublicContentAsync(url,
            "text/html,application/xhtml+xml,text/plain,text/markdown,application/json;q=0.8", token,
            noticeArticle: includeImages).ConfigureAwait(false);
        using (response)
        {
            var type = response.Content.Headers.ContentType;
            var mediaType = type?.MediaType?.ToLowerInvariant();
            if (!IsTextType(mediaType))
                throw new PublicWebException("web_unsupported_content", "这个网址返回的内容无法按网页正文读取。");
            var weChat = IsWeChatArticleHost(current);
            var bytes = await ReadBoundedAsync(response.Content, includeImages && weChat ? WeChatNoticePageBytes : PageBytes, token)
                .ConfigureAwait(false);
            if (bytes.AsSpan().IndexOf((byte)0) >= 0 && !PublicWebText.IsWideEncoding(bytes, type?.CharSet))
                throw new PublicWebException("web_unsupported_content", "这个网址返回的内容无法按网页正文读取。");
            var page = PublicWebText.DecodePage(bytes, mediaType, type?.CharSet, current.IdnHost, includeImages ? current : null);
            if (weChat && IsWeChatVerificationPage(page.Title, page.Text))
                throw new PublicWebException("web_verification_required", "微信要求验证后才能读取这篇文章及图片。");
            return new(current.AbsoluteUri, page.Title, page.Text, page.ImageUrls);
        }
    }

    internal Task<(Uri Url, byte[] Bytes)> ReadNoticeImageAsync(Uri url, CancellationToken token) =>
        WithDeadlineAsync(TimeSpan.FromSeconds(10), async readToken =>
        {
            var (current, response) = await OpenPublicContentAsync(url.AbsoluteUri,
                "image/avif,image/webp,image/png,image/jpeg,image/gif", readToken).ConfigureAwait(false);
            using (response)
            {
                if (response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() is not
                    ("image/avif" or "image/webp" or "image/png" or "image/jpeg" or "image/gif" or "image/bmp"))
                    throw new PublicWebException("web_unsupported_image", "网页图片格式无法识别。");
                return (current, await ReadBoundedAsync(response.Content, ImageBytes, readToken).ConfigureAwait(false));
            }
        }, token);

    private async Task<(Uri Url, HttpResponseMessage Response)> OpenPublicContentAsync(
        string url, string accept, CancellationToken token, bool noticeArticle = false)
    {
        if (!TryNormalizeUrl(url, out var current)) throw InvalidUrl();
        for (var redirects = 0; redirects <= MaxRedirects; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            var useDesktopFormat = noticeArticle && IsWeChatArticleHost(current);
            request.Headers.UserAgent.ParseAdd(useDesktopFormat ? DesktopArticleUserAgent : "Arior/1.0");
            if (useDesktopFormat) request.Headers.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9,en;q=0.8");
            request.Headers.Accept.ParseAdd(accept);
            var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            try
            {
                if (!IsRedirect(response.StatusCode))
                {
                    EnsureSuccess(response);
                    return (current!, response);
                }
                var destination = response.Headers.Location;
                if (destination is null || !Uri.TryCreate(current, destination, out var next) ||
                    !TryNormalizeUrl(next.AbsoluteUri, out current)) throw InvalidUrl();
            }
            catch { response.Dispose(); throw; }
            response.Dispose();
        }

        throw new PublicWebException("web_redirect_limit", "这个网页跳转次数过多。");
    }

    private static bool IsWeChatArticleHost(Uri? uri) =>
        string.Equals(uri?.IdnHost, "mp.weixin.qq.com", StringComparison.OrdinalIgnoreCase);

    private static bool IsWeChatVerificationPage(string title, string text) =>
        text.Contains("验证", StringComparison.Ordinal) &&
        (title is "环境异常" or "当前环境异常" or "安全验证" || text.Length <= 512 &&
            (text.Contains("当前环境异常", StringComparison.Ordinal) ||
                text.Contains("完成验证后即可继续访问", StringComparison.Ordinal)));

    private async Task<IReadOnlyList<PublicWebResult>> SearchExaAsync(string query, CancellationToken token)
    {
        var clean = query.Trim();
        if (clean.Length is < 1 or > 400 || clean.Any(char.IsControl))
            throw new PublicWebException("web_invalid_query", "请使用 1 到 400 字的公开搜索关键词。");

        var body = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new
            {
                name = "web_search_exa",
                arguments = new
                {
                    query = clean,
                    numResults = SearchResults,
                    type = "auto",
                    livecrawl = "fallback",
                    contextMaxCharacters = 12_000
                }
            }
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, ExaEndpoint);
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        EnsureSuccess(response);
        var bytes = await ReadBoundedAsync(response.Content, SearchBytes, token).ConfigureAwait(false);
        return PublicWebText.ReadSearchResults(Encoding.UTF8.GetString(bytes), SearchResults);
    }

    private static async Task<T> WithDeadlineAsync<T>(TimeSpan timeout, Func<CancellationToken, Task<T>> work,
        CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try { return await work(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new PublicWebException("web_timeout", "网页服务响应超时，请稍后重试。");
        }
        catch (HttpRequestException error) when (error.InnerException is PublicWebException denied)
        {
            throw denied;
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            token.ThrowIfCancellationRequested();
            throw new PublicWebException("web_unavailable", "暂时无法连接网页服务，请稍后重试。");
        }
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        throw response.StatusCode switch
        {
            HttpStatusCode.TooManyRequests => new PublicWebException("web_rate_limited", "网页服务请求过于频繁，请稍后重试。"),
            HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized =>
                new PublicWebException("web_access_denied", "网站拒绝了访问，可能需要登录或验证。"),
            HttpStatusCode.NotFound or HttpStatusCode.Gone =>
                new PublicWebException("web_not_found", "找不到这个网页，它可能已被移除。"),
            _ => new PublicWebException("web_http_error", $"网页服务返回 HTTP {(int)response.StatusCode}。")
        };
    }

    private static bool IsRedirect(HttpStatusCode status) =>
        status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or
            HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static bool IsTextType(string? type) => type is null || type.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
        type is "application/xhtml+xml" or "application/json" or "application/xml" ||
        type.EndsWith("+json", StringComparison.OrdinalIgnoreCase) || type.EndsWith("+xml", StringComparison.OrdinalIgnoreCase);

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int maximum, CancellationToken token)
    {
        if (content.Headers.ContentLength > maximum) throw TooLarge();
        using var input = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var length = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (length == 0) return output.ToArray();
            if (output.Length + length > maximum) throw TooLarge();
            output.Write(buffer, 0, length);
        }
    }

    private static PublicWebException InvalidUrl() =>
        new("web_invalid_url", "只能读取普通 HTTP 或 HTTPS 公共网址。");

    private static PublicWebException TooLarge() =>
        new("web_response_too_large", "网站返回的内容过大，暂时无法读取正文。");

    internal static bool TryNormalizeUrl(string? value, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? result)
    {
        result = null;
        if (value is not { Length: <= 8192 } || value.Any(char.IsControl) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0 ||
            !uri.IsDefaultPort || uri.IsLoopback) return false;
        var host = uri.IdnHost.TrimEnd('.');
        if (IPAddress.TryParse(host, out var address))
        {
            if (!IsPublicAddress(address)) return false;
        }
        else if (uri.HostNameType != UriHostNameType.Dns || !host.Contains('.') ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase)) return false;

        result = new UriBuilder(uri) { Fragment = "" }.Uri;
        return true;
    }

    private static async ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] :
            await Dns.GetHostAddressesAsync(host, token).ConfigureAwait(false);
        if (literal is null && addresses.Length > 0 && addresses.All(IsFakeAddress))
        {
            // Some system proxies substitute 198.18/15 for every DNS response. Resolve the
            // already-approved hostname independently rather than trusting the proxy's synthetic address.
            addresses = await ResolvePublicDnsAsync(host, 1, token).ConfigureAwait(false);
            if (addresses.Length == 0)
                addresses = await ResolvePublicDnsAsync(host, 28, token).ConfigureAwait(false);
        }
        if (addresses.Length == 0 || addresses.Any(address => !IsPublicAddress(address))) throw InvalidUrl();

        SocketException? failure = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                // Connect to the same numeric address we checked, retaining the original URL host for TLS validation.
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException error) { failure = error; socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new HttpRequestException("Could not connect to the public website.", failure);
    }

    private static bool IsFakeAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        return address.AddressFamily == AddressFamily.InterNetwork && bytes[0] == 198 && bytes[1] is 18 or 19;
    }

    private static async Task<IPAddress[]> ResolvePublicDnsAsync(string host, int recordType, CancellationToken token)
    {
        var uri = new Uri($"https://1.1.1.1/dns-query?name={Uri.EscapeDataString(host)}&type={recordType}");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.ParseAdd("application/dns-json");
        using var response = await PublicDns.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        EnsureSuccess(response);
        var body = await ReadBoundedAsync(response.Content, DnsAnswerBytes, token).ConfigureAwait(false);
        return ReadDnsAnswer(body, host, recordType);
    }

    internal static IPAddress[] ReadDnsAnswer(byte[] body, string host, int recordType)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("Status", out var status) || !ReadInt(status, 0) ||
                !root.TryGetProperty("Question", out var questions) || questions.ValueKind != JsonValueKind.Array ||
                !questions.EnumerateArray().Any(question => MatchesQuestion(question, host, recordType)) ||
                !root.TryGetProperty("Answer", out var answers) || answers.ValueKind != JsonValueKind.Array) return [];

            var addresses = new List<IPAddress>();
            foreach (var answer in answers.EnumerateArray())
            {
                if (answer.ValueKind == JsonValueKind.Object &&
                    answer.TryGetProperty("type", out var type) && ReadInt(type, recordType) &&
                    answer.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String &&
                    IPAddress.TryParse(data.GetString(), out var address))
                    addresses.Add(address);
            }
            return addresses.Distinct().ToArray();
        }
        catch (JsonException)
        {
            throw new PublicWebException("web_dns_unavailable", "暂时无法确认网站的公共地址。");
        }

        static bool MatchesQuestion(JsonElement question, string host, int recordType) =>
            question.ValueKind == JsonValueKind.Object && question.TryGetProperty("type", out var type) &&
            ReadInt(type, recordType) && question.TryGetProperty("name", out var name) &&
            name.ValueKind == JsonValueKind.String &&
            string.Equals(name.GetString()?.TrimEnd('.'), host.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);

        static bool ReadInt(JsonElement value, int expected) =>
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number == expected;
    }

    internal static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var (first, second, third) = (bytes[0], bytes[1], bytes[2]);
            return first is not (0 or 10 or 127 or >= 224) &&
                (first != 100 || second is not (>= 64 and <= 127)) &&
                (first != 169 || second != 254) &&
                (first != 172 || second is not (>= 16 and <= 31)) &&
                (first != 192 || second != 168 && (second != 0 || third is not (0 or 2)) && (second != 88 || third != 99)) &&
                (first != 198 || second is not (18 or 19) && (second != 51 || third != 100)) &&
                (first != 203 || second != 0 || third != 113);
        }
        if (address.AddressFamily != AddressFamily.InterNetworkV6 || address.ScopeId != 0) return false;
        return (bytes[0] & 0xe0) == 0x20 &&
            !(bytes[0] == 0x20 && bytes[1] == 1 && (bytes[2] < 2 || bytes[2] == 0x0d && bytes[3] == 0xb8)) &&
            !(bytes[0] == 0x20 && bytes[1] == 2) &&
            !(bytes[0] == 0x3f && bytes[1] == 0xff && (bytes[2] & 0xf0) == 0);
    }
}
