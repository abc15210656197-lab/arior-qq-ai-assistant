using System.Net;

namespace QqAiAssistant.OneBotGateway;

/// <summary>Which pinned kernel serves the loopback OneBot endpoint; their contracts differ.</summary>
public enum OneBotSourceDialect { NapCat, SnowLuma }

public sealed class LoopbackOneBotOptions
{
    public LoopbackOneBotOptions(
        Uri httpEndpoint,
        Uri eventEndpoint,
        string accessToken,
        TimeSpan? requestTimeout = null,
        int maximumPayloadBytes = 2 * 1024 * 1024,
        int historyPageSize = 50,
        int maximumHistoryPages = 20,
        TimeSpan? eventIdleTimeout = null,
        OneBotSourceDialect dialect = OneBotSourceDialect.NapCat)
    {
        if (!Enum.IsDefined(dialect)) throw new ArgumentOutOfRangeException(nameof(dialect));
        Dialect = dialect;
        HttpEndpoint = RequireEndpoint(httpEndpoint, "http", "/", nameof(httpEndpoint));
        EventEndpoint = RequireEndpoint(eventEndpoint, "ws", null, nameof(eventEndpoint));
        if (EventEndpoint.AbsolutePath is not "/" and not "/event" and not "/event/")
        {
            throw new ArgumentException("The event endpoint must use / or /event.", nameof(eventEndpoint));
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        if (accessToken.Length > 512 || accessToken.Any(character => character < '!' || character > '~'))
        {
            throw new ArgumentException("The access token must be bounded printable ASCII.", nameof(accessToken));
        }
        AccessToken = accessToken;
        RequestTimeout = RequireTimeout(requestTimeout ?? TimeSpan.FromSeconds(15), 60, nameof(requestTimeout));
        // A forward SnowLuma read may scan multiple QQ sequence windows behind login history requests.
        SnowLumaForwardHistoryTimeout = requestTimeout ?? TimeSpan.FromSeconds(30);
        EventIdleTimeout = RequireTimeout(eventIdleTimeout ?? TimeSpan.FromSeconds(90), 300, nameof(eventIdleTimeout));
        if (maximumPayloadBytes is < 1024 or > 8 * 1024 * 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumPayloadBytes));
        }
        if (historyPageSize is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(historyPageSize));
        }
        if (maximumHistoryPages is < 1 or > 50)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumHistoryPages));
        }
        MaximumPayloadBytes = maximumPayloadBytes;
        HistoryPageSize = historyPageSize;
        MaximumHistoryPages = maximumHistoryPages;
    }

    public OneBotSourceDialect Dialect { get; }

    /// <summary>
    /// Minimum spacing between the starts of requests that make the kernel contact QQ servers
    /// (history, friend list, file URLs, forwarded messages). Zero disables pacing.
    /// </summary>
    public TimeSpan ServerRequestSpacing
    {
        get => _serverRequestSpacing;
        init => _serverRequestSpacing = value >= TimeSpan.Zero && value <= TimeSpan.FromSeconds(30)
            ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }
    private readonly TimeSpan _serverRequestSpacing;
    public Uri HttpEndpoint { get; }
    public Uri EventEndpoint { get; }
    // Intentionally no public token getter, record-generated ToString, or logging.
    internal string AccessToken { get; }
    public TimeSpan RequestTimeout { get; }
    internal TimeSpan SnowLumaForwardHistoryTimeout { get; }
    public TimeSpan EventIdleTimeout { get; }
    public int MaximumPayloadBytes { get; }
    public int HistoryPageSize { get; }
    public int MaximumHistoryPages { get; }

    private static Uri RequireEndpoint(Uri value, string scheme, string? path, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (!value.IsAbsoluteUri || value.Scheme != scheme ||
            !IPAddress.TryParse(value.Host.Trim('[', ']'), out var address) ||
            !(address.Equals(IPAddress.Loopback) || address.Equals(IPAddress.IPv6Loopback)) ||
            value.UserInfo.Length != 0 || value.Query.Length != 0 || value.Fragment.Length != 0 ||
            value.Port is < 1 or > 65535 || (path is not null && value.AbsolutePath != path))
        {
            throw new ArgumentException("Only a numeric local loopback endpoint is supported.", parameterName);
        }
        return value;
    }

    private static TimeSpan RequireTimeout(TimeSpan value, int maximumSeconds, string name)
    {
        if (value < TimeSpan.FromMilliseconds(100) || value > TimeSpan.FromSeconds(maximumSeconds))
        {
            throw new ArgumentOutOfRangeException(name);
        }
        return value;
    }
}
