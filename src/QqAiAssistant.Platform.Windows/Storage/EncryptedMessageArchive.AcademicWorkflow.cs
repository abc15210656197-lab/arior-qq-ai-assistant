using System.Text;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed record ArchiveAcademicWorkflowJob(string MessageId, long SentUtcTicks, string? PendingPayload);

public sealed partial class EncryptedMessageArchive
{
    public const int MaximumAcademicWorkflowBytes = 16 * 1024 * 1024;
    private const int MaximumAcademicJobBytes = 4096;
    private const int MaximumAcademicJobRows = 60000;

    /// <summary>The academic workflow shares the account-bound, encrypted archive.</summary>
    public (string? State, IReadOnlyList<ArchiveAcademicWorkflowJob> Jobs) ReadAcademicWorkflowState(string accountId)
    {
        accountId = ConversationRef.RequireQqId(accountId, nameof(accountId));
        lock (_sync)
        {
            ThrowIfDisposed();
            RequireBoundAccount(accountId);
            var state = ReadAcademicWorkflowStateCore(accountId);
            if (state is null) return (null, []);
            var jobs = _connection.Query("SELECT message_id,sent_ticks,pending_payload FROM academic_workflow_jobs WHERE account_id=? LIMIT ?",
                accountId, MaximumAcademicJobRows + 1);
            if (jobs.Count > MaximumAcademicJobRows)
                throw new InvalidDataException("Academic workflow jobs exceed their storage limit.");
            return (state, jobs.Select(row => new ArchiveAcademicWorkflowJob(row[0]!, ParseLong(row[1]!), row[2])).ToArray());
        }
    }

    public void WriteAcademicWorkflowState(string accountId, string? previous, string payload,
        IReadOnlyList<ArchiveAcademicWorkflowJob> upserts, IReadOnlyList<string> removed)
    {
        accountId = ConversationRef.RequireQqId(accountId, nameof(accountId));
        ArgumentException.ThrowIfNullOrEmpty(payload);
        var bytes = Encoding.UTF8.GetByteCount(payload);
        if (bytes > MaximumAcademicWorkflowBytes)
            throw new ArgumentException("Academic workflow state exceeds its storage limit.", nameof(payload));
        if (upserts.Count > MaximumAcademicJobRows || removed.Count > MaximumAcademicJobRows)
            throw new ArgumentException("Academic workflow job changes exceed their storage limit.");
        var jobBytes = 0L;
        foreach (var job in upserts)
        {
            ValidateAcademicJobId(job.MessageId);
            if (job.SentUtcTicks is <= 0 or > 3155378975999999999)
                throw new ArgumentException("Invalid academic job timestamp.");
            var payloadBytes = job.PendingPayload is null ? 0 : Encoding.UTF8.GetByteCount(job.PendingPayload);
            if (payloadBytes > MaximumAcademicJobBytes)
                throw new ArgumentException("Academic workflow job exceeds its storage limit.");
            jobBytes += payloadBytes + 256L;
        }
        foreach (var id in removed) ValidateAcademicJobId(id);
        Write(bytes * 3L + jobBytes * 4L + 65536, () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                RequireBoundAccount(accountId);
                _connection.Execute("BEGIN IMMEDIATE");
                try
                {
                    if (!string.Equals(ReadAcademicWorkflowStateCore(accountId), previous, StringComparison.Ordinal))
                        throw new InvalidOperationException("Academic workflow state changed. Reload it before writing.");
                    if (previous is null)
                        _connection.Execute("CREATE TABLE IF NOT EXISTS academic_workflow_jobs(account_id TEXT NOT NULL,message_id TEXT NOT NULL,sent_ticks INTEGER NOT NULL,pending_payload TEXT,PRIMARY KEY(account_id,message_id))");
                    foreach (var id in removed)
                        _connection.Execute("DELETE FROM academic_workflow_jobs WHERE account_id=? AND message_id=?", accountId, id);
                    foreach (var job in upserts)
                        _connection.Execute("INSERT INTO academic_workflow_jobs VALUES(?,?,?,?) ON CONFLICT(account_id,message_id) DO UPDATE SET sent_ticks=excluded.sent_ticks,pending_payload=excluded.pending_payload",
                            accountId, job.MessageId, job.SentUtcTicks, job.PendingPayload);
                    _connection.Execute("INSERT INTO app_state VALUES(?,?) ON CONFLICT(name) DO UPDATE SET payload=excluded.payload",
                        AcademicWorkflowKey(accountId), payload);
                    _connection.Execute("COMMIT");
                }
                catch { _connection.Execute("ROLLBACK"); throw; }
            }
            return true;
        });
    }

    private string? ReadAcademicWorkflowStateCore(string accountId)
    {
        var key = AcademicWorkflowKey(accountId);
        var size = _connection.Query("SELECT length(CAST(payload AS BLOB)) FROM app_state WHERE name=?", key).FirstOrDefault();
        if (size is null) return null;
        if (size[0] is not { } length || ParseLong(length) is < 1 or > MaximumAcademicWorkflowBytes)
            throw new InvalidDataException("Invalid academic workflow state size.");
        return _connection.Query("SELECT payload FROM app_state WHERE name=?", key)[0][0];
    }

    private static string AcademicWorkflowKey(string accountId) => "academic-workflow/v1:" + accountId;

    private static void ValidateAcademicJobId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 160 || id.Any(char.IsControl))
            throw new ArgumentException("Invalid academic job identity.", nameof(id));
    }
}
