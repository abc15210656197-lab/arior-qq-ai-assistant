using System.Net;

namespace QqAiAssistant.App.Presentation;

/// <summary>Navigation validation only. This policy never resolves hosts or downloads content.</summary>
public static class AnswerLinkPolicy
{
    public static bool TryGetWebUri(string? candidate, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Length > 8192 ||
            candidate.Any(value => char.IsControl(value) || char.IsWhiteSpace(value) || value == '\\'))
            return false;
        // Browsers may decode these before following a link. Never accept disguised separators/control bytes.
        string decoded;
        try { decoded = Uri.UnescapeDataString(candidate); }
        catch (UriFormatException) { return false; }
        if (decoded.Any(value => char.IsControl(value) || value == '\\')) return false;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var parsed) ||
            parsed.Scheme is not ("http" or "https") || parsed.UserInfo.Length != 0 ||
            parsed.Port is not (80 or 443)) return false;

        var host = parsed.IdnHost.TrimEnd('.');
        if (host.Length == 0 || host.Contains('%') || host.Contains(':') ||
            IPAddress.TryParse(host, out _) || Uri.CheckHostName(host) != UriHostNameType.Dns ||
            !host.Contains('.') || host.All(value => char.IsDigit(value) || value == '.')) return false;
        // IP literals are intentionally disallowed too: a citation is not authority to contact a local service.
        string[] privateSuffixes = ["localhost", "local", "internal", "lan", "home", "localdomain", "test", "invalid", "onion"];
        if (privateSuffixes.Any(suffix => host.Equals(suffix, StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase))) return false;
        uri = parsed;
        return true;
    }
}
