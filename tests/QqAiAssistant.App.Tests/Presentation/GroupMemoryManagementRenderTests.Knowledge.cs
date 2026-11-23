using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed partial class GroupMemoryManagementRenderTests
{
    private static readonly DateTimeOffset KnowledgeTime = new(2026, 11, 20, 2, 0, 0, TimeSpan.Zero);

    private static AcademicKnowledgeCard KnowledgeCard(string id, string text, string? group, AcademicKnowledgeStatus status,
        string? source = null, string? conflictsWith = null) =>
        new(id, AcademicKnowledgeKind.Place, text, group, AcademicKnowledgeOrigin.Organizing, status, KnowledgeTime, KnowledgeTime)
        {
            Key = "老地方", SourceGroupId = source, ConflictsWithId = conflictsWith,
            Citations = [new AcademicKnowledgeCitation(source ?? group ?? "synthetic-0", "message", "老地方就是仙二201", KnowledgeTime)]
        };

    // Synthetic cards only: the list shows waiting cards first, and each action reaches the host with the card it is on.
    private static void AssertKnowledgeCardsListAndActions()
    {
        AcademicKnowledgeCard[] cards =
        [
            KnowledgeCard("mine", "老地方指仙二201", "synthetic-0", AcademicKnowledgeStatus.UserWritten),
            KnowledgeCard("waiting", "老地方指仙二203", "synthetic-0", AcademicKnowledgeStatus.Pending, conflictsWith: "mine"),
            KnowledgeCard("global-waiting", "DDL 指截止时间", null, AcademicKnowledgeStatus.Pending, source: "synthetic-0"),
            KnowledgeCard("other", "图书馆指杜厦图书馆", "synthetic-1", AcademicKnowledgeStatus.ModelProposed)
        ];
        var names = new Dictionary<string, string> { ["synthetic-0"] = GroupName, ["synthetic-1"] = "B01 合成群" };
        var actions = new RecordingKnowledgeActions();
        var view = new KnowledgeCardsView();
        view.Attach(actions);
        view.Show(cards, "synthetic-0", everyGroup: false, names);
        var frame = new ContentControl { Content = view, Background = Brushes.White };
        Layout(frame, 700, 600);

        var pending = Assert.IsType<ItemsControl>(view.FindName("PendingRows"));
        var inUse = Assert.IsType<ItemsControl>(view.FindName("CardRows"));
        Assert.Equal(new[] { "waiting", "global-waiting" }.Order(), pending.Items.Cast<KnowledgeCardRow>().Select(row => row.Card.Id).Order());
        Assert.Equal("mine", Assert.Single(inUse.Items.Cast<KnowledgeCardRow>()).Card.Id);
        var waiting = pending.Items.Cast<KnowledgeCardRow>().Single(row => row.Card.Id == "waiting");
        Assert.Contains("老地方指仙二201", waiting.ConflictLabel);
        Assert.Equal("待你确认 · 2 条", Assert.IsType<TextBlock>(view.FindName("PendingHeading")).Text);

        var adopt = Descendants(pending).OfType<Button>().First(button => (string)button.Content == "采用" &&
            ((KnowledgeCardRow)button.DataContext).Card.Id == "waiting");
        adopt.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal("waiting", actions.Confirmed);

        Assert.IsType<Button>(view.FindName("AddButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.IsType<TextBox>(view.FindName("KeyEditor")).Text = "教超";
        Assert.IsType<TextBox>(view.FindName("TextEditor")).Text = "教超指教育超市";
        var editor = Assert.IsType<Border>(view.FindName("EditorPanel"));
        Assert.Equal(Visibility.Visible, editor.Visibility);
        Layout(frame, 700, 600);
        Descendants(editor).OfType<Button>().First(button => (string)button.Content == "保存")
            .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal(("教超指教育超市", "教超", "synthetic-0"), actions.Saved);
        Assert.Equal(Visibility.Collapsed, editor.Visibility);

        view.Show(cards, null, everyGroup: true, names);
        Layout(frame, 700, 600);
        Assert.Equal("global-waiting", Assert.Single(pending.Items.Cast<KnowledgeCardRow>()).Card.Id);
        Assert.Contains("来自" + GroupName, Assert.Single(pending.Items.Cast<KnowledgeCardRow>()).OriginLabel);
        Assert.Empty(inUse.Items);
        Assert.Equal("整体知识", Assert.IsType<TextBlock>(view.FindName("Heading")).Text);
    }

    // A group taken into cards shows its cards and no longer offers its old memory text or note for editing.
    private static void AssertMigratedGroupShowsCardsInsteadOfTheOldText()
    {
        var view = new GroupMemoryManagementView();
        var global = new KnowledgeCardsView();
        view.AttachGlobalKnowledge(global);
        var source = new KnowledgeSource();
        view.Configure(source);
        Drain(view.RefreshTask);
        view.SelectGroup("synthetic-0");
        var frame = new ContentControl { Content = view, Background = Brushes.White };
        Layout(frame);
        Assert.Equal(Visibility.Visible, Assert.IsType<Border>(view.FindName("GroupBackgroundCard")).Visibility);

        source.Migrated = true;
        // A page outside a shown window reads again only when configured; the app reads on its change event.
        view.Configure(source);
        Drain(view.RefreshTask);
        Layout(frame);
        Assert.Equal(Visibility.Collapsed, Assert.IsType<Border>(view.FindName("GroupBackgroundCard")).Visibility);
        Assert.Equal(Visibility.Collapsed, Assert.IsType<Expander>(view.FindName("NoteDisclosure")).Visibility);
        Assert.Equal(Visibility.Collapsed, Assert.IsType<Border>(view.FindName("CalibrationSection")).Visibility);
        var groupKnowledge = Assert.IsType<KnowledgeCardsView>(view.FindName("GroupKnowledge"));
        Assert.Equal("mine", Assert.Single(Assert.IsType<ItemsControl>(groupKnowledge.FindName("CardRows")).Items.Cast<KnowledgeCardRow>()).Card.Id);
        Assert.Equal("global", Assert.Single(Assert.IsType<ItemsControl>(global.FindName("CardRows")).Items.Cast<KnowledgeCardRow>()).Card.Id);
        view.Detach();
    }

    private sealed class RecordingKnowledgeActions : IKnowledgeCardActions
    {
        public string? Confirmed { get; private set; }
        public (string Text, string? Key, string? GroupId) Saved { get; private set; }
        public Task<string?> SaveKnowledgeCardAsync(string? id, AcademicKnowledgeKind kind, string text, string? key, string? groupId)
        {
            Saved = (text, key, groupId);
            return Task.FromResult<string?>(null);
        }
        public Task<string?> ConfirmKnowledgeCardAsync(string id)
        {
            Confirmed = id;
            return Task.FromResult<string?>(null);
        }
        public Task<string?> DeleteKnowledgeCardAsync(string id) => Task.FromResult<string?>(null);
        public Task<string?> OpenKnowledgeEvidenceAsync(AcademicSource source) => Task.FromResult<string?>(null);
    }

    private sealed class KnowledgeSource : IAcademicDrawerSource
    {
        public bool Migrated { get; set; }
        public event Action? Changed;
        public void NotifyChanged() => Changed?.Invoke();
        public AcademicDrawerSnapshot GetSnapshot() => new(null, [], "合成展示", false)
        {
            AllVisibleGroups = [new AcademicDrawerGroup("synthetic-0", GroupName)],
            GroupBackgrounds = [new("synthetic-0", GroupName, Summary, [], [], 10, 10, KnowledgeTime, KnowledgeTime, KnowledgeTime, true)],
            Clarifications = [],
            KnowledgeCards =
            [
                KnowledgeCard("mine", "老地方指仙二201", "synthetic-0", AcademicKnowledgeStatus.UserWritten),
                KnowledgeCard("global", "DDL 指截止时间", null, AcademicKnowledgeStatus.ModelProposed, source: "synthetic-0")
            ],
            KnowledgeMigratedGroups = Migrated ? new HashSet<string>(StringComparer.Ordinal) { "synthetic-0" } : new HashSet<string>()
        };
        public Task EnableAsync(IReadOnlyList<string> groupIds) => Task.CompletedTask;
        public Task EnableCommunityAsync(IReadOnlyList<string> groupIds) => Task.CompletedTask;
        public Task SetPausedAsync(bool paused) => Task.CompletedTask;
        public Task ImportPreviewAsync() => Task.CompletedTask;
        public Task RetryAsync() => Task.CompletedTask;
        public Task RefreshAsync() => Task.CompletedTask;
        public Task RecheckItemAsync(string itemId) => Task.CompletedTask;
        public Task SaveAsync(AcademicDrawerDraft draft) => Task.CompletedTask;
        public Task SetCompletedAsync(string itemId, bool completed) => Task.CompletedTask;
        public Task ResolveReviewAsync(string itemId, bool accept) => Task.CompletedTask;
        public Task OpenEvidenceAsync(AcademicSource source) => Task.CompletedTask;
        public Task<AcademicProfileDiscovery?> DiscoverProfileAsync() => Task.FromResult<AcademicProfileDiscovery?>(null);
        public Task SaveProfileAsync(AcademicProfile profile) => Task.CompletedTask;
        public Task KeepItemAsync(string itemId) => Task.CompletedTask;
    }
}
