using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App;

public partial class MainWindow : Window
{
    private MainWindowViewModel? _chatViewModel;
    private DispatcherOperation? _pendingConversationScroll;
    private bool _lastAiBusy;
    private string _lastPendingQuestion = string.Empty;
    private bool _closed;
    private readonly DispatcherTimer _statusTimer;

    public MainWindow()
    {
        InitializeComponent();
        WheelScrollBehavior.SetIsEnabled(this, true);
        _statusTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _statusTimer.Tick += OnStatusTick;
        _statusTimer.Start();
        MinHeight = Math.Min(640, SystemParameters.WorkArea.Height);
        MinWidth = Math.Min(980, SystemParameters.WorkArea.Width);
        MaxHeight = SystemParameters.WorkArea.Height;
        MaxWidth = SystemParameters.WorkArea.Width;
        Width = Math.Min(1280, SystemParameters.WorkArea.Width);
        Height = Math.Min(820, SystemParameters.WorkArea.Height);
        DataContextChanged += OnChatDataContextChanged;
        Activated += OnInboxForegroundChanged;
        Deactivated += OnInboxForegroundChanged;
        StateChanged += OnInboxForegroundChanged;
        IsVisibleChanged += OnInboxVisibilityChanged;
        Closed += OnChatWindowClosed;
        ObserveChat(DataContext as MainWindowViewModel);
    }

    private void QuestionInput_OnPreviewKeyDown(object sender, KeyEventArgs eventArgs)
    {
        // IME composition uses ImeProcessed rather than Enter; Shift+Enter stays a newline.
        if (eventArgs.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
        eventArgs.Handled = true;
        if (sender is TextBox input) input.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        if (DataContext is MainWindowViewModel viewModel && viewModel.AskAiCommand.CanExecute(null))
            viewModel.AskAiCommand.Execute(null);
    }

    private async void AddAttachment_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        CloseComposerMenus();
        if (DataContext is not MainWindowViewModel viewModel || !viewModel.CanAddLocalAttachments) return;
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = "添加附件 · 仅在发送问题时交给所选模型", Multiselect = true, CheckFileExists = true,
            Filter = "支持的文档与图片|*.pdf;*.docx;*.pptx;*.xlsx;*.txt;*.md;*.csv;*.json;*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.webp"
        };
        if (picker.ShowDialog(this) == true) await viewModel.AddLocalAttachmentsAsync(picker.FileNames);
    }

    private void ComposerMenuAction_OnClick(object sender, RoutedEventArgs eventArgs) => CloseComposerMenus();

    private void CloseComposerMenus()
    {
        ComposerPlusToggle.IsChecked = false;
        ComposerModelToggle.IsChecked = false;
    }

    private async void DeleteFileLibraryCopy_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is not MainWindowViewModel viewModel || !viewModel.CanDeleteFileLibraryItem ||
            viewModel.SelectedFileLibraryItem is not { } selected) return;
        var confirmedId = selected.Item.Id;
        var choice = MessageBox.Show(this,
            $"删除“{selected.DisplayName}”在助手中的原件、预览和解析缓存？\n\n不会删除你原来的本机来源文件，也不会撤回 QQ 消息。QQ 原件可能无法再次下载，请确认不再需要。\n\n数据库中清除的空间供后续复用，数据库文件不一定立即缩小。",
            "删除助手副本", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (choice == MessageBoxResult.Yes) await viewModel.DeleteFileLibraryManagedCopyAsync(confirmedId);
    }

    private async void QqAttachment_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        if (sender is FrameworkElement { DataContext: InboxAttachmentOption option } && DataContext is MainWindowViewModel viewModel)
        {
            var before = viewModel.AttachedDocuments.Count;
            await viewModel.PrepareQqAttachmentAsync(option);
            if (viewModel.AttachedDocuments.Count > before) viewModel.ShowAiCommand.Execute(null);
        }
    }

    private async void AttachmentPreview_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        if (sender is not FrameworkElement { DataContext: AttachedDocumentViewModel document } || DataContext is not MainWindowViewModel viewModel) return;
        var cancellation = new CancellationTokenSource();
        var preview = new Window { Owner = this, Title = document.DisplayName + " · 本机文字预览", Width = 760, Height = 560,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = System.Windows.Media.Brushes.White };
        var body = new Grid { Margin = new Thickness(18) };
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition());
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var title = new TextBlock { Text = "读取中…", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,10) };
        var text = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, BorderThickness = new Thickness(0) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,10,0,0) };
        var previous = new Button { Content = "上一段", Margin = new Thickness(0,0,8,0) };
        var next = new Button { Content = "下一段" };
        actions.Children.Add(previous); actions.Children.Add(next);
        Grid.SetRow(text, 1); Grid.SetRow(actions, 2);
        body.Children.Add(title); body.Children.Add(text); body.Children.Add(actions); preview.Content = body;
        var number = 1;
        async Task Load(int target)
        {
            previous.IsEnabled = next.IsEnabled = false;
            try
            {
                var unit = await viewModel.ReadAttachedUnitAsync(document.Id, target, cancellation.Token);
                if (cancellation.IsCancellationRequested) return;
                number = target;
                title.Text = $"{unit.Locator} · {target}/{document.Info.UnitCount}" + (unit.IsOcr ? " · 文字识别" : "") +
                    (document.Info.HasUnreadVisuals ? "\n仅提取文字；视觉内容未完整审阅。" : "");
                text.Text = unit.Text;
                previous.IsEnabled = number > 1; next.IsEnabled = number < document.Info.UnitCount;
            }
            catch (OperationCanceledException) { }
            catch { if (!cancellation.IsCancellationRequested) title.Text = "这段附件未能读取，请重新选择附件后重试。"; }
        }
        previous.Click += async (_, _) => await Load(number - 1);
        next.Click += async (_, _) => await Load(number + 1);
        preview.Closed += (_, _) => { cancellation.Cancel(); cancellation.Dispose(); };
        preview.Show();
        await Load(1);
    }

    private void ConversationOpen_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        if (sender is FrameworkElement { DataContext: GroupOptionViewModel conversation } &&
            DataContext is MainWindowViewModel viewModel)
        {
            viewModel.ActiveConversation = conversation;
            viewModel.ShowInboxCommand.Execute(null);
        }
    }

    private void GroupingManager_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is MainWindowViewModel viewModel) viewModel.OpenConversationGrouping();
    }

    private void ConversationGrouping_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        if (sender is FrameworkElement { DataContext: GroupOptionViewModel conversation } &&
            DataContext is MainWindowViewModel viewModel)
            viewModel.OpenConversationGrouping(conversation);
    }

    private void AnswerHost_OnLoaded(object sender, RoutedEventArgs eventArgs) => RenderAnswer(sender);

    private void Timeline_OnLoaded(object sender, RoutedEventArgs eventArgs)
    {
        if (sender is not ContentControl host || host.Content is RangeTimeline) return;
        var timeline = new RangeTimeline { IsEmbeddedComposerLayout = true };
        timeline.SetBinding(RangeTimeline.SegmentsSourceProperty, new Binding("DataContext.CoverageTimelineSegments") { Source = this });
        timeline.SegmentSelected += (_, args) =>
        { if (DataContext is MainWindowViewModel viewModel) viewModel.SelectCoverageSegment(args.Segment); };
        host.Content = timeline;
    }

    private void AnswerHost_OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs eventArgs)
        => RenderAnswer(sender);

    private static void RenderAnswer(object sender)
    {
        if (sender is not ContentControl host) return;
        if (host.DataContext is not ChatTurnViewModel turn)
        {
            host.Content = null;
            return;
        }

        var document = turn.Presentation;
        if (host.Content is AnswerView existing && ReferenceEquals(existing.Document, document)) return;
        host.Content = new AnswerView(document);
    }

    private void OnChatDataContextChanged(object sender, DependencyPropertyChangedEventArgs eventArgs)
        => ObserveChat(eventArgs.NewValue as MainWindowViewModel);

    private void ObserveChat(MainWindowViewModel? viewModel)
    {
        _pendingConversationScroll?.Abort();
        _pendingConversationScroll = null;
        if (_chatViewModel is not null)
        {
            _chatViewModel.IsInboxForeground = false;
            _chatViewModel.ChatTurns.CollectionChanged -= OnChatTurnsChanged;
            _chatViewModel.PropertyChanged -= OnChatViewModelPropertyChanged;
        }
        _chatViewModel = viewModel;
        UpdateInboxForeground();
        _lastAiBusy = viewModel?.IsAiBusy ?? false;
        _lastPendingQuestion = viewModel?.AiPendingQuestion ?? string.Empty;
        if (viewModel is null || _closed) return;
        viewModel.ChatTurns.CollectionChanged += OnChatTurnsChanged;
        viewModel.PropertyChanged += OnChatViewModelPropertyChanged;
    }

    private void OnChatTurnsChanged(object? sender, NotifyCollectionChangedEventArgs eventArgs)
    {
        var viewModel = _chatViewModel;
        if (viewModel is null || !ReferenceEquals(sender, viewModel.ChatTurns) ||
            !FollowsChatChange(eventArgs, viewModel.ChatTurns.Count)) return;
        ForActiveChat(viewModel, () => ScheduleConversationScroll(viewModel));
    }

    /// <summary>
    /// A new or replaced turn scrolls to the end. Older history inserted at the top while the
    /// reader is up there must keep the reading position instead.
    /// </summary>
    internal static bool FollowsChatChange(NotifyCollectionChangedEventArgs change, int count) => change.Action switch
    {
        NotifyCollectionChangedAction.Replace => true,
        NotifyCollectionChangedAction.Add => change.NewStartingIndex < 0 ||
            change.NewStartingIndex + (change.NewItems?.Count ?? 1) >= count,
        _ => false,
    };

    private void OnChatViewModelPropertyChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName is nameof(MainWindowViewModel.IsSettingsVisible) or nameof(MainWindowViewModel.IsHistoryVisible))
        {
            UpdateInboxForeground();
            return;
        }
        if (sender is MainWindowViewModel streamingViewModel && eventArgs.PropertyName == nameof(MainWindowViewModel.AiStreamingText))
        {
            ForActiveChat(streamingViewModel, () =>
            {
                if (ConversationScroll.ScrollableHeight - ConversationScroll.VerticalOffset < 70)
                    ScheduleConversationScroll(streamingViewModel);
            });
            return;
        }
        if (sender is not MainWindowViewModel viewModel ||
            eventArgs.PropertyName is not (nameof(MainWindowViewModel.AiPendingQuestion) or nameof(MainWindowViewModel.IsAiBusy))) return;
        ForActiveChat(viewModel, () =>
        {
            var changed = _lastAiBusy != viewModel.IsAiBusy ||
                !string.Equals(_lastPendingQuestion, viewModel.AiPendingQuestion, StringComparison.Ordinal);
            _lastAiBusy = viewModel.IsAiBusy;
            _lastPendingQuestion = viewModel.AiPendingQuestion;
            if (changed) ScheduleConversationScroll(viewModel);
        });
    }

    private void ForActiveChat(MainWindowViewModel viewModel, Action action)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        void Apply()
        {
            if (!_closed && ReferenceEquals(_chatViewModel, viewModel)) action();
        }
        if (Dispatcher.CheckAccess()) Apply();
        else _ = Dispatcher.InvokeAsync(Apply, DispatcherPriority.DataBind);
    }

    private void ScheduleConversationScroll(MainWindowViewModel viewModel)
    {
        // Coalesce actual new messages/state transitions after bindings and layout.
        // No ScrollChanged handler is attached: reading older messages never forces a jump.
        _pendingConversationScroll?.Abort();
        _pendingConversationScroll = Dispatcher.InvokeAsync(() =>
        {
            _pendingConversationScroll = null;
            if (!_closed && IsLoaded && ReferenceEquals(_chatViewModel, viewModel))
                ConversationScroll.ScrollToEnd();
        }, DispatcherPriority.Loaded);
    }

    private void OnChatWindowClosed(object? sender, EventArgs eventArgs)
    {
        _statusTimer.Stop();
        _statusTimer.Tick -= OnStatusTick;
        if (_chatViewModel is not null) _chatViewModel.IsInboxForeground = false;
        _closed = true;
        DataContextChanged -= OnChatDataContextChanged;
        Closed -= OnChatWindowClosed;
        Activated -= OnInboxForegroundChanged;
        Deactivated -= OnInboxForegroundChanged;
        StateChanged -= OnInboxForegroundChanged;
        IsVisibleChanged -= OnInboxVisibilityChanged;
        ObserveChat(null);
    }

    private void OnStatusTick(object? sender, EventArgs e)
    {
        if (!_closed && _chatViewModel?.IsAiBusy == true) _chatViewModel.RefreshWorkspaceStatus();
    }

    private void OnInboxForegroundChanged(object? sender, EventArgs eventArgs) => UpdateInboxForeground();
    private void OnInboxVisibilityChanged(object sender, DependencyPropertyChangedEventArgs eventArgs) => UpdateInboxForeground();
    private void UpdateInboxForeground()
    {
        if (_chatViewModel is not null)
            _chatViewModel.IsInboxForeground = !_closed && !_chatViewModel.IsSettingsVisible && !_chatViewModel.IsHistoryVisible && IsActive && IsVisible && WindowState != WindowState.Minimized;
        if (_chatViewModel is { IsInboxForeground: true }) _ = RefreshVisibleInboxImagesAsync();
    }
}
