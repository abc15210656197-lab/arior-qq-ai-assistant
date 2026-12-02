using System.Collections.ObjectModel;
using System.ComponentModel;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

/// <summary>Keeps per-group drafts stable while background reading updates the shared snapshot.</summary>
internal sealed class GroupMemoryManagementState : INotifyPropertyChanged
{
    private readonly ObservableCollection<AcademicDrawer.GroupBackgroundRow> _allGroups = [];
    private readonly Dictionary<string, AcademicDrawer.ClarificationRow> _questionEditors = new(StringComparer.Ordinal);
    private readonly ObservableCollection<AcademicDrawer.ClarificationRow> _pending = [];
    private readonly ObservableCollection<AcademicDrawer.ClarificationRow> _processed = [];
    private readonly Dictionary<string, GroupMemoryBackgroundEditor> _backgroundEditors = new(StringComparer.Ordinal);
    private AcademicDrawer.GroupBackgroundRow? _selectedGroup;
    private string _profileSummary = "尚未填写个人档案。";
    private bool _usesSidebarSelection;
    private string? _sidebarGroupId;

    public event PropertyChangedEventHandler? PropertyChanged;
    public ObservableCollection<AcademicDrawer.ClarificationRow> PendingQuestions { get; } = [];
    public ObservableCollection<AcademicDrawer.ClarificationRow> ProcessedQuestions { get; } = [];
    public ObservableCollection<AcademicDrawer.ClarificationRow> ArchivedQuestions { get; } = [];
    public GroupMemoryBackgroundEditor? SelectedBackground => SelectedGroup is { } group ? _backgroundEditors.GetValueOrDefault(group.GroupId) : null;
    public string ProfileSummary { get => _profileSummary; private set { _profileSummary = value; Notify(nameof(ProfileSummary)); } }
    public AcademicDrawer.GroupBackgroundRow? SelectedGroup
    {
        get => _selectedGroup;
        private set
        {
            if (ReferenceEquals(_selectedGroup, value)) return;
            _selectedGroup = value;
            Notify(nameof(SelectedGroup)); Notify(nameof(SelectedBackground)); Notify(nameof(HasSelectedGroup));
            RefreshQuestions();
        }
    }
    public bool HasSelectedGroup => SelectedGroup is not null;
    public bool HasPendingQuestions => PendingQuestions.Count > 0;
    public bool HasProcessedQuestions => ProcessedQuestions.Count > 0;
    public bool HasArchivedQuestions => ArchivedQuestions.Count > 0;
    public string QuestionCountLabel => PendingQuestions.Count == 0 ? "目前没有需要你补充的问题。" : $"待我补充 · {PendingQuestions.Count} 个问题";

    internal void ApplySnapshot(AcademicDrawerSnapshot snapshot)
    {
        AcademicDrawer.SynchronizeGroupBackgroundRows(_allGroups, snapshot);
        AcademicDrawer.SynchronizeClarificationRows(_pending, _questionEditors, snapshot, processed: false);
        AcademicDrawer.SynchronizeClarificationRows(_processed, _questionEditors, snapshot, processed: true);
        var visibleIds = snapshot.AllVisibleGroups.Select(group => group.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var stale in _backgroundEditors.Keys.Where(id => !visibleIds.Contains(id)).ToArray()) _backgroundEditors.Remove(stale);
        foreach (var group in snapshot.AllVisibleGroups)
        {
            if (!_backgroundEditors.TryGetValue(group.Id, out var editor))
                _backgroundEditors.Add(group.Id, editor = new(group.Id));
            editor.Update(snapshot.GroupBackgrounds.FirstOrDefault(background => background.GroupId == group.Id),
                snapshot.GroupMemoryRevisions.GetValueOrDefault(group.Id));
        }
        ProfileSummary = DescribeProfile(snapshot.Profile);
        RefreshSelection();
        RefreshQuestions();
        Notify(nameof(SelectedBackground));
    }

    internal void SelectGroup(string? groupId)
    {
        _usesSidebarSelection = true;
        _sidebarGroupId = groupId;
        RefreshSelection();
    }

    private void RefreshSelection()
    {
        if (_usesSidebarSelection) SelectedGroup = _allGroups.FirstOrDefault(group => group.GroupId == _sidebarGroupId);
        else if (SelectedGroup is null || !_allGroups.Contains(SelectedGroup)) SelectedGroup = _allGroups.FirstOrDefault();
    }

    private void RefreshQuestions()
    {
        Reconcile(PendingQuestions, _pending.Where(question => question.Source.GroupId == SelectedGroup?.GroupId).ToArray());
        Reconcile(ProcessedQuestions, _processed.Where(question => question.Source.GroupId == SelectedGroup?.GroupId).ToArray());
        Reconcile(ArchivedQuestions, ProcessedQuestions.Where(question => question.StatusLabel != "已回答").ToArray());
        Notify(nameof(QuestionCountLabel)); Notify(nameof(HasPendingQuestions)); Notify(nameof(HasProcessedQuestions));
        Notify(nameof(HasArchivedQuestions));
    }

    private static void Reconcile<T>(ObservableCollection<T> collection, IReadOnlyList<T> desired) where T : class
    {
        for (var index = 0; index < desired.Count; index++)
        {
            if (index < collection.Count && ReferenceEquals(collection[index], desired[index])) continue;
            var previous = collection.IndexOf(desired[index]);
            if (previous >= 0) collection.Move(previous, index);
            else collection.Insert(index, desired[index]);
        }
        while (collection.Count > desired.Count) collection.RemoveAt(collection.Count - 1);
    }

    internal static string DescribeProfile(AcademicProfile? profile)
    {
        if (profile is null) return "尚未填写个人档案。";
        var lines = new List<string>();
        var identity = string.Join(" · ", new[] { profile.DisplayName, profile.University, profile.College, profile.MajorOrTrack,
            profile.Cohort, profile.ClassName }.Where(value => !string.IsNullOrWhiteSpace(value)));
        if (identity.Length > 0) lines.Add(identity);
        if (profile.Courses.Count > 0) lines.Add("已确认课程：" + string.Join("、", profile.Courses.Select(course =>
            course.Name + (string.IsNullOrWhiteSpace(course.Section) ? "" : $"（{course.Section}）"))));
        if (profile.AudienceMemberships is { Count: > 0 }) lines.Add("已参加或已确认的身份：" + string.Join("、", profile.AudienceMemberships));
        if (profile.ExcludedAudiences is { Count: > 0 }) lines.Add("明确不参加或不适用：" + string.Join("、", profile.ExcludedAudiences));
        return lines.Count > 0 ? string.Join("\n", lines) : "尚未填写个人档案。";
    }

    private void Notify(string name) => PropertyChanged?.Invoke(this, new(name));
}

/// <summary>A user's whole-document revision is independent of incoming AI reading checkpoints.</summary>
internal sealed class GroupMemoryBackgroundEditor(string groupId) : INotifyPropertyChanged
{
    private string _draft = "";
    private string _saved = "";
    private string _latestText = "";
    private string? _latestVersion;
    // The AI summary text the draft started from: without a user revision both versions are null, so a newer
    // summary arriving during an edit is only visible as a different text.
    private string _latestOriginal = "";
    private string _expectedOriginal = "";
    private string? _message;
    private bool _initialized;
    private bool _isEditing;
    public event PropertyChangedEventHandler? PropertyChanged;
    public string GroupId { get; } = groupId;
    public string? ExpectedVersion { get; private set; }
    public string Draft
    {
        get => _draft;
        set { if (_draft == value) return; _draft = value ?? ""; _message = null; Notify(nameof(Draft)); NotifyState(); }
    }
    public bool IsEditing
    {
        get => _isEditing;
        set { if (_isEditing == value) return; _isEditing = value; Notify(nameof(IsEditing)); }
    }
    public bool HasUnsavedChanges => !string.Equals(_draft, _saved, StringComparison.Ordinal);
    public bool HasExternalChanges => HasUnsavedChanges && (_latestVersion != ExpectedVersion || _latestOriginal != _expectedOriginal);

    internal bool TryGetSaveVersion(Func<bool> confirmOverwrite, out string? version)
    {
        // The modal dialog pumps dispatcher events. Confirm only the revision known before it opened.
        version = _latestVersion;
        return !HasExternalChanges || confirmOverwrite();
    }
    public string Status => _message ?? (HasExternalChanges ? "正文已在其他位置更新，你的草稿仍保留。请重载后合并。" : HasUnsavedChanges ? "尚未保存" : "");
    public string CoverageLabel { get; private set; } = "尚无阅读记录";
    public string OriginLabel { get; private set; } = "AI 整理的正文 · 可直接校准";
    public string EmptyHint { get; private set; } = "可直接填写这个群的背景。";
    public string GeneratedUpdate { get; private set; } = "";
    public bool HasGeneratedUpdate => GeneratedUpdate.Length > 0;
    public bool IsEmpty => _draft.Length == 0;

    internal void Update(AcademicGroupBackground? background, AcademicGroupMemoryRevision? revision)
    {
        var original = revision?.Text ?? (background is { IsComplete: true } ? background.Summary : "");
        _latestText = MemoryDisplayText.Clean(original);
        _latestOriginal = _latestText;
        _latestVersion = revision?.Version;
        OriginLabel = revision?.IncludedAnswers is { Count: > 0 }
            ? "旧版正文曾合并活动回答。请编辑并保存适合长期使用的群背景。"
            : revision is null ? "AI 整理的正文 · 可直接校准" :
            $"你的修订 · {revision.UpdatedAtUtc.ToOffset(TimeSpan.FromHours(8)):MM.dd HH:mm} 保存 · 自动整理不会覆盖";
        Notify(nameof(OriginLabel));
        var generated = revision is not null && background is { IsComplete: true, LastUpdateNewMessages: > 0 } &&
            background.UpdatedAtUtc > revision.UpdatedAtUtc ? MemoryDisplayText.Clean(background.Summary) : "";
        if (GeneratedUpdate != generated)
        {
            GeneratedUpdate = generated;
            Notify(nameof(GeneratedUpdate));
            Notify(nameof(HasGeneratedUpdate));
        }
        if (!_initialized || !HasUnsavedChanges)
        {
            _draft = _saved = _latestText;
            ExpectedVersion = _latestVersion;
            _expectedOriginal = _latestOriginal;
            _initialized = true;
            Notify(nameof(Draft));
        }
        CoverageLabel = background switch
        {
            null => "尚无阅读记录",
            { LastUpdateNewMessages: { } added } =>
                $"{CoverageOf(background)} · 累计已整理 {background.ReadMessageCount:N0} 条 · 上次更新新增 {added:N0} 条" +
                (background.LastUpdateContextMessages > 0 ? $"（另带 {background.LastUpdateContextMessages:N0} 条上下文）" : ""),
            _ => $"{CoverageOf(background)} · 已读 {background.ReadMessageCount:N0} / {background.ArchivedMessageCount:N0} 条" +
                (background.IsComplete ? " · 已整理" : " · 整理中")
        };
        EmptyHint = background is { IsComplete: false } && revision is null
            ? "自动整理尚未完成。你可以先填写明确知道的群聊背景。" : "直接编辑群聊背景；保存后将以你的修订为准。";
        Notify(nameof(CoverageLabel)); Notify(nameof(EmptyHint)); NotifyState();
    }

    private static string CoverageOf(AcademicGroupBackground background)
    {
        if (background.CoverageStartUtc is not { } start) return "本机归档";
        var label = background.LastUpdateNewMessages is null ? "最近一周" : "已覆盖范围";
        var beijing = TimeSpan.FromHours(8);
        return $"{label} · {start.ToOffset(beijing):MM.dd}–{background.CoverageEndUtc?.ToOffset(beijing):MM.dd}";
    }

    internal void Reload()
    {
        _draft = _saved = _latestText;
        ExpectedVersion = _latestVersion;
        _expectedOriginal = _latestOriginal;
        _message = null;
        Notify(nameof(Draft)); NotifyState();
    }
    internal void AcceptSaved(string submitted, string? version, string? originalDraft = null)
    {
        var unchanged = _draft == (originalDraft ?? submitted);
        ExpectedVersion = version;
        _saved = submitted;
        if (unchanged && version == _latestVersion)
        {
            Reload();
        }
        else if (unchanged)
        {
            _draft = submitted;
            Notify(nameof(Draft));
        }
        _message = HasUnsavedChanges ? null : "已保存";
        NotifyState();
    }
    internal void SetError(string message) { _message = message; Notify(nameof(Status)); }
    private void NotifyState() { Notify(nameof(HasUnsavedChanges)); Notify(nameof(HasExternalChanges)); Notify(nameof(IsEmpty)); Notify(nameof(Status)); }
    private void Notify(string name) => PropertyChanged?.Invoke(this, new(name));
}

