using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class FileLibraryViewModelTests
{
    [Fact]
    public async Task ClickingTheSameFileSelectionAgainClearsItsCheckAndActions()
    {
        using var model = Model();
        model.ConfigureFileLibrary(new Library());
        await model.RefreshFileLibraryAsync();
        var first = model.FileLibraryItems[0];
        var second = model.FileLibraryItems[1];

        model.ToggleFileLibrarySelection(first);
        Assert.True(first.IsSelected);
        Assert.True(model.CanDeleteFileLibraryItem);

        model.ToggleFileLibrarySelection(second);
        Assert.False(first.IsSelected);
        Assert.True(second.IsSelected);

        model.ToggleFileLibrarySelection(second);
        Assert.False(second.IsSelected);
        Assert.Null(model.SelectedFileLibraryItem);
        Assert.False(model.CanDeleteFileLibraryItem);
    }

    [Fact]
    public async Task OpenLibraryLoadsAllKindsAndSeparatesLogicalTextFromPhysicalDatabase()
    {
        using var model = Model(); var service = new Library(); model.ConfigureFileLibrary(service);
        model.OpenFileLibraryCommand.Execute(null);
        await model.FileLibraryTask;
        Assert.True(model.IsSettingsVisible);
        Assert.Equal(7, model.SettingsPageIndex);
        Assert.True(model.IsStorageFileLibraryPage);
        Assert.Equal(2, model.FileLibraryItems.Count);
        Assert.Contains(model.FileLibraryItems, item => !item.Item.HasOriginal && item.Item.HasParsedText);
        Assert.Contains("17 GiB", model.FileLibraryDiskSummary);
        Assert.Contains("5 GiB", model.FileLibraryDiskSummary);
        Assert.Contains("解析文字（逻辑量）2 MiB", model.FileLibraryUsageSummary);
        Assert.Contains("数据库文件（实际占用）64 MiB", model.FileLibraryUsageSummary);
        Assert.Equal("512", model.FileLibraryQuotaMbText);
        Assert.Equal(0, service.PrepareCalls);
        Assert.Equal(0, service.PreviewCalls);
    }

    [Fact]
    public async Task ThumbnailWorkIsExplicitCachedAndAnOldRowCannotPublishAfterRefresh()
    {
        using var model = Model();
        var service = new Library();
        model.ConfigureFileLibrary(service);
        await model.RefreshFileLibraryAsync();
        var original = model.FileLibraryItems[0];
        var late = model.ReadFileLibraryThumbnailAsync(original, default);
        await service.PreviewStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await model.RefreshFileLibraryAsync();
        var bitmap = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4);
        bitmap.Freeze();
        service.PreviewCompletion.SetResult(bitmap);
        Assert.Null(await late);
        Assert.Null(await model.ReadFileLibraryThumbnailAsync(original, default));
        Assert.Null(await model.ReadFileLibraryThumbnailAsync(model.FileLibraryItems[1], default));
        var current = model.FileLibraryItems[0];
        Assert.Same(bitmap, await model.ReadFileLibraryThumbnailAsync(current, default));
        Assert.Same(bitmap, await model.ReadFileLibraryThumbnailAsync(current, default));
        Assert.Equal(2, service.PreviewCalls);
        Assert.Equal(0, service.PrepareCalls);
    }

    [Fact]
    public async Task SearchMatchesNameFormatOrSourceAndCannotLeaveAnInvisibleDeletionSelection()
    {
        using var model = Model(); var service = new Library(); model.ConfigureFileLibrary(service);
        await model.RefreshFileLibraryAsync();
        model.SelectedFileLibraryItem = model.FileLibraryItems[0];
        model.FileLibrarySearchText = "QQ";
        Assert.Equal("课件.pdf", Assert.Single(model.FileLibraryItems).DisplayName);
        Assert.Null(model.SelectedFileLibraryItem);
        Assert.False(model.CanDeleteFileLibraryItem);
        model.SelectedFileLibraryItem = model.FileLibraryItems[0];
        Assert.False(model.CanClearFileLibraryParsedCache);
        model.FileLibrarySearchText = "TXT";
        Assert.Equal("本机笔记.txt", Assert.Single(model.FileLibraryItems).DisplayName);
        model.FileLibrarySearchText = "";
        Assert.Equal(2, model.FileLibraryItems.Count);
    }

    [Fact]
    public async Task CancelledReadCannotApplyLateSnapshotOrEnableWritesPrematurely()
    {
        using var model = Model(); var service = new Library { DelayRead = true }; model.ConfigureFileLibrary(service);
        var read = model.RefreshFileLibraryAsync();
        await service.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(model.IsFileLibraryBusy);
        Assert.False(model.CanChangeFileLibrary);
        Assert.True(model.CancelFileLibraryReadCommand.CanExecute(null));
        model.CancelFileLibraryReadCommand.Execute(null);
        service.CompleteRead.TrySetResult(service.Snapshot);
        await read;
        Assert.Empty(model.FileLibraryItems);
        Assert.False(model.IsFileLibraryBusy);
        Assert.False(model.CancelFileLibraryReadCommand.CanExecute(null));
        Assert.Contains("取消", model.FileLibraryStatus);
    }

    [Fact]
    public async Task FailureIsVisibleLocallyAndDoesNotLeakExceptionOrFilePath()
    {
        using var model = Model(); var service = new Library { FailRead = true }; model.ConfigureFileLibrary(service);
        await model.RefreshFileLibraryAsync();
        Assert.True(model.FileLibraryStatusIsError);
        Assert.Contains("重试", model.FileLibraryStatus);
        Assert.DoesNotContain("SECRET", model.FileLibraryStatus);
        Assert.DoesNotContain(@"D:\", model.FileLibraryStatus);
        Assert.False(model.IsFileLibraryBusy);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("65537")]
    [InlineData("9999999999999999999999999")]
    [InlineData("秘密路径")]
    public async Task InvalidQuotaNeverCallsTheStorageService(string input)
    {
        using var model = Model(); var service = new Library(); model.ConfigureFileLibrary(service);
        model.FileLibraryQuotaMbText = input;
        await model.SaveFileLibraryQuotaAsync();
        Assert.Null(service.SavedQuota);
        Assert.True(model.FileLibraryStatusIsError);
    }

    [Fact]
    public async Task QuotaUsesMebibytesAndDoesNotDeleteFiles()
    {
        using var model = Model(); var service = new Library(); model.ConfigureFileLibrary(service);
        model.FileLibraryQuotaMbText = "256";
        await model.SaveFileLibraryQuotaAsync();
        Assert.Equal(256L * 1024 * 1024, service.SavedQuota);
        Assert.Empty(service.DeletedIds);
        Assert.Contains("不会因此自动删除", model.FileLibraryStatus);
    }

    [Fact]
    public async Task PreparingAddsAnAttachmentWithoutSendingAndDuplicateAddDoesNotDiscardIt()
    {
        using var model = Model(); var service = new Library(); model.ConfigureFileLibrary(service);
        await model.RefreshFileLibraryAsync();
        model.SelectedFileLibraryItem = model.FileLibraryItems[0];
        model.IsSettingsVisible = true;
        await model.AddSelectedFileLibraryToQuestionAsync();
        Assert.Equal(service.Prepared.Id, Assert.Single(model.AttachedDocuments).Id);
        Assert.False(model.IsSettingsVisible);
        Assert.Empty(model.ChatTurns);
        Assert.Contains("发送问题时", model.FileLibraryStatus);
        await model.AddSelectedFileLibraryToQuestionAsync();
        Assert.Single(model.AttachedDocuments);
        Assert.Contains("已在", model.FileLibraryStatus);
    }

    [Fact]
    public async Task PreparingCannotAttachALateResultToANewConversation()
    {
        using var model = Model(); var service = new Library { DelayPreparation = true }; model.ConfigureFileLibrary(service);
        await model.RefreshFileLibraryAsync(); model.SelectedFileLibraryItem = model.FileLibraryItems[0];
        var preparing = model.AddSelectedFileLibraryToQuestionAsync();
        await service.PreparationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        model.NewChatCommand.Execute(null);
        service.CompletePreparation.TrySetResult(service.Prepared);
        await preparing;
        Assert.Empty(model.AttachedDocuments);
        Assert.Contains("对话已切换", model.FileLibraryStatus);
    }

    [Fact]
    public async Task APreparationIdentityMismatchNeverAttachesAnotherFile()
    {
        using var model = Model(); var service = new Library { WrongPreparedIdentity = true }; model.ConfigureFileLibrary(service);
        await model.RefreshFileLibraryAsync(); model.SelectedFileLibraryItem = model.FileLibraryItems[0];
        await model.AddSelectedFileLibraryToQuestionAsync();
        Assert.Empty(model.AttachedDocuments);
        Assert.True(model.FileLibraryStatusIsError);
    }

    [Fact]
    public async Task ClearParsedCacheRemovesStaleSelectedAttachmentWithoutClaimingDatabaseShrinkage()
    {
        using var model = Model(); var service = new Library(); model.ConfigureFileLibrary(service);
        await model.RefreshFileLibraryAsync();
        model.SelectedFileLibraryItem = model.FileLibraryItems[0];
        Assert.True(model.AddPreparedAttachment(service.Prepared));
        await model.ClearSelectedFileLibraryParsedCacheAsync();
        Assert.Equal([service.Prepared.Id], service.ClearedIds);
        Assert.Empty(model.AttachedDocuments);
        Assert.Empty(service.DeletedIds);
        Assert.Contains("空间可复用", model.FileLibraryStatus);
        Assert.Contains("不一定立即缩小", model.FileLibraryStatus);
    }

    [Fact]
    public async Task DeleteRequiresTheSameConfirmedIdentityAndNeverDeletesAChangedSelection()
    {
        using var model = Model(); var service = new Library(); model.ConfigureFileLibrary(service);
        await model.RefreshFileLibraryAsync();
        model.SelectedFileLibraryItem = model.FileLibraryItems[0];
        var confirmedId = model.SelectedFileLibraryItem.Item.Id;
        model.SelectedFileLibraryItem = model.FileLibraryItems[1];
        await model.DeleteFileLibraryManagedCopyAsync(confirmedId);
        Assert.Empty(service.DeletedIds);
        model.SelectedFileLibraryItem = model.FileLibraryItems[0];
        await model.DeleteFileLibraryManagedCopyAsync(confirmedId);
        Assert.Equal([confirmedId], service.DeletedIds);
        Assert.Contains("用户来源文件不变", model.FileLibraryStatus);
    }

    [Fact]
    public async Task ImportBusyDisablesDeleteClearPrepareAndQuotaButAllowsReadOnlyRefresh()
    {
        using var model = Model(); var service = new Library(); model.ConfigureFileLibrary(service);
        await model.RefreshFileLibraryAsync(); model.SelectedFileLibraryItem = model.FileLibraryItems[0];
        var workspace = new PendingWorkspace(); model.ConfigureAttachmentWorkspace(workspace);
        var import = model.AddLocalAttachmentsAsync([@"D:\synthetic\file.txt"]);
        Assert.True(model.IsAttachmentBusy);
        Assert.False(model.CanDeleteFileLibraryItem);
        Assert.False(model.ClearFileLibraryParsedCacheCommand.CanExecute(null));
        Assert.False(model.AddFileLibraryToQuestionCommand.CanExecute(null));
        Assert.False(model.SaveFileLibraryQuotaCommand.CanExecute(null));
        Assert.True(model.RefreshFileLibraryCommand.CanExecute(null));
        await model.DeleteFileLibraryManagedCopyAsync(model.SelectedFileLibraryItem!.Item.Id);
        Assert.Empty(service.DeletedIds);
        model.CancelAttachmentImportCommand.Execute(null);
        workspace.Completion.TrySetResult(service.Prepared);
        await import;
    }

    private static MainWindowViewModel Model()
    {
        var start = DateTimeOffset.Parse("2026-10-26T00:00:00Z");
        return new(new LocalMessageQueryService(new Store()), [], new TimeRangeViewModel(start, start.AddDays(1), TimeZoneInfo.Utc));
    }
    private sealed class Store : IMessageQueryStore { public IReadOnlyList<CanonicalMessage> SnapshotMessages() => []; }

    [Fact]
    public async Task GalleryRegroupsByBeijingDateOrExactConversationAndKeepsSelection()
    {
        using var model = Model();
        var service = new Library();
        var beforeMidnight = new DateTimeOffset(2026, 11, 13, 15, 59, 0, TimeSpan.Zero);
        var afterMidnight = beforeMidnight.AddMinutes(2);
        var qq = service.Snapshot.Files[1];
        service.Snapshot = service.Snapshot with
        {
            Files = [
                qq with { SourceConversationKey = "one", SourceConversationName = "同名群", FileDate = afterMidnight },
                qq with { Id = "other-file", SourceConversationKey = "two", SourceConversationName = "同名群", FileDate = beforeMidnight },
                qq with { Id = "third-file", SourceConversationKey = "one", SourceConversationName = "同名群", FileDate = beforeMidnight },
                service.Snapshot.Files[0]]
        };
        model.ConfigureFileLibrary(service);
        await model.RefreshFileLibraryAsync();
        Assert.Equal(new[] { "2026-11-14", "2026-11-13", "日期未知" },
            model.FileLibraryGalleryRows.Where(row => row.IsHeading).Select(row => row.Heading));

        var selected = model.FileLibraryItems[0];
        model.SelectedFileLibraryItem = selected;
        model.FileLibraryGroupByConversation = true;
        Assert.Equal(new[] { 2, 1, 1 }, model.FileLibraryGalleryRows.Where(row => row.IsHeading).Select(row => row.GroupCount));
        Assert.Contains(model.FileLibraryGalleryRows, row => row.Cards.Count == 2);
        model.ResizeFileLibraryGallery(400);
        Assert.All(model.FileLibraryGalleryRows.Where(row => !row.IsHeading), row => Assert.Single(row.Cards));
        Assert.Same(selected, model.SelectedFileLibraryItem);
        Assert.True(selected.IsSelected);
        model.FileLibrarySearchText = "同名群";
        Assert.Equal(3, model.FileLibraryItems.Count);
        Assert.Equal(selected.Item.Id, model.SelectedFileLibraryItem?.Item.Id);
    }

    private sealed class Library : IFileLibraryService
    {
        private const long MiB = 1024 * 1024;
        public AttachmentDocumentInfo Prepared { get; } = new(new string('A', 64), "本机笔记.txt", "txt", 1, 4, false, "");
        public FileLibrarySnapshot Snapshot { get; set; } = new([
            new(new string('A', 64), "本机笔记.txt", "txt", "本机导入", MiB, MiB, 1, true, true, false, ""),
            new(new string('B', 64), "课件.pdf", "pdf", "QQ 附件", 0, MiB, 2, false, true, true, "图形未全部识别")],
            MiB, 2 * MiB, 0, 64 * MiB, 4 * MiB, 17L * 1024 * MiB, 5L * 1024 * MiB, 128 * MiB, 512 * MiB);
        public bool DelayRead { get; init; }
        public bool DelayPreparation { get; init; }
        public bool WrongPreparedIdentity { get; init; }
        public bool FailRead { get; init; }
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<FileLibrarySnapshot> CompleteRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PreparationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<AttachmentDocumentInfo> CompletePreparation { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int PrepareCalls { get; private set; }
        public int PreviewCalls { get; private set; }
        public TaskCompletionSource PreviewStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<BitmapSource?> PreviewCompletion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long? SavedQuota { get; private set; }
        public List<string> ClearedIds { get; } = [];
        public List<string> DeletedIds { get; } = [];
        public Task<FileLibrarySnapshot> ReadSnapshotAsync(CancellationToken token = default)
        {
            ReadStarted.TrySetResult();
            return FailRead ? Task.FromException<FileLibrarySnapshot>(new IOException(@"SECRET D:\private\file.txt")) :
                DelayRead ? CompleteRead.Task : Task.FromResult(Snapshot);
        }
        public Task<AttachmentDocumentInfo> PrepareForQuestionAsync(string id, CancellationToken token = default)
        {
            PrepareCalls++; PreparationStarted.TrySetResult();
            return DelayPreparation ? CompletePreparation.Task : Task.FromResult(WrongPreparedIdentity ? Prepared with { Id = new string('C', 64) } : Prepared);
        }
        public Task<BitmapSource?> ReadThumbnailAsync(string id, CancellationToken token = default)
        {
            PreviewCalls++;
            PreviewStarted.TrySetResult();
            return PreviewCompletion.Task;
        }
        public Task<FileLibraryActionResult> ClearParsedCacheAsync(string id, CancellationToken token = default)
        {
            ClearedIds.Add(id);
            Snapshot = Snapshot with { Files = Snapshot.Files.Select(item => item.Id == id ? item with { HasParsedText = false, ParsedTextBytes = 0 } : item).ToArray() };
            return Task.FromResult(new FileLibraryActionResult("", ReusableDatabaseBytes: MiB));
        }
        public Task<FileLibraryActionResult> DeleteManagedCopyAsync(string id, CancellationToken token = default)
        {
            DeletedIds.Add(id); Snapshot = Snapshot with { Files = Snapshot.Files.Where(item => item.Id != id).ToArray() };
            return Task.FromResult(new FileLibraryActionResult("", RemovedFileBytes: MiB));
        }
        public Task SetCacheQuotaAsync(long bytes, CancellationToken token = default)
        { SavedQuota = bytes; Snapshot = Snapshot with { CacheQuotaBytes = bytes }; return Task.CompletedTask; }
    }
    private sealed class PendingWorkspace : IAttachmentWorkspace
    {
        public TaskCompletionSource<AttachmentDocumentInfo> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<AttachmentDocumentInfo> ImportLocalAsync(string path, CancellationToken cancellationToken = default) => Completion.Task;
        public IReadOnlyList<QqAiAssistant.App.Services.LocalAi.AiEvidence> ReadEvidence(IReadOnlyList<string> ids, CancellationToken cancellationToken = default) => [];
        public AttachmentTextUnit ReadUnit(string id, int unit) => throw new NotSupportedException();
    }
}
