using System.Globalization;
using System.Security.Cryptography;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.Platform.Windows.Storage;

public enum ArchiveConflictField { Identity, Conversation, Sender, ServerTime, ElementCount, Position, Kind, Text, Attribute }
public enum ArchiveConflictAttributeField { File, FileId, Size, BusId, Url, NativeId, MessageId, TargetId, ForwardId, SegmentType, OtherAttribute }
public sealed record ArchiveConflictDifference(ArchiveConflictField Field, MessageElementKind? ElementKind,
    ArchiveConflictAttributeField? AttributeField, int Count, bool ResourceLocationOnly);
public enum ArchiveSourcePlaceholder { None, EmptyMessage, UnparsedSegment, MergedForward, Other }
public sealed record ArchiveConflictElementTransition(MessageElementKind StoredKind, MessageElementKind IncomingKind,
    ArchiveSourcePlaceholder StoredPlaceholder, ArchiveSourcePlaceholder IncomingPlaceholder, int Count);
public sealed record ArchiveConflictDiagnosticResult(int ComparedMessages, int FoundMessages, int MissingMessages,
    int MatchingCoreMessages, int CoreConflictMessages, int ResourceLocationOnlyMessages,
    IReadOnlyList<ArchiveConflictDifference> Differences)
{
    public IReadOnlyList<ArchiveConflictElementTransition> ElementTransitions { get; init; } =
        Array.Empty<ArchiveConflictElementTransition>();
}

/// <summary>Read-only local comparison. Its public result contains only fixed enums and aggregate counts.</summary>
public sealed class ArchiveConflictDiagnostics : IDisposable
{
    private const long MaximumDatabaseBytes = 16L * 1024 * 1024 * 1024;
    private const long MaximumPayloadBytes = 8L * 1024 * 1024;
    private const long MaximumBatchPayloadBytes = 64L * 1024 * 1024;
    private readonly Lock _sync = new();
    private readonly EncryptedSqliteConnection _connection;
    private readonly string _accountId;
    private bool _disposed;

    private ArchiveConflictDiagnostics(EncryptedSqliteConnection connection, string accountId)
    {
        _connection = connection;
        _accountId = accountId;
    }

    public static ArchiveConflictDiagnostics Open(VerifiedRuntimeLayout runtime, string expectedAccountId)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ValidateAccount(expectedAccountId);
        byte[]? key = null;
        byte[]? protectedKey = null;
        try
        {
            if (!runtime.Root.Equals(FixedRuntimeLayout.ProductionRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException();
            var databasePath = Path.Combine(runtime.Database, "messages.db");
            var keyPath = Path.Combine(runtime.State, "archive-key.dpapi");
            ValidatePaths(runtime.Layout, databasePath, keyPath);
            using (var keyStream = new FileStream(keyPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (keyStream.Length is < 32 or > 4096) throw new InvalidDataException();
                protectedKey = new byte[(int)keyStream.Length];
                keyStream.ReadExactly(protectedKey);
            }
            key = WindowsProtectedSecret.Unprotect(protectedKey);
            if (key.Length != 32) throw new CryptographicException();
            return OpenConnection(databasePath, key, expectedAccountId);
        }
        catch (Exception)
        {
            // Never propagate file paths, source values, native errors or an inner exception.
            throw new InvalidOperationException("The existing bound archive could not be opened for read-only diagnostics.");
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            if (protectedKey is not null) CryptographicOperations.ZeroMemory(protectedKey);
        }
    }

    internal static ArchiveConflictDiagnostics OpenForTests(string path, byte[] key, string expectedAccountId)
    {
        ValidateAccount(expectedAccountId);
        ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), path);
        return OpenConnection(path, key, expectedAccountId);
    }

    private static ArchiveConflictDiagnostics OpenConnection(string path, byte[] key, string expectedAccountId)
    {
        EncryptedSqliteConnection? connection = null;
        try
        {
            connection = new EncryptedSqliteConnection(path, key, readOnly: true);
            var version = connection.Query("SELECT version FROM archive_version");
            var account = connection.Query("SELECT account_id FROM archive_account WHERE singleton=1");
            if (version.Count != 1 || version[0][0] != "1" || account.Count != 1 || account[0][0] != expectedAccountId ||
                connection.Query("SELECT count(*) FROM archive_account")[0][0] != "1")
                throw new InvalidDataException();
            return new ArchiveConflictDiagnostics(connection, expectedAccountId);
        }
        catch (Exception)
        {
            connection?.Dispose();
            throw new InvalidOperationException("The existing bound archive could not be opened for read-only diagnostics.");
        }
    }

    /// <summary>
    /// Returns an exact-window, incomplete checkpoint anchor for a local read.
    /// The opaque result must never be included in diagnostic output or logs.
    /// Missing/completed checkpoints return null; invalid anchors never select latest.
    /// </summary>
    public string? ReadHistoryResumeCursor(ConversationRef conversation, DateTimeOffset start, DateTimeOffset end)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        if (conversation.AccountId != _accountId || start == default || end <= start)
            throw new ArgumentException("A matching diagnostic account and positive exact time window are required.");
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var inTransaction = false;
            try
            {
                _connection.Execute("BEGIN");
                inTransaction = true;
                var account = _connection.Query("SELECT account_id FROM archive_account WHERE singleton=1");
                if (account.Count != 1 || account[0][0] != _accountId ||
                    _connection.Query("SELECT count(*) FROM archive_account")[0][0] != "1")
                    throw new InvalidDataException();
                var metadata = _connection.Query(
                    "SELECT length(CAST(older_cursor AS BLOB)),completed FROM history_checkpoints WHERE scope_key=? AND start_ticks=? AND end_ticks=?",
                    conversation.ScopeKey, start.UtcTicks, end.UtcTicks);
                if (metadata.Count > 1 || metadata.Count == 1 && metadata[0][1] is not "0" and not "1")
                    throw new InvalidDataException();
                string? cursor = null;
                if (metadata.Count == 1 && metadata[0][1] == "0")
                {
                    if (!int.TryParse(metadata[0][0], NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) ||
                        bytes is < 1 or > 160)
                        throw new InvalidDataException();
                    var rows = _connection.Query(
                        "SELECT older_cursor FROM history_checkpoints WHERE scope_key=? AND start_ticks=? AND end_ticks=?",
                        conversation.ScopeKey, start.UtcTicks, end.UtcTicks);
                    cursor = rows[0][0];
                    if (cursor is null || cursor.Length is < 1 or > 160 || cursor == "0" ||
                        cursor.Any(character => character < '!' || character > '~'))
                        throw new InvalidDataException();
                }
                _connection.Execute("COMMIT");
                inTransaction = false;
                return cursor;
            }
            catch (Exception)
            {
                if (inTransaction)
                {
                    try { _connection.Execute("ROLLBACK"); }
                    catch (Exception) { /* Only the fixed safe failure leaves this boundary. */ }
                }
                throw new InvalidOperationException("The exact history resume checkpoint is unavailable or invalid.");
            }
        }
    }

    public ArchiveConflictDiagnosticResult Compare(IReadOnlyList<CanonicalMessage> incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        if (incoming.Count > 50)
            throw new ArgumentException("Diagnostics accept no more than fifty incoming messages.", nameof(incoming));
        var captured = incoming.ToArray();
        if (captured.Any(message => message is null || message.Conversation?.AccountId != _accountId))
            throw new ArgumentException("Diagnostic messages must identify the expected account.", nameof(incoming));
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var differences = new Dictionary<DifferenceKey, int>();
            var transitions = new Dictionary<TransitionKey, int>();
            var found = 0;
            var conflicts = 0;
            var resourceOnly = 0;
            long totalBytes = 0;
            var inTransaction = false;
            try
            {
                _connection.Execute("BEGIN");
                inTransaction = true;
                foreach (var message in captured)
                {
                    var lengths = _connection.Query("SELECT length(CAST(payload AS BLOB)) FROM messages WHERE id=?", message.MessageId);
                    if (lengths.Count == 0) continue;
                    var bytes = long.Parse(lengths[0][0]!, CultureInfo.InvariantCulture);
                    totalBytes = checked(totalBytes + bytes);
                    if (bytes is < 1 or > MaximumPayloadBytes || totalBytes > MaximumBatchPayloadBytes)
                        throw new InvalidDataException();
                    var rows = _connection.Query("SELECT payload FROM messages WHERE id=?", message.MessageId);
                    var stored = StoredMessageCodec.Decode(rows[0][0]!);
                    found++;
                    var coreDifferent = false;
                    var locationDifferent = false;
                    void Add(ArchiveConflictField field, MessageElementKind? kind = null,
                        ArchiveConflictAttributeField? attribute = null, bool locationOnly = false)
                    {
                        var key = new DifferenceKey(field, kind, attribute, locationOnly);
                        differences[key] = differences.GetValueOrDefault(key) + 1;
                        if (locationOnly) locationDifferent = true;
                        else coreDifferent = true;
                    }
                    if (stored.Identity != message.Identity || stored.GroupId != message.GroupId) Add(ArchiveConflictField.Identity);
                    if (stored.Conversation is not null && stored.Conversation != message.Conversation) Add(ArchiveConflictField.Conversation);
                    if (stored.SenderId != message.SenderId) Add(ArchiveConflictField.Sender);
                    if (stored.ServerTimestampUtc != message.ServerTimestampUtc) Add(ArchiveConflictField.ServerTime);
                    if (stored.Elements.Count != message.Elements.Count) Add(ArchiveConflictField.ElementCount);
                    for (var index = 0; index < Math.Min(stored.Elements.Count, message.Elements.Count); index++)
                    {
                        var first = stored.Elements[index];
                        var second = message.Elements[index];
                        if (first.Kind == MessageElementKind.Unknown || second.Kind == MessageElementKind.Unknown || first.Kind != second.Kind)
                        {
                            var transition = new TransitionKey(first.Kind, second.Kind, ClassifyPlaceholder(first), ClassifyPlaceholder(second));
                            transitions[transition] = transitions.GetValueOrDefault(transition) + 1;
                        }
                        if (first.Position != second.Position) Add(ArchiveConflictField.Position, second.Kind);
                        if (first.Kind != second.Kind) Add(ArchiveConflictField.Kind, second.Kind);
                        if (first.Text != second.Text) Add(ArchiveConflictField.Text, second.Kind);
                        foreach (var attribute in first.Attributes.Keys.Union(second.Attributes.Keys, StringComparer.Ordinal))
                        {
                            var hasFirst = first.Attributes.TryGetValue(attribute, out var firstValue);
                            var hasSecond = second.Attributes.TryGetValue(attribute, out var secondValue);
                            if (hasFirst == hasSecond && firstValue == secondValue) continue;
                            var isLocation = (first.Kind is MessageElementKind.Image or MessageElementKind.File) &&
                                (second.Kind is MessageElementKind.Image or MessageElementKind.File) && attribute == "url";
                            Add(ArchiveConflictField.Attribute, second.Kind, MapAttribute(attribute), isLocation);
                        }
                    }
                    if (coreDifferent) conflicts++;
                    else if (locationDifferent) resourceOnly++;
                }
                _connection.Execute("COMMIT");
                inTransaction = false;
                var output = differences.OrderBy(pair => pair.Key.Field).ThenBy(pair => pair.Key.ElementKind)
                    .ThenBy(pair => pair.Key.AttributeField).ThenBy(pair => pair.Key.ResourceLocationOnly)
                    .Select(pair => new ArchiveConflictDifference(pair.Key.Field, pair.Key.ElementKind,
                        pair.Key.AttributeField, pair.Value, pair.Key.ResourceLocationOnly)).ToArray();
                var transitionOutput = transitions.OrderBy(pair => pair.Key.StoredKind).ThenBy(pair => pair.Key.IncomingKind)
                    .ThenBy(pair => pair.Key.StoredPlaceholder).ThenBy(pair => pair.Key.IncomingPlaceholder)
                    .Select(pair => new ArchiveConflictElementTransition(pair.Key.StoredKind, pair.Key.IncomingKind,
                        pair.Key.StoredPlaceholder, pair.Key.IncomingPlaceholder, pair.Value)).ToArray();
                return new(captured.Length, found, captured.Length - found, found - conflicts, conflicts, resourceOnly,
                    Array.AsReadOnly(output)) { ElementTransitions = Array.AsReadOnly(transitionOutput) };
            }
            catch (Exception)
            {
                if (inTransaction)
                {
                    try { _connection.Execute("ROLLBACK"); }
                    catch (Exception) { /* The only outward error is the fixed diagnostic failure. */ }
                }
                throw new InvalidOperationException("Read-only archive comparison could not be completed.");
            }
        }
    }

    private static ArchiveSourcePlaceholder ClassifyPlaceholder(MessageElement element)
    {
        if (element.Kind != MessageElementKind.Unknown) return ArchiveSourcePlaceholder.None;
        // These are exact fixed literals emitted by OneBotMessageNormalizer.
        // Never include a user/source string or an arbitrary attribute in output.
        return element.Text switch
        {
            "[空消息]" => ArchiveSourcePlaceholder.EmptyMessage,
            "[未解析消息段]" => ArchiveSourcePlaceholder.UnparsedSegment,
            "[合并转发]" => ArchiveSourcePlaceholder.MergedForward,
            _ => ArchiveSourcePlaceholder.Other
        };
    }

    private static ArchiveConflictAttributeField MapAttribute(string attribute) => attribute switch
    {
        "file" => ArchiveConflictAttributeField.File,
        "file_id" => ArchiveConflictAttributeField.FileId,
        "size" => ArchiveConflictAttributeField.Size,
        "busid" => ArchiveConflictAttributeField.BusId,
        "url" => ArchiveConflictAttributeField.Url,
        "native_id" => ArchiveConflictAttributeField.NativeId,
        "message_id" => ArchiveConflictAttributeField.MessageId,
        "target_id" => ArchiveConflictAttributeField.TargetId,
        "forward_id" => ArchiveConflictAttributeField.ForwardId,
        "segment_type" => ArchiveConflictAttributeField.SegmentType,
        _ => ArchiveConflictAttributeField.OtherAttribute
    };

    private static void ValidateAccount(string accountId)
    {
        if (string.IsNullOrEmpty(accountId) || accountId.Length > 20 || accountId.Any(character => character is < '0' or > '9'))
            throw new ArgumentException("The expected diagnostic account is invalid.", nameof(accountId));
    }

    private static void ValidatePaths(FixedRuntimeLayout layout, string databasePath, string keyPath)
    {
        var context = WindowsAcl.CaptureInspectionContext();
        ManagedPathGuard.ValidateExistingPathChain(layout, databasePath);
        ManagedPathGuard.ValidateExistingPathChain(layout, keyPath);
        if (!WindowsAcl.Inspect(layout.Root, context).IsAcceptable) throw new InvalidOperationException();
        foreach (var directory in new[] { Path.Combine(layout.Root, "Data"), layout.Database, layout.State })
            if (!Directory.Exists(directory) || !WindowsAcl.InspectManagedChild(directory, true, context).IsAcceptable)
                throw new InvalidOperationException();
        foreach (var file in new[] { databasePath, keyPath })
            if (!File.Exists(file) || !WindowsAcl.InspectManagedChild(file, false, context).IsAcceptable)
                throw new InvalidOperationException();
        if (new FileInfo(databasePath).Length is < 4096 or > MaximumDatabaseBytes ||
            new FileInfo(keyPath).Length is < 32 or > 4096)
            throw new InvalidDataException();
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var sidecar = databasePath + suffix;
            ManagedPathGuard.ValidateExistingPathChain(layout, sidecar);
            if (File.Exists(sidecar) && (!WindowsAcl.InspectManagedChild(sidecar, false, context).IsAcceptable ||
                    new FileInfo(sidecar).Length > MaximumDatabaseBytes))
                throw new InvalidOperationException();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _connection.Dispose();
        }
    }

    private readonly record struct DifferenceKey(ArchiveConflictField Field, MessageElementKind? ElementKind,
        ArchiveConflictAttributeField? AttributeField, bool ResourceLocationOnly);
    private readonly record struct TransitionKey(MessageElementKind StoredKind, MessageElementKind IncomingKind,
        ArchiveSourcePlaceholder StoredPlaceholder, ArchiveSourcePlaceholder IncomingPlaceholder);
}
