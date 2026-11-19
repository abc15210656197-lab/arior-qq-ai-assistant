using QqAiAssistant.App.Services.Attachments;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal Task OpenFileLibraryItemAsync(FileLibraryItemViewModel row, Func<string, string> open)
    {
        if (_disposed || !_fileLibraryItems.Contains(row) || IsFileLibraryBusy) return Task.CompletedTask;
        SelectedFileLibraryItem = row;
        if (!row.Item.HasOriginal)
        {
            SetFileLibraryStatus("本机没有这份原件，可以从来源重新保存。", true);
            return Task.CompletedTask;
        }

        return RunFileLibraryOperationAsync("正在准备打开文件…", true, async (service, token) =>
        {
            try
            {
                var path = await service.MaterializeForOpeningAsync(row.Item.Id, token);
                token.ThrowIfCancellationRequested();
                if (!_disposed && IsFileLibraryShown &&
                    ReferenceEquals(service, _fileLibraryService)) SetFileLibraryStatus(open(path));
                // The user left the page meanwhile: the file is not opened, and the loading text must not stay behind.
                else if (!_disposed) SetFileLibraryStatus("已离开文件库，文件未打开。");
            }
            catch (AttachmentReadException error) when (error.Code is "file_open_original_unavailable" or "file_open_source_changed")
            {
                if (!_disposed) SetFileLibraryStatus(error.Message, true);
            }
        });
    }
}
