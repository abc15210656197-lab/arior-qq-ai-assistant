using System.Reflection;
using System.Runtime.CompilerServices;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;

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
