namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>
/// One question's loopback material service for a Codex CLI turn (按需读取). The CLI reads the token from an
/// environment variable of its own process only; it is never written to a file or a command line.
/// </summary>
public sealed class CodexCliMaterialTools(Uri url, string bearerToken)
{
    public Uri Url { get; } = url ?? throw new ArgumentNullException(nameof(url));
    internal string BearerToken { get; } = bearerToken is { Length: >= 16 and <= 256 } && bearerToken.All(c => c is >= '!' and <= '~')
        ? bearerToken : throw new ArgumentException("Invalid material token.", nameof(bearerToken));
    public override string ToString() => "Question material tools";
}
