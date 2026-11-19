using System.Security.Cryptography;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class PersonalMemoryMigrationTests
{
    private const string Account = "10001";
    private static readonly AcademicProfile Legacy = new("合成旧称呼", "合成大学", null, "2026级", "技科9班",
        [new("线性代数", "2班", "合成教师"), new("鼓楼排球初级14", "14班")]);

    [Fact]
    public void Completed_migration_survives_reopen_and_never_readds_deleted_courses_or_changes_original_data()
    {
        using var fixture = new Fixture();
        string document = "# 个人资料\n称呼：合成手写称呼\n其他课程包括：\n";
        string? itemId;
        using (var archive = fixture.Open())
        {
            var store = new AcademicWorkflowStore(archive, Account);
            store.SaveProfile(Legacy);
            store.SaveManual(null, new("原日程", AcademicItemKind.Task, ""));
            itemId = Assert.Single(store.Snapshot().Items).Id;
            store.ReplaceTimetable("term", "合成学期", "https://jw.nju.edu.cn/synthetic",
                [new("鼓楼排球初级14", new(2026, 11, 13), new(8, 0), new(10, 0), ClassCode: "14班")],
                DateTimeOffset.Parse("2026-11-13T00:00:00Z"));
            Assert.Equal(PersonalMemoryMigrationResult.Completed, store.MergeLegacyPersonalMemory(Account, false,
                () => document, (next, expected) => CompareExchange(ref document, next, expected)));
            Assert.Contains("合成手写称呼", document);
            Assert.DoesNotContain("合成旧称呼", document);
            Assert.Contains("线性代数", document);
            Assert.DoesNotContain("14班", document);
            Assert.DoesNotContain("初级14", document);
            Assert.Equal("2班", store.ReadProfile().Courses[0].Section);
            var timetable = Assert.Single(store.Snapshot().Timetables ?? []);
            Assert.Equal("鼓楼排球初级14", Assert.Single(timetable.Occurrences).Course);
            Assert.Equal("14班", Assert.Single(timetable.Occurrences).ClassCode);
        }
        document = "我已自行重写全部个人资料。";
        using var reopened = fixture.Open();
        var restored = new AcademicWorkflowStore(reopened, Account);
        Assert.Equal(PersonalMemoryMigrationResult.AlreadyCompleted,
            restored.MergeLegacyPersonalMemory(Account, false,
                () => throw new InvalidOperationException("Completed migrations must not read the document."),
                (_, _) => throw new InvalidOperationException("Completed migrations must not write the document.")));
        Assert.Equal("我已自行重写全部个人资料。", document);
        Assert.Contains(restored.Snapshot().Items, item => item.Id == itemId);
        Assert.Equal("14班", restored.ReadProfile().Courses[1].Section);
    }

    [Fact]
    public void Cas_conflict_rereads_external_edits_before_merging()
    {
        using var fixture = new Fixture();
        using var archive = fixture.Open();
        var store = new AcademicWorkflowStore(archive, Account);
        store.SaveProfile(Legacy);
        var document = "其他课程包括：";
        var writes = 0;
        var result = store.MergeLegacyPersonalMemory(Account, false, () => document, (next, expected) =>
        {
            if (++writes == 1)
            {
                document = "称呼：外部编辑的新称呼\n其他课程包括：\n提醒：11月14日保留这个日期。";
                return false;
            }
            return CompareExchange(ref document, next, expected);
        });
        Assert.Equal(PersonalMemoryMigrationResult.Completed, result);
        Assert.Equal(2, writes);
        Assert.Contains("外部编辑的新称呼", document);
        Assert.DoesNotContain("合成旧称呼", document);
        Assert.Contains("11月14日", document);
    }

    [Fact]
    public void Unresolved_cas_conflict_does_not_mark_the_migration_complete()
    {
        using var fixture = new Fixture();
        using var archive = fixture.Open();
        var store = new AcademicWorkflowStore(archive, Account);
        store.SaveProfile(Legacy);
        var document = "其他课程包括：";
        var writes = 0;
        Assert.Equal(PersonalMemoryMigrationResult.RetryNeeded, store.MergeLegacyPersonalMemory(Account, false,
            () => document, (_, _) => { writes++; return false; }));
        Assert.Equal(3, writes);
        Assert.Equal("其他课程包括：", document);
        Assert.Equal(PersonalMemoryMigrationResult.Completed, store.MergeLegacyPersonalMemory(Account, false,
            () => document, (next, expected) => CompareExchange(ref document, next, expected)));
    }

    [Theory]
    [InlineData(Account, true)]
    [InlineData("99999", false)]
    public void Dirty_editor_or_changed_account_never_reads_writes_or_marks_completed(string expectedAccount,
        bool dirty)
    {
        using var fixture = new Fixture();
        using var archive = fixture.Open();
        var store = new AcademicWorkflowStore(archive, Account);
        store.SaveProfile(Legacy);
        Assert.Equal(dirty ? PersonalMemoryMigrationResult.DeferredForDraft : PersonalMemoryMigrationResult.ContextChanged,
            store.MergeLegacyPersonalMemory(expectedAccount, dirty,
            () => throw new InvalidOperationException("The pending editor/account must not be read."),
            (_, _) => throw new InvalidOperationException("The pending editor/account must not be written.")));
        var document = "其他课程包括：";
        Assert.Equal(PersonalMemoryMigrationResult.Completed, store.MergeLegacyPersonalMemory(Account, false,
            () => document, (next, previous) => CompareExchange(ref document, next, previous)));
    }

    [Fact]
    public void Retry_after_document_commit_before_completion_journal_does_not_duplicate_the_merge()
    {
        using var fixture = new Fixture();
        using var archive = fixture.Open();
        var store = new AcademicWorkflowStore(archive, Account);
        store.SaveProfile(Legacy);
        var document = "称呼：合成手写称呼\n其他课程包括：";
        Assert.Throws<IOException>(() => store.MergeLegacyPersonalMemory(Account, false, () => document, (next, _) =>
        {
            document = next;
            throw new IOException("Synthetic interruption after document commit.");
        }));
        var committed = document;
        Assert.Equal(PersonalMemoryMigrationResult.Completed, store.MergeLegacyPersonalMemory(Account, false,
            () => document, (next, expected) => CompareExchange(ref document, next, expected)));
        Assert.Equal(committed, document);
    }

    private static bool CompareExchange(ref string document, string next, string expected)
    {
        if (document != expected) return false;
        document = next;
        return true;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"personal-memory-test-{Guid.NewGuid():N}.db");
        internal EncryptedMessageArchive Open()
        {
            var archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            archive.BindAccount(Account);
            return archive;
        }
        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }
}
