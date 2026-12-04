using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed partial class EncryptedMessageArchive
{
    // UI hints only need this small in-memory map, independent of archive reads and disk writes.
    private readonly Lock _selectionMaterialVersionsLock = new();
    private readonly Dictionary<string, long> _selectionMaterialVersions = new(StringComparer.Ordinal);
    private long _selectionMaterialSequence;
    private long _selectionMaterialUnknownScopeVersion;
    private string? _selectionMaterialDataVersion;

    /// <summary>A refresh hint after an archive change. Listeners should defer work off the archive lock.</summary>
    public event Action? SelectionMaterialChanged;

    /// <summary>Reads the latest material revision for a selection without opening its message bodies.</summary>
    public long ReadSelectionMaterialRevision(QueryScope scope, bool verifyExternalWrites = false)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (verifyExternalWrites)
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                // The version changes only for writes from a different SQLite connection.
                // Such changes have no local conversation attribution.
                var dataVersion = _connection.Query("PRAGMA data_version")[0][0];
                var changed = _selectionMaterialDataVersion is not null && dataVersion != _selectionMaterialDataVersion;
                _selectionMaterialDataVersion = dataVersion;
                if (changed) SelectionArchiveMaterialChangedLocked(null);
            }
        }

        lock (_selectionMaterialVersionsLock)
        {
            var result = _selectionMaterialUnknownScopeVersion;
            foreach (var group in scope.GroupIds)
                result = Math.Max(result, _selectionMaterialVersions.GetValueOrDefault(group));
            return result;
        }
    }

    // Called after the transaction commits, while holding the archive lock.
    private void SelectionArchiveMaterialChangedLocked(IReadOnlyCollection<string>? groups)
    {
        if (groups is { Count: 0 }) return;
        lock (_selectionMaterialVersionsLock)
        {
            var revision = ++_selectionMaterialSequence;
            if (groups is null)
                _selectionMaterialUnknownScopeVersion = revision;
            else
                foreach (var group in groups) _selectionMaterialVersions[group] = revision;
        }
        try { SelectionMaterialChanged?.Invoke(); }
        catch (Exception exception) when (exception is not OutOfMemoryException and not AccessViolationException)
        { /* An optional refresh hint cannot invalidate a committed archive write. */ }
    }
}
