using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App;

public partial class MainWindow : Window
{
    private MainWindowViewModel? _chatViewModel;
    private DispatcherOperation? _pendingConversationScroll;
    private string _lastPendingQuestion = string.Empty;
    private bool _closed;
    private readonly DispatcherTimer _statusTimer;
    private readonly DispatcherTimer _workspaceNoticeTimer;
    private bool _workspaceNoticeReady;

    public MainWindow()
    {
        InitializeComponent();
        ConfigureAcademicRuleEditor();
        ConfigureAcademicSettingsCards();
        GroupMemoryManagement.AiEditRequested += OpenMemoryAiEditor;
        GroupMemoryManagement.AttachGlobalKnowledge(GlobalKnowledge);
        GroupMemoryManagement.ScheduleRequested += OpenScheduleFromMemory;
        ConfigureShellChrome();
        ConfigureComposerPopupMotion();
        QuestionInput.TextChanged += QuestionInput_OnTextChanged;
        CommandManager.AddPreviewCanExecuteHandler(QuestionInput, QuestionInput_OnPreviewCanExecute);
        CommandManager.AddPreviewExecutedHandler(QuestionInput, QuestionInput_OnPreviewExecuted);
        WheelScrollBehavior.SetIsEnabled(this, true);
        _statusTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _statusTimer.Tick += OnStatusTick;
        _statusTimer.Start();
        _workspaceNoticeTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(5) };
        _workspaceNoticeTimer.Tick += OnWorkspaceNoticeTimeout;
        MinHeight = Math.Min(640, SystemParameters.WorkArea.Height);
        MinWidth = Math.Min(980, SystemParameters.WorkArea.Width);
        // Bound the initial restored size only. Windows maximizes the outer frame
        // to the current monitor, including the resize border outside its work area.
        Width = Math.Min(1280, SystemParameters.WorkArea.Width);
        Height = Math.Min(820, SystemParameters.WorkArea.Height);
        DataContextChanged += OnChatDataContextChanged;
        Activated += OnInboxForegroundChanged;
        Deactivated += OnInboxForegroundChanged;
        StateChanged += OnInboxForegroundChanged;
        IsVisibleChanged += OnInboxVisibilityChanged;
        Closing += (_, args) =>
        {
            if (DataContext is not MainWindowViewModel { HasAnyActiveChatQuestion: true } viewModel) return;
            args.Cancel = true;
            viewModel.ReportCloseWhileAnswering();
        };
        Closed += OnChatWindowClosed;
        ObserveChat(DataContext as MainWindowViewModel);
        ConfigureWorkspaceTransitions();
    }

    private int _mentionTriggerStart = -1;

    private void QuestionInput_OnPreviewKeyDown(object sender, KeyEventArgs eventArgs)
    {
        if (DataContext is MainWindowViewModel vm && vm.IsAcademicMentionPopupOpen)
        {
            if (eventArgs.Key == Key.Down)
            {
                eventArgs.Handled = true;
                if (vm.AcademicMentionSuggestions.Count > 0)
                {
                    vm.SelectedAcademicMentionIndex = (vm.SelectedAcademicMentionIndex + 1) % vm.AcademicMentionSuggestions.Count;
                    ScrollHighlightedMentionIntoView(vm.SelectedAcademicMentionIndex);
                }
                return;
            }
            if (eventArgs.Key == Key.Up)
            {
                eventArgs.Handled = true;
                if (vm.AcademicMentionSuggestions.Count > 0)
                {
                    vm.SelectedAcademicMentionIndex = (vm.SelectedAcademicMentionIndex - 1 + vm.AcademicMentionSuggestions.Count) % vm.AcademicMentionSuggestions.Count;
                    ScrollHighlightedMentionIntoView(vm.SelectedAcademicMentionIndex);
                }
                return;
            }
            if (eventArgs.Key == Key.Escape)
            {
                eventArgs.Handled = true;
                _mentionTriggerStart = -1;
                vm.CloseAcademicMentionPopup();
                return;
            }
            if (eventArgs.Key is Key.Enter or Key.Tab && Keyboard.Modifiers == ModifierKeys.None)
            {
                eventArgs.Handled = true;
                if (vm.SelectedAcademicMentionIndex >= 0 && vm.SelectedAcademicMentionIndex < vm.AcademicMentionSuggestions.Count)
                    AcceptAcademicMention(vm, vm.AcademicMentionSuggestions[vm.SelectedAcademicMentionIndex]);
                return;
            }
        }
        // IME composition uses ImeProcessed rather than Enter; Shift+Enter stays a newline.
        if (eventArgs.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
        eventArgs.Handled = true;
        if (sender is TextBox input) input.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        if (DataContext is MainWindowViewModel viewModel && viewModel.AskAiCommand.CanExecute(null))
            viewModel.AskAiCommand.Execute(null);
    }

    private void QuestionInput_OnTextChanged(object sender, TextChangedEventArgs eventArgs)
    {
        if (DataContext is not MainWindowViewModel vm || sender is not TextBox input) return;
        var caret = input.CaretIndex;
        var text = input.Text ?? string.Empty;
        if (caret <= 0 || caret > text.Length)
        {
            _mentionTriggerStart = -1;
            vm.CloseAcademicMentionPopup();
            return;
        }
        var atIndex = text.LastIndexOf('@', caret - 1);
        if (atIndex >= 0)
        {
            var token = text[(atIndex + 1)..caret];
            if (!token.Any(char.IsWhiteSpace) && token.Length <= 40)
            {
                _mentionTriggerStart = atIndex;
                vm.UpdateAcademicMentionFilter(token);
                return;
            }
        }
        _mentionTriggerStart = -1;
        vm.CloseAcademicMentionPopup();
    }

    private void AcademicMentionCategory_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is MainWindowViewModel vm && sender is FrameworkElement { DataContext: AcademicMentionCategoryTab tab })
        {
            vm.SelectAcademicMentionCategory(tab.Key);
            AcademicMentionScrollViewer?.ScrollToTop();
        }
    }

    private void ScrollHighlightedMentionIntoView(int index)
    {
        if (AcademicMentionList is null || index < 0) return;
        if (AcademicMentionList.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement container)
            container.BringIntoView();
    }

    private void AcademicMentionItem_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is MainWindowViewModel vm && sender is FrameworkElement { DataContext: AcademicMentionOption option })
            AcceptAcademicMention(vm, option);
    }

    private void OpenAcademicMention_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        CloseComposerMenus();
        if (DataContext is not MainWindowViewModel vm) return;
        QuestionInput.Focus();
        var caret = QuestionInput.CaretIndex;
        var text = QuestionInput.Text ?? string.Empty;
        var insert = "@";
        QuestionInput.Text = text.Insert(caret, insert);
        QuestionInput.CaretIndex = caret + insert.Length;
        _mentionTriggerStart = caret;
        vm.UpdateAcademicMentionFilter(string.Empty);
    }

    private void AcceptAcademicMention(MainWindowViewModel vm, AcademicMentionOption option)
    {
        var text = QuestionInput.Text ?? string.Empty;
        var caret = QuestionInput.CaretIndex;
        var start = _mentionTriggerStart;
        _mentionTriggerStart = -1;
        if (start >= 0 && start <= caret && caret <= text.Length)
        {
            var replacement = $"@{option.Title} ";
            QuestionInput.Text = text[..start] + replacement + text[caret..];
            QuestionInput.CaretIndex = start + replacement.Length;
        }
        vm.AddAcademicMention(option);
        QuestionInput.Focus();
    }

    private void QuestionInput_OnPreviewCanExecute(object sender, CanExecuteRoutedEventArgs args)
    {
        if (args.Command != ApplicationCommands.Paste || DataContext is not MainWindowViewModel { CanAddLocalAttachments: true } ||
            ClipboardAttachment() is null) return;
        args.CanExecute = true;
        args.Handled = true;
    }

    private async void QuestionInput_OnPreviewExecuted(object sender, ExecutedRoutedEventArgs args)
    {
        if (args.Command != ApplicationCommands.Paste || DataContext is not MainWindowViewModel { CanAddLocalAttachments: true } model ||
            ClipboardAttachment() is not { } data) return;
        args.Handled = true;
        await AddComposerAttachmentAsync(model, data);
    }

    private static IDataObject? ClipboardAttachment()
    {
        try { return Clipboard.GetDataObject() is { } data && ComposerAttachmentInput.HasAttachment(data) ? data : null; }
        catch (ExternalException) { return null; }
    }

    private void QuestionComposer_OnPreviewDragOver(object sender, DragEventArgs args)
    {
        try
        {
            if (!ComposerAttachmentInput.HasAttachment(args.Data)) return;
            args.Effects = DataContext is MainWindowViewModel { CanAddLocalAttachments: true } &&
                args.AllowedEffects.HasFlag(DragDropEffects.Copy) ? DragDropEffects.Copy : DragDropEffects.None;
            args.Handled = true;
        }
        catch (ExternalException) { }
    }

    private async void QuestionComposer_OnPreviewDrop(object sender, DragEventArgs args)
    {
        if (DataContext is not MainWindowViewModel { CanAddLocalAttachments: true } model) return;
        try { if (!ComposerAttachmentInput.HasAttachment(args.Data)) return; }
        catch (ExternalException) { return; }
        args.Handled = true;
        args.Effects = DragDropEffects.Copy;
        QuestionInput.Focus();
        await AddComposerAttachmentAsync(model, args.Data);
    }

    private static async Task AddComposerAttachmentAsync(MainWindowViewModel viewModel, IDataObject data)
    {
        string? tempPath = null;
        try
        {
            var paths = ComposerAttachmentInput.ReadPaths(data);
            if (paths.Length > 0)
            {
                await viewModel.AddLocalAttachmentsAsync(paths);
                return;
            }
            var pngBytes = ComposerAttachmentInput.TryReadPngBytes(data);
            if (pngBytes is not null)
            {
                tempPath = MainWindowViewModel.CreateClipboardImageTempPath();
                var targetPath = tempPath;
                await Task.Run(() => File.WriteAllBytes(targetPath, pngBytes));
                await viewModel.AddLocalAttachmentsAsync([tempPath]);
                return;
            }
            if (ComposerAttachmentInput.ReadImage(data) is not { } image)
            {
                viewModel.ReportComposerImageFailure();
                return;
            }
            // Copy raw pixels on the UI thread into a thread-independent buffer before encoding PNG off-thread:
            // clipboard InteropBitmap / BitmapFrameDecode instances are Dispatcher-affined and throw
            // InvalidOperationException if accessed from a ThreadPool worker.
            var snapshot = ComposerAttachmentInput.CaptureSnapshot(image);
            tempPath = MainWindowViewModel.CreateClipboardImageTempPath();
            var encodedPath = tempPath;
            await Task.Run(() => ComposerAttachmentInput.SaveSnapshotAsPng(snapshot, encodedPath));
            await viewModel.AddLocalAttachmentsAsync([tempPath]);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ExternalException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            viewModel.ReportComposerImageFailure();
        }
        finally
        {
            if (tempPath is not null)
                try { File.Delete(tempPath); } catch { }
        }
    }

    private async void AddAttachment_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        try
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
        catch { /* Attachment errors are reported inline and must not crash the UI thread. */ }
    }

    private void ComposerMenuAction_OnClick(object sender, RoutedEventArgs eventArgs) => CloseComposerMenus();

    private void ComposerQuickPrompt_OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs eventArgs)
    {
        if (sender is FrameworkElement element && eventArgs.NewValue is true && element.IsLoaded)
            MotionReveal.Play(element, offsetY: 0, offsetX: 0, durationMs: 160);
    }

    private void CloseComposerMenus()
    {
        ComposerPlusToggle.IsChecked = false;
        ComposerModelToggle.IsChecked = false;
        _mentionTriggerStart = -1;
        _chatViewModel?.CloseAcademicMentionPopup();
    }

    // The in-app confirmation of 存储管理 captures the selected file; only that file is deleted, after 删除 there.
    private void DeleteFileLibraryCopy_OnClick(object sender, RoutedEventArgs eventArgs) =>
        OpenStorageConfirmation(sender, model => model.BeginFileLibraryDelete());

    private async void QqAttachment_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        try
        {
            if (sender is FrameworkElement { DataContext: InboxAttachmentOption option } && DataContext is MainWindowViewModel viewModel)
            {
                var before = viewModel.AttachedDocuments.Count;
                await viewModel.PrepareQqAttachmentAsync(option);
                if (viewModel.AttachedDocuments.Count > before) viewModel.ShowAiCommand.Execute(null);
            }
        }
        catch { /* AttachmentStatus surfaces errors inline without crashing WPF. */ }
    }

    private async void AttachmentPreview_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        try
        {
            if (sender is not FrameworkElement { DataContext: AttachedDocumentViewModel document } || DataContext is not MainWindowViewModel viewModel) return;
            if (document.Thumbnail is { } bitmap)
            {
                var imagePreview = new Window
                {
                    Owner = this, Title = document.DisplayName, Width = 480, Height = 400,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = System.Windows.Media.Brushes.White,
                    Content = new Image { Source = bitmap, Stretch = System.Windows.Media.Stretch.Uniform, Margin = new Thickness(14) }
                };
                OwnedWindowMotion.Attach(imagePreview);
                imagePreview.Show();
                return;
            }
            var cancellation = new CancellationTokenSource();
            var previewToken = cancellation.Token;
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
                    var unit = await viewModel.ReadAttachedUnitAsync(document.Id, target, previewToken);
                    if (previewToken.IsCancellationRequested) return;
                    number = target;
                    title.Text = $"{unit.Locator} · {target}/{document.Info.UnitCount}" + (unit.IsOcr ? " · 文字识别" : "") +
                        (document.Info.HasUnreadVisuals ? "\n仅提取文字；视觉内容未完整审阅。" : "");
                    text.Text = unit.Text;
                    previous.IsEnabled = number > 1; next.IsEnabled = number < document.Info.UnitCount;
                }
                catch (OperationCanceledException) { }
                catch { if (!previewToken.IsCancellationRequested) title.Text = "这段附件未能读取，请重新选择附件后重试。"; }
            }
            previous.Click += async (_, _) => { try { await Load(number - 1); } catch { } };
            next.Click += async (_, _) => { try { await Load(number + 1); } catch { } };
            preview.Closed += (_, _) => { cancellation.Cancel(); cancellation.Dispose(); };
            OwnedWindowMotion.Attach(preview);
            preview.Show();
            await Load(1);
        }
        catch { /* Preview failures must never terminate the UI process. */ }
    }

    private void ConversationOpen_OnClick(object sender, RoutedEventArgs eventArgs)
    {
        if (sender is FrameworkElement { DataContext: GroupOptionViewModel conversation } &&
            DataContext is MainWindowViewModel viewModel)
        {
            if (TryOpenConversationMemory(viewModel, conversation)) return;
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

    private void RenderAnswer(object sender)
    {
        if (sender is not ContentControl host) return;
        if (host.DataContext is not ChatTurnViewModel turn)
        {
            host.Content = null;
            return;
        }

        var document = turn.Presentation;
        if (host.Content is AnswerView existing && ReferenceEquals(existing.Document, document)) return;
        host.Content = new AnswerView(document, streaming: false, openAttachment: attachment =>
            OpenAnswerAttachmentAsync(attachment, document.Citations.FirstOrDefault(citation => citation.MessageId == attachment.MessageId)),
            navigateSource: citation => NavigateToInboxMessageAsync(citation.GroupId, citation.MessageId),
            openAttachmentFolder: attachment => OpenLocalAnswerAttachmentAsync(attachment, selectInExplorer: true),
            animateEntrance: turn.TryConsumeCompletionEntrance(),
            reviewAnswer: turn.ReviewSnapshot is not null && DataContext is MainWindowViewModel viewModel
                ? () => viewModel.ReviewAnswerAsync(turn) : null,
            reviewFeedback: turn.ReviewFeedback, isReviewing: turn.IsReviewing, isReviewed: turn.IsReviewed);
    }

    private void OnChatDataContextChanged(object sender, DependencyPropertyChangedEventArgs eventArgs)
    {
        var viewModel = eventArgs.NewValue as MainWindowViewModel;
        var animatedDestination = _newChatTransitionRunning && ReferenceEquals(viewModel, _newChatTransitionTarget);
        if (!animatedDestination) CancelNewChatTransition();
        ResetAcademicPeekMotion();
        ObserveChat(viewModel);
        if (!IsLoaded || _closed || viewModel is null) return;
        if (!animatedDestination) ResetThreadWelcome(viewModel);
        if (!viewModel.IsChatEmpty)
        {
            if (!animatedDestination && _shellEntranceFinished && ConversationStage.IsVisible)
                MotionReveal.Play(ConversationContent, offsetY: 0, durationMs: 185);
            ScheduleConversationScroll(viewModel);
        }
    }

    private void HistorySession_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: ChatHistorySession session } ||
            _chatViewModel is not { } viewModel) return;
        viewModel.SelectedHistorySession = session;
        viewModel.OpenSelectedHistoryCommand.Execute(null);
    }

    private void ObserveChat(MainWindowViewModel? viewModel)
    {
        _pendingConversationScroll?.Abort();
        _pendingConversationScroll = null;
        if (_chatViewModel is not null)
        {
            _chatViewModel.IsInboxForeground = false;
            _chatViewModel.PropertyChanged -= OnChatViewModelPropertyChanged;
            _chatViewModel.NewChatStarting -= OnNewChatStarting;
            _chatViewModel.FocusAcademicItemRequested -= FocusAcademicItemFromChat;
            _chatViewModel.InboxTimelineWillPrepend -= OnInboxTimelineWillPrepend;
            _chatViewModel.InboxTimelineChanged -= OnInboxTimelineChanged;
        }
        _chatViewModel = viewModel;
        RefreshWorkspaceNoticeCountdown();
        UpdateInboxForeground();
        UpdateSettingsSidebar(animate: false);
        SetAcademicMentionPopupOpen(viewModel?.IsAcademicMentionPopupOpen == true, animate: false);
        _lastPendingQuestion = viewModel?.AiPendingQuestion ?? string.Empty;
        if (viewModel is null || _closed) return;
        viewModel.PropertyChanged += OnChatViewModelPropertyChanged;
        viewModel.NewChatStarting += OnNewChatStarting;
        viewModel.FocusAcademicItemRequested += FocusAcademicItemFromChat;
        viewModel.InboxTimelineWillPrepend += OnInboxTimelineWillPrepend;
        viewModel.InboxTimelineChanged += OnInboxTimelineChanged;
    }

    private void OnChatViewModelPropertyChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (sender is MainWindowViewModel mentionViewModel &&
            eventArgs.PropertyName == nameof(MainWindowViewModel.IsAcademicMentionPopupOpen))
        {
            ForActiveChat(mentionViewModel, () => SetAcademicMentionPopupOpen(mentionViewModel.IsAcademicMentionPopupOpen));
            return;
        }
        if (sender is MainWindowViewModel memoryViewModel && eventArgs.PropertyName is
            nameof(MainWindowViewModel.SelectedMemoryGroupId) or nameof(MainWindowViewModel.IsMemoryManagementVisible))
        {
            ForActiveChat(memoryViewModel, () =>
            {
                if (_academicDrawerOpen && memoryViewModel.IsMemoryManagementVisible)
                    CloseAcademicDrawer(animate: false, restoreFocus: false);
                SynchronizeSelectedGroupMemory(memoryViewModel);
                UpdateInboxForeground();
            });
            return;
        }
        if (sender is MainWindowViewModel modeViewModel && eventArgs.PropertyName is
            nameof(MainWindowViewModel.IsInboxMode) or nameof(MainWindowViewModel.IsAiMode) or nameof(MainWindowViewModel.IsWorkspaceVisible))
        {
            ForActiveChat(modeViewModel, () =>
            {
                if (_academicDrawerOpen && (!modeViewModel.IsWorkspaceVisible || !modeViewModel.IsAiMode))
                    CloseAcademicDrawer(animate: false, restoreFocus: false);
            });
            return;
        }
        if (eventArgs.PropertyName == nameof(MainWindowViewModel.WorkspaceNoticeAutoDismiss) &&
            sender is MainWindowViewModel noticeViewModel)
        {
            ForActiveChat(noticeViewModel, RefreshWorkspaceNoticeCountdown);
            return;
        }
        if (eventArgs.PropertyName == nameof(MainWindowViewModel.IsChatEmpty) &&
            _chatViewModel is { IsChatEmpty: false } && !_newChatTransitionRunning)
            PlayFirstQuestionLandmarkExit();
        else if (eventArgs.PropertyName == nameof(MainWindowViewModel.IsChatEmpty) && ReferenceEquals(sender, _chatViewModel) &&
                 _chatViewModel is { IsChatEmpty: true } && _landmarkExitRequested && !_newChatTransitionRunning)
            RestoreWelcomeAfterEmptiedThread();
        if (eventArgs.PropertyName == nameof(MainWindowViewModel.WorkspaceGreeting))
        {
            RefreshGreetingAnimation();
            return;
        }
        if (eventArgs.PropertyName is nameof(MainWindowViewModel.IsSettingsVisible) or nameof(MainWindowViewModel.IsHistoryVisible))
        {
            if (sender is MainWindowViewModel navViewModel)
                ForActiveChat(navViewModel, () =>
                {
                    if (_academicDrawerOpen && (navViewModel.IsSettingsVisible || navViewModel.IsHistoryVisible))
                        CloseAcademicDrawer(animate: false, restoreFocus: false);
                });
            // Queue the rail first: a failing inbox refresh must not keep the settings rail beside the workspace.
            QueueSettingsSidebarUpdate();
            UpdateInboxForeground();
            return;
        }
        if (sender is not MainWindowViewModel viewModel ||
            eventArgs.PropertyName != nameof(MainWindowViewModel.AiPendingQuestion)) return;
        ForActiveChat(viewModel, () =>
        {
            var submitted = _lastPendingQuestion.Length == 0 && viewModel.AiPendingQuestion.Length > 0;
            _lastPendingQuestion = viewModel.AiPendingQuestion;
            if (submitted)
            {
                if (!viewModel.HasChatTurns)
                {
                    CancelNewChatTransition();
                    PlayFirstQuestionAcademicPeekExit();
                }
                PlayFirstQuestionLandmarkExit();
                ScheduleConversationScroll(viewModel);
                _ = Dispatcher.InvokeAsync(() =>
                {
                    if (!_closed && PendingQuestionBubble.IsVisible)
                        MotionReveal.Play(PendingQuestionBubble, offsetY: 8, durationMs: 200);
                }, DispatcherPriority.Loaded);
            }
        });
    }

    private void StreamingAnswerHost_OnLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is not ContentControl host || host.Content is StreamingAnswerView) return;
        var preview = new StreamingAnswerView();
        preview.SetBinding(StreamingAnswerView.MarkdownProperty, nameof(MainWindowViewModel.AiStreamingText));
        host.Content = preview;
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
        _pendingConversationScroll?.Abort();
        _pendingConversationScroll = Dispatcher.InvokeAsync(() =>
        {
            _pendingConversationScroll = null;
            if (!_closed && IsLoaded && ReferenceEquals(_chatViewModel, viewModel))
                RevealLatestQuestion(ConversationScroll);
        }, DispatcherPriority.Loaded);
    }

    internal static void RevealLatestQuestion(ScrollViewer viewer)
    {
        // A finite offset keeps the reader here as the answer below grows.
        viewer.ScrollToVerticalOffset(viewer.ScrollableHeight);
    }

    private void OnChatWindowClosed(object? sender, EventArgs eventArgs)
    {
        _statusTimer.Stop();
        _statusTimer.Tick -= OnStatusTick;
        _workspaceNoticeTimer.Stop();
        _workspaceNoticeTimer.Tick -= OnWorkspaceNoticeTimeout;
        if (_chatViewModel is not null) _chatViewModel.IsInboxForeground = false;
        _closed = true;
        _answerAttachmentLifetime.Cancel();
        _answerAttachmentLifetime.Dispose();
        StopWorkspaceTransitions();
        DisposeWorkspaceLandmark();
        RightSlideVisibility.Stop(HistoryOverlay);
        RightSlideVisibility.Stop(AcademicSettingsSectionPage);
        RightSlideVisibility.Stop(NewConversationGroupingOverlay);
        DataContextChanged -= OnChatDataContextChanged;
        Closed -= OnChatWindowClosed;
        Activated -= OnInboxForegroundChanged;
        Deactivated -= OnInboxForegroundChanged;
        StateChanged -= OnInboxForegroundChanged;
        IsVisibleChanged -= OnInboxVisibilityChanged;
        ObserveChat(null);
    }

    private void RefreshWorkspaceNoticeCountdown()
    {
        _workspaceNoticeTimer.Stop();
        if (_workspaceNoticeReady && _chatViewModel is { WorkspaceNoticeAutoDismiss: true })
            _workspaceNoticeTimer.Start();
    }

    private void OnWorkspaceNoticeTimeout(object? sender, EventArgs e)
    {
        _workspaceNoticeTimer.Stop();
        _chatViewModel?.DismissTransientWorkspaceNotice();
    }

    private void OnStatusTick(object? sender, EventArgs e)
    {
        if (_closed || _chatViewModel is not { } viewModel) return;
        viewModel.RefreshGreeting(DateTimeOffset.Now);
        if (viewModel.IsAiBusy) viewModel.RefreshWorkspaceStatus();
    }

    private void OnInboxForegroundChanged(object? sender, EventArgs eventArgs) => UpdateInboxForeground();
    private void OnInboxVisibilityChanged(object sender, DependencyPropertyChangedEventArgs eventArgs) => UpdateInboxForeground();
    private void UpdateInboxForeground()
    {
        if (_chatViewModel is not null)
            _chatViewModel.IsInboxForeground = !_closed && !_chatViewModel.IsSettingsVisible && !_chatViewModel.IsHistoryVisible &&
                !_chatViewModel.IsMemoryManagementVisible && IsActive && IsVisible && WindowState != WindowState.Minimized;
        if (_chatViewModel is { IsInboxForeground: true })
        {
            QueueInboxViewportMentionCheck();
            _ = RefreshVisibleInboxImagesAsync();
        }
    }
}
