using System.Text;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed partial class EncryptedMessageArchive
{
    private const int MaximumGroupBackgroundDocumentBytes = 8 * 1024 * 1024;

    /// <summary>Removes generated background documents for the bound account, retaining user notes and original messages.</summary>
    public int ClearGeneratedGroupBackgrounds(string accountId)
    {
        accountId = ConversationRef.RequireQqId(accountId, nameof(accountId));
        var prefix = "group-background/v1:" + accountId + ":";
        var runKey = ActiveGroupBackgroundRunKey(accountId);
        return Write(65536, () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                RequireBoundAccount(accountId);
                _connection.Execute("BEGIN IMMEDIATE");
                try
                {
                    // Enumerate only names under this exact account prefix. Delete an explicit
                    // allowlist of generated document kinds; notes and unknown future kinds stay.
                    var groups = new HashSet<string>(StringComparer.Ordinal);
                    var names = _connection.Query("SELECT name FROM app_state WHERE substr(name,1,length(?))=?", prefix, prefix);
                    foreach (var row in names)
                    {
                        if (row[0] is not { } name || !name.StartsWith(prefix, StringComparison.Ordinal)) continue;
                        var separator = name.IndexOf(':', prefix.Length);
                        if (separator < 0) continue;
                        var group = name[prefix.Length..separator];
                        try { ConversationRef.RequireQqId(group, nameof(accountId)); }
                        catch (ArgumentException) { continue; }
                        var document = name[(separator + 1)..];
                        if (document is not ("summary" or "progress" or "last-complete" or "failure") &&
                            !(document.StartsWith("batch/", StringComparison.Ordinal) && document.Length > "batch/".Length) &&
                            !(document.Length == 99 && (document.StartsWith("m/", StringComparison.Ordinal) ||
                                document.StartsWith("r/", StringComparison.Ordinal)))) continue;
                        _connection.Execute("DELETE FROM app_state WHERE name=?", name);
                        groups.Add(group);
                    }
                    _connection.Execute("DELETE FROM app_state WHERE name=?", runKey);
                    _connection.Execute("COMMIT");
                    return groups.Count;
                }
                catch { _connection.Execute("ROLLBACK"); throw; }
            }
        });
    }

    public string? ReadActiveGroupBackgroundRunDocument(string accountId)
    {
        var key = ActiveGroupBackgroundRunKey(accountId);
        lock (_sync)
        {
            ThrowIfDisposed();
            RequireBoundAccount(accountId);
            return ReadGroupBackgroundDocumentCore(key);
        }
    }

    public void WriteActiveGroupBackgroundRunDocument(string accountId, string? previous, string payload)
    {
        var key = ActiveGroupBackgroundRunKey(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(payload);
        var bytes = Encoding.UTF8.GetByteCount(payload);
        if (bytes > MaximumGroupBackgroundDocumentBytes) throw new ArgumentException("Background run document is too large.");
        Write(bytes * 3L + 65536, () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                RequireBoundAccount(accountId);
                _connection.Execute("BEGIN IMMEDIATE");
                try
                {
                    if (!string.Equals(ReadGroupBackgroundDocumentCore(key), previous, StringComparison.Ordinal))
                        throw new InvalidOperationException("Group background run changed. Reload before saving.");
                    _connection.Execute("INSERT INTO app_state VALUES(?,?) ON CONFLICT(name) DO UPDATE SET payload=excluded.payload", key, payload);
                    _connection.Execute("COMMIT");
                }
                catch { _connection.Execute("ROLLBACK"); throw; }
            }
            return true;
        });
    }

    private static string ActiveGroupBackgroundRunKey(string accountId) =>
        "group-background-run/v1:" + ConversationRef.RequireQqId(accountId, nameof(accountId));

    public string? ReadGroupBackgroundDocument(string accountId, string groupId, string document)
    {
        var key = GroupBackgroundKey(accountId, groupId, document);
        lock (_sync)
        {
            ThrowIfDisposed();
            RequireBoundAccount(accountId);
            return ReadGroupBackgroundDocumentCore(key);
        }
    }

    // A page's notes and its checkpoint commit together. A failed save never advances the read count.
    public void WriteGroupBackgroundDocuments(string accountId, string groupId, string expectedDocument,
        string? previous, IReadOnlyDictionary<string, string> documents, Guid? committedReadSnapshot = null)
    {
        var expectedKey = GroupBackgroundKey(accountId, groupId, expectedDocument);
        if (documents.Count is < 1 or > 8) throw new ArgumentException("Invalid background document count.");
        var rows = documents.Select(pair => (Key: GroupBackgroundKey(accountId, groupId, pair.Key), Value: pair.Value)).ToArray();
        if (!rows.Any(row => row.Key == expectedKey)) throw new ArgumentException("Checkpoint must be written.");
        var readPrefix = committedReadSnapshot is { } snapshot
            ? GroupBackgroundKey(accountId, groupId, "r/" + snapshot.ToString("N") + "/") : null;
        long bytes = 0;
        foreach (var row in rows)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(row.Value);
            var length = Encoding.UTF8.GetByteCount(row.Value);
            if (length > MaximumGroupBackgroundDocumentBytes) throw new ArgumentException("Background document is too large.");
            bytes += length;
        }
        Write(bytes * 3 + 65536, () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                RequireBoundAccount(accountId);
                _connection.Execute("BEGIN IMMEDIATE");
                try
                {
                    if (!string.Equals(ReadGroupBackgroundDocumentCore(expectedKey), previous, StringComparison.Ordinal))
                        throw new InvalidOperationException("Group background changed. Reload before saving.");
                    foreach (var row in rows)
                        _connection.Execute("INSERT INTO app_state VALUES(?,?) ON CONFLICT(name) DO UPDATE SET payload=excluded.payload", row.Key, row.Value);
                    // The entire page is durable now. Remove only its superseded read nodes
                    // in the same transaction so an interrupted commit keeps them available.
                    if (readPrefix is not null)
                        _connection.Execute("DELETE FROM app_state WHERE name >= ? AND name < ? AND length(name)=?",
                            readPrefix, readPrefix[..^1] + "0", readPrefix.Length + 64);
                    _connection.Execute("COMMIT");
                }
                catch { _connection.Execute("ROLLBACK"); throw; }
            }
            return true;
        });
    }

    private string? ReadGroupBackgroundDocumentCore(string key)
    {
        var row = _connection.Query("SELECT CASE WHEN length(CAST(payload AS BLOB)) BETWEEN 1 AND ? THEN payload END FROM app_state WHERE name=?",
            MaximumGroupBackgroundDocumentBytes, key).FirstOrDefault();
        return row is null ? null : row[0] ?? throw new InvalidDataException("Invalid group background storage size.");
    }

    private static string GroupBackgroundKey(string accountId, string groupId, string document)
    {
        ConversationRef.RequireQqId(accountId, nameof(accountId));
        ConversationRef.RequireQqId(groupId, nameof(groupId));
        if (string.IsNullOrWhiteSpace(document) || document.Length > 100 ||
            document.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '/'))
            throw new ArgumentException("Invalid background document key.", nameof(document));
        return "group-background/v1:" + accountId + ":" + groupId + ":" + document;
    }
}
