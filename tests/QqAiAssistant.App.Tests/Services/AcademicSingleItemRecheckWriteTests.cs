using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicSingleItemRecheckWriteTests
{
    [Fact]
    public void RecheckRestoresRegistrationWithoutUsingTheSavedEventDateAsADeadline()
    {
        const string account = "10001", group = "20401";
        var now = new DateTimeOffset(2026, 11, 17, 0, 0, 0, TimeSpan.Zero);
        var source = new AcademicSource("signup", group, "通知群", now.AddMinutes(-3));
        const string quote = "观星实习11月19日下午举行，参加者请填写报名表。";
        var day = new DateOnly(2026, 11, 19);
        var evidence = new AcademicScheduleEvidence(source, quote);
        var legacy = new AcademicCandidate("观星实习报名", AcademicItemKind.Task, quote, Date: day,
            ScheduleEvidence: evidence, DateRole: AcademicDateRole.Start);
        var corrected = legacy with
        {
            Date = null, DateRole = AcademicDateRole.Deadline, ScheduleEvidence = null,
            Registration = new("观星实习")
            {
                Sessions = [new(day, null, null, null, "下午", evidence) { Title = "观星实习" }]
            }
        };
        var path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"academic-signup-recheck-{Guid.NewGuid():N}.db");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(path, key);
            archive.BindAccount(account);
            var store = new AcademicWorkflowStore(archive, account);
            store.Enable([group], now.AddDays(-1));
            Assert.True(store.Enqueue(source));
            store.Apply(Assert.Single(store.GetDueJobs(now, 2)), [legacy], now);
            var id = Assert.Single(store.Snapshot(false).Items).Id;
            var groups = new HashSet<string> { group };
            var batch = Assert.IsType<AcademicItemRecheckBatch>(store.GetItemRecheckBatch(id, groups, now));
            var result = store.ApplyItemRecheckBatch(batch, [(Assert.Single(batch.Targets), corrected)], groups, now);
            Assert.Equal(1, result!.Updated);
            var saved = Assert.Single(store.Snapshot(false).Items);
            Assert.Equal(id, saved.Id);
            Assert.Equal(AcademicDateRole.Deadline, saved.Value.DateRole);
            Assert.Null(saved.Value.Date);
            Assert.Equal(day, Assert.Single(saved.GetRegistrationSessions()).Date);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(path + suffix);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void FocusedRecheckPersistsOnlyTheSelectedItem(bool selectRegistration, bool siblingReportedAsBackground)
    {
        const string group = "20401";
        const string account = "10001";
        var now = new DateTimeOffset(2026, 11, 17, 0, 0, 0, TimeSpan.Zero);
        var source = new AcademicSource("one-circular", group, "实习通知", now.AddMinutes(-3));
        IReadOnlySet<string> groups = new HashSet<string> { group };
        var registration = new AcademicCandidate("填写报名表", AcademicItemKind.Task, "希望参加观测实习的同学请填写报名表。")
            { Registration = new("观测实习") };
        var preparation = new AcademicCandidate("预习手册", AcademicItemKind.Task, "请阅读随通知发布的手册，完成入场前的准备。");
        var path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"academic-focused-recheck-{Guid.NewGuid():N}.db");
        var key = RandomNumberGenerator.GetBytes(32);
        string selectedId;
        string siblingId;
        string savedSibling;
        try
        {
            using (var archive = EncryptedMessageArchive.OpenForTests(path, key))
            {
                archive.BindAccount(account);
                var store = new AcademicWorkflowStore(archive, account);
                store.Enable([group], now.AddDays(-1));
                Assert.True(store.Enqueue(source));
                store.Apply(Assert.Single(store.GetDueJobs(now, 2)), [registration, preparation], now);
                var items = store.Snapshot(false).Items;
                var selected = Assert.Single(items, item => (item.Value.Registration is not null) == selectRegistration);
                var sibling = Assert.Single(items, item => item.Id != selected.Id);
                selectedId = selected.Id;
                siblingId = sibling.Id;
                savedSibling = JsonSerializer.Serialize(sibling);

                var cohort = Assert.IsType<AcademicItemRecheckBatch>(store.GetItemRecheckBatch(selectedId, groups, now));
                Assert.Equal(2, cohort.Targets.Count);
                var selectedUpdate = selected.Value with { Location = "报告厅" };
                var siblingUpdate = sibling.Value with { Location = "实习基地" };
                var extraction = new AcademicExtractionResult
                {
                    [source.MessageId] = siblingReportedAsBackground ? [selectedUpdate] : [siblingUpdate, selectedUpdate]
                };
                if (siblingReportedAsBackground) extraction.BackgroundQuotes[source.MessageId] = sibling.Value.Evidence;

                var (batch, match) = AcademicWorkflowController.MatchSingleItemRecheck(cohort, selectedId, extraction[source.MessageId]);
                Assert.False(Assert.Single(batch.Targets).IsOnlyItemForSource);
                var outcome = store.ApplyItemRecheckBatch(batch, [match], groups, now, learningResults: extraction);
                Assert.Equal(1, outcome!.Updated);
                Assert.Equal(0, outcome.Dismissed);
            }
            using var reopened = EncryptedMessageArchive.OpenForTests(path, key);
            reopened.BindAccount(account);
            var persisted = new AcademicWorkflowStore(reopened, account).Snapshot(false).Items;
            Assert.Equal(2, persisted.Count);
            Assert.Equal("报告厅", Assert.Single(persisted, item => item.Id == selectedId).Value.Location);
            Assert.Equal(savedSibling, JsonSerializer.Serialize(Assert.Single(persisted, item => item.Id == siblingId)));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(path + suffix);
        }
    }
}
