using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Runtime.ExceptionServices;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

/// <summary>Synthetic storage plans only. These tests never open or clean a live archive.</summary>
public sealed class StorageManagementViewModelTests
{
    [Fact]
    public async Task OldVersionsShowWithoutTheArchiveAndOnlyTheRemovableOnesCanBeDeleted()
    {
        const long MiB = 1024 * 1024;
        var now = DateTimeOffset.Parse("2026-11-18T00:00:00Z");
        using var model = Model(); var service = new Storage
        {
            FailRead = true, // The archive statistics fail (for instance no QQ account); versions still show.
            Releases = [new("release-c", now, 240 * MiB, true, AppReleaseRole.Running), new("release-b", now.AddDays(-1), 230 * MiB, true, AppReleaseRole.Fallback),
                new("release-a", now.AddDays(-2), 220 * MiB, true, AppReleaseRole.Removable), new("release-0", now.AddDays(-3), 210 * MiB, true, AppReleaseRole.Removable)]
        };
        model.ConfigureStorageManagement(service);
        model.OpenStorageManagementCommand.Execute(null); await model.StorageManagementTask;

        Assert.Contains("2 个旧版本共 430 MiB", model.StorageReleaseSummary);
        // Every version is listed with its role; nothing is ticked at first, so nothing can be deleted yet.
        Assert.Equal(["release-c", "release-b", "release-a", "release-0"], model.StorageReleaseOptions.Select(item => item.Name));
        Assert.Equal(["正在运行", "上一版", "", ""], model.StorageReleaseOptions.Select(item => item.RoleText));
        Assert.Equal([false, false, true, true], model.StorageReleaseOptions.Select(item => item.CanSelect));
        Assert.All(model.StorageReleaseOptions, item => Assert.False(item.IsSelected));
        Assert.False(model.CanCleanOldReleases);
        Assert.Empty(model.CaptureSelectedReleaseNames());
        Assert.Equal("240 MiB", model.StorageReleaseOptions[0].SizeText);
        Assert.Equal("2026-11-18 00:00", model.StorageReleaseOptions[0].InstalledText);

        // A kept version cannot be ticked.
        model.StorageReleaseOptions[0].IsSelected = true;
        Assert.False(model.StorageReleaseOptions[0].IsSelected);
        Assert.False(model.CanCleanOldReleases);

        model.SelectAllRemovableReleasesCommand.Execute(null);
        Assert.Equal(["release-a", "release-0"], model.CaptureSelectedReleaseNames());
        Assert.False(model.SelectAllRemovableReleasesCommand.CanExecute(null));
        model.StorageReleaseOptions[3].IsSelected = false; // keep one old version
        Assert.Equal(["release-a"], model.CaptureSelectedReleaseNames());
        Assert.Contains("已选 1 个，共 220 MiB", model.StorageReleaseSelectionText);
        var confirmation = model.StorageReleaseConfirmationText(model.CaptureSelectedReleaseNames());
        Assert.Contains("所选 1 个旧版本程序，共 220 MiB", confirmation);
        Assert.Contains("2026-11-16 00:00", confirmation);
        Assert.DoesNotContain("2026-11-15", confirmation);

        await model.CleanOldReleasesAsync(["release-a", "release-c"]); // a kept version invalidates the confirmation
        await model.CleanOldReleasesAsync(["release-0"]); // an unticked version invalidates it too
        Assert.Empty(service.DeletedReleases);
        await model.CleanOldReleasesAsync(model.CaptureSelectedReleaseNames());
        Assert.Equal(["release-a"], Assert.Single(service.DeletedReleases));
        Assert.Contains("已释放", model.StorageStatus);
    }

    [Fact]
    public async Task UnreadableProgramVersionsDoNotHideTheArchiveStatistics()
    {
        using var model = Model(); var service = new Storage { FailReleases = true };
        model.ConfigureStorageManagement(service); await model.RefreshStorageManagementAsync();

        Assert.NotEmpty(model.StoragePhysicalRows);
        Assert.Equal(2, model.StorageConversationOptions.Count);
        Assert.Empty(model.StorageReleaseOptions);
        Assert.True(model.StorageStatusIsError);
        Assert.Contains("旧版本程序和临时文件暂不能读取", model.StorageStatus);
    }

    [Fact]
    public async Task ConversationsAreListedLargestFirstWithTheirEstimatedSpace()
    {
        const long MiB = 1024 * 1024;
        using var model = Model(); var baseline = new Storage().Snapshot;
        var service = new Storage
        {
            Snapshot = baseline with
            {
                // More messages but fewer bytes: the size, not the message count, decides the order.
                Conversations = [new("group-a", "甲群", 20, null, null, null, MessageBytes: 2 * MiB),
                    new("group-b", "乙群", 5, null, null, null, MessageBytes: MiB, FileBytes: 3 * MiB)]
            }
        };
        model.ConfigureStorageManagement(service); await model.RefreshStorageManagementAsync();

        Assert.Equal(["group-b", "group-a"], model.StorageConversationOptions.Select(item => item.Id));
        Assert.Equal(4 * MiB, model.StorageConversationOptions[0].Bytes);
        Assert.Equal("4 MiB", model.StorageConversationOptions[0].SizeText);
        Assert.Equal("2 MiB", model.StorageConversationOptions[1].SizeText);
        Assert.Contains("乙群", model.StorageConversationOptions[0].DeleteAllActionName);
        Assert.True(model.HasStorageConversations);
        Assert.Empty(service.Previews);
    }

    [Fact]
    public async Task ConversationCacheActionPreviewsOnlyThatConversationsFilesAndRunsOnlyThatPreview()
    {
        using var model = Model(); var service = new Storage(); model.ConfigureStorageManagement(service);
        Assert.True(model.AddPreparedAttachment(new("asset-a", "笔记.txt", "txt", 1, 10, false, "")));
        await model.BeginPendingChatTurnAsync("当前问题");
        await model.RefreshStorageManagementAsync();

        await model.PreviewConversationCleanupAsync("group-b", StorageConversationCleanupKind.Cache);
        var selection = Assert.Single(service.Previews);
        Assert.Equal(["group-b"], selection.ConversationIds);
        Assert.Equal(StorageCleanupContent.ManagedFiles | StorageCleanupContent.ParsedCache, selection.Content);
        Assert.True(selection.ConversationScopedOnly);
        Assert.Equal(["asset-a"], selection.ProtectedAssetIds);
        Assert.Equal(model.CurrentChatSessionId, selection.ProtectedChatSessionId);
        Assert.InRange(selection.CutoffUtc, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow);
        Assert.Empty(service.Executed); // a preview deletes nothing

        var plan = model.ConversationCleanupPreview!;
        Assert.True(model.CanExecuteConversationCleanup);
        Assert.Equal("删除缓存文件", model.ConversationCleanupTitle);
        Assert.Contains("“乙群”", model.ConversationCleanupConfirmationText);
        Assert.Contains("文件 3 个", model.ConversationCleanupConfirmationText);
        Assert.Contains("消息保留", model.ConversationCleanupConfirmationText);

        await model.ExecuteConversationCleanupAsync("another-plan");
        Assert.Empty(service.Executed);
        await model.ExecuteConversationCleanupAsync(plan.Id);
        await model.ExecuteConversationCleanupAsync(plan.Id);
        Assert.Equal([plan.Id], service.Executed);
        Assert.Null(model.ConversationCleanupPreview);
    }

    [Fact]
    public async Task ConversationDeleteAllSaysItIsLocalOnlyAndNotBackfilledAndADeclinedPreviewCannotRun()
    {
        using var model = Model(); var service = new Storage(); model.ConfigureStorageManagement(service);
        await model.RefreshStorageManagementAsync();

        await model.PreviewConversationCleanupAsync("group-a", StorageConversationCleanupKind.Everything);
        var selection = Assert.Single(service.Previews);
        Assert.Equal(["group-a"], selection.ConversationIds);
        Assert.Equal(StorageCleanupContent.Messages | StorageCleanupContent.ManagedFiles | StorageCleanupContent.ParsedCache, selection.Content);
        Assert.True(selection.ConversationScopedOnly);
        Assert.Equal("全部删除", model.ConversationCleanupTitle);
        var text = model.ConversationCleanupConfirmationText;
        Assert.Contains("消息 10 条", text);
        Assert.Contains("QQ 中的消息不受影响", text);
        Assert.Contains("不会自动补查", text);

        var plan = model.ConversationCleanupPreview!;
        model.CancelConversationCleanup();
        Assert.Null(model.ConversationCleanupPreview);
        Assert.False(model.CanExecuteConversationCleanup);
        await model.ExecuteConversationCleanupAsync(plan.Id);
        Assert.Empty(service.Executed);
        Assert.Contains("没有删除", model.StorageStatus);
    }

    [Fact]
    public async Task AConversationActionForAnUnknownConversationPreviewsNothing()
    {
        using var model = Model(); var service = new Storage(); model.ConfigureStorageManagement(service);
        await model.RefreshStorageManagementAsync();
        await model.PreviewConversationCleanupAsync("group-unknown", StorageConversationCleanupKind.Everything);
        Assert.Empty(service.Previews); Assert.Null(model.ConversationCleanupPreview);
    }

    [Fact]
    public async Task CacheCleanupCalculatesFirstAndDeletesOnlyTheConfirmedCalculation()
    {
        using var model = Model(); var service = new Storage(); model.ConfigureStorageManagement(service);
        model.OpenStorageManagementCommand.Execute(null); await model.StorageManagementTask;
        Assert.False(model.CanExecuteCacheCleanup);
        Assert.True(model.CacheCleanTemporary); Assert.True(model.CacheCleanParsed); Assert.True(model.CacheCleanHarness); Assert.False(model.CacheCleanMedia);

        await model.PreviewCacheCleanupAsync();
        var selection = Assert.Single(service.Previews);
        Assert.Equal(StorageCleanupContent.ParsedCache | StorageCleanupContent.HarnessCache, selection.Content);
        Assert.Empty(selection.ConversationIds);
        Assert.InRange(selection.CutoffUtc, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow);
        Assert.Contains("临时文件 2 MiB", model.CacheCleanupPreviewText);
        Assert.True(model.CanExecuteCacheCleanup);

        await model.CleanCacheAsync("another-plan");
        Assert.Empty(service.Executed); Assert.Equal(0, service.TemporaryDeletes);
        await model.CleanCacheAsync(model.CacheCleanupPlanId);
        Assert.Equal(1, service.TemporaryDeletes);
        Assert.Equal("plan-1", Assert.Single(service.Executed));
        Assert.False(model.CanExecuteCacheCleanup);
    }

    [Fact]
    public async Task AConversationConfirmationOpensAtOnceWhileComputingAndRunsOnlyTheShownPreviewOnce()
    {
        using var model = Model(); var service = new Storage { DelayPreview = true }; model.ConfigureStorageManagement(service);
        await model.RefreshStorageManagementAsync();

        var confirmation = model.BeginConversationCleanup("group-b", StorageConversationCleanupKind.Everything);
        // Open in the same call, before the preview has finished.
        Assert.NotNull(confirmation); Assert.Same(confirmation, model.StorageConfirmation);
        Assert.True(confirmation.IsComputing); Assert.False(confirmation.CanConfirm); Assert.True(confirmation.CanCancel);
        Assert.Contains("乙群", confirmation.ProgressText);
        await service.PreviewStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(model.BeginConversationCleanup("group-a", StorageConversationCleanupKind.Cache)); // one at a time
        await model.ConfirmStorageConfirmationAsync(confirmation);
        Assert.Empty(service.Executed); // nothing can run while computing

        service.CompletePreview.TrySetResult(service.Plan(service.Previews[0]));
        await model.StorageConfirmationTask;
        Assert.Equal(StorageConfirmationPhase.Ready, confirmation.Phase); Assert.True(confirmation.CanConfirm);
        Assert.Contains("“乙群”", confirmation.Body); Assert.Contains("消息 10 条", confirmation.Body);
        Assert.Contains("QQ 中的消息不受影响", confirmation.Body); Assert.Contains("不会自动补查", confirmation.Body);
        var planId = model.ConversationCleanupPreview!.Id;

        await model.ConfirmStorageConfirmationAsync(confirmation); await model.ConfirmStorageConfirmationAsync(confirmation);
        Assert.Equal([planId], service.Executed);
        Assert.Equal(StorageConfirmationPhase.Done, confirmation.Phase); Assert.Contains("清理已完成", confirmation.Body);
        Assert.Equal("关闭", confirmation.CancelLabel);
        confirmation.CancelCommand.Execute(null);
        Assert.Null(model.StorageConfirmation);
    }

    [Fact]
    public async Task CancellingWhileComputingCancelsThePreviewAndALatePreviewCanNeverRun()
    {
        using var model = Model(); var service = new Storage { DelayPreview = true }; model.ConfigureStorageManagement(service);
        await model.RefreshStorageManagementAsync();
        var confirmation = model.BeginConversationCleanup("group-a", StorageConversationCleanupKind.Cache)!;
        await service.PreviewStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        confirmation.CancelCommand.Execute(null);
        Assert.Null(model.StorageConfirmation);
        Assert.True(confirmation.Token.IsCancellationRequested);
        Assert.True(Assert.Single(service.PreviewTokens).IsCancellationRequested);

        var late = service.Plan(service.Previews[0]);
        service.CompletePreview.TrySetResult(late); await model.StorageConfirmationTask;
        Assert.Equal(StorageConfirmationPhase.Computing, confirmation.Phase); // never shown as ready
        Assert.Null(model.ConversationCleanupPreview); Assert.False(model.CanExecuteConversationCleanup);
        await model.ConfirmStorageConfirmationAsync(confirmation);
        await model.ExecuteConversationCleanupAsync(late.Id);
        Assert.Empty(service.Executed);
        Assert.False(model.IsStorageManagementBusy); Assert.Contains("没有删除", model.StorageStatus);
    }

    [Fact]
    public async Task AReadyPreviewThatBecomesStaleCannotBeConfirmed()
    {
        using var model = Model(); var service = new Storage(); model.ConfigureStorageManagement(service);
        await model.RefreshStorageManagementAsync();
        var confirmation = model.BeginConversationCleanup("group-b", StorageConversationCleanupKind.Cache)!;
        await model.StorageConfirmationTask;
        Assert.True(confirmation.CanConfirm);

        Assert.True(model.AddPreparedAttachment(new("asset-a", "笔记.txt", "txt", 1, 10, false, "")));
        Assert.False(confirmation.CanConfirm); Assert.Contains("预览已失效", confirmation.BlockedText);
        await model.ConfirmStorageConfirmationAsync(confirmation);
        Assert.Empty(service.Executed); Assert.Equal(StorageConfirmationPhase.Ready, confirmation.Phase);
    }

    [Fact]
    public async Task PreviewsReadNoStatisticsOrProgramVersionsAndTheRefreshFollowsTheDeletion()
    {
        using var model = Model(); var service = new Storage(); model.ConfigureStorageManagement(service);
        model.OpenStorageManagementCommand.Execute(null); await model.StorageManagementTask; await model.CacheEstimateTask;
        var (snapshots, releases, temporary) = (service.SnapshotReads, service.ReleaseReads, service.TemporaryReads);

        var conversation = model.BeginConversationCleanup("group-b", StorageConversationCleanupKind.Everything)!;
        await model.StorageConfirmationTask;
        Assert.Equal(StorageConfirmationPhase.Ready, conversation.Phase);
        Assert.Equal(snapshots, service.SnapshotReads); Assert.Equal(releases, service.ReleaseReads); Assert.Equal(temporary, service.TemporaryReads);
        conversation.CancelCommand.Execute(null);

        // The cache confirmation re-reads only the scratch-file size.
        var cache = model.BeginCacheCleanup()!;
        Assert.True(cache.IsComputing);
        await model.StorageConfirmationTask;
        Assert.Equal(StorageConfirmationPhase.Ready, cache.Phase);
        Assert.Equal(StorageCleanupContent.ParsedCache | StorageCleanupContent.HarnessCache, service.Previews[^1].Content);
        Assert.Contains("临时文件 2 MiB", cache.Body);
        Assert.Equal(snapshots, service.SnapshotReads); Assert.Equal(releases, service.ReleaseReads); Assert.Equal(temporary + 1, service.TemporaryReads);

        await model.ConfirmStorageConfirmationAsync(cache);
        Assert.Equal(1, service.TemporaryDeletes); Assert.Equal(service.Plan(service.Previews[^1]).Id, Assert.Single(service.Executed));
        // Statistics are refreshed after the deletion, never before the confirmation; the versions are not rescanned.
        Assert.Equal(snapshots + 1, service.SnapshotReads); Assert.Equal(releases, service.ReleaseReads);
        Assert.Equal(StorageConfirmationPhase.Done, cache.Phase);
    }

    [Fact]
    public async Task UsageRowsAreUpdatedInPlaceSoARefreshNeverRemovesOrAddsRows()
    {
        const long MiB = 1024 * 1024;
        using var model = Model(); var service = new Storage(); model.ConfigureStorageManagement(service);
        await model.RefreshStorageManagementAsync();
        var rows = model.StoragePhysicalRows; var before = rows.ToArray();
        var structural = 0;
        ((INotifyCollectionChanged)rows).CollectionChanged += (_, change) =>
        { if (change.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Reset) structural++; };

        service.Snapshot = service.Snapshot with { PhysicalCategories = [new("database", "加密数据库", 2 * MiB), new("files", "附件", 6 * MiB, 9, true)] };
        await model.RefreshStorageManagementAsync();

        Assert.Same(rows, model.StoragePhysicalRows);
        Assert.Equal(before.Length, rows.Count);
        Assert.Equal(0, structural);
        Assert.All(before, row => Assert.Contains(row, rows));
        Assert.Equal(["files", "database"], rows.Select(item => item.Id)); // still largest first
        Assert.Equal("6 MiB", rows[0].BytesText); Assert.Equal(75d, rows[0].SharePercent);
    }

    [Fact]
    public async Task TheCacheCardShowsEachKindsOwnSizeAndTheTickedTotal()
    {
        const long MiB = 1024 * 1024;
        using var model = Model(); var service = new Storage { DelayEstimate = true }; model.ConfigureStorageManagement(service);
        model.OpenStorageManagementCommand.Execute(null); await model.StorageManagementTask;

        Assert.Equal(["临时文件", "文件解析缓存", "引擎续接缓存", "QQ 图片和文件的本机副本"], model.StorageCacheOptions.Select(item => item.Name));
        Assert.Equal([true, true, true, false], model.StorageCacheOptions.Select(item => item.IsSelected));
        Assert.True(model.StorageCacheOptions[3].HasWarning); Assert.False(model.StorageCacheOptions[0].HasWarning);
        // Computed in the background: a placeholder until then, and nothing can be started.
        Assert.Equal("2 MiB", model.StorageCacheOptions[0].SizeText);
        Assert.All(model.StorageCacheOptions.Skip(1), item => { Assert.True(item.IsSizePending); Assert.Equal("计算中…", item.SizeText); });
        Assert.Equal("清理所选 · 计算中…", model.CacheCleanupButtonText); Assert.False(model.CanStartCacheCleanup);
        Assert.Null(model.BeginCacheCleanup());

        service.CompleteEstimate.TrySetResult(service.Estimate); await model.CacheEstimateTask;
        Assert.Equal(["2 MiB", "3 MiB", "1 MiB", "5 MiB"], model.StorageCacheOptions.Select(item => item.SizeText));
        Assert.Equal(6 * MiB, model.CacheSelectedBytes);
        Assert.Equal("清理所选 · 6 MiB", model.CacheCleanupButtonText); Assert.True(model.CanStartCacheCleanup);
        // Removing the local copies also clears their parsed text, so the total follows the cleanup's own rule.
        model.CacheCleanMedia = true;
        Assert.Equal((2 + 1 + 5 + 4) * MiB, model.CacheSelectedBytes);
        foreach (var option in model.StorageCacheOptions) option.IsSelected = false;
        Assert.Equal("清理所选", model.CacheCleanupButtonText); Assert.False(model.CanStartCacheCleanup);
        Assert.Empty(service.Previews); Assert.Empty(service.Executed); // sizes hold no preview and delete nothing
    }

    [Fact]
    public async Task TheCacheButtonIsDisabledWhenTheTickedTotalIsZeroOrUnknown()
    {
        const long MiB = 1024 * 1024;
        using var empty = Model(); var none = new Storage { Estimate = new(0, 0, new(0, 0, 0, 0, 0)), TemporaryBytes = 0 };
        empty.ConfigureStorageManagement(none);
        empty.OpenStorageManagementCommand.Execute(null); await empty.StorageManagementTask; await empty.CacheEstimateTask;
        Assert.Equal(0, empty.CacheSelectedBytes); Assert.False(empty.CanStartCacheCleanup);
        Assert.Contains("没有可清理", empty.CacheCleanupHint);

        // Without a QQ account the library sizes are unknown; the other kinds can still be cleaned on their own.
        using var model = Model(); var service = new Storage { Estimate = new(MiB, 1, null) }; model.ConfigureStorageManagement(service);
        model.OpenStorageManagementCommand.Execute(null); await model.StorageManagementTask; await model.CacheEstimateTask;
        Assert.Equal("暂不能统计", model.StorageCacheOptions[1].SizeText);
        Assert.Null(model.CacheSelectedBytes); Assert.False(model.CanStartCacheCleanup);
        model.CacheCleanParsed = false;
        Assert.Equal(3 * MiB, model.CacheSelectedBytes); Assert.True(model.CanStartCacheCleanup);
    }

    [Fact]
    public async Task OldVersionsTimeRangePlansAndRestoringBackfillAllGoThroughTheInAppConfirmation()
    {
        var now = DateTimeOffset.Parse("2026-11-18T00:00:00Z");
        using var model = Model(); var service = new Storage
        {
            Releases = [new("release-c", now, 240, true, AppReleaseRole.Running), new("release-b", now.AddDays(-1), 230, true, AppReleaseRole.Fallback),
                new("release-a", now.AddDays(-2), 220, true, AppReleaseRole.Removable)]
        };
        model.ConfigureStorageManagement(service); await model.RefreshStorageManagementAsync();

        // Old versions: nothing to compute, so the card is ready at once; declining deletes nothing.
        model.StorageReleaseOptions[2].IsSelected = true;
        var releases = model.BeginReleaseCleanup()!;
        Assert.Equal(StorageConfirmationPhase.Ready, releases.Phase); Assert.Contains("所选 1 个旧版本程序", releases.Body);
        releases.CancelCommand.Execute(null);
        Assert.Empty(service.DeletedReleases); Assert.Contains("没有删除", model.StorageStatus);
        releases = model.BeginReleaseCleanup()!;
        await model.ConfirmStorageConfirmationAsync(releases);
        Assert.Equal(["release-a"], Assert.Single(service.DeletedReleases));
        releases.CancelCommand.Execute(null);

        // The time-range plan generated on the page is the one shown and the one run.
        await model.PreviewStorageCleanupAsync(); var plan = model.StorageCleanupPreview!;
        var range = model.BeginStorageCleanupConfirmation()!;
        Assert.Contains("不在此删除计划中", range.Body);
        await model.ConfirmStorageConfirmationAsync(range); await model.ConfirmStorageConfirmationAsync(range);
        Assert.Equal([plan.Id], service.Executed);
        range.CancelCommand.Execute(null);

        var restore = model.BeginStorageRestoreConfirmation()!;
        Assert.False(restore.IsDestructive); Assert.Contains("不会直接恢复", restore.Body);
        await model.ConfirmStorageConfirmationAsync(restore);
        Assert.Equal(["group-a"], Assert.Single(service.Restored));
    }

    [Fact]
    public async Task TheOriginalsRowOpensTheFileLibraryInsideTheOverviewAndBackReturns()
    {
        const long MiB = 1024 * 1024;
        using var model = Model();
        var service = new Storage { Snapshot = new(DateTimeOffset.Parse("2026-11-18T00:00:00Z"), 17L * 1024 * MiB,
            [new("database", "数据库", 3 * MiB), new("originals", "已保留原件副本（图片/文件）", 2 * MiB, 3, true)], [], [], 0, []) };
        model.ConfigureStorageManagement(service);
        model.OpenStorageManagementCommand.Execute(null); await model.StorageManagementTask;

        var row = Assert.Single(model.StoragePhysicalRows, item => item.CanOpen);
        Assert.Equal("已保留原件副本（图片/文件）", row.Name);
        row.OpenCommand!.Execute(null);
        Assert.True(model.IsStorageFileLibraryPage);
        Assert.True(model.IsStorageOverviewTab); // the file library belongs to 概览与清理
        Assert.False(model.ShowsStorageFileLibraryTab);
        model.BackToStorageOverviewCommand.Execute(null);
        Assert.True(model.IsStorageOverviewPage);
    }

    [Fact]
    public void OldPageNumbersOpenTheMatchingStorageSubPageAndLimitedEntryOpensCleanup()
    {
        using var model = Model(); model.ConfigureStorageManagement(new Storage());
        model.SettingsPageIndex = 6;
        Assert.Equal(7, model.SettingsPageIndex); Assert.True(model.IsStorageFileLibraryPage);
        model.SettingsPageIndex = 4;
        Assert.Equal(7, model.SettingsPageIndex); Assert.True(model.IsStorageSearchPage);

        model.EnterLimitedStorageMode();
        Assert.True(model.IsSettingsVisible); Assert.Equal(7, model.SettingsPageIndex); Assert.True(model.IsStorageOverviewPage);
        Assert.True(model.HasStorageLowSpaceNotice);
        Assert.Contains("受限进入", model.WorkspaceNoticeMessage);
    }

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
        // Nine settings pages after memory management moved to the main workspace; clamp to the final Help page.
        Assert.False(model.CanExecuteStorageCleanup); model.SettingsPageIndex = 200; Assert.Equal(9, model.SettingsPageIndex);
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
        private int _snapshotReads, _releaseReads, _temporaryReads, _estimates;
        public int SnapshotReads => Volatile.Read(ref _snapshotReads);
        public int ReleaseReads => Volatile.Read(ref _releaseReads);
        public int TemporaryReads => Volatile.Read(ref _temporaryReads);
        public int Estimates => Volatile.Read(ref _estimates);
        public ConcurrentQueue<CancellationToken> PreviewTokens { get; } = new();
        public StorageCacheEstimate Estimate { get; set; } = new(MiB, 1, new(3 * MiB, 2, 5 * MiB, 4 * MiB, 3));
        public bool DelayEstimate { get; init; }
        public TaskCompletionSource<StorageCacheEstimate> CompleteEstimate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long TemporaryBytes { get; set; } = 2 * MiB;
        public Task<StorageCacheEstimate> EstimateCacheAsync(StorageCacheEstimateRequest request, CancellationToken token = default)
        { Interlocked.Increment(ref _estimates); return DelayEstimate ? CompleteEstimate.Task : Task.FromResult(Estimate); }
        public StorageSnapshot Snapshot { get; set; } = new(DateTimeOffset.Parse("2026-10-28T00:00:00Z"), 17L * 1024 * MiB,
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
        public IReadOnlyList<AppReleaseEntry> Releases { get; init; } = [];
        public List<string[]> DeletedReleases { get; } = [];
        public int TemporaryDeletes { get; private set; }
        public bool FailReleases { get; init; }
        public Task<IReadOnlyList<AppReleaseEntry>> ReadReleasesAsync(CancellationToken token = default)
        {
            Interlocked.Increment(ref _releaseReads);
            return FailReleases ? Task.FromException<IReadOnlyList<AppReleaseEntry>>(new UnauthorizedAccessException("synthetic")) : Task.FromResult(Releases);
        }
        public Task<MaintenanceCleanupResult> DeleteOldReleasesAsync(IReadOnlyList<string> confirmedNames, CancellationToken token = default)
        { DeletedReleases.Add(confirmedNames.ToArray()); return Task.FromResult(new MaintenanceCleanupResult(confirmedNames.Count, 3 * MiB, 0, 0)); }
        public Task<TemporaryFilesSummary> ReadTemporaryFilesAsync(CancellationToken token = default)
        { Interlocked.Increment(ref _temporaryReads); return Task.FromResult(new TemporaryFilesSummary(TemporaryBytes, 4, true)); }
        public Task<MaintenanceCleanupResult> DeleteTemporaryFilesAsync(CancellationToken token = default)
        { TemporaryDeletes++; return Task.FromResult(new MaintenanceCleanupResult(4, 2 * MiB, 0, 0)); }
        public StorageCleanupPlan Plan(StorageCleanupSelection selection) => new("plan-" + Previews.Count, "account-synthetic", selection, 10, 2, 1, 3, MiB, 0, []);
        public Task<StorageSnapshot> ReadSnapshotAsync(CancellationToken token = default)
        {
            Interlocked.Increment(ref _snapshotReads);
            WorkerThreads.Add(Environment.CurrentManagedThreadId); ReadStarted.TrySetResult();
            return FailRead || (FailReadAfterExecute && Executed.Count != 0) ? Task.FromException<StorageSnapshot>(new IOException(@"SECRET D:\private\account.txt")) : DelayRead ? CompleteRead.Task : Task.FromResult(Snapshot);
        }
        public Task<StorageCleanupPlan> PreviewCleanupAsync(StorageCleanupSelection selection, CancellationToken token = default)
        {
            WorkerThreads.Add(Environment.CurrentManagedThreadId); PreviewTokens.Enqueue(token); Previews.Add(selection); PreviewStarted.TrySetResult(); var plan = Plan(selection);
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
