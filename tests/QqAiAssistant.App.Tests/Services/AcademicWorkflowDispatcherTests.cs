using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicWorkflowDispatcherTests
{
    [Fact]
    public async Task IgnoringAnItemReturnsToTheCallerWhileTheWorkflowLockIsHeld()
    {
        var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
        await using var controller = new AcademicWorkflowController(session, null!, _ => Task.CompletedTask);
        var gateField = typeof(AcademicWorkflowController).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic);
        var gate = Assert.IsType<Lock>(gateField?.GetValue(controller));

        var operation = RequestIgnoreWhileLocked(controller, gate);

        // With no account bound, the worker must reject the change after it acquires the lock.
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await operation.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task IdleProcessPassDoesNotRaiseChangedUnlessRefreshCompleted()
    {
        const string account = "10001";
        var dbPath = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "academic-controller-idle-" + Guid.NewGuid().ToString("N") + ".db");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(dbPath, key);
            archive.BindAccount(account);
            var store = new AcademicWorkflowStore(archive, account);
            store.Enable(["g1"], DateTimeOffset.UtcNow.AddHours(-1));
            store.SeedPreview([], store.Snapshot(includeTimetableItems: false).AuthorizationVersion);
            store.ConfirmPreview();

            var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
            typeof(LiveDesktopSession).GetField("_archive", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(session, archive);
            await using var controller = new AcademicWorkflowController(session, null!, _ => Task.CompletedTask,
                readWorkspaceMemory: () => null, deferBackgroundWorkers: true);
            controller.SetContext(account, [new AcademicDrawerGroup("g1", "合成课程群")]);

            var changed = 0;
            controller.Changed += () => Interlocked.Increment(ref changed);
            var processAsync = typeof(AcademicWorkflowController).GetMethod("ProcessAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            // First pass initializes archive reconciliation checkpoint if needed; subsequent idle passes must emit zero Changed events.
            _ = await (Task<bool>)processAsync.Invoke(controller, [CancellationToken.None])!;
            Volatile.Write(ref changed, 0);
            Assert.False(await (Task<bool>)processAsync.Invoke(controller, [CancellationToken.None])!);
            Assert.False(await (Task<bool>)processAsync.Invoke(controller, [CancellationToken.None])!);
            Assert.Equal(0, Volatile.Read(ref changed));

            // Completing an explicit refresh must still emit Changed so the drawer clears IsRefreshing and shows the notice.
            typeof(AcademicWorkflowController).GetField("_refreshRequested", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(controller, true);
            Assert.False(await (Task<bool>)processAsync.Invoke(controller, [CancellationToken.None])!);
            Assert.Equal(1, Volatile.Read(ref changed));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            foreach (var suffix in new[] { string.Empty, "-wal", "-shm", "-journal" })
                if (File.Exists(dbPath + suffix)) File.Delete(dbPath + suffix);
        }
    }

    private static Task RequestIgnoreWhileLocked(AcademicWorkflowController controller, Lock gate)
    {
        using var held = gate.EnterScope();
        var returned = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(() => returned.SetResult(
            controller.SetItemDispositionAsync("synthetic-item", AcademicItemDisposition.Unrelated)));

        var operation = returned.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Assert.False(operation.IsCompleted);
        return operation;
    }
}
