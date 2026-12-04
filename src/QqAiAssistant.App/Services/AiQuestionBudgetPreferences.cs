using System.IO;
using System.Text.Json;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.App.Services;

/// <summary>A non-secret per-question protection setting, separate from reception and credentials.</summary>
public sealed class AiQuestionBudgetPreferences
{
    private const string State = @"D:\QQ-AI-Assistant\Data\State";
    private const string PathName = State + @"\ai-question-budget.json";
    private const string Schema = "qq-ai-question-budget/v2";
    private const string LegacySchema = "qq-ai-question-budget/v1";
    public long TokenLimit { get; private set; } = AiQuestionBudgetSettings.DefaultTokenLimit;
    public string LoadNotice { get; private set; } = string.Empty;

    public static long ParseTokenLimit(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is < 1 or > 512) throw new InvalidDataException("Invalid AI budget preference size.");
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2 ||
            root.EnumerateObject().Select(item => item.Name).Distinct(StringComparer.Ordinal).Count() != 2 ||
            !root.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.String || schema.GetString() is not (Schema or LegacySchema) ||
            !root.TryGetProperty("tokenLimit", out var limit) || limit.ValueKind != JsonValueKind.Number ||
            !limit.TryGetInt64(out var value) ||
            (value != 0 || schema.GetString() == LegacySchema) && value is < AiQuestionBudgetSettings.MinimumTokenLimit or > AiQuestionBudgetSettings.MaximumTokenLimit)
            throw new InvalidDataException("Invalid AI budget preference.");
        // A v1 value represented a context-window preference. Only v2 explicitly sets the spending allowance.
        return schema.GetString() == LegacySchema ? AiQuestionBudgetSettings.DefaultTokenLimit : value;
    }

    internal static byte[] EncodeTokenLimit(long value)
    {
        _ = new AiQuestionBudgetSettings(value);
        return JsonSerializer.SerializeToUtf8Bytes(new { schema = Schema, tokenLimit = value });
    }

    public static AiQuestionBudgetPreferences Load()
    {
        var preferences = new AiQuestionBudgetPreferences();
        try
        {
            Check(State);
            if (!Path.Exists(PathName)) return preferences;
            Check(PathName);
            using var stream = new FileStream(PathName, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is < 1 or > 512) throw new InvalidDataException();
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            preferences.TokenLimit = ParseTokenLimit(bytes);
        }
        catch
        {
            preferences.TokenLimit = AiQuestionBudgetSettings.DefaultTokenLimit;
            preferences.LoadNotice = $"用量设置未能读取，已启用默认单题上限 {preferences.TokenLimit:N0} token。可在「模型与授权」重新保存。";
        }
        return preferences;
    }

    public void SaveTokenLimit(long value)
    {
        var bytes = EncodeTokenLimit(value);
        Check(State);
        if (Path.Exists(PathName)) Check(PathName);
        var pending = System.IO.Path.Combine(State, ".ai-question-budget-" + Guid.NewGuid().ToString("N") + ".tmp");
        using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        { stream.Write(bytes); stream.Flush(true); }
        Check(pending);
        if (File.Exists(PathName)) File.Replace(pending, PathName, null);
        else File.Move(pending, PathName);
        Check(PathName);
        using var readback = new FileStream(PathName, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (readback.Length is < 1 or > 512) throw new InvalidDataException();
        var saved = new byte[checked((int)readback.Length)];
        readback.ReadExactly(saved);
        if (ParseTokenLimit(saved) != value) throw new IOException("AI budget preference readback failed.");
        TokenLimit = value;
        LoadNotice = string.Empty;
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
