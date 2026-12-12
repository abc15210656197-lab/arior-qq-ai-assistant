using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Presentation;

public partial class StorageView
{
    private readonly Dictionary<Image, CancellationTokenSource> _fileThumbnailLoads = new();

    private void FileLibraryList_OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.WidthChanged && args.NewSize.Width > 0 && DataContext is MainWindowViewModel model)
            model.ResizeFileLibraryGallery(args.NewSize.Width);
    }

    private void ToggleFileLibrarySelection_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: FileLibraryItemViewModel item } &&
            DataContext is MainWindowViewModel model)
            model.ToggleFileLibrarySelection(item);
    }

    private async void OpenFileLibraryItem_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: FileLibraryItemViewModel item } &&
            DataContext is MainWindowViewModel model)
            await model.OpenFileLibraryItemAsync(item, OpenFileLibraryOriginal);
    }

    private static string OpenFileLibraryOriginal(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) ||
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new FileNotFoundException("文件副本已不可用。", path);

        var launch = FileLibraryStartInfo(path);
        try { using var process = Process.Start(launch); }
        catch (Win32Exception error) when (launch.UseShellExecute && error.NativeErrorCode is 31 or 1155)
        {
            using var process = Process.Start(MainWindow.AnswerAttachmentStartInfo(path, selectInExplorer: true));
            return "Windows 尚未为这个格式设置默认应用，已在文件夹中选中文件。";
        }
        return launch.UseShellExecute ? "已用默认应用打开。" : "已在文件夹中选中文件。";
    }

    internal static ProcessStartInfo FileLibraryStartInfo(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".doc" or ".xls" or ".ppt" or ".svg" or ".ico" or ".heic" or ".avif" or
            ".raf" or ".raw" or ".arw" or ".cr2" or ".cr3" or ".dng" or ".nef" or ".orf" or ".rw2" or
            ".psd" or ".ai" or ".avi" or ".wmv" or ".aac" or ".ogg" or ".webm" or ".zip" or ".7z" or ".rar")
            return new(path) { UseShellExecute = true, Verb = "open" };
        return MainWindow.AnswerAttachmentStartInfo(path, selectInExplorer: false);
    }

    private void FileThumbnail_OnLoaded(object sender, RoutedEventArgs args) => UpdateFileThumbnail((Image)sender);

    private void FileThumbnail_OnUnloaded(object sender, RoutedEventArgs args) => ReleaseFileThumbnail((Image)sender);

    private void FileThumbnail_OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args) =>
        UpdateFileThumbnail((Image)sender);

    private void FileThumbnail_OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        var image = (Image)sender;
        ReleaseFileThumbnail(image);
        UpdateFileThumbnail(image);
    }

    private async void UpdateFileThumbnail(Image image)
    {
        if (!image.IsLoaded || !image.IsVisible)
        {
            ReleaseFileThumbnail(image);
            return;
        }
        if (image.Source is not null || _fileThumbnailLoads.ContainsKey(image) ||
            image.DataContext is not FileLibraryItemViewModel row || DataContext is not MainWindowViewModel model) return;

        using var load = new CancellationTokenSource();
        _fileThumbnailLoads.Add(image, load);
        try
        {
            var thumbnail = await model.ReadFileLibraryThumbnailAsync(row, load.Token);
            if (!load.IsCancellationRequested && image.IsLoaded && image.IsVisible &&
                ReferenceEquals(image.DataContext, row) && ReferenceEquals(DataContext, model)) image.Source = thumbnail;
        }
        finally
        {
            if (_fileThumbnailLoads.TryGetValue(image, out var current) && ReferenceEquals(current, load))
                _fileThumbnailLoads.Remove(image);
        }
    }

    private void ReleaseFileThumbnail(Image image)
    {
        if (_fileThumbnailLoads.Remove(image, out var load)) load.Cancel();
        image.Source = null;
    }
}
