using QqAiAssistant.App.Services.Harness;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>
/// One question's loopback material service for a Codex CLI turn (按需读取). The CLI reads the token from an
/// environment variable of its own process only; it is never written to a file or a command line.
/// </summary>
public sealed class CodexCliMaterialTools(Uri url, string bearerToken,
    HarnessMediaOffer mediaOffer = default,
    Func<IReadOnlySet<string>>? readVisualSourceIds = null,
    Func<IReadOnlySet<string>>? readFileSourceIds = null)
{
    private static readonly IReadOnlySet<string> EmptySourceIds = new HashSet<string>(StringComparer.Ordinal);

    public Uri Url { get; } = url ?? throw new ArgumentNullException(nameof(url));
    internal string BearerToken { get; } = bearerToken is { Length: >= 16 and <= 256 } && bearerToken.All(c => c is >= '!' and <= '~')
        ? bearerToken : throw new ArgumentException("Invalid material token.", nameof(bearerToken));
    internal HarnessMediaOffer MediaOffer { get; } = mediaOffer;
    internal Func<IReadOnlySet<string>, HarnessMediaOffer>? DescribeScope { get; init; }
    internal Func<IReadOnlySet<string>, ScopedCodexCliMaterialTools?>? OpenScope { get; init; }
    internal IReadOnlySet<string> ReadVisualSourceIds => readVisualSourceIds?.Invoke() ?? EmptySourceIds;
    internal IReadOnlySet<string> ReadFileSourceIds => readFileSourceIds?.Invoke() ?? EmptySourceIds;
    public override string ToString() => "Question material tools";
}

internal sealed class ScopedCodexCliMaterialTools(CodexCliMaterialTools tools, Action revoke) : IDisposable
{
    private Action? _revoke = revoke;
    internal CodexCliMaterialTools Tools { get; } = tools;
    internal CancellationTokenRegistration RevokeOnCancellation(CancellationToken cancellationToken) =>
        cancellationToken.Register(static state => ((ScopedCodexCliMaterialTools)state!).Dispose(), this);
    public void Dispose() => Interlocked.Exchange(ref _revoke, null)?.Invoke();
}
