using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.App.Services;

/// <summary>User preference only; never selects a group, reads an archive or grants QQ writes.</summary>
public sealed class AiScopeDefaultPolicy
{
    private const string Root = @"D:\QQ-AI-Assistant";
    private const string State = Root + @"\Data\State";
    private const string PolicyPath = State + @"\ai-selected-scope-default.json";
    private const string Schema = "qq-ai-selected-scope-default/v1";

    private AiScopeDefaultPolicy(bool enabled) => Enabled = enabled;
    public bool Enabled { get; private set; }

    public static AiScopeDefaultPolicy Load()
    {
        try
        {
            using var document = ReadValidated();
            return new AiScopeDefaultPolicy(document.RootElement.GetProperty("enabled").GetBoolean());
        }
        catch (Exception) { return new AiScopeDefaultPolicy(false); }
    }

    public void SaveEnabled(bool enabled)
    {
        // Only update an existing, protected record of the user's persistent
        // consent. Missing/corrupt records cannot be turned into consent here.
        using var current = ReadValidated();
        var node = JsonNode.Parse(current.RootElement.GetRawText())!.AsObject();
        node["enabled"] = enabled;
        node["updatedAtUtc"] = DateTimeOffset.UtcNow.ToString("O");
        var pending = Path.Combine(State, ".ai-scope-default-" + Guid.NewGuid().ToString("N") + ".tmp");
        CheckPath(State);
        var created = false;
        try
        {
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                var bytes = JsonSerializer.SerializeToUtf8Bytes(node, new JsonSerializerOptions { WriteIndented = true });
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            CheckPath(pending);
            CheckPath(PolicyPath);
            File.Replace(pending, PolicyPath, destinationBackupFileName: null);
            created = false;
            using var readback = ReadValidated();
            if (readback.RootElement.GetProperty("enabled").GetBoolean() != enabled) throw new IOException("Preference readback failed.");
            Enabled = enabled;
        }
        finally
        {
            if (created && File.Exists(pending)) { CheckPath(pending); File.Delete(pending); }
        }
    }

    private static JsonDocument ReadValidated()
    {
        CheckPath(PolicyPath);
        using var stream = new FileStream(PolicyPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 1 or > 8192) throw new InvalidDataException();
        var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 8 });
        try
        {
            var value = document.RootElement;
            if (value.ValueKind != JsonValueKind.Object ||
                value.EnumerateObject().Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != value.EnumerateObject().Count() ||
                value.GetProperty("schema").GetString() != Schema ||
                value.GetProperty("scopeMode").GetString() != "current-selection-only" ||
                value.GetProperty("readOnly").ValueKind != JsonValueKind.True ||
                value.GetProperty("userApproved").ValueKind != JsonValueKind.True ||
                value.GetProperty("enabled").ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !value.GetProperty("updatedAtUtc").TryGetDateTimeOffset(out _)) throw new InvalidDataException();
            return document;
        }
        catch { document.Dispose(); throw; }
    }

    private static void CheckPath(string path)
    {
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(Root + "\\", StringComparison.OrdinalIgnoreCase) ||
            !WindowsAcl.Inspect(Root).IsAcceptable || (File.GetAttributes(Root) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException();
        var current = Root;
        foreach (var part in Path.GetRelativePath(Root, full).Split('\\'))
        {
            current = Path.Combine(current, part);
            if (!Path.Exists(current) || (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0 ||
                !WindowsAcl.InspectManagedChild(current).IsAcceptable) throw new InvalidDataException();
        }
    }
}
