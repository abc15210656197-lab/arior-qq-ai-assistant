using System.Text;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed partial class EncryptedMessageArchive
{
    public const int MaximumAcademicClarificationBytes = 16 * 1024 * 1024;

    public string? ReadAcademicClarificationState(string accountId)
    {
        var key = AcademicClarificationKey(accountId);
        lock (_sync)
        {
            ThrowIfDisposed();
            RequireBoundAccount(accountId);
            return ReadAcademicClarificationStateCore(key);
        }
    }

    public void WriteAcademicClarificationState(string accountId, string? previous, string payload)
    {
        var key = AcademicClarificationKey(accountId);
        var bytes = MeasureAcademicClarification(payload);
        Write(bytes * 3L + 65536, () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                RequireBoundAccount(accountId);
                _connection.Execute("BEGIN IMMEDIATE");
                try
                {
                    WriteAcademicClarificationStateCore(key, previous, payload);
                    _connection.Execute("COMMIT");
                }
                catch { _connection.Execute("ROLLBACK"); throw; }
            }
            return true;
        });
    }

    private static int MeasureAcademicClarification(string payload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(payload);
        var bytes = Encoding.UTF8.GetByteCount(payload);
        if (bytes > MaximumAcademicClarificationBytes) throw new ArgumentException("待补充问题及答案已达到存储容量，未保存本次修改。", nameof(payload));
        return bytes;
    }

    private void WriteAcademicClarificationStateCore(string key, string? previous, string payload)
    {
        if (!string.Equals(ReadAcademicClarificationStateCore(key), previous, StringComparison.Ordinal))
            throw new InvalidOperationException("待补充问题已更新，请重新加载后再保存。");
        _connection.Execute("INSERT INTO app_state VALUES(?,?) ON CONFLICT(name) DO UPDATE SET payload=excluded.payload", key, payload);
    }

    private string? ReadAcademicClarificationStateCore(string key)
    {
        var row = _connection.Query("SELECT CASE WHEN length(CAST(payload AS BLOB)) BETWEEN 1 AND ? THEN payload END FROM app_state WHERE name=?",
            MaximumAcademicClarificationBytes, key).FirstOrDefault();
        return row is null ? null : row[0] ?? throw new InvalidDataException("待补充问题及答案的存储大小无效。");
    }

    private static string AcademicClarificationKey(string accountId) =>
        "academic-clarifications/v1:" + ConversationRef.RequireQqId(accountId, nameof(accountId));
}
