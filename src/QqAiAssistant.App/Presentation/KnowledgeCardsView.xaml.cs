using System.Windows;
using System.Windows.Controls;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

/// <summary>What the knowledge list asks its host to do; each returns null on success, or what to tell the user.</summary>
internal interface IKnowledgeCardActions
{
    Task<string?> SaveKnowledgeCardAsync(string? id, AcademicKnowledgeKind kind, string text, string? key, string? groupId);
    Task<string?> ConfirmKnowledgeCardAsync(string id);
    Task<string?> DeleteKnowledgeCardAsync(string id);
    Task<string?> OpenKnowledgeEvidenceAsync(AcademicSource source);
}

/// <summary>
/// The knowledge cards of one group, or the cards that apply to every group: those waiting for the user first, then
/// those in use. The user adds, edits, adopts and removes cards here.
/// </summary>
internal partial class KnowledgeCardsView : UserControl
{
    private static readonly (AcademicKnowledgeKind Kind, string Label)[] Kinds =
    [
        (AcademicKnowledgeKind.Overview, "群概况"), (AcademicKnowledgeKind.Person, "人"), (AcademicKnowledgeKind.Place, "地点"), (AcademicKnowledgeKind.Wording, "说法"),
        (AcademicKnowledgeKind.Convention, "群约定"), (AcademicKnowledgeKind.MyRelation, "我的关系")
    ];

    private IKnowledgeCardActions? _actions;
    private string? _groupId;
    private bool _everyGroup = true;
    private string? _editingId;
    private bool _busy;
    private KnowledgeCardRow[] _pending = [];
    private KnowledgeCardRow[] _inUse = [];

    public KnowledgeCardsView()
    {
        InitializeComponent();
        KindPicker.ItemsSource = Kinds.Select(kind => kind.Label).ToArray();
        KindPicker.SelectedIndex = 0;
        ScopePicker.ItemsSource = new[] { "本群", "所有群" };
        ScopePicker.SelectedIndex = 0;
        Show([], null, true, new Dictionary<string, string>());
    }

    internal void Attach(IKnowledgeCardActions? actions) => _actions = actions;

    /// <summary>Shows the cards of <paramref name="groupId"/>, or with <paramref name="everyGroup"/> the cards for every group.</summary>
    internal void Show(IReadOnlyList<AcademicKnowledgeCard> cards, string? groupId, bool everyGroup,
        IReadOnlyDictionary<string, string> groupNames)
    {
        ArgumentNullException.ThrowIfNull(cards);
        if (_groupId != groupId || _everyGroup != everyGroup) CloseEditor();
        _groupId = groupId;
        _everyGroup = everyGroup;
        Heading.Text = everyGroup ? "整体知识" : "这个群的知识";
        Hint.Text = everyGroup
            ? "对所有群都成立的知识，例如学校通用的地名、你本人的情况。整理消息时自动补充，也可以自己添加。"
            : "帮助看懂这个群消息的人、地点、说法、群约定和你的关系。事项、截止和日期记在学业日程里。";
        ScopePicker.Visibility = everyGroup ? Visibility.Collapsed : Visibility.Visible;
        var mine = cards.Where(card => everyGroup ? card.GroupId is null : card.GroupId == groupId ||
            card.GroupId is null && card.Status == AcademicKnowledgeStatus.Pending && card.SourceGroupId == groupId).ToArray();
        var byId = cards.ToDictionary(card => card.Id, StringComparer.Ordinal);
        _pending = mine.Where(card => card.Status == AcademicKnowledgeStatus.Pending)
            .OrderByDescending(card => card.CreatedAtUtc).ThenBy(card => card.Id, StringComparer.Ordinal)
            .Select(card => new KnowledgeCardRow(card, byId, groupNames, everyGroup)).ToArray();
        _inUse = mine.Where(card => card.IsInUse || card.IsActivityScoped)
            .OrderBy(card => card.IsUsers ? 0 : 1).ThenBy(card => Array.FindIndex(Kinds, kind => kind.Kind == card.Kind))
            .ThenByDescending(card => card.LastSeenUtc).ThenBy(card => card.Id, StringComparer.Ordinal)
            .Select(card => new KnowledgeCardRow(card, byId, groupNames, everyGroup)).ToArray();
        PendingRows.ItemsSource = _pending;
        CardRows.ItemsSource = _inUse;
        PendingPanel.Visibility = _pending.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        PendingHeading.Text = $"待你确认 · {_pending.Length} 条";
        EmptyText.Visibility = _pending.Length + _inUse.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = everyGroup ? "还没有整体知识。" : "还没有这个群的知识。";
        if (_editingId is not null && !mine.Any(card => card.Id == _editingId)) CloseEditor();
        AddButton.IsEnabled = everyGroup || groupId is not null;
    }

    private void Add_OnClick(object sender, RoutedEventArgs args) => OpenEditor(null);

    private void Edit_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: KnowledgeCardRow row }) OpenEditor(row.Card);
    }

    private void OpenEditor(AcademicKnowledgeCard? card)
    {
        _editingId = card?.Id;
        KindPicker.SelectedIndex = Math.Max(0, Array.FindIndex(Kinds, kind => kind.Kind == (card?.Kind ?? AcademicKnowledgeKind.Person)));
        ScopePicker.SelectedIndex = card is { GroupId: null } ? 1 : 0;
        KeyEditor.Text = card?.Key ?? "";
        TextEditor.Text = card?.Text ?? "";
        EditorStatus.Text = "";
        EditorPanel.Visibility = Visibility.Visible;
        TextEditor.Focus();
    }

    private void CloseEditor()
    {
        _editingId = null;
        EditorPanel.Visibility = Visibility.Collapsed;
        EditorStatus.Text = "";
    }

    private void CancelEdit_OnClick(object sender, RoutedEventArgs args) => CloseEditor();

    private async void SaveEdit_OnClick(object sender, RoutedEventArgs args)
    {
        if (_busy || _actions is not { } actions) return;
        var text = MemoryDisplayText.Clean(TextEditor.Text).Trim();
        var key = MemoryDisplayText.Clean(KeyEditor.Text).Trim();
        if (text.Length == 0) { EditorStatus.Text = "请填写内容。"; return; }
        if (text.Length > AcademicKnowledgeCard.MaximumUserTextLength) { EditorStatus.Text = "内容请控制在 4000 字以内。"; return; }
        if (key.Length > AcademicKnowledgeCard.MaximumKeyLength || key.Contains('\n')) { EditorStatus.Text = "关键词最多 40 字，且只能一行。"; return; }
        var kind = Kinds[Math.Max(0, KindPicker.SelectedIndex)].Kind;
        var groupId = _everyGroup || ScopePicker.SelectedIndex == 1 ? null : _groupId;
        if (!_everyGroup && _groupId is null) return;
        _busy = true;
        try
        {
            if (await actions.SaveKnowledgeCardAsync(_editingId, kind, text, key.Length == 0 ? null : key, groupId) is { } failure)
                EditorStatus.Text = failure + " 内容仍保留。";
            else CloseEditor();
        }
        finally { _busy = false; }
    }

    private async void Confirm_OnClick(object sender, RoutedEventArgs args)
    {
        if (_busy || sender is not FrameworkElement { DataContext: KnowledgeCardRow row } || _actions is not { } actions) return;
        _busy = true;
        try { ActionStatus.Text = await actions.ConfirmKnowledgeCardAsync(row.Card.Id) ?? ""; }
        finally { _busy = false; }
    }

    private async void Delete_OnClick(object sender, RoutedEventArgs args)
    {
        if (_busy || sender is not FrameworkElement { DataContext: KnowledgeCardRow row } || _actions is not { } actions) return;
        if (row.IsInUse && row.Card.IsUsers && MessageBox.Show(Window.GetWindow(this), "删除这条你写下或确认过的知识？",
                "删除知识", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        _busy = true;
        try
        {
            var failure = await actions.DeleteKnowledgeCardAsync(row.Card.Id);
            ActionStatus.Text = failure ?? "";
            if (failure is null && _editingId == row.Card.Id) CloseEditor();
        }
        finally { _busy = false; }
    }

    private async void Evidence_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: KnowledgeCardRow { Evidence: { } evidence } } && _actions is { } actions)
            ActionStatus.Text = await actions.OpenKnowledgeEvidenceAsync(evidence) ?? "";
    }

    internal static string KindLabel(AcademicKnowledgeKind kind) =>
        Kinds.FirstOrDefault(entry => entry.Kind == kind).Label ?? "说法";
}

/// <summary>One card as the list shows it.</summary>
internal sealed class KnowledgeCardRow
{
    internal KnowledgeCardRow(AcademicKnowledgeCard card, IReadOnlyDictionary<string, AcademicKnowledgeCard> all,
        IReadOnlyDictionary<string, string> groupNames, bool everyGroup)
    {
        Card = card;
        KindLabel = KnowledgeCardsView.KindLabel(card.Kind);
        Text = MemoryDisplayText.Clean(card.Text);
        var beijing = TimeSpan.FromHours(8);
        var learnedFrom = everyGroup && card.SourceGroupId is { } source && groupNames.TryGetValue(source, out var sourceName)
            ? " · 来自" + sourceName : "";
        var scope = !everyGroup && card.GroupId is null ? "适用于所有群 · " : "";
        OriginLabel = card.IsActivityScoped ? "旧版记录 · 含活动回答，仅供查阅" : scope + card.Status switch
        {
            AcademicKnowledgeStatus.UserWritten => card.Origin == AcademicKnowledgeOrigin.Migration ? "你原来的记忆" : "你写的",
            AcademicKnowledgeStatus.UserConfirmed => "你确认的",
            AcademicKnowledgeStatus.Pending => $"模型整理，等你确认 · 见于 {card.LastSeenUtc.ToOffset(beijing):MM.dd}",
            _ => $"模型整理 · 最后见于 {card.LastSeenUtc.ToOffset(beijing):MM.dd} · 可能过时"
        } + learnedFrom;
        if (card.ConflictsWithId is { } other && all.TryGetValue(other, out var conflicting))
            ConflictLabel = "与你写的不同，未替换：" + MemoryDisplayText.Clean(conflicting.Text);
        if (card.Citations.FirstOrDefault() is { } citation)
        {
            Evidence = new AcademicSource(citation.MessageId, citation.GroupId,
                groupNames.GetValueOrDefault(citation.GroupId) ?? citation.GroupId, citation.SentAtUtc);
            EvidenceQuote = MemoryDisplayText.Clean(citation.Quote);
        }
    }

    public AcademicKnowledgeCard Card { get; }
    public string KindLabel { get; }
    public string Text { get; }
    public string OriginLabel { get; }
    public string? ConflictLabel { get; }
    public bool HasConflict => ConflictLabel is not null;
    public bool IsPending => Card.Status == AcademicKnowledgeStatus.Pending;
    public bool IsInUse => Card.IsInUse;
    public AcademicSource? Evidence { get; }
    public string? EvidenceQuote { get; }
    public bool HasEvidence => Evidence is not null;
}
