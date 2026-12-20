using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicScheduleProposalControllerTests
{
    [Fact]
    public async Task ReviewingACandidateUsesCurrentSourceVisibilityAndPersistsTheUsersCorrection()
    {
        const string account = "10001";
        const string group = "proposal-source";
        var now = new DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);
        var day = new DateOnly(2026, 11, 25);
        var path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"academic-proposal-controller-{Guid.NewGuid():N}.db");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(path, key);
            archive.BindAccount(account);
            var store = new AcademicWorkflowStore(archive, account);
            store.Enable([group], now);
            var source = new AcademicSource("notice", group, "测试群", now.AddMinutes(1));
            var evidence = new AcademicScheduleEvidence(source, "两份安排对开始时刻的说明不同。");
            var proposal = new AcademicScheduleProposal(false, "成果展", day, new(14, 0), new(15, 0), "展览厅", evidence,
                "两份安排的时刻冲突。");
            var value = new AcademicCandidate("成果展", AcademicItemKind.Event, evidence.Quote)
                { ScheduleProposals = [proposal] };
            Assert.True(store.Enqueue(source));
            store.Apply(Assert.Single(store.GetDueJobs(source.SentAtUtc, 1)), [value], source.SentAtUtc);
            var id = Assert.Single(store.Snapshot(false).Items).Id;

            var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
            typeof(LiveDesktopSession).GetField("_archive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, archive);
            await using var controller = new AcademicWorkflowController(session, null!, _ => Task.CompletedTask, deferBackgroundWorkers: true);
            IAcademicDrawerSource drawer = controller;
            var corrected = new AcademicDrawerDraft(id, "成果展", AcademicItemKind.Event, null, day,
                new(16, 0), "礼堂", null, new(17, 0));
            controller.SetContext(account, []);
            await Assert.ThrowsAsync<InvalidOperationException>(() => drawer.ResolveScheduleProposalAsync(id, proposal.Id, true, corrected));
            controller.SetContext(account, [new(group, "测试群")]);
            var gate = (Lock)typeof(AcademicWorkflowController).GetField("_gate",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(controller)!;
            await SubmitWhileWorkflowIsBusy(gate, () => drawer.ResolveScheduleProposalAsync(id, proposal.Id, true, corrected));

            var reopened = Assert.Single(new AcademicWorkflowStore(archive, account).Snapshot(false).Items);
            Assert.Equal(corrected.Date, reopened.Value.Date);
            Assert.Equal(corrected.Time, reopened.Value.Time);
            Assert.Equal(corrected.EndTime, reopened.Value.EndTime);
            Assert.Equal(corrected.Location, reopened.Value.Location);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(path + suffix);
        }
    }

    private static Task SubmitWhileWorkflowIsBusy(Lock gate, Func<Task> submit)
    {
        using var held = gate.EnterScope();
        var submitted = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(() => submitted.SetResult(submit()));
        // The UI receives an unfinished task even while another part of the workflow holds its lock.
        var operation = submitted.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Assert.False(operation.IsCompleted);
        return operation;
    }
}
