using System.IO;
using System.Text.Json;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.OneBotGateway;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.App.Services;

/// <summary>The local QQ kernel that serves the loopback OneBot endpoint.</summary>
public enum QqKernel { SnowLuma, NapCat }

/// <summary>One login tree for the selected kernel; never a message API or AI grant.</summary>
public interface IQqLoginSession : IAsyncDisposable
{
    bool HasCompletedLogin { get; }
    Task<bool> IsReadyAsync(CancellationToken cancellation = default);
    Task LoginAsync(IProgress<NapCatLoginProgress> progress, CancellationToken cancellation, bool interactive = true);
}

public static class QqLoginSessions
{
    /// <summary>The kernel is read once per process: switching takes effect after a restart.</summary>
    public static QqKernel Current { get; } = QqKernelPreference.Load();

    public static OneBotSourceDialect Dialect => Current == QqKernel.SnowLuma ? OneBotSourceDialect.SnowLuma : OneBotSourceDialect.NapCat;

    public static Task<IQqLoginSession> CreateAsync(CancellationToken cancellation = default) =>
        CreateAsync(null, cancellation);

    internal static async Task<IQqLoginSession> CreateAsync(VerifiedRuntimeLayout? runtime,
        CancellationToken cancellation) => Current switch
    {
        QqKernel.SnowLuma => await SnowLumaLoginSession.CreateAsync(runtime, cancellation),
        _ => await NapCatLoginSession.CreateAsync(runtime, cancellation),
    };
}

/// <summary>Non-secret local switch, stored beside the other client preferences.</summary>
public static class QqKernelPreference
{
    private const string State = @"D:\QQ-AI-Assistant\Data\State";
    private const string PathName = State + @"\qq-kernel.json";
    private const string Schema = "qq-ai-kernel/v1";

    /// <summary>SnowLuma unless NapCat was explicitly chosen (user decision of 2026-11-01).</summary>
    public static QqKernel Load()
    {
        try
        {
            Check(State);
            if (!Path.Exists(PathName)) return QqKernel.SnowLuma;
            Check(PathName);
            return Parse(File.ReadAllBytes(PathName));
        }
        catch { return QqKernel.SnowLuma; }
    }

    public static QqKernel Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 1 or > 4096) throw new InvalidDataException();
        using var json = JsonDocument.Parse(bytes.ToArray());
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2 ||
            root.GetProperty("schema").GetString() != Schema) throw new InvalidDataException();
        return root.GetProperty("kernel").GetString() switch
        {
            "snowluma" => QqKernel.SnowLuma,
            "napcat" => QqKernel.NapCat,
            _ => throw new InvalidDataException(),
        };
    }

    public static void Save(QqKernel kernel)
    {
        if (!Enum.IsDefined(kernel)) throw new ArgumentOutOfRangeException(nameof(kernel));
        Check(State);
        if (File.Exists(PathName)) Check(PathName);
        var pending = Path.Combine(State, ".qq-kernel-" + Guid.NewGuid().ToString("N") + ".tmp");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { schema = Schema, kernel = kernel == QqKernel.SnowLuma ? "snowluma" : "napcat" });
        using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        { stream.Write(bytes); stream.Flush(true); }
        Check(pending);
        if (File.Exists(PathName)) File.Replace(pending, PathName, null);
        else File.Move(pending, PathName);
        Check(PathName);
        if (Parse(File.ReadAllBytes(PathName)) != kernel) throw new IOException("Kernel preference readback failed.");
    }

    private static void Check(string path)
    {
        const string root = @"D:\QQ-AI-Assistant";
        var full = Path.GetFullPath(path);
        if ((full != State && !full.StartsWith(State + "\\", StringComparison.OrdinalIgnoreCase)) ||
            !WindowsAcl.Inspect(root).IsAcceptable || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException();
        var current = root;
        foreach (var part in Path.GetRelativePath(root, full).Split('\\'))
        {
            current = Path.Combine(current, part);
            if (!Path.Exists(current) || (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0 ||
                !WindowsAcl.InspectManagedChild(current).IsAcceptable) throw new InvalidDataException();
        }
    }
}
