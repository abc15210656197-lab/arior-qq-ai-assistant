using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App;

public partial class App
{
    private bool _initializeMemoryRequested;
    private bool _retryFailedMemoryWeekRequested;
    private CancellationTokenSource? _memoryInitializationCancellation;
    private Task _memoryInitializationTask = Task.CompletedTask;

    private void QueueRequestedMemoryInitialization(MainWindow window, MainWindowViewModel viewModel)
    {
        if ((!_initializeMemoryRequested && !_retryFailedMemoryWeekRequested) || !viewModel.IsLive) return;
        var recentRetry = _retryFailedMemoryWeekRequested;
        _initializeMemoryRequested = false;
        _retryFailedMemoryWeekRequested = false;
        _memoryInitializationCancellation = new CancellationTokenSource();
        _memoryInitializationTask = InitializeRequestedMemoryAsync(window, viewModel, recentRetry, _memoryInitializationCancellation.Token);
    }

    private async Task InitializeRequestedMemoryAsync(MainWindow window, MainWindowViewModel viewModel, bool recentRetry, CancellationToken token)
    {
        var receipt = new MemoryInitializationReceipt();
        var launch = Guid.NewGuid();
        var requested = DateTimeOffset.UtcNow;
        var runObserved = 0;
        var finished = 0;
        AcademicWorkflowController? workflow = null;
        HashSet<string> retryGroups = [];
        void Observe(string phase, string? failure = null)
        {
            // GetSnapshot and its documents remain inside the application. Only counts leave in this receipt.
            AcademicDrawerSnapshot? snapshot = null;
            try { snapshot = workflow?.GetSnapshot(); }
            catch (Exception) { /* A closing archive may no longer provide a snapshot. */ }
            if (snapshot?.IsBuildingGroupBackgrounds == true) Interlocked.Exchange(ref runObserved, 1);
            var visible = snapshot?.AllVisibleGroups.Select(group => group.Id).ToHashSet(StringComparer.Ordinal) ?? [];
            var backgrounds = snapshot?.GroupBackgrounds.Where(group => visible.Contains(group.GroupId)).ToArray() ?? [];
            receipt.TryWrite(new(launch, Environment.ProcessId, requested, DateTimeOffset.UtcNow, phase,
                Volatile.Read(ref runObserved) != 0, visible.Count, backgrounds.Length,
                backgrounds.Count(group => group.IsComplete), backgrounds.Count(group => group.UpdatedAtUtc >= requested),
                backgrounds.Sum(group => group.ReadMessageCount), backgrounds.Sum(group => group.ArchivedMessageCount), failure)
            {
                Operation = recentRetry ? "retry_failed_recent_week" : "initialize",
                TargetGroups = recentRetry ? snapshot?.GroupBackgroundActivity?.TotalGroups ?? retryGroups.Count : visible.Count,
                FinishedTargetGroups = recentRetry ? snapshot?.GroupBackgroundActivity?.CompletedGroups ?? 0 : backgrounds.Count(group => group.IsComplete),
                FailedTargetGroups = snapshot?.GroupBackgroundOutcomes.Count(outcome => outcome.Failure is not null) ?? 0
            });
        }
        void OnChanged()
        {
            if (Volatile.Read(ref finished) == 0) Observe("reading");
        }
        try
        {
            Observe("waiting_for_startup");
            // Skipping the opening wait does not mean the catalog is fully loaded. Drain that same
            // startup operation first, then the dispatcher notifications that apply the catalog.
            await _startupServices.WaitAsync(token);
            await _defaultAiStartup.WaitAsync(token);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle, token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(MainWindow, window) || _academicWorkflow is not { } ready || _liveSession is null)
            { Observe("failed", "startup_unavailable"); return; }
            workflow = ready;
            window.OpenMemoryManagement();
            if (recentRetry)
                retryGroups = workflow.GetSnapshot().GroupBackgroundOutcomes.Where(outcome => outcome.Failure is not null)
                    .Select(outcome => outcome.GroupId).ToHashSet(StringComparer.Ordinal);
            var groups = viewModel.GetBackgroundGroups();
            if (groups.Count == 0 || workflow.GetSnapshot().Workflow is null)
            { Observe("failed", "no_visible_groups"); return; }
            Observe("ready");
            workflow.Changed += OnChanged;
            // One invocation captures the nonhidden scope. The controller cancels on any scope or
            // account change; this hook never retries with a broader scope or changes MCP grants.
            using var monitorTrigger = ModelActivityHub.PushTriggerReason(ModelPlanetKind.Memory, "启动参数");
            if (recentRetry) await workflow.RetryFailedGroupMemoriesRecentWeekAsync();
            else await workflow.InitializeGroupMemoriesAsync();
            Observe(token.IsCancellationRequested ? "cancelled" : "attempt_finished",
                token.IsCancellationRequested ? "cancelled" : null);
        }
        catch (OperationCanceledException) { Observe("cancelled", "cancelled"); }
        catch (Exception) { Observe("failed", "initialization_failed"); }
        finally
        {
            Interlocked.Exchange(ref finished, 1);
            if (workflow is not null) workflow.Changed -= OnChanged;
        }
    }
}
