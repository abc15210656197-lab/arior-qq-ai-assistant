using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.App.Services;

public sealed record AiReasoningPreferenceState(IReadOnlyDictionary<string, string> Selections)
{
    public static AiReasoningPreferenceState Empty => new(new ReadOnlyDictionary<string, string>(
        new Dictionary<string, string>(StringComparer.Ordinal)));
}

/// <summary>Non-secret, model-specific local preferences. No archive identities, text or credentials.</summary>
public sealed class AiReasoningPreferences
{
    private const string StateDirectory = @"D:\QQ-AI-Assistant\Data\State";
    private const string PathName = StateDirectory + @"\ai-reasoning.json";
    private const string Schema = "qq-ai-reasoning/v1";
    private const int MaximumBytes = 64 * 1024;
    public AiReasoningPreferenceState State { get; private set; } = AiReasoningPreferenceState.Empty;
    public string LoadNotice { get; private set; } = string.Empty;

    public static string SelectionKey(bool isQwen, string model)
    {
        if (!AiRequestPolicy.IsModelId(model)) throw new InvalidDataException("Invalid reasoning preference model.");
        return (isQwen ? "qwen|" : "codex|") + model;
    }

    public static AiReasoningPreferences Load()
    {
        var preferences = new AiReasoningPreferences();
        try
        {
            Check(StateDirectory);
            if (!Path.Exists(PathName)) return preferences;
            Check(PathName);
            using var stream = new FileStream(PathName, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is < 1 or > MaximumBytes) throw new InvalidDataException();
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            preferences.State = Decode(bytes);
        }
        catch
        {
            preferences.LoadNotice = "思考深度设置未能读取，已临时恢复订阅低思考、千问关闭；可重新选择后保存。";
        }
        return preferences;
    }

    public void Save(AiReasoningPreferenceState state)
    {
        var bytes = Encode(state);
        Check(StateDirectory);
        if (Path.Exists(PathName)) Check(PathName);
        var pending = Path.Combine(StateDirectory, ".ai-reasoning-" + Guid.NewGuid().ToString("N") + ".tmp");
        using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        { stream.Write(bytes); stream.Flush(true); }
        Check(pending);
        if (File.Exists(PathName)) File.Replace(pending, PathName, null);
        else File.Move(pending, PathName);
        Check(PathName);
        using var readback = new FileStream(PathName, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (readback.Length is < 1 or > MaximumBytes) throw new InvalidDataException();
        var saved = new byte[checked((int)readback.Length)];
        readback.ReadExactly(saved);
        var restored = Decode(saved);
        if (!state.Selections.OrderBy(item => item.Key, StringComparer.Ordinal)
            .SequenceEqual(restored.Selections.OrderBy(item => item.Key, StringComparer.Ordinal)))
            throw new IOException("Reasoning preference readback failed.");
        State = restored;
        LoadNotice = string.Empty;
    }

    internal static byte[] Encode(AiReasoningPreferenceState state)
    {
        Validate(state);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { schema = Schema, selections = state.Selections });
        if (bytes.Length > MaximumBytes) throw new InvalidDataException();
        return bytes;
    }

    internal static AiReasoningPreferenceState Decode(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is < 1 or > MaximumBytes) throw new InvalidDataException();
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2 ||
                root.EnumerateObject().Select(item => item.Name).Distinct(StringComparer.Ordinal).Count() != 2 ||
                !root.TryGetProperty("schema", out var schema) || schema.GetString() != Schema ||
                !root.TryGetProperty("selections", out var values) || values.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException();
            var selections = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in values.EnumerateObject())
                if (!selections.TryAdd(item.Name, item.Value.GetString()!)) throw new InvalidDataException();
            var state = new AiReasoningPreferenceState(new ReadOnlyDictionary<string, string>(selections));
            Validate(state);
            return state;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        { throw new InvalidDataException("Invalid reasoning preference."); }
    }

    internal static void Validate(AiReasoningPreferenceState state)
    {
        if (state?.Selections is null || state.Selections.Count > 256) throw new InvalidDataException();
        foreach (var entry in state.Selections)
        {
            var separator = entry.Key.IndexOf('|');
            if (separator < 0 || entry.Key[..separator] is not ("codex" or "qwen") ||
                !AiRequestPolicy.IsModelId(entry.Key[(separator + 1)..]) ||
                entry.Value is not ("none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max"))
                throw new InvalidDataException();
        }
    }

    private static void Check(string path)
    {
        const string root = @"D:\QQ-AI-Assistant";
        var full = Path.GetFullPath(path);
        if ((full != StateDirectory && !full.StartsWith(StateDirectory + "\\", StringComparison.OrdinalIgnoreCase)) ||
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
