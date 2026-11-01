using System.IO;
using System.Text.Json;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.App.Services;

/// <summary>Non-secret local switch; never changes AI consent or chooses messages.</summary>
public sealed class ClientPreferences
{
    private const string State = @"D:\QQ-AI-Assistant\Data\State";
    private const string PathName = State + @"\client-preferences.json";
    public bool AutoReceiveEnabled { get; private set; } = true;

    public static bool ParseAutoReceive(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is < 1 or > 4096) throw new InvalidDataException();
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            root.EnumerateObject().Select(item => item.Name).Distinct(StringComparer.Ordinal).Count() != root.EnumerateObject().Count() ||
            root.GetProperty("schema").GetString() != "qq-ai-client-preferences/v1" ||
            root.GetProperty("autoReceive").ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new InvalidDataException();
        return root.GetProperty("autoReceive").GetBoolean();
    }

    public static ClientPreferences Load()
    {
        var preferences = new ClientPreferences();
        try
        {
            Check(State);
            if (Path.Exists(PathName))
            {
                Check(PathName);
                using var stream = new FileStream(PathName, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length is < 1 or > 4096) throw new InvalidDataException();
                var bytes = new byte[(int)stream.Length];
                stream.ReadExactly(bytes);
                preferences.AutoReceiveEnabled = ParseAutoReceive(bytes);
            }
        }
        catch { preferences.AutoReceiveEnabled = false; }
        return preferences;
    }

    public void SaveAutoReceive(bool enabled)
    {
        Check(State);
        if (File.Exists(PathName)) Check(PathName);
        var pending = System.IO.Path.Combine(State, ".client-preferences-" + Guid.NewGuid().ToString("N") + ".tmp");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { schema = "qq-ai-client-preferences/v1", autoReceive = enabled });
        using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        { stream.Write(bytes); stream.Flush(true); }
        Check(pending);
        if (File.Exists(PathName)) File.Replace(pending, PathName, null);
        else File.Move(pending, PathName);
        Check(PathName);
        using (var readback = new FileStream(PathName, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (readback.Length is < 1 or > 4096) throw new InvalidDataException();
            var saved = new byte[(int)readback.Length];
            readback.ReadExactly(saved);
            if (ParseAutoReceive(saved) != enabled) throw new IOException("Preference readback failed.");
        }
        AutoReceiveEnabled = enabled;
    }

    private static void Check(string path)
    {
        const string root = @"D:\QQ-AI-Assistant";
        var full = System.IO.Path.GetFullPath(path);
        if ((full != State && !full.StartsWith(State + "\\", StringComparison.OrdinalIgnoreCase)) ||
            !WindowsAcl.Inspect(root).IsAcceptable || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException();
        var current = root;
        foreach (var part in System.IO.Path.GetRelativePath(root, full).Split('\\'))
        {
            current = System.IO.Path.Combine(current, part);
            if (!Path.Exists(current) || (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0 ||
                !WindowsAcl.InspectManagedChild(current).IsAcceptable) throw new InvalidDataException();
        }
    }
}
