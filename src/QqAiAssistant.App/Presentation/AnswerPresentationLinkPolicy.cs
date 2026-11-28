using System.Net;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Presentation;

/// <summary>Navigation validation only. This policy never resolves hosts or downloads content.</summary>
public static class AnswerLinkPolicy
{
    internal const int MaximumPublicSources = 32;

    internal static AiPublicWebSource[] CapturePublicSources(IReadOnlyList<AiPublicWebSource>? sources)
    {
        var verified = new Dictionary<string, AiPublicWebSource>(StringComparer.Ordinal);
        foreach (var candidate in (sources ?? []).Take(MaximumPublicSources))
        {
            if (candidate is null || !TryGetWebUri(candidate.Url, out var uri) || IsQqAttachmentHost(uri!)) continue;
            var url = uri!.AbsoluteUri;
            var identity = PublicSourceIdentity(url);
            if (verified.TryGetValue(identity, out var existing) && (!candidate.WasOpened || existing.WasOpened)) continue;
            var clipped = (candidate.Title ?? string.Empty).AsSpan();
            if (clipped.Length > 240)
                clipped = clipped[..(char.IsHighSurrogate(clipped[239]) ? 239 : 240)];
            var title = string.Concat(clipped.ToString().Where(character => !char.IsControl(character))).Trim();
            verified[identity] = new(url, title.Length == 0 ? uri.IdnHost : title) { WasOpened = candidate.WasOpened };
        }
        return verified.Values.ToArray();
    }

    internal static string PublicSourceIdentity(string url)
    {
        if (!TryGetWebUri(url, out var safe) || safe!.Query.Length < 2) return url;
        // Only remove well-known attribution parameters. Content-selecting query fields
        // remain part of a page's identity.
        var query = string.Join("&", safe.Query[1..].Split('&').Where(parameter =>
        {
            var key = parameter.Split('=', 2)[0].ToLowerInvariant();
            return !key.StartsWith("utm_", StringComparison.Ordinal) &&
                key is not ("trk" or "gclid" or "fbclid" or "msclkid");
        }));
        return query.Length == safe.Query.Length - 1 ? safe.AbsoluteUri : new UriBuilder(safe) { Query = query }.Uri.AbsoluteUri;
    }

    public static bool TryGetWebUri(string? candidate, out Uri? uri) =>
        TryGetWebUri(candidate, out uri, out _);

    internal static bool TryGetWebUri(string? candidate, out Uri? uri, out bool malformed)
    {
        uri = null;
        malformed = true;
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Length > 8192 ||
            candidate.Any(value => char.IsControl(value) || char.IsWhiteSpace(value) || value == '\\'))
            return false;
        // Browsers may decode these before following a link. Never accept disguised separators/control bytes.
        string decoded;
        try { decoded = Uri.UnescapeDataString(candidate); }
        catch (UriFormatException) { return false; }
        if (decoded.Any(value => char.IsControl(value) || value == '\\')) return false;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var parsed)) return false;
        malformed = false;
        if (parsed.Scheme is not ("http" or "https") || parsed.UserInfo.Length != 0 ||
            parsed.Port is not (80 or 443)) return false;

        // Uri.TryCreate may succeed before the runtime validates the internationalized host.
        string host;
        try { host = parsed.IdnHost.TrimEnd('.'); }
        catch (UriFormatException)
        {
            malformed = true;
            return false;
        }
        var hostType = Uri.CheckHostName(host);
        malformed = host.Length == 0 || host.Contains('%') || hostType == UriHostNameType.Unknown;
        if (malformed || host.Contains(':') || IPAddress.TryParse(host, out _) || hostType != UriHostNameType.Dns ||
            !host.Contains('.') || host.All(value => char.IsDigit(value) || value == '.')) return false;
        // IP literals are intentionally disallowed too: a citation is not authority to contact a local service.
        string[] privateSuffixes = ["localhost", "local", "internal", "lan", "home", "localdomain", "test", "invalid", "onion"];
        if (privateSuffixes.Any(suffix => host.Equals(suffix, StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase))) return false;
        uri = parsed;
        return true;
    }

    internal static bool IsQqAttachmentHost(Uri uri)
    {
        var host = uri.IdnHost.TrimEnd('.');
        return host.Equals("download.ftn.qq.com", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith("-download.ftn.qq.com", StringComparison.OrdinalIgnoreCase) ||
            host.Equals("multimedia.nt.qq.com.cn", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".qpic.cn", StringComparison.OrdinalIgnoreCase);
    }
}
