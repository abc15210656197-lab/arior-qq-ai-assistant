using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

/// <summary>Synthetic storage plans only. These tests never open or clean a live archive.</summary>
public sealed class StorageManagementViewModelTests
{
    [Fact]
    public async Task OpeningEighthPageReadsUsageWithoutPreviewingOrDeletingAndUsesConservativeDefaults()
    {
        using var model = Model(); var service = new Storage(); model.ConfigureStorageManagement(service);
        model.OpenStorageManagementCommand.Execute(null); await model.StorageManagementTask;
        Assert.Equal(7, model.SettingsPageIndex); Assert.True(model.IsSettingsVisible);
        Assert.Equal(2, model.StoragePhysicalRows.Count); Assert.Single(model.StorageLogicalRows);
        Assert.Equal(75d, model.StoragePhysicalRows[0].SharePercent);
        Assert.Contains("4 MiB", model.StorageDiskSummary); Assert.Contains("17 GiB", model.StorageDiskSummary);
        Assert.Contains("不能与文件占用相加", model.StorageDatabaseSummary);
        Assert.Equal("1 MiB", model.StorageLogicalRows[0].BytesText);
        Assert.True(model.StorageAllConversations); Assert.True(model.StorageCleanParsedCache);
        Assert.False(model.StorageCleanMessages); Assert.False(model.StorageCleanQuestionHistory);
        Assert.False(model.StorageCleanManagedFiles); Assert.False(model.StorageCleanHarnessCache); Assert.False(model.StorageCleanLogs);
        Assert.Empty(service.Previews); Assert.Empty(service.Executed); Assert.Empty(service.Restored);
    }

    [Fact]
    public async Task PreviewUsesExplicitAllAndProtectsAttachedAssetsAndCurrentChat()
    {
        using var model = Model(); var service = new Storage(); model.ConfigureStorageManagement(service);
        Assert.True(model.AddPreparedAttachment(new("asset-a", "笔记.txt", "txt", 1, 10, false, "")));
        await model.BeginPendingChatTurnAsync("当前问题");
        model.StorageCutoffLocalText = "2026-01-02 03:04";
        await model.PreviewStorageCleanupAsync();
        var selected = Assert.Single(service.Previews);
        Assert.Empty(selected.ConversationIds); Assert.Equal(StorageCleanupContent.ParsedCache, selected.Content);
        Assert.Equal(["asset-a"], selected.ProtectedAssetIds); Assert.Equal(model.CurrentChatSessionId, selected.ProtectedChatSessionId);
        Assert.Equal(DateTimeOffset.Parse("2026-01-02T03:04:00Z"), selected.CutoffUtc);
        Assert.True(model.CanExecuteStorageCleanup); Assert.Empty(service.Executed);
        Assert.Contains("全部会话", model.StorageCleanupConfirmationText);
        Assert.Contains("数据库逻辑量", model.StorageCleanupPreviewText);
        Assert.Contains("不在此删除计划中", model.StorageCleanupConfirmationText);
    }

    [Fact]
    public async Task IndependentConversationSelectionNeverChangesAiReferencesAndNeverTreatsEmptyAsAll()
    {
        using var model = Model(); var service = new Storage(); model.ConfigureStorageManagement(service);
        model.Groups[0].IsSelected = true; await model.RefreshStorageManagementAsync();
        model.StorageAllConversations = false;
        Assert.False(model.CanPreviewStorageCleanup); Assert.Contains("请选择会话", model.StorageFilterValidationText);
        await model.PreviewStorageCleanupAsync(); Assert.Empty(service.Previews);
        model.StorageConversationOptions[1].IsSelected = true; await model.PreviewStorageCleanupAsync();
        Assert.Equal(["group-b"], Assert.Single(service.Previews).ConversationIds);
        Assert.True(model.Groups[0].IsSelected); Assert.False(model.Groups[1].IsSelected);
        Assert.Contains("乙群", model.StorageCleanupPreviewText);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a date")]
    [InlineData("1960-01-01")]
    [InlineData("9999-01-01")]
    [InlineData("2026-13-02")]
    public async Task InvalidCutoffCannotStartAPlan(string date)
    {
        using var model = Model(); var service = new Storage(); model.ConfigureStorageManagement(service);
        model.StorageCutoffLocalText = date; await model.PreviewStorageCleanupAsync();
        Assert.False(model.CanPreviewStorageCleanup); Assert.Empty(service.Previews); Assert.Empty(service.Executed);
    }

    [Fact]
    public async Task NoContentCannotCreateAPlan()
    {
        using var model = Model(); var service = new Storage(); model.ConfigureStorageManagement(service);
        model.StorageCleanParsedCache = false; await model.PreviewStorageCleanupAsync();
        Assert.False(model.CanPreviewStorageCleanup); Assert.Contains("至少一种", model.StorageFilterValidationText); Assert.Empty(service.Previews);
    }

    [Theory]
    [InlineData("date")]
    [InlineData("content")]
    [InlineData("conversation")]
    [InlineData("attachment")]
    [InlineData("chat")]
    public async Task EveryMaterialSelectionChangeInvalidatesTheConfirmedPlan(string change)
    {
        using var model = Model(); var service = new Storage(); model.ConfigureStorageManagement(service);
        await model.RefreshStorageManagementAsync(); await model.PreviewStorageCleanupAsync(); var planId = model.StorageCleanupPreview!.Id;
        switch (change)
        {
            case "date": model.StorageCutoffLocalText = "2026-01-01"; break;
            case "content": model.StorageCleanLogs = true; break;
            case "conversation": model.StorageAllConversations = false; model.StorageConversationOptions[0].IsSelected = true; break;
            case "attachment": model.AddPreparedAttachment(new("asset-a", "笔记.txt", "txt", 1, 10, false, "")); break;
            case "chat": await model.BeginPendingChatTurnAsync("当前对话"); break;
        }
        Assert.False(model.HasStorageCleanupPreview); Assert.False(model.CanExecuteStorageCleanup);
        await model.ExecuteStorageCleanupAsync(planId); Assert.Empty(service.Executed);
    }

    [Fact]
    public async Task WrongPlanIdentityDoesNotDeleteAndAnExactConfirmationCanRunOnlyOnce()
    {
        using var model = Model(); var service = new Storage(); model.ConfigureStorageManagement(service);
        await model.PreviewStorageCleanupAsync(); var plan = model.StorageCleanupPreview!;
        await model.ExecuteStorageCleanupAsync("different-plan"); Assert.Empty(service.Executed); Assert.True(model.CanExecuteStorageCleanup);
        await model.ExecuteStorageCleanupAsync(plan.Id); await model.ExecuteStorageCleanupAsync(plan.Id);
        Assert.Equal([plan.Id], service.Executed); Assert.False(model.HasStorageCleanupPreview);
        Assert.Contains("实际移除文件 0 B", model.StorageStatus);
        Assert.Contains("移除数据库逻辑内容 2 MiB", model.StorageStatus);
        Assert.Contains("不表示数据库文件已经缩小", model.StorageStatus);
    }

    [Theory]
    [InlineData("cutoff")]
    [InlineData("groups")]
    [InlineData("content")]
    [InlineData("protected-asset")]
    [InlineData("protected-chat")]
    [InlineData("invalid-id")]
    public async Task APlanReturnedForAnotherSelectionFailsClosed(string changed)
    {
        using var model = Model(); var service = new Storage { ChangePlan = changed }; model.ConfigureStorageManagement(service);
        await model.PreviewStorageCleanupAsync(); Assert.False(model.HasStorageCleanupPreview);
        Assert.True(model.StorageStatusIsError); Assert.Empty(service.Executed);
    }

    [Fact]
    public async Task CancellationRejectsALateSnapshotAndPreventsParallelImportAndChatChanges()
    {
        using var model = Model(); var service = new Storage { DelayRead = true }; model.ConfigureStorageManagement(service);
        var workspace = new Workspace(); model.ConfigureAttachmentWorkspace(workspace);
        await model.BeginPendingChatTurnAsync("原对话"); var session = model.CurrentChatSessionId;
        var operation = model.RefreshStorageManagementAsync(); await service.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(model.IsStorageManagementBusy); Assert.False(model.CanAddLocalAttachments); Assert.False(model.NewChatCommand.CanExecute(null));
        await model.AddLocalAttachmentsAsync([@"D:\synthetic\note.txt"]); Assert.Equal(0, workspace.Imports);
        Assert.False(model.AddPreparedAttachment(new("asset-b", "笔记.txt", "txt", 1, 10, false, "")));
        model.NewChatCommand.Execute(null); Assert.Equal(session, model.CurrentChatSessionId);
        Assert.False(await model.BeginPendingChatTurnAsync("不应开始"));
        model.CancelStorageManagementReadCommand.Execute(null); service.CompleteRead.TrySetResult(service.Snapshot); await operation;
        Assert.Empty(model.StoragePhysicalRows); Assert.False(model.IsStorageManagementBusy);
        Assert.True(model.NewChatCommand.CanExecute(null)); Assert.Empty(service.Executed);
    }

    [Fact]
    public async Task LatePreviewIsDiscardedWhenSelectionChangesDuringRead()
    {
        using var model = Model(); var service = new Storage { DelayPreview = true }; model.ConfigureStorageManagement(service);
        var operation = model.PreviewStorageCleanupAsync(); await service.PreviewStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        model.StorageCleanLogs = true; service.CompletePreview.TrySetResult(service.Plan(service.Previews[0])); await operation;
        Assert.False(model.HasStorageCleanupPreview); Assert.Contains("重新预览", model.StorageStatus); Assert.Empty(service.Executed);
    }

    [Theory]
    [InlineData(DesktopHistoryPhase.Starting)]
    [InlineData(DesktopHistoryPhase.Reading)]
    public async Task ActiveHistoryAllowsPreviewButCannotExecuteOrRestore(DesktopHistoryPhase phase)
    {
        var session = new Session(); using var model = Model(session); var service = new Storage(); model.ConfigureStorageManagement(service);
        await model.RefreshStorageManagementAsync(); await model.PreviewStorageCleanupAsync(); var plan = model.StorageCleanupPreview!;
        session.Report(phase); Assert.True(model.CanPreviewStorageCleanup); Assert.False(model.CanExecuteStorageCleanup); Assert.False(model.CanRestoreStorageRanges);
        await model.ExecuteStorageCleanupAsync(plan.Id); await model.RestoreStorageRangesAsync(["group-a"]); Assert.Empty(service.Executed); Assert.Empty(service.Restored);
        session.Report(DesktopHistoryPhase.Completed); Assert.True(model.CanExecuteStorageCleanup); Assert.True(model.CanRestoreStorageRanges);
    }

    [Fact]
    public async Task RestoreRequiresTheSameCurrentConversationSetAndDoesNotPretendToRecoverDeletedData()
    {
        using var model = Model(); var service = new Storage(); model.ConfigureStorageManagement(service); await model.RefreshStorageManagementAsync();
        var ids = model.CaptureStorageRestoreConversationIds(); Assert.Equal(["group-a"], ids);
        Assert.Contains("不会直接恢复", model.StorageRestoreConfirmationText(ids));
        await model.RestoreStorageRangesAsync(["group-b"]); Assert.Empty(service.Restored);
        await model.RestoreStorageRangesAsync(ids); Assert.Equal(["group-a"], Assert.Single(service.Restored));
        Assert.Contains("没有自动发起同步", model.StorageStatus); Assert.Empty(service.Executed);
    }

    [Fact]
    public async Task FailureDoesNotExposePrivatePathsOrProviderBodies()
    {
        using var model = Model(); var service = new Storage { FailRead = true }; model.ConfigureStorageManagement(service);
        await model.RefreshStorageManagementAsync(); Assert.True(model.StorageStatusIsError);
        Assert.DoesNotContain("SECRET", model.StorageStatus); Assert.DoesNotContain("private", model.StorageStatus); Assert.Empty(service.Executed);
    }

    [Fact]
    public async Task IncompleteInventoryIsALowerBoundAndNeverClaimsACompleteDiskTotal()
    {
        using var model = Model(); var baseline = new Storage().Snapshot;
        var service = new Storage { Snapshot = baseline with { PhysicalCategories = [new("database", "加密数据库", 3 * 1024 * 1024, IsComplete: false)] } };
        model.ConfigureStorageManagement(service); await model.RefreshStorageManagementAsync();
        Assert.Contains("已统计占用至少", model.StorageDiskSummary); Assert.DoesNotContain("文件实际占用", model.StorageDiskSummary);
        Assert.Equal("统计未完全完成", Assert.Single(model.StoragePhysicalRows).Notice); Assert.Empty(service.Executed);
    }

    [Fact]
    public async Task PartialCleanupIsDistinctFromCompleteSuccessAndKeepsExactCompletedCounts()
    {
        using var model = Model(); var service = new Storage
        { Result = new(3, 0, 1, 1024 * 1024, 2 * 1024 * 1024, false, "后续文件已变化，已停止。", IsPartial: true) };
        model.ConfigureStorageManagement(service); await model.PreviewStorageCleanupAsync();
        await model.ExecuteStorageCleanupAsync(model.StorageCleanupPreview!.Id);
        Assert.StartsWith("清理仅完成一部分。", model.StorageStatus); Assert.True(model.StorageStatusIsError);
        Assert.Contains("消息 3 条", model.StorageStatus); Assert.Contains("文件 1 个", model.StorageStatus);
        Assert.Contains("实际移除文件 1 MiB", model.StorageStatus); Assert.Contains("已停止", model.StorageStatus);
        Assert.False(model.HasStorageCleanupPreview); Assert.False(model.CanExecuteStorageCleanup); Assert.Single(service.Executed);
    }

    [Fact]
    public async Task AFailedSnapshotAfterDeletionCannotReplaceCompletedDeletionCountsWithAGenericFailure()
    {
        using var model = Model(); var service = new Storage { FailReadAfterExecute = true };
        model.ConfigureStorageManagement(service); await model.RefreshStorageManagementAsync(); await model.PreviewStorageCleanupAsync();
        await model.ExecuteStorageCleanupAsync(model.StorageCleanupPreview!.Id);
        Assert.Contains("移除消息 10 条", model.StorageStatus); Assert.Contains("历史回答 1 条", model.StorageStatus);
        Assert.Contains("实际移除文件 0 B", model.StorageStatus); Assert.Contains("存储统计尚未刷新", model.StorageStatus);
        Assert.True(model.StorageStatusIsError); Assert.False(model.IsStorageManagementBusy); Assert.False(model.HasStorageCleanupPreview);
        Assert.DoesNotContain("SECRET", model.StorageStatus); Assert.DoesNotContain("private", model.StorageStatus);
        Assert.Equal(2, model.StoragePhysicalRows.Count); // The previous snapshot remains explicitly stale, not silently zeroed.
        Assert.Single(service.Executed);
    }

    [Fact]
    public async Task CancelledResultKeepsCompletedCountsAndCannotBeReusedForAnotherDeletion()
    {
        using var model = Model(); var service = new Storage { Result = new(2, 0, 0, 0, 500, true, "未开始的项目没有清理。") };
        model.ConfigureStorageManagement(service); await model.PreviewStorageCleanupAsync(); var id = model.StorageCleanupPreview!.Id;
        await model.ExecuteStorageCleanupAsync(id); await model.ExecuteStorageCleanupAsync(id);
        Assert.StartsWith("清理已中止。", model.StorageStatus); Assert.Contains("消息 2 条", model.StorageStatus);
        Assert.True(model.StorageStatusIsError); Assert.Single(service.Executed); Assert.False(model.HasStorageCleanupPreview);
    }

    [Fact]
    public async Task ExecutionExceptionInvalidatesPlanWithoutLeakingBodyOrClaimingSuccess()
    {
        using var model = Model(); var service = new Storage { FailExecute = true }; model.ConfigureStorageManagement(service);
        await model.PreviewStorageCleanupAsync(); var id = model.StorageCleanupPreview!.Id;
        await model.ExecuteStorageCleanupAsync(id); await model.ExecuteStorageCleanupAsync(id);
        Assert.True(model.StorageStatusIsError); Assert.Contains("未完成", model.StorageStatus);
        Assert.DoesNotContain("SECRET", model.StorageStatus); Assert.DoesNotContain("private", model.StorageStatus);
        Assert.False(model.IsStorageManagementBusy); Assert.False(model.HasStorageCleanupPreview); Assert.Single(service.Executed);
    }

    [Fact]
    public async Task DisposingDuringAReadNeverAppliesALateSnapshot()
    {
        using var model = Model(); var service = new Storage { DelayRead = true }; model.ConfigureStorageManagement(service);
        var reading = model.RefreshStorageManagementAsync(); await service.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        model.Dispose(); service.CompleteRead.TrySetResult(service.Snapshot); await reading;
        Assert.Empty(model.StoragePhysicalRows); Assert.False(model.CanReadStorageManagement); Assert.False(model.CanExecuteStorageCleanup);
    }

    [Fact]
    public void BackgroundServiceCompletionReturnsAllStorageNotificationsToTheCallingUiContext()
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var context = new PumpContext(); SynchronizationContext.SetSynchronizationContext(context);
                var owner = Environment.CurrentManagedThreadId; using var model = Model(); var service = new Storage();
                model.ConfigureStorageManagement(service); var notifications = new List<int>();
                model.PropertyChanged += (_, _) => notifications.Add(Environment.CurrentManagedThreadId);
                context.Complete(model.RefreshStorageManagementAsync()); context.Complete(model.PreviewStorageCleanupAsync());
                context.Complete(model.ExecuteStorageCleanupAsync(model.StorageCleanupPreview!.Id));
                Assert.NotEmpty(notifications); Assert.All(notifications, observed => Assert.Equal(owner, observed));
                Assert.NotEmpty(service.WorkerThreads); Assert.DoesNotContain(owner, service.WorkerThreads);
                Assert.Contains("清理已完成", model.StorageStatus);
            }
            catch (Exception exception) { failure = ExceptionDispatchInfo.Capture(exception); }
        }) { IsBackground = true };
        thread.Start(); Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "Synthetic UI context did not complete."); failure?.Throw();
    }

    [Fact]
    public void UnconfiguredOldFixturesRemainUsableAndCannotClean()
    {
        using var model = Model(); Assert.False(model.IsStorageManagementBusy); Assert.False(model.CanReadStorageManagement);
        Assert.False(model.CanExecuteStorageCleanup); model.SettingsPageIndex = 200; Assert.Equal(7, model.SettingsPageIndex);
    }

    private static MainWindowViewModel Model(Session? session = null)
    {
        var start = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        return new(new LocalMessageQueryService(new Store()), [new("group-a", "甲群"), new("group-b", "乙群")],
            new TimeRangeViewModel(start, start.AddDays(1), TimeZoneInfo.Utc), liveSession: session);
    }
    private sealed class Store : IMessageQueryStore { public IReadOnlyList<CanonicalMessage> SnapshotMessages() => []; }
    private sealed class Workspace : IAttachmentWorkspace
    {
        public int Imports { get; private set; }
        public Task<AttachmentDocumentInfo> ImportLocalAsync(string path, CancellationToken cancellationToken = default)
        { Imports++; return Task.FromResult(new AttachmentDocumentInfo("asset", "笔记.txt", "txt", 1, 10, false, "")); }
        public IReadOnlyList<AiEvidence> ReadEvidence(IReadOnlyList<string> ids, CancellationToken cancellationToken = default) => [];
        public AttachmentTextUnit ReadUnit(string id, int unit) => throw new NotSupportedException();
    }
    private sealed class Session : ILiveDesktopSession
    {
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public event Action<DesktopSessionStatus>? StatusChanged;
        public void Report(DesktopHistoryPhase phase) => StatusChanged?.Invoke(new(false, "合成连接", "合成收件", new(phase)));
        public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<DesktopGroup>>([]);
        public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups, DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken) => Task.CompletedTask;
        public void StopCollection() { }
    }
    private sealed class Storage : IStorageManagementService
    {
        private const long MiB = 1024 * 1024;
        public StorageSnapshot Snapshot { get; init; } = new(DateTimeOffset.Parse("2026-10-28T00:00:00Z"), 17L * 1024 * MiB,
            [new("database", "加密数据库", 3 * MiB), new("files", "附件", MiB, 3, true)], [new("messages", "消息正文", MiB, 20, true)],
            [new("group-a", "甲群", 20, DateTimeOffset.Parse("2026-01-01T00:00:00Z"), DateTimeOffset.Parse("2026-10-01T00:00:00Z"), DateTimeOffset.Parse("2026-02-01T00:00:00Z")),
                new("group-b", "乙群", 5, null, null, null)], 2 * MiB, []);
        public bool DelayRead { get; init; }
        public bool DelayPreview { get; init; }
        public bool FailRead { get; init; }
        public bool FailReadAfterExecute { get; init; }
        public bool FailExecute { get; init; }
        public StorageCleanupResult? Result { get; init; }
        public string? ChangePlan { get; init; }
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<StorageSnapshot> CompleteRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PreviewStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<StorageCleanupPlan> CompletePreview { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<StorageCleanupSelection> Previews { get; } = [];
        public List<string> Executed { get; } = [];
        public List<string[]> Restored { get; } = [];
        public List<int> WorkerThreads { get; } = [];
        public StorageCleanupPlan Plan(StorageCleanupSelection selection) => new("plan-" + Previews.Count, "account-synthetic", selection, 10, 2, 1, 3, MiB, 0, []);
        public Task<StorageSnapshot> ReadSnapshotAsync(CancellationToken token = default)
        {
            WorkerThreads.Add(Environment.CurrentManagedThreadId); ReadStarted.TrySetResult();
            return FailRead || (FailReadAfterExecute && Executed.Count != 0) ? Task.FromException<StorageSnapshot>(new IOException(@"SECRET D:\private\account.txt")) : DelayRead ? CompleteRead.Task : Task.FromResult(Snapshot);
        }
        public Task<StorageCleanupPlan> PreviewCleanupAsync(StorageCleanupSelection selection, CancellationToken token = default)
        {
            WorkerThreads.Add(Environment.CurrentManagedThreadId); Previews.Add(selection); PreviewStarted.TrySetResult(); var plan = Plan(selection);
            plan = ChangePlan switch
            {
                "cutoff" => plan with { Selection = selection with { CutoffUtc = selection.CutoffUtc.AddMinutes(1) } },
                "groups" => plan with { Selection = selection with { ConversationIds = ["other"] } },
                "content" => plan with { Selection = selection with { Content = StorageCleanupContent.Messages } },
                "protected-asset" => plan with { Selection = selection with { ProtectedAssetIds = ["other"] } },
                "protected-chat" => plan with { Selection = selection with { ProtectedChatSessionId = "other" } },
                "invalid-id" => plan with { Id = "\ninvalid" }, _ => plan
            };
            return DelayPreview ? CompletePreview.Task : Task.FromResult(plan);
        }
        public Task<StorageCleanupResult> ExecuteCleanupAsync(string confirmedPlanId, CancellationToken token = default)
        { WorkerThreads.Add(Environment.CurrentManagedThreadId); Executed.Add(confirmedPlanId);
          return FailExecute ? Task.FromException<StorageCleanupResult>(new IOException(@"SECRET D:\private\account.txt")) :
              Task.FromResult(Result ?? new StorageCleanupResult(10, 1, 3, 0, 2 * MiB, false, "")); }
        public Task RestoreClearedRangesAsync(IReadOnlyList<string> confirmedConversationIds, CancellationToken token = default)
        { Restored.Add(confirmedConversationIds.ToArray()); return Task.CompletedTask; }
    }
    private sealed class PumpContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _callbacks = new();
        public override void Post(SendOrPostCallback callback, object? state) => _callbacks.Add((callback, state));
        public void Complete(Task task)
        {
            while (!task.IsCompleted)
            {
                if (!_callbacks.TryTake(out var callback, TimeSpan.FromSeconds(5))) throw new TimeoutException("Synthetic UI callback was not posted.");
                callback.Callback(callback.State);
            }
            task.GetAwaiter().GetResult();
        }
        public void Dispose() { SynchronizationContext.SetSynchronizationContext(null); _callbacks.Dispose(); }
    }
}
