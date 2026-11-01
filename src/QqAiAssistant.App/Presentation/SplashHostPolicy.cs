using System.IO;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.App.Presentation;

internal static class SplashHostPolicy
{
    internal const string Host = "splash.qqai.local";
    internal const string PageUrl = "https://" + Host + "/host.html";
    private const string Root = @"D:\QQ-AI-Assistant";
    internal const string CacheDirectory = Root + @"\Temp\WebView2Splash";
    internal const string BrowserArguments = "--disable-component-update --disable-background-networking --disable-domain-reliability --disable-sync";
    private static readonly HashSet<string> ResourcePaths = new(StringComparer.Ordinal)
    {
        "/host.html", "/host.js", "/splash/nju-splash.js",
        "/svg/nju-beidalou.svg", "/svg/nju-nandaxing.svg", "/svg/nju-duxia.svg", "/svg/nju-suzhou.svg"
    };

    internal static bool IsHostPage(string uri) => uri == PageUrl;
    internal static bool IsExpectedCacheDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            return Path.IsPathFullyQualified(path) && Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))
                .Equals(CacheDirectory, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        { return false; }
    }
    internal static bool IsAllowedResource(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.Host == Host && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
        ResourcePaths.Contains(uri.AbsolutePath);

    internal static (string AssetDirectory, string CacheDirectory) PrepareLocalPaths()
    {
        var assets = Path.Combine(AppContext.BaseDirectory, "Assets", "LandmarksV6");
        var cache = CacheDirectory;
        ValidatePath(assets);
        ValidatePath(cache);
        Directory.CreateDirectory(cache);
        ValidatePath(cache);
        foreach (var resource in ResourcePaths)
        {
            var file = Path.Combine(assets, resource.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
            ValidatePath(file);
            if (!File.Exists(file)) throw new InvalidDataException("Bundled splash file missing.");
        }
        return (assets, cache);
    }

    private static void ValidatePath(string path)
    {
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(Root) || !WindowsAcl.Inspect(Root).IsAcceptable)
            throw new InvalidDataException("Splash storage is outside its managed boundary.");
        var current = Root;
        foreach (var segment in Path.GetRelativePath(Root, full).Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            if (!Path.Exists(current)) continue;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0 ||
                !WindowsAcl.InspectManagedChild(current).IsAcceptable)
                throw new InvalidDataException("Splash path is not trusted.");
        }
    }
}

/// <summary>Single-attempt lifecycle guard; failed or stopped hosts cannot be revived by a late continuation.</summary>
internal sealed class SplashAnimationLifetime
{
    private int _generation;
    private bool _started;
    internal bool HasFailed { get; private set; }
    internal bool IsStopping { get; private set; }
    internal bool TryStart(out int generation)
    {
        generation = _generation;
        if (_started || HasFailed || IsStopping) return false;
        _started = true;
        generation = ++_generation;
        return true;
    }
    internal bool CanContinue(int generation) => _started && !HasFailed && !IsStopping && generation == _generation;
    internal bool TryFail()
    {
        if (HasFailed || IsStopping) return false;
        HasFailed = true;
        _generation++;
        return true;
    }
    internal bool TryStop()
    {
        if (IsStopping) return false;
        IsStopping = true;
        _generation++;
        return true;
    }
}

internal enum StartupPromptChoice { Retry, SignIn, Offline, Cancel }

/// <summary>Fixed UI choices, separate from the services that perform startup work.</summary>
internal sealed record StartupPromptOptions(string Message, bool CanRetry = true,
    bool CanSignIn = false, bool CanOffline = true, string ArchiveEntryLabel = "离线进入")
{
    internal static readonly IReadOnlyList<(StartupPromptChoice Choice, string Label)> Buttons =
        Array.AsReadOnly(new[]
        {
            (StartupPromptChoice.Retry, "重试"),
            (StartupPromptChoice.SignIn, "本人登录 QQ"),
            (StartupPromptChoice.Offline, "离线进入"),
            (StartupPromptChoice.Cancel, "关闭助手")
        });

    internal string DisplayMessage => ToDisplayText(Message, 600) is { Length: > 0 } text
        ? text : "启动准备未完成，请选择下一步。";

    internal bool Allows(StartupPromptChoice choice) => choice switch
    {
        StartupPromptChoice.Retry => CanRetry,
        StartupPromptChoice.SignIn => CanSignIn,
        StartupPromptChoice.Offline => CanOffline,
        StartupPromptChoice.Cancel => true,
        _ => false
    };

    internal static string ToDisplayText(string? text, int maxLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLength, 2);
        var plain = new string((text ?? "").Where(character =>
            !char.IsControl(character) || character is '\n' or '\t').ToArray()).Trim();
        if (plain.Length <= maxLength) return plain;
        var length = maxLength - 1;
        if (char.IsHighSurrogate(plain[length - 1])) length--;
        return plain[..length] + "…";
    }
}

/// <summary>A choice can settle once only; stale clicks cannot start another operation.</summary>
internal sealed class StartupPromptSession(StartupPromptOptions options)
{
    private readonly TaskCompletionSource<StartupPromptChoice> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task<StartupPromptChoice> Completion => _completion.Task;
    internal bool TryComplete(StartupPromptChoice choice) => options.Allows(choice) && _completion.TrySetResult(choice);
    internal bool TryCancel(CancellationToken token) => _completion.TrySetCanceled(token);
}
