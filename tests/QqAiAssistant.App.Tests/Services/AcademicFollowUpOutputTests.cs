using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicFollowUpOutputTests
{
    [Fact]
    public async Task APausedWorkerLeavesPendingLegacyScheduleRepairUntouched()
    {
        const string account = "10001";
        const string group = "10002";
        var started = new DateTimeOffset(2026, 11, 20, 4, 0, 0, TimeSpan.Zero);
        var source = new AcademicSource("notice", group, "合成通知群", started.AddMinutes(1));
        var path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"academic-follow-up-{Guid.NewGuid():N}.db");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(path, key);
            archive.BindAccount(account);
            var store = new AcademicWorkflowStore(archive, account);
            store.Enable([group], started);
            Assert.True(store.Enqueue(source));
            var candidate = new AcademicCandidate("夜间观测", AcademicItemKind.Event, "夜间观测定于11月26日23:30–00:30。",
                Date: new(2026, 11, 26), Time: new(23, 30));
            store.Apply(Assert.Single(store.GetDueJobs(source.SentAtUtc, 1)), [candidate], source.SentAtUtc);
            var before = Assert.Single(store.GetScheduleRepairItems([group])!);
            store.Disable();

            var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
            typeof(LiveDesktopSession).GetField("_archive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, archive);
            await using var controller = new AcademicWorkflowController(session, null!, _ => Task.CompletedTask);
            controller.SetContext(account, [new(group, "合成通知群")]);
            var process = typeof(AcademicWorkflowController).GetMethod("ProcessAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.False(await Assert.IsAssignableFrom<Task<bool>>(process.Invoke(controller, [CancellationToken.None])));

            var reopened = new AcademicWorkflowStore(archive, account);
            Assert.False(reopened.Snapshot(includeTimetableItems: false).Enabled);
            Assert.Equal(before.Value, Assert.Single(reopened.GetScheduleRepairItems([group])!).Value);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(path + suffix);
        }
    }
}
