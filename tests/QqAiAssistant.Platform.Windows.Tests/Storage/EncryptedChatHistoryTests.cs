using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

/// <summary>Only synthetic payloads in an isolated managed D-drive directory.</summary>
public sealed class EncryptedChatHistoryTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 23, 0, 0, 0, TimeSpan.Zero);
    private const string Account = "10001";

    [Fact]
    public void CompletedHistorySurvivesReopenAndDatabaseContainsNoPlaintextQuestion()
    {
        using var fixture = new Fixture();
        var session = Guid.NewGuid().ToString("N");
        var turn = Guid.NewGuid().ToString("N");
        const string payload = "{\"question\":\"SYNTHETIC_PRIVATE_QUESTION_73DF\",\"answer\":\"合成答案\"}";
        using (var archive = fixture.Open())
        {
            archive.BindAccount(Account);
            archive.SaveChatHistoryTurn(Account, session, "合成历史标题", Start, Start.AddMinutes(1), turn, payload);
        }
        using (var reopened = fixture.Open())
        {
            Assert.Equal(session, Assert.Single(reopened.ListChatHistorySessions(Account)).SessionId);
            Assert.Equal(payload, Assert.Single(reopened.ReadChatHistoryTurns(Account, session).Turns).Payload);
        }
        Assert.DoesNotContain("SYNTHETIC_PRIVATE_QUESTION_73DF", Encoding.UTF8.GetString(File.ReadAllBytes(fixture.PathName)), StringComparison.Ordinal);
    }

    [Fact]
    public void SeparateProgressSurvivesReopenAndAnOldWriterInvalidatesIt()
    {
        using var fixture = new Fixture();
        var session = Guid.NewGuid().ToString("N");
        var turn = Guid.NewGuid().ToString("N");
        const string oldShape = "{\"answer\":\"SYNTHETIC_FIRST_ANSWER\"}";
        const string progress = "{\"syntheticProgress\":\"SYNTHETIC_PROGRESS_41AA\"}";
        using (var archive = fixture.Open())
        {
            archive.BindAccount(Account);
            archive.SaveChatHistoryTurn(Account, session, "合成进度", Start, Start, turn, oldShape, progress);
        }

        Assert.DoesNotContain("SYNTHETIC_PROGRESS_41AA", Encoding.UTF8.GetString(File.ReadAllBytes(fixture.PathName)), StringComparison.Ordinal);
        using var reopened = fixture.Open();
        var restored = Assert.Single(reopened.ReadChatHistoryTurns(Account, session).Turns);
        Assert.Equal(oldShape, restored.Payload);
        Assert.Equal(progress, restored.ProgressPayload);
        using (var oldWriter = fixture.Connection())
        {
            Assert.Equal(oldShape, Assert.Single(oldWriter.Query("SELECT payload FROM chat_turns"))[0]);
            // This is the old binary's write against the same existing table.
            const string edited = "{\"answer\":\"SYNTHETIC_EDITED_ANSWER\"}";
            oldWriter.Execute("""
                INSERT INTO chat_turns(session_id,turn_id,payload,payload_bytes) VALUES(?,?,?,?)
                ON CONFLICT(session_id,turn_id) DO UPDATE SET payload=excluded.payload,payload_bytes=excluded.payload_bytes
                """, session, turn, edited, Encoding.UTF8.GetByteCount(edited));
            Assert.Empty(oldWriter.Query("SELECT payload FROM chat_turn_progress"));
            var editedTurn = Assert.Single(reopened.ReadChatHistoryTurns(Account, session).Turns);
            Assert.Equal(restored.Sequence, editedTurn.Sequence);
            Assert.Equal(edited, editedTurn.Payload);
            Assert.Null(editedTurn.ProgressPayload);

            reopened.SaveChatHistoryTurn(Account, session, "合成进度", Start, Start, turn, edited, progress);
            Assert.Single(oldWriter.Query("SELECT payload FROM chat_turn_progress"));
            oldWriter.Execute("DELETE FROM chat_turns WHERE sequence=?", restored.Sequence);
            Assert.Empty(oldWriter.Query("SELECT payload FROM chat_turn_progress"));
        }
    }

    [Fact]
    public void ProgressCountsAgainstTheExistingQuotaAndLimitViolationLeavesTheSavedTurnIntact()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var session = Guid.NewGuid().ToString("N");
        var turn = Guid.NewGuid().ToString("N");
        const string answer = "{\"ok\":true}";
        const string progress = "{\"batch\":2}";
        archive.SaveChatHistoryTurn(Account, session, "合成额度", Start, Start, turn, answer, progress);
        using var connection = fixture.Connection();
        var bytes = Encoding.UTF8.GetByteCount(answer);
        connection.Execute("UPDATE chat_turns SET payload_bytes=?", EncryptedMessageArchive.MaximumChatHistoryBytes - bytes);
        Assert.Throws<ChatHistoryLimitException>(() =>
            archive.SaveChatHistoryTurn(Account, session, "合成额度", Start, Start, Guid.NewGuid().ToString("N"), answer));
        connection.Execute("UPDATE chat_turns SET payload_bytes=?", bytes);
        var intact = Assert.Single(archive.ReadChatHistoryTurns(Account, session).Turns);
        Assert.Equal(progress, intact.ProgressPayload);
        Assert.Equal(bytes + Encoding.UTF8.GetByteCount(progress), archive.ReadStorageMetadata(Account).ChatBytes);
    }

    [Fact]
    public void UpdatingPendingTurnDoesNotDuplicateOrChangeItsPagingSequence()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var session = Guid.NewGuid().ToString("N"); var turn = Guid.NewGuid().ToString("N");
        archive.SaveChatHistoryTurn(Account, session, "合成问题", Start, Start, turn, "{\"state\":\"pending\"}");
        var sequence = Assert.Single(archive.ReadChatHistoryTurns(Account, session).Turns).Sequence;
        archive.SaveChatHistoryTurn(Account, session, "合成问题", Start, Start.AddMinutes(1), turn, "{\"state\":\"completed\"}");
        Assert.Equal(1, Assert.Single(archive.ListChatHistorySessions(Account)).TurnCount);
        Assert.Equal(sequence, Assert.Single(archive.ReadChatHistoryTurns(Account, session).Turns).Sequence);
    }

    [Fact]
    public void PagingIsBoundedChronologicalAndDoesNotLoseOlderTurns()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var session = Guid.NewGuid().ToString("N");
        for (var index = 0; index < 55; index++) archive.SaveChatHistoryTurn(Account, session, "合成分页", Start,
            Start.AddSeconds(index), Guid.NewGuid().ToString("N"), $"{{\"number\":{index}}}");
        var latest = archive.ReadChatHistoryTurns(Account, session, count: 20);
        var middle = archive.ReadChatHistoryTurns(Account, session, latest.OlderSequence, 20);
        var oldest = archive.ReadChatHistoryTurns(Account, session, middle.OlderSequence, 20);
        Assert.Equal(20, latest.Turns.Count); Assert.Equal(20, middle.Turns.Count); Assert.Equal(15, oldest.Turns.Count);
        Assert.Null(oldest.OlderSequence);
        Assert.Equal(55, oldest.Turns.Concat(middle.Turns).Concat(latest.Turns).Select(turn => turn.TurnId).Distinct().Count());
        Assert.True(oldest.Turns.Last().Sequence < middle.Turns.First().Sequence);
        Assert.True(middle.Turns.Last().Sequence < latest.Turns.First().Sequence);
    }

    [Fact]
    public void CrossAccountReadsAndWritesFailWithoutChangingExistingHistory()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var session = Guid.NewGuid().ToString("N"); var turn = Guid.NewGuid().ToString("N");
        archive.SaveChatHistoryTurn(Account, session, "合成历史", Start, Start, turn, "{\"ok\":true}");
        Assert.Throws<InvalidOperationException>(() => archive.ListChatHistorySessions("20002"));
        Assert.Throws<InvalidOperationException>(() => archive.ReadChatHistoryTurns("20002", session));
        Assert.Throws<InvalidOperationException>(() => archive.SaveChatHistoryTurn("20002", session, "合成历史", Start, Start, turn, "{\"bad\":true}"));
        Assert.Equal("{\"ok\":true}", Assert.Single(archive.ReadChatHistoryTurns(Account, session).Turns).Payload);
    }

    [Fact]
    public void CorruptLengthMetadataIsRejectedBeforeLoadingPayload()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var session = Guid.NewGuid().ToString("N");
        archive.SaveChatHistoryTurn(Account, session, "合成历史", Start, Start, Guid.NewGuid().ToString("N"), "{\"ok\":true}");
        using (var connection = fixture.Connection()) connection.Execute("UPDATE chat_turns SET payload_bytes=1");
        Assert.Throws<InvalidDataException>(() => archive.ReadChatHistoryTurns(Account, session));
    }

    [Fact]
    public void TotalBudgetRefusesNewWriteWithoutDeletingAnyExistingTurn()
    {
        using var fixture = new Fixture(); using var archive = fixture.Open(); archive.BindAccount(Account);
        var session = Guid.NewGuid().ToString("N"); const string payload = "{\"ok\":true}";
        archive.SaveChatHistoryTurn(Account, session, "合成历史", Start, Start, Guid.NewGuid().ToString("N"), payload);
        using (var connection = fixture.Connection()) connection.Execute("UPDATE chat_turns SET payload_bytes=?", EncryptedMessageArchive.MaximumChatHistoryBytes);
        var limit = Assert.Throws<ChatHistoryLimitException>(() => archive.SaveChatHistoryTurn(Account, session, "合成历史", Start, Start,
            Guid.NewGuid().ToString("N"), "{\"new\":true}"));
        // The shared write gate latches all archive writes read-only on IOException.
        Assert.IsNotAssignableFrom<IOException>(limit);
        using (var connection = fixture.Connection()) connection.Execute("UPDATE chat_turns SET payload_bytes=?", Encoding.UTF8.GetByteCount(payload));
        Assert.Equal(payload, Assert.Single(archive.ReadChatHistoryTurns(Account, session).Turns).Payload);
        Assert.Equal(1, Assert.Single(archive.ListChatHistorySessions(Account)).TurnCount);
    }

    private sealed class Fixture : IDisposable
    {
        private const string Parent = @"D:\QQ-AI-Assistant\Temp\encrypted-archive-tests";
        private readonly string _directory = System.IO.Path.Combine(Parent, Guid.NewGuid().ToString("N"));
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        public string PathName => System.IO.Path.Combine(_directory, "chat-tests.db");
        public Fixture()
        {
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), _directory);
            Directory.CreateDirectory(_directory);
        }
        public EncryptedMessageArchive Open() => EncryptedMessageArchive.OpenForTests(PathName, _key);
        public EncryptedSqliteConnection Connection() => new(PathName, _key);
        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(_key);
            var resolved = System.IO.Path.GetFullPath(_directory);
            if (!string.Equals(System.IO.Path.GetDirectoryName(resolved), Parent, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException();
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), resolved);
            if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
        }
    }
}
