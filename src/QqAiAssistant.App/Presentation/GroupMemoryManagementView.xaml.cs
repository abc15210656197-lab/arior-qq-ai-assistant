using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal partial class GroupMemoryManagementView : UserControl, IKnowledgeCardActions
{
    private KnowledgeCardsView? _globalKnowledge;
    /// <summary>The user asked to see the academic schedule, where current matters are kept.</summary>
    internal event Action? ScheduleRequested;
    private readonly GroupMemoryManagementState _state = new();
    private readonly DispatcherTimer _activityTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private IAcademicDrawerSource? _source;
    private ClientPreferences? _preferences;
    private bool _loadingParallelism;
    private AcademicDrawerSnapshot? _snapshot;
    private bool _starting;
    private bool _saving;
    private bool _pausing;
    private int _refreshQueued;
    private int _refreshRevision;
    private bool _refreshReading;
    private bool _refreshWhenShown;
    private Task _refreshTask = Task.CompletedTask;
    private static readonly AcademicDrawerSnapshot Unconnected = new(null, [], "", false);
    private GroupMemoryOutcomeRow[] _resultRows = [];
    private ActiveGroupRow[] _activeRows = [];
    internal event Action<string, string, Action<string>>? AiEditRequested;

    public static readonly DependencyProperty ProfileSummaryProperty = DependencyProperty.Register(nameof(ProfileSummary),
        typeof(string), typeof(GroupMemoryManagementView), new PropertyMetadata("尚未填写个人档案。"));
    public string ProfileSummary { get => (string)GetValue(ProfileSummaryProperty); private set => SetValue(ProfileSummaryProperty, value); }

    public GroupMemoryManagementView()
    {
        InitializeComponent();
        ParallelismPicker.ItemsSource = Enumerable.Range(1, ClientPreferences.MaximumGroupMemoryParallelism);
        MemoryRoot.DataContext = _state;
        GroupKnowledge.Attach(this);
        _state.PropertyChanged += State_OnPropertyChanged;
        _activityTimer.Tick += (_, _) => UpdateActivityTiming();
        IsVisibleChanged += (_, _) =>
        {
            UpdateActivityTimer();
            if (IsVisible && _refreshWhenShown) StartRefresh();
        };
        RefreshAvailability();
    }

    /// <summary>The latest off-thread snapshot read; completes once it was applied or dropped.</summary>
    internal Task RefreshTask => _refreshTask;

    internal void Configure(IAcademicDrawerSource source, ClientPreferences? preferences = null)
    {
        var replaced = _source is { } previous && !ReferenceEquals(previous, source);
        Detach();
        _source = source;
        _preferences = preferences;
        SelectParallelism(preferences?.GroupMemoryParallelism ?? ClientPreferences.DefaultGroupMemoryParallelism);
        source.Changed += QueueRefresh;
        // Another account's groups must not stay on screen while the new snapshot is read.
        if (replaced) ApplySnapshot(Unconnected);
        RefreshAvailability();
        StartRefresh();
    }

    internal void Detach()
    {
        if (_source is { } source) source.Changed -= QueueRefresh;
        _source = null;
        _preferences = null;
        _snapshot = null;
        _refreshWhenShown = false;
        _activityTimer.Stop();
    }

    internal void SelectGroup(string? groupId) => _state.SelectGroup(groupId);

    internal void SetMonitorGroupHint(string? groupName)
    {
        GroupSelectionHint.Text = groupName is null ? "从左侧选择群聊，查看和校准它的记忆。" :
            $"暂时无法显示「{groupName}」的群聊背景和知识卡。";
    }

    internal void ScrollToGroupStart() => GroupDetailsScroll.ScrollToTop();

    /// <summary>Shows the cards for every group in a list placed elsewhere (the 整体记忆 page), kept from the same snapshot.</summary>
    internal void AttachGlobalKnowledge(KnowledgeCardsView view)
    {
        _globalKnowledge = view;
        view.Attach(this);
        view.IsVisibleChanged += (_, _) =>
        {
            if (view.IsVisible && _refreshWhenShown) StartRefresh();
        };
        RefreshKnowledge();
    }

    private void RefreshKnowledge()
    {
        var snapshot = _snapshot ?? Unconnected;
        var names = snapshot.AllVisibleGroups.DistinctBy(group => group.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Id, group => group.Name, StringComparer.Ordinal);
        var selected = _state.SelectedGroup?.GroupId;
        // A group taken into cards no longer uses its old memory text or note, so they are not shown for editing.
        var migrated = selected is not null && snapshot.KnowledgeMigratedGroups.Contains(selected);
        GroupKnowledge.Show(snapshot.KnowledgeCards, selected, everyGroup: false, names);
        _globalKnowledge?.Show(snapshot.KnowledgeCards, null, everyGroup: true, names);
        GroupBackgroundCard.Visibility = migrated ? Visibility.Collapsed : Visibility.Visible;
        var hasOldMemory = selected is not null && (snapshot.GroupBackgrounds.Any(background => background.GroupId == selected && background.IsComplete) ||
            snapshot.GroupMemoryRevisions.ContainsKey(selected) || !string.IsNullOrWhiteSpace(snapshot.GroupBackgroundNotes.GetValueOrDefault(selected)));
        MigrationNotice.Visibility = !migrated && hasOldMemory ? Visibility.Visible : Visibility.Collapsed;
        MigrationStatus.Text = snapshot.KnowledgeStatus ?? "";
        MigrationStatus.Visibility = string.IsNullOrEmpty(snapshot.KnowledgeStatus) ? Visibility.Collapsed : Visibility.Visible;
        NoteDisclosure.Visibility = migrated ? Visibility.Collapsed : Visibility.Visible;
        CalibrationHeading.Text = migrated ? "待补充问题" : "校准记忆";
        // Reading on in the archive now ends in cards: the read is followed by taking its text into knowledge.
        RefreshGroupButton.Content = migrated ? "从历史补读" : "更新这个群";
        RefreshGroupButton.ToolTip = migrated
            ? "从这个群上次读到的位置接着读本机归档，读出的知识整理成卡片。"
            : "从这个群上次成功整理的位置接着读。没有新增消息时保留原记忆。";
        CalibrationSection.Visibility = migrated && !_state.HasPendingQuestions && !_state.HasArchivedQuestions
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private bool SelectedGroupIsMigrated => _state.SelectedGroup?.GroupId is { } selected &&
        _snapshot?.KnowledgeMigratedGroups.Contains(selected) == true;

    private void OpenSchedule_OnClick(object sender, RoutedEventArgs args) => ScheduleRequested?.Invoke();

    private async void MigrateNow_OnClick(object sender, RoutedEventArgs args)
    {
        if (_state.SelectedGroup is not { } row || !IsVisibleGroup(row.GroupId)) return;
        MigrateNowButton.IsEnabled = false;
        try { await RunActionAsync(source => source.MigrateKnowledgeGroupNowAsync(row.GroupId), "未能开始整理，请重试。"); }
        finally { MigrateNowButton.IsEnabled = true; }
    }

    Task<string?> IKnowledgeCardActions.SaveKnowledgeCardAsync(string? id, AcademicKnowledgeKind kind, string text, string? key,
        string? groupId) =>
        groupId is not null && !IsVisibleGroup(groupId) ? Task.FromResult<string?>("此群已隐藏，不能编辑它的知识。") :
        KnowledgeActionAsync(source => source.SaveKnowledgeCardAsync(id, kind, text, key, groupId), "知识未能保存，请重试。");

    Task<string?> IKnowledgeCardActions.ConfirmKnowledgeCardAsync(string id) =>
        KnowledgeActionAsync(source => source.ConfirmKnowledgeCardAsync(id), "未能采用这条知识，请重试。");

    Task<string?> IKnowledgeCardActions.DeleteKnowledgeCardAsync(string id) =>
        KnowledgeActionAsync(source => source.DeleteKnowledgeCardAsync(id), "未能删除这条知识，请重试。");

    Task<string?> IKnowledgeCardActions.OpenKnowledgeEvidenceAsync(AcademicSource evidence) =>
        !IsVisibleGroup(evidence.GroupId) ? Task.FromResult<string?>("原消息所在的群已隐藏。") :
        KnowledgeActionAsync(source => source.OpenEvidenceAsync(evidence), "暂时无法打开原消息，请重试。");

    // The list shows its own failure, so the page's status line is not left repeating it.
    private async Task<string?> KnowledgeActionAsync(Func<IAcademicDrawerSource, Task> action, string failure)
    {
        if (_source is null) return "连接 QQ 并打开本机归档后才能编辑知识。";
        if (_saving) return "另一项操作正在进行，请稍后再试。";
        if (await RunActionAsync(action, failure)) return null;
        var message = string.IsNullOrEmpty(ActionStatus.Text) ? failure : ActionStatus.Text;
        ActionStatus.Text = "";
        return message;
    }

    private void State_OnPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(GroupMemoryManagementState.ProfileSummary)) ProfileSummary = _state.ProfileSummary;
        if (args.PropertyName == nameof(GroupMemoryManagementState.SelectedGroup))
        {
            GroupDetailsScroll.ScrollToTop();
            RefreshAvailability();
            RefreshKnowledge();
        }
    }

    // Raised by background readers on any thread.
    private void QueueRefresh()
    {
        if (Dispatcher.HasShutdownStarted || Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            // A hidden page only notes that it is behind and reads once when it is shown again. The list of cards for
            // every group on the other memory page counts as showing it.
            if (!IsVisible && _globalKnowledge?.IsVisible != true) _refreshWhenShown = _source is not null;
            else StartRefresh();
        }, DispatcherPriority.Background);
    }

    // GetSnapshot waits on the workflow lock that background readers hold for seconds. On the UI thread that wait
    // froze the whole window, so the snapshot is read on the thread pool. One read runs at a time; requests made
    // during it cause exactly one more read, and a result for an older request or another source is dropped.
    private void StartRefresh()
    {
        if (_source is null) return;
        _refreshWhenShown = false;
        _refreshRevision++;
        if (_refreshReading) return;
        _refreshTask = ReadSnapshotAsync();
    }

    // Callers read _snapshot right after an action (for example the saved revision), so wait for the fresh one.
    private Task RefreshAndWaitAsync()
    {
        StartRefresh();
        return _refreshTask;
    }

    private async Task ReadSnapshotAsync()
    {
        _refreshReading = true;
        try
        {
            int revision;
            do
            {
                revision = _refreshRevision;
                if (_source is not { } source) return;
                var snapshot = await new OffDispatcherRead<AcademicDrawerSnapshot>(source.GetSnapshot, Dispatcher);
                if (revision != _refreshRevision) continue;
                // Detached meanwhile: the result belongs to a source this view no longer shows.
                if (!ReferenceEquals(source, _source)) return;
                // A failed read keeps the last usable snapshot. The next change retries.
                if (snapshot is null) return;
                ApplySnapshot(snapshot);
            }
            while (revision != _refreshRevision);
        }
        catch (Exception) { /* Keep the last usable snapshot. The next change retries. */ }
        finally { _refreshReading = false; }
    }

    private void ApplySnapshot(AcademicDrawerSnapshot snapshot)
    {
        _snapshot = snapshot;
        _state.ApplySnapshot(_snapshot);
        ReadStatus.Text = _snapshot.GroupBackgroundStatus ??
            (_snapshot.Workflow is null ? "连接 QQ 并打开本机归档后，即可整理逐群记忆。" :
                "已有记忆从上次成功的位置续读，最多带上之前 10 条作上下文。首次整理读取全部本机归档。");
        RefreshActivity();
        RefreshResults(_snapshot);
        RefreshHeadline();
        RefreshAvailability();
        RefreshKnowledge();
    }

    private void RefreshResults(AcademicDrawerSnapshot snapshot)
    {
        var rows = GroupMemoryOutcomeRow.FromSnapshot(snapshot);
        var isCurrentRun = snapshot.IsBuildingGroupBackgrounds && snapshot.GroupBackgroundActivity is { Finished: null };
        ResultHeading.Text = isCurrentRun ? "本轮结果" : "整理结果";
        RunResults.Visibility = rows.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (_resultRows.SequenceEqual(rows)) return;
        _resultRows = rows;
        ResultRows.ItemsSource = rows;
        var headingOutcomes = isCurrentRun && snapshot.GroupBackgroundActivity is { TargetGroupIds.Count: > 0 }
            ? new[] { GroupMemoryOutcome.Complete, GroupMemoryOutcome.Unchanged, GroupMemoryOutcome.Failed, GroupMemoryOutcome.Running, GroupMemoryOutcome.Queued }
            : Enum.GetValues<GroupMemoryOutcome>();
        ResultCounts.ItemsSource = headingOutcomes
            .Where(outcome => outcome is not (GroupMemoryOutcome.Queued or GroupMemoryOutcome.Unchanged) || rows.Any(row => row.Outcome == outcome))
            .Select(outcome => new
            {
                Outcome = outcome,
                Label = $"{GroupMemoryOutcomeRow.Describe(outcome)} {rows.Count(row => row.Outcome == outcome):N0}"
            }).ToArray();
    }

    private void RefreshHeadline()
    {
        var activity = _snapshot is { IsBuildingGroupBackgrounds: true, GroupBackgroundActivity.Finished: null }
            ? _snapshot.GroupBackgroundActivity : null;
        var total = activity?.TotalGroups ?? _resultRows.Length;
        var complete = activity?.CompletedGroups ?? _resultRows.Count(row => row.Outcome is GroupMemoryOutcome.Complete or GroupMemoryOutcome.Unchanged);
        var active = _activeRows.Length;
        var queued = _resultRows.Count(row => row.Outcome == GroupMemoryOutcome.Queued);
        var failed = _resultRows.Count(row => row.Outcome == GroupMemoryOutcome.Failed);
        RunHeadline.Text = total == 0 ? "暂无整理记录" :
            $"已完成 {complete:N0} / {total:N0} 个群" + (active > 0 ? $" · {active} 个整理中" : "") +
            (queued > 0 ? $" · {queued} 个排队中" : "") + (failed > 0 ? $" · {failed} 个失败" : "");
        RunHeadline.ToolTip = ReadStatus.Text;
    }

    private void RefreshActivity()
    {
        var activity = _snapshot?.GroupBackgroundActivity;
        var active = _snapshot?.IsBuildingGroupBackgrounds == true && activity is { Finished: null }
            ? activity.ActiveGroups.Where(work => IsVisibleGroup(work.GroupId)).ToArray()
            : [];
        if (!_activeRows.Select(row => row.Work).SequenceEqual(active))
        {
            _activeRows = active.Select(work => new ActiveGroupRow(work)).ToArray();
            RunMarkers.ItemsSource = ActiveRunRows.ItemsSource = _activeRows;
        }
        ActiveRunRows.Visibility = active.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumn(RunMetrics, active.Length == 0 ? 0 : 1);
        RunMetrics.HorizontalAlignment = active.Length == 0 ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        RunActivity.Visibility = activity is null ? Visibility.Collapsed : Visibility.Visible;
        if (activity is not null)
        {
            RunModel.Text = $"{activity.ModelId} / {activity.ReasoningEffort}";
            RunRequests.Text = $"模型调用 {activity.Requests:N0} 次 · 已返回用量 {activity.UsageReportedRequests:N0} 次";
            RunUsage.Text = activity.Usage is { } reported
                ? $"输入 {reported.InputTokens:N0} token\n输出 {reported.OutputTokens:N0} token"
                : "暂无已返回的 token 用量";
        }
        UpdateActivityTimer();
    }

    private void UpdateActivityTimer()
    {
        _activityTimer.IsEnabled = IsVisible && _snapshot?.GroupBackgroundActivity is { Finished: null };
        UpdateActivityTiming();
    }

    private void UpdateActivityTiming()
    {
        if (_snapshot?.GroupBackgroundActivity is not { } activity) return;
        var now = activity.Finished ?? Stopwatch.GetTimestamp();
        RunTiming.Text = $"用时 {FormatElapsed(Stopwatch.GetElapsedTime(activity.Started, now))}";
        foreach (var row in _activeRows) row.UpdateWait(now);
    }

    private static string FormatElapsed(TimeSpan elapsed) => elapsed.TotalHours >= 1
        ? $"{(int)elapsed.TotalHours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
        : $"{elapsed.Minutes:00}:{elapsed.Seconds:00}";

    private sealed class ActiveGroupRow(AcademicGroupBackgroundWork work) : INotifyPropertyChanged
    {
        public AcademicGroupBackgroundWork Work { get; } = work;
        public bool HasModelRequest => Work.RequestStarted is not null;
        public string Detail => HasModelRequest ? $"{Work.Stage} · 正在{Work.RequestDescription}，等待模型返回" : Work.Stage;
        public string StatusTooltip => $"{Work.Name}\n{(HasModelRequest ? "模型处理中" : "归档处理中")} · {Detail}";
        public string Wait { get; private set; } = "";
        public event PropertyChangedEventHandler? PropertyChanged;

        public void UpdateWait(long now)
        {
            if (Work.RequestStarted is not { } started) return;
            var wait = FormatElapsed(Stopwatch.GetElapsedTime(started, now));
            if (Wait == wait) return;
            Wait = wait;
            PropertyChanged?.Invoke(this, new(nameof(Wait)));
        }
    }

    private void RefreshAvailability()
    {
        var running = _starting || _snapshot?.IsBuildingGroupBackgrounds == true;
        var available = _source is not null && _snapshot?.Workflow is not null && _snapshot.AllVisibleGroups.Count > 0;
        InitializeButton.IsEnabled = available && !running;
        ContinueAllButton.IsEnabled = available && !running;
        RetryFailedButton.IsEnabled = available && !running && _resultRows.Any(row => row.Outcome == GroupMemoryOutcome.Failed);
        RefreshGroupButton.IsEnabled = available && !running && _state.HasSelectedGroup;
        PauseButton.IsEnabled = running && !_pausing;
        PauseButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        PauseButton.Content = _pausing ? "正在暂停…" : "暂停";
        ParallelismPanel.Visibility = _preferences is null ? Visibility.Collapsed : Visibility.Visible;
        ParallelismPicker.IsEnabled = !running;
    }

    private void SelectParallelism(int count)
    {
        _loadingParallelism = true;
        try { ParallelismPicker.SelectedItem = count; }
        finally { _loadingParallelism = false; }
    }

    private long _parallelismSaveVersion;

    private async void Parallelism_OnSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_loadingParallelism || _preferences is not { } preferences || ParallelismPicker.SelectedItem is not int count ||
            count == preferences.GroupMemoryParallelism) return;
        var version = ++_parallelismSaveVersion;
        try
        {
            await preferences.SaveGroupMemoryParallelismAsync(count);
            if (version == _parallelismSaveVersion && ReferenceEquals(_preferences, preferences)) ActionStatus.Text = "";
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException)
        {
            if (version != _parallelismSaveVersion || !ReferenceEquals(_preferences, preferences)) return;
            SelectParallelism(preferences.GroupMemoryParallelism);
            ActionStatus.Text = "同时整理的群数未能保存，请重试。";
        }
    }

    private async void Initialize_OnClick(object sender, RoutedEventArgs args)
    {
        // Discards every AI summary and automatic memory, then re-reads every visible group: never on one stray click.
        if (MessageBox.Show(Window.GetWindow(this), "从零重建会丢弃所有群的 AI 总结和自动记忆，再重新通读各群的全部归档，耗时长、用量大。确定继续吗？",
                "从零重建群记忆", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        await RunBuildAsync(source => source.InitializeGroupMemoriesAsync());
    }
    private async void ContinueAll_OnClick(object sender, RoutedEventArgs args) =>
        await RunBuildAsync(source => source.BuildGroupBackgroundsAsync());
    private async void RetryFailedRecentWeek_OnClick(object sender, RoutedEventArgs args) =>
        await RunBuildAsync(source => source.RetryFailedGroupMemoriesRecentWeekAsync());
    private async void RefreshGroup_OnClick(object sender, RoutedEventArgs args)
    {
        if (_state.SelectedGroup is { } row) await RunBuildAsync(source => source.BuildGroupBackgroundAsync(row.GroupId));
    }

    private async Task RunBuildAsync(Func<IAcademicDrawerSource, Task> action)
    {
        if (_starting || _snapshot?.IsBuildingGroupBackgrounds == true || _source is not { } source) return;
        _starting = true;
        ActionStatus.Text = "";
        RefreshAvailability();
        try
        {
            using var monitorTrigger = ModelActivityHub.PushTriggerReason(ModelPlanetKind.Memory, "记忆管理");
            await action(source);
        }
        catch (OperationCanceledException) { /* Recorded batches remain resumable. */ }
        catch (InvalidOperationException error) { if (ReferenceEquals(source, _source)) ActionStatus.Text = error.Message; }
        catch (Exception) { if (ReferenceEquals(source, _source)) ActionStatus.Text = "本轮整理未完成，已有记忆和阅读进度已保留。"; }
        finally
        {
            _starting = false;
            RefreshAvailability();
            StartRefresh();
        }
    }

    private async void Pause_OnClick(object sender, RoutedEventArgs args)
    {
        if (_pausing || _source is not { } source) return;
        _pausing = true;
        RefreshAvailability();
        try { await source.PauseGroupBackgroundsAsync(); }
        catch (Exception) { ActionStatus.Text = "暂时未能暂停，请重试。"; }
        finally
        {
            _pausing = false;
            RefreshAvailability();
            StartRefresh();
        }
    }

    private async void SaveNote_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: AcademicDrawer.GroupBackgroundRow row } || !row.HasUnsavedNote ||
            !IsVisibleGroup(row.GroupId)) return;
        var draft = row.Note;
        var note = MemoryDisplayText.Clean(draft).Trim();
        if (note.Length > 4000) { row.SetNoteError("补充请控制在 4000 字以内。"); return; }
        if (await RunActionAsync(source => source.SaveGroupBackgroundNoteAsync(row.GroupId, note), "群聊补充未能保存，请重试。"))
            row.AcceptSavedNote(note, draft);
    }

    private async void SaveBackground_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: GroupMemoryBackgroundEditor row } ||
            !row.HasUnsavedChanges || !IsVisibleGroup(row.GroupId)) return;
        var draft = row.Draft;
        if (draft.Contains('\0'))
        {
            row.SetError("背景正文包含无法保存的字符，请检查后重试。");
            return;
        }
        var text = MemoryDisplayText.Clean(draft);
        if (Encoding.UTF8.GetByteCount(text) > 16 * 1024)
        {
            row.SetError("背景正文过长，请精简后再保存。");
            return;
        }
        // The summary changed while this draft was open: saving would replace the newer one with an edit of the older.
        if (!row.TryGetSaveVersion(() => MessageBox.Show(Window.GetWindow(this),
                "编辑期间，这个群的总结已经更新。保存会用你基于旧版的编辑覆盖新版。\n\n点“确定”仍然保存；点“取消”可先点“重载已保存版本”查看新版再合并。",
                "群记忆已更新", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK,
                out var version)) return;
        if (await RunActionAsync(source => source.SaveGroupBackgroundSummaryAsync(row.GroupId, text, version),
            "背景正文未能保存，你的草稿仍保留。"))
            row.AcceptSaved(text, _snapshot?.GroupMemoryRevisions.GetValueOrDefault(row.GroupId)?.Version, draft);
        else row.SetError(string.IsNullOrEmpty(ActionStatus.Text) ? "另一项操作正在进行，你的草稿仍保留，请稍后再保存。" : ActionStatus.Text);
    }

    private void ReloadBackground_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: GroupMemoryBackgroundEditor row } && IsVisibleGroup(row.GroupId)) row.Reload();
    }

    private void ToggleBackgroundEditor_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: GroupMemoryBackgroundEditor row } || !IsVisibleGroup(row.GroupId)) return;
        row.IsEditing = !row.IsEditing;
        if (row.IsEditing) BackgroundEditor.Focus();
    }

    private void OpenCalibration_OnClick(object sender, RoutedEventArgs args)
    {
        if (SelectedGroupIsMigrated)
        {
            GroupKnowledge.BringIntoView();
            return;
        }
        if (!_state.HasPendingQuestions) NoteDisclosure.IsExpanded = true;
        CalibrationHeading.BringIntoView();
    }

    private void AiEditBackground_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: GroupMemoryBackgroundEditor row })
            RequestAiEdit(row.GroupId, "群聊背景", () => row.Draft, text => { row.Draft = text; row.IsEditing = true; });
    }
    private void AiEditNote_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: AcademicDrawer.GroupBackgroundRow row })
            RequestAiEdit(row.GroupId, "我的补充", () => row.Note, text => row.Note = text);
    }
    private void AiEditAnswer_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: AcademicDrawer.ClarificationRow row })
            RequestAiEdit(row.Source.GroupId, "回答：" + row.Question, () => row.Answer, text => row.Answer = text);
    }
    private void RequestAiEdit(string groupId, string subject, Func<string> readDraft, Action<string> applyDraft)
    {
        if (!IsVisibleGroup(groupId) || _source is not { } source) return;
        var draft = readDraft();
        var groupName = _snapshot!.AllVisibleGroups.First(group => group.Id == groupId).Name;
        AiEditRequested?.Invoke(groupName + " · " + subject, draft, revised =>
        {
            if (!ReferenceEquals(source, _source) || !IsVisibleGroup(groupId)) return;
            if (readDraft() != draft)
            {
                ActionStatus.Text = "草稿已发生变化，AI 修改未覆盖你的新内容，请重新打开 AI 帮改。";
                return;
            }
            applyDraft(revised);
        });
    }

    private async void ChooseOption_OnClick(object sender, RoutedEventArgs args)
    {
        if (_saving || sender is not FrameworkElement { DataContext: string option, Tag: AcademicDrawer.ClarificationRow row } ||
            !IsVisibleGroup(row.Source.GroupId)) return;
        row.SelectOption(option);
        await SaveAnswerAsync(row);
    }

    private async void SaveAnswer_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: AcademicDrawer.ClarificationRow row }) await SaveAnswerAsync(row);
    }

    private async Task SaveAnswerAsync(AcademicDrawer.ClarificationRow row)
    {
        if (!row.CanSaveAnswer || !IsVisibleGroup(row.Source.GroupId)) return;
        var draft = row.Answer;
        var answer = MemoryDisplayText.Clean(draft).Trim();
        if (answer.Length == 0) { row.SetAnswerError("请填写对这件事的回答。"); return; }
        if (answer.Length > 4000) { row.SetAnswerError("回答请控制在 4000 字以内。"); return; }
        if (await RunActionAsync(source => source.AnswerClarificationAsync(row.Id, answer), "回答未能保存，请重试。"))
            row.AcceptSavedAnswer(answer, draft);
        else row.SetAnswerError("回答尚未保存，可点击保存回答重试。");
    }

    private async void DismissQuestion_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: AcademicDrawer.ClarificationRow row } && row.CanDismiss && IsVisibleGroup(row.Source.GroupId))
            await RunActionAsync(source => source.DismissClarificationAsync(row.Id), "暂未能收起这个问题，请重试。");
    }

    private async void Evidence_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: AcademicDrawer.GroupBackgroundCitationRow row }) await OpenEvidenceAsync(row.Source);
    }
    private async void RecentEvidence_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: AcademicDrawer.GroupRecentUpdateRow row }) await OpenEvidenceAsync(row.Source);
    }
    private async void QuestionEvidence_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: AcademicDrawer.ClarificationRow row }) await OpenEvidenceAsync(row.Source);
    }
    private async void QuestionReminder_OnClick(object sender, RoutedEventArgs args)
    {
        if (_snapshot is { } snapshot && sender is FrameworkElement { DataContext: AcademicDrawer.ClarificationRow row } &&
            row.CurrentReminderSource(snapshot) is { } source) await OpenEvidenceAsync(source);
    }
    private async Task OpenEvidenceAsync(AcademicSource evidence)
    {
        if (IsVisibleGroup(evidence.GroupId)) await RunActionAsync(source => source.OpenEvidenceAsync(evidence), "暂时无法打开原消息，请重试。");
    }

    private bool IsVisibleGroup(string groupId) => _snapshot?.AllVisibleGroups.Any(group => group.Id == groupId) == true;

    private async Task<bool> RunActionAsync(Func<IAcademicDrawerSource, Task> action, string failure)
    {
        if (_saving || _source is not { } source) return false;
        _saving = true;
        ActionStatus.Text = "";
        bool succeeded;
        try
        {
            await action(source);
            succeeded = true;
        }
        catch (InvalidOperationException error) { if (ReferenceEquals(source, _source)) ActionStatus.Text = error.Message; succeeded = false; }
        catch (Exception) { if (ReferenceEquals(source, _source)) ActionStatus.Text = failure; succeeded = false; }
        _saving = false;
        await RefreshAndWaitAsync();
        return succeeded && ReferenceEquals(source, _source);
    }
}
