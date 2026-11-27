using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App;

/// <summary>
/// Reachable from a startup that stopped for lack of space: removes old program versions the user ticks and the
/// program's scratch files without opening the archive, so the user can free space and then enter normally.
/// </summary>
public sealed class LowSpaceCleanupWindow : Window
{
    private readonly string _runningDirectory;
    private readonly TextBlock _free;
    private readonly TextBlock _releaseText;
    private readonly StackPanel _releaseList;
    private readonly TextBlock _releaseSelection;
    private readonly TextBlock _temporaryText;
    private readonly TextBlock _status;
    private readonly Button _selectAllReleases;
    private readonly Button _cleanReleases;
    private readonly Button _cleanTemporary;
    private readonly Button _done;
    // The same in-app confirmation as 存储管理, inside this window instead of a system dialog.
    private readonly StorageConfirmationOverlay _confirmation = new();
    private AppMaintenanceInventory? _inventory;
    private IReadOnlyList<StorageReleaseOption> _releaseOptions = [];
    private TemporaryFilesSummary? _temporary;
    private bool _busy;
    private bool _lastActionFailed;

    public LowSpaceCleanupWindow(string runningDirectory)
    {
        _runningDirectory = runningDirectory;
        SetResourceReference(FontFamilyProperty, "AppReadingFont");
        SetResourceReference(BackgroundProperty, "CardBrush");
        Title = "清理 D 盘空间";
        Width = 480; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new Thickness(28, 24, 28, 22) };
        panel.Children.Add(Text("清理 D 盘空间", 20, FontWeights.SemiBold, new Thickness(0, 0, 0, 6)));
        _free = Text("正在检查…", 13, FontWeights.Normal, new Thickness(0, 0, 0, 16));
        panel.Children.Add(_free);
        (_releaseText, _releaseList, _releaseSelection, _selectAllReleases, _cleanReleases) = ReleaseCard(panel);
        (_temporaryText, _cleanTemporary) = Card(panel, "临时文件", "清理临时文件");
        var note = Text("消息、附件等数据要在程序内清理：可用空间至少 2 GiB 时，在启动提示中选择“受限进入”，到“设置 → 存储管理”处理。",
            12, FontWeights.Normal, new Thickness(0, 4, 0, 0));
        note.SetResourceReference(TextBlock.ForegroundProperty, "MutedInkBrush");
        panel.Children.Add(note);
        _status = Text("", 12, FontWeights.Normal, new Thickness(0, 10, 0, 0));
        _status.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");
        panel.Children.Add(_status);
        _done = new Button { Content = "完成", MinWidth = 88, IsCancel = true, IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        _done.Click += (_, _) => { if (!_busy && _confirmation.Confirmation is null) Close(); };
        panel.Children.Add(_done);
        var root = new Grid();
        root.Children.Add(panel);
        root.Children.Add(_confirmation);
        Content = root;
        _selectAllReleases.Click += (_, _) =>
        {
            if (_busy) return;
            foreach (var option in _releaseOptions.Where(item => item.CanSelect)) option.IsSelected = true;
        };
        _cleanReleases.Click += async (_, _) => await CleanReleasesAsync();
        _cleanTemporary.Click += async (_, _) => await CleanTemporaryAsync();
        Closing += (_, args) => args.Cancel = _busy;
        OwnedWindowMotion.Attach(this);
        Loaded += async (_, _) => await RefreshAsync(null);
    }

    private async Task RefreshAsync(string? result)
    {
        SetBusy(true);
        try
        {
            var (releases, temporary, free) = await Task.Run(() =>
            {
                _inventory ??= AppMaintenanceInventory.OpenForLowSpace(_runningDirectory);
                return (_inventory.ReadReleases(), _inventory.ReadTemporaryFiles(), _inventory.AvailableBytes);
            });
            _temporary = temporary;
            _free.Text = $"D 盘可用 {Gib(free)}；" + (free >= StoragePressurePolicy.InstallationMinimumBytes
                ? "已达到正常启动所需的 5 GiB，关闭此窗口后会重新进入。" : "正常启动需要至少 5 GiB。");
            ShowReleases(releases);
            _temporaryText.Text = temporary.Bytes == 0 ? "没有可清理的临时文件。" :
                $"引擎临时目录、打开附件时的临时副本等，共 {Size(temporary.Bytes)}。正在使用的会跳过。";
            _status.Text = result ?? string.Empty;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _status.Text = "目录检查未通过，暂不能清理：" + StoragePreparationFailure.Describe(exception);
            _inventory = null;
        }
        finally { SetBusy(false); }
    }

    // A refresh keeps the ticks of versions that are still removable; nothing is ticked at first.
    private void ShowReleases(IReadOnlyList<AppReleaseEntry> releases)
    {
        var ticked = _releaseOptions.Where(item => item.IsSelected).Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        _releaseOptions = releases.Select(item => new StorageReleaseOption(item, TimeZoneInfo.Local, ticked.Contains(item.Name), UpdateButtons)).ToArray();
        var removable = _releaseOptions.Where(item => item.CanSelect).ToArray();
        _releaseText.Text = removable.Length == 0
            ? $"共 {releases.Count} 个版本，没有可删除的旧版本（保留正在运行的、最新的和上一版）。"
            : $"{removable.Length} 个旧版本共 {Size(removable.Sum(item => item.Bytes))} 可删除。勾选要删除的版本。";
        _releaseList.Children.Clear();
        foreach (var option in _releaseOptions) _releaseList.Children.Add(ReleaseRow(option));
    }

    private Task CleanReleasesAsync()
    {
        var selected = _releaseOptions.Where(item => item.CanSelect && item.IsSelected).ToArray();
        if (_busy || _inventory is not { } inventory || selected.Length == 0) return Task.CompletedTask;
        // Only the names shown in the confirmation are passed; the inventory removes only those still removable.
        var names = selected.Select(item => item.Name).ToArray();
        OpenConfirmation(_cleanReleases, "删除旧版本程序", StorageReleaseOption.DescribeDeletion(selected), async () =>
        {
            SetBusy(true);
            string text;
            try { text = Describe("旧版本", await Task.Run(() => inventory.DeleteReleases(names))); _lastActionFailed = false; }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            { text = "旧版本未能删除：" + StoragePreparationFailure.Describe(exception); _lastActionFailed = true; }
            await RefreshAsync(text);
        });
        return Task.CompletedTask;
    }

    private Task CleanTemporaryAsync()
    {
        if (_busy || _inventory is not { } inventory || _temporary is not { Bytes: > 0 } temporary) return Task.CompletedTask;
        OpenConfirmation(_cleanTemporary, "清理临时文件", $"将删除约 {Size(temporary.Bytes)} 临时文件；正在使用的会跳过。\n\n删除后不能撤销。", async () =>
        {
            SetBusy(true);
            string text;
            try { text = Describe("临时文件", await Task.Run(() => inventory.DeleteTemporaryFiles())); _lastActionFailed = false; }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            { text = "临时文件未能删除：" + StoragePreparationFailure.Describe(exception); _lastActionFailed = true; }
            await RefreshAsync(text);
        });
        return Task.CompletedTask;
    }

    // Opens the in-window confirmation; the deletion runs only from its 删除 button, once.
    private void OpenConfirmation(Button origin, string title, string body, Func<Task> run)
    {
        if (_busy || _confirmation.Confirmation is not null) return;
        var card = new StorageConfirmation(title, "删除", true, string.Empty, CloseConfirmation, item => _ = RunConfirmationAsync(item));
        card.SetReady(body, () => _busy ? "正在处理，请稍候。" : null, run);
        // While the card is open, Esc and Enter belong to it, not to 完成.
        _done.IsCancel = false; _done.IsDefault = false;
        _confirmation.ReturnFocusTarget = origin;
        _confirmation.FallbackFocusTarget = _done;
        _confirmation.Confirmation = card;
    }

    private async Task RunConfirmationAsync(StorageConfirmation card)
    {
        if (!ReferenceEquals(_confirmation.Confirmation, card) || card.Run is not { } run || !card.TryBeginExecuting("正在删除…")) return;
        await run();
        card.SetDone(_status.Text.Length == 0 ? "已完成。" : _status.Text, _lastActionFailed);
    }

    private void CloseConfirmation(StorageConfirmation card)
    {
        if (!ReferenceEquals(_confirmation.Confirmation, card) || !card.CanCancel) return;
        card.CancelPending();
        _confirmation.Confirmation = null;
        _done.IsCancel = true; _done.IsDefault = true;
    }

    internal static string Describe(string what, MaintenanceCleanupResult result) =>
        $"{what}：已释放 {Size(result.RemovedBytes)}" +
        (result.SkippedInUse > 0 ? $"；{result.SkippedInUse} 项正在使用，已跳过" : string.Empty) +
        (result.Failed > 0 ? $"；{result.Failed} 项未能删除，可稍后重试" : string.Empty) + "。";

    private void SetBusy(bool busy)
    {
        _busy = busy;
        if (busy) _status.Text = "正在处理…";
        _releaseList.IsEnabled = !busy;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var ready = !_busy && _inventory is not null;
        var selected = _releaseOptions.Where(item => item.CanSelect && item.IsSelected).ToArray();
        _cleanReleases.IsEnabled = ready && selected.Length > 0;
        _selectAllReleases.IsEnabled = ready && _releaseOptions.Any(item => item.CanSelect && !item.IsSelected);
        _cleanTemporary.IsEnabled = ready && _temporary is { Bytes: > 0 };
        _releaseSelection.Text = selected.Length == 0 ? "未选择。正在运行的、最新的和上一版不能删除。"
            : $"已选 {selected.Length} 个，共 {Size(selected.Sum(item => item.Bytes))}。";
    }

    private static string Size(long bytes) => MainWindowViewModel.FormatLibraryBytes(bytes);
    private static string Gib(long bytes) => (bytes / (double)StoragePressurePolicy.OneGiB).ToString("F2", CultureInfo.InvariantCulture) + " GiB";

    // One installed version: a tick box for removable ones, a role tag for kept ones.
    private static FrameworkElement ReleaseRow(StorageReleaseOption option)
    {
        var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3), MinHeight = 28 };
        var box = new CheckBox { IsEnabled = option.CanSelect, VerticalAlignment = VerticalAlignment.Center, Width = 28,
            Visibility = option.CanSelect ? Visibility.Visible : Visibility.Hidden };
        box.SetBinding(ToggleButton.IsCheckedProperty, new Binding(nameof(StorageReleaseOption.IsSelected)) { Source = option, Mode = BindingMode.TwoWay });
        AutomationProperties.SetName(box, option.AccessibleName);
        DockPanel.SetDock(box, Dock.Left);
        row.Children.Add(box);
        if (option.HasRole)
        {
            var tag = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(7, 1, 7, 1), Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center, ToolTip = "保留，不能删除" };
            tag.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");
            var role = new TextBlock { Text = option.RoleText, FontSize = 11 };
            role.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            tag.Child = role;
            DockPanel.SetDock(tag, Dock.Right);
            row.Children.Add(tag);
        }
        var size = Text(option.SizeText, 12, FontWeights.Normal, new Thickness(8, 0, 0, 0));
        size.SetResourceReference(TextBlock.ForegroundProperty, "MutedInkBrush");
        size.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(size, Dock.Right);
        row.Children.Add(size);
        var installed = Text(option.InstalledText + " 安装", 13, FontWeights.Normal, new Thickness(0));
        installed.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(installed);
        return row;
    }

    private static (TextBlock Detail, StackPanel List, TextBlock Selection, Button SelectAll, Button Delete) ReleaseCard(Panel parent)
    {
        var card = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 0, 0, 10) };
        card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        var content = new StackPanel();
        content.Children.Add(Text("旧版本程序", 14, FontWeights.SemiBold, new Thickness(0, 0, 0, 4)));
        var detail = Text("正在统计…", 12, FontWeights.Normal, new Thickness(0, 0, 0, 6));
        detail.SetResourceReference(TextBlock.ForegroundProperty, "MutedInkBrush");
        content.Children.Add(detail);
        var list = new StackPanel();
        content.Children.Add(new ScrollViewer { Content = list, MaxHeight = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        var selection = Text("", 12, FontWeights.Normal, new Thickness(0, 6, 0, 8));
        selection.SetResourceReference(TextBlock.ForegroundProperty, "MutedInkBrush");
        content.Children.Add(selection);
        var actions = new WrapPanel();
        var selectAll = new Button { Content = "全选可删除", MinWidth = 96, Margin = new Thickness(0, 0, 8, 0), IsEnabled = false };
        selectAll.SetResourceReference(StyleProperty, "QuietButton");
        var delete = new Button { Content = "删除所选…", MinWidth = 104, IsEnabled = false };
        actions.Children.Add(selectAll);
        actions.Children.Add(delete);
        content.Children.Add(actions);
        card.Child = content;
        parent.Children.Add(card);
        return (detail, list, selection, selectAll, delete);
    }

    private static (TextBlock Detail, Button Action) Card(Panel parent, string title, string action)
    {
        var card = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 0, 0, 10) };
        card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        var dock = new DockPanel();
        var button = new Button { Content = action, MinWidth = 104, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0), IsEnabled = false };
        DockPanel.SetDock(button, Dock.Right);
        dock.Children.Add(button);
        var texts = new StackPanel();
        texts.Children.Add(Text(title, 14, FontWeights.SemiBold, new Thickness(0, 0, 0, 4)));
        var detail = Text("正在统计…", 12, FontWeights.Normal, new Thickness(0));
        detail.SetResourceReference(TextBlock.ForegroundProperty, "MutedInkBrush");
        texts.Children.Add(detail);
        dock.Children.Add(texts);
        card.Child = dock;
        parent.Children.Add(card);
        return (detail, button);
    }

    private static TextBlock Text(string text, double size, FontWeight weight, Thickness margin)
    {
        var block = new TextBlock { Text = text, FontSize = size, FontWeight = weight, Margin = margin, TextWrapping = TextWrapping.Wrap };
        block.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
        return block;
    }
}
