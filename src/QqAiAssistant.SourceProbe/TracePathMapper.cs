using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace QqAiAssistant.SourceProbe;

/// <summary>Maps paths without reading the named files; only sanitized non-D paths leave the analyzer.</summary>
internal sealed class TracePathMapper
{
    public const int MaximumMappings = 50;
    private readonly Dictionary<string, string> _mappings = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _traceMappings = new(StringComparer.OrdinalIgnoreCase);

    public TracePathMapper()
    {
        for (var letter = 'A'; letter <= 'Z'; letter++)
        {
            var buffer = new StringBuilder(32768);
            if (QueryDosDevice(letter + ":", buffer, buffer.Capacity) != 0)
                Add(buffer.ToString().Split('\0')[0], letter + ":", fromTrace: false);
        }
    }

    public long MappingLimitEvents { get; private set; }

    public void Add(string nativePrefix, string dosPrefix, bool fromTrace)
    {
        if (string.IsNullOrWhiteSpace(nativePrefix) || nativePrefix.Length > 512 ||
            !Regex.IsMatch(dosPrefix.TrimEnd('\\'), "^[A-Za-z]:$", RegexOptions.CultureInvariant)) return;
        var key = nativePrefix.TrimEnd('\\');
        if (!_mappings.ContainsKey(key) && _mappings.Count >= MaximumMappings)
        {
            MappingLimitEvents++;
            return;
        }
        _mappings[key] = dosPrefix.TrimEnd('\\');
        if (fromTrace) _traceMappings.Add(key);
    }

    public TraceMappedPath Map(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 2048) return new(null, false, false);
        var path = raw.Replace('/', '\\');
        foreach (var prefix in new[] { @"\??\", @"\\?\", @"\DosDevices\" })
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { path = path[prefix.Length..]; break; }
        if (path.StartsWith(@"\Device\NamedPipe\", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(@"\Device\Afd\", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(@"\Device\ConDrv\", StringComparison.OrdinalIgnoreCase)) return new(null, true, false);
        if (path.StartsWith(@"\Device\Mup\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path[12..];
        if (path.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            return new(Path.GetDirectoryName(Environment.SystemDirectory) + path[11..], false, true);
        if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\') return new(path, false, false);
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return new(path, false, false);
        foreach (var mapping in _mappings.OrderByDescending(entry => entry.Key.Length))
        {
            if (path.StartsWith(mapping.Key + "\\", StringComparison.OrdinalIgnoreCase) || path.Equals(mapping.Key, StringComparison.OrdinalIgnoreCase))
                return new(mapping.Value + path[mapping.Key.Length..], false, !_traceMappings.Contains(mapping.Key));
        }
        return new(null, false, false);
    }

    public static string Sanitize(string path)
    {
        var parts = path.Split('\\');
        for (var index = 0; index < parts.Length; index++)
        {
            var part = parts[index];
            if (index > 0 && parts[index - 1].Equals("Users", StringComparison.OrdinalIgnoreCase)) part = "<user>";
            if (path.StartsWith(@"\\", StringComparison.Ordinal) && index is 2 or 3) part = index == 2 ? "<network-server>" : "<share>";
            part = Regex.Replace(part, @"[0-9]{5,}|[A-Fa-f0-9]{16,}|u_[A-Za-z0-9_-]{8,}", "<id>", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            if (part.Length > 128) part = "<long-name>";
            parts[index] = string.Concat(part.Select(character => char.IsControl(character) ? '_' : character));
        }
        var sanitized = string.Join('\\', parts);
        return sanitized.Length > 512 ? sanitized[..480] + "\\<truncated>" : sanitized;
    }

    [DllImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDevice(string deviceName, StringBuilder targetPath, int maximumLength);
}

internal readonly record struct TraceMappedPath(string? Path, bool NonFileSystem, bool CurrentMachineFallback);
