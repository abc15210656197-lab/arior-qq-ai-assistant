using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class CoverageBoardViewModelTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-20T00:00:00Z");

    [Fact]
    public async Task BoardReadsOnlyWhileVisibleAndShowsLoadingUntilItsReadArrives()
    {
        using var vm = Create();
        var source = new Source();
        vm.ConfigureCoverageTimeline(source);
        await vm.CoverageTimelineRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        source.Emit();
        await vm.CoverageTimelineRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(0, source.Calls);
        Assert.Empty(vm.CoverageBoardCategories);

        source.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.IsCoverageBoardVisible = true;
        Assert.NotEmpty(vm.CoverageBoardCategories);
        Assert.Equal(3, vm.CoverageBoardCategories.Sum(category => category.Rows.Count));
        Assert.All(vm.CoverageBoardCategories, category =>
        {
            Assert.Equal(CoverageTimelineState.Loading, Assert.Single(category.Summary).State);
            Assert.All(category.Rows, row => Assert.Equal(CoverageTimelineState.Loading, Assert.Single(row.Segments).State));
        });

        source.Gate.SetResult();
        await vm.CoverageBoardRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(vm.CoverageBoardCategories.Count, source.Calls);
        Assert.All(vm.CoverageBoardCategories, category =>
        {
            Assert.Equal(CoverageTimelineState.RequestFinished, Assert.Single(category.Summary).State);
            Assert.All(category.Rows, row => Assert.Equal(CoverageTimelineState.RequestFinished, Assert.Single(row.Segments).State));
        });
        Assert.Contains("点色条查看详情", vm.CoverageBoardStatus);

        // Hidden again: new receipts no longer cause reads.
        vm.IsCoverageBoardVisible = false;
        var calls = source.Calls;
        source.Emit();
        await vm.CoverageBoardRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(calls, source.Calls);
    }

    [Fact]
    public void WithoutASourceNothingIsShownAsLoading()
    {
        using var vm = Create();
        vm.IsCoverageBoardVisible = true;
        Assert.NotEmpty(vm.CoverageBoardCategories);
        Assert.All(vm.CoverageBoardCategories, category =>
            Assert.Equal(CoverageTimelineState.Unknown, Assert.Single(category.Summary).State));
        Assert.Contains("未连接", vm.CoverageBoardStatus);
    }

    [Fact]
    public void CategoryCheckboxSelectsEveryChatThenClearsThem()
    {
        using var vm = Create();
        vm.IsCoverageBoardVisible = true;
        var category = vm.CoverageBoardCategories.First(item => item.Rows.Count > 1);
        Assert.Equal(false, category.SelectionState);

        category.Rows[0].Conversation.IsSelected = true;
        Assert.Null(category.SelectionState);
        Assert.Equal($"已选 1/{category.Rows.Count}", category.SelectionSummary);

        // A partly selected category selects the rest first.
        category.ToggleSelectionCommand.Execute(null);
        Assert.Equal(true, category.SelectionState);
        Assert.All(category.Rows, row => Assert.True(row.Conversation.IsSelected));
        category.ToggleSelectionCommand.Execute(null);
        Assert.Equal(false, category.SelectionState);
        Assert.All(category.Rows, row => Assert.False(row.Conversation.IsSelected));
    }

    [Fact]
    public void AMixedCategoryWhoseRestIsLeftOutOfBulkSelectionClearsOnClick()
    {
        using var vm = Create();
        vm.IsCoverageBoardVisible = true;
        var category = vm.CoverageBoardCategories.First(item => item.Rows.Count > 1);
        var ignored = category.Rows[^1].Conversation;
        ignored.IsBulkSelectionIgnored = true;
        foreach (var row in category.Rows.Where(row => !ReferenceEquals(row.Conversation, ignored))) row.Conversation.IsSelected = true;
        Assert.Null(category.SelectionState);

        // Select-all cannot add the ignored chat, so the click must clear rather than do nothing.
        category.ToggleSelectionCommand.Execute(null);
        Assert.Equal(false, category.SelectionState);
        Assert.All(category.Rows, row => Assert.False(row.Conversation.IsSelected));
        category.ToggleSelectionCommand.Execute(null);
        Assert.Null(category.SelectionState);
        Assert.False(ignored.IsSelected);
    }

    [Fact]
    public void SelectAllAndClearCoverEveryChatOnTheBoard()
    {
        using var vm = Create();
        vm.IsCoverageBoardVisible = true;
        vm.SelectAllCoverageBoardCommand.Execute(null);
        Assert.Equal(3, vm.SelectedCount);
        Assert.All(vm.CoverageBoardCategories, category => Assert.Equal(true, category.SelectionState));
        vm.ClearCoverageBoardSelectionCommand.Execute(null);
        Assert.Equal(0, vm.SelectedCount);
        Assert.All(vm.CoverageBoardCategories, category => Assert.Equal(false, category.SelectionState));
    }

    [Fact]
    public void RowsKeepTheirObjectsAndOrderWhenTheSidebarOrderChanges()
    {
        using var vm = Create();
        vm.IsCoverageBoardVisible = true;
        var category = vm.CoverageBoardCategories.First(item => item.Rows.Count > 1);
        var before = category.Rows.ToArray();
        var changes = 0;
        ((System.Collections.Specialized.INotifyCollectionChanged)category.Rows).CollectionChanged += (_, _) => changes++;

        Assert.False(category.SetMembers(before.Select(row => row.Conversation).Reverse().ToArray()));
        Assert.Equal(before, category.Rows);
        Assert.Equal(0, changes);
    }

    [Fact]
    public void RunsMergeAdjacentStatesPerChatAndTheSummaryCountsEachChatOnce()
    {
        static CoverageTimelineConversationStatus Status(string key, CoverageTimelineState state, long archived = 0) =>
            new(key, "合成会话" + key, state, archived, 0, state == CoverageTimelineState.Failed ? "请求失败" : string.Empty);
        CoverageTimelineSegment Bucket(int hour, params CoverageTimelineConversationStatus[] states) =>
            new(Start.AddHours(hour), Start.AddHours(hour + 1), CoverageTimelinePlanner.Aggregate(states), states);
        var segments = new[]
        {
            Bucket(0, Status("1", CoverageTimelineState.RequestFinished), Status("2", CoverageTimelineState.RequestFinished)),
            Bucket(1, Status("1", CoverageTimelineState.RequestFinished), Status("2", CoverageTimelineState.RequestFinished)),
            Bucket(2, Status("1", CoverageTimelineState.Failed), Status("2", CoverageTimelineState.Archived, 3)),
            Bucket(3, Status("1", CoverageTimelineState.Failed), Status("2", CoverageTimelineState.Archived, 2))
        };

        var layout = CoverageBoardRuns.Build(segments, "学习", [("1", "合成会话1"), ("2", "合成会话2")]);

        Assert.Equal([CoverageTimelineState.RequestFinished, CoverageTimelineState.Failed], layout.Summary.Select(item => item.State));
        Assert.Equal(Start.AddHours(2), layout.Summary[1].StartUtc);
        Assert.Equal(Start.AddHours(4), layout.Summary[1].EndUtc);
        Assert.Equal(["1", "2"], layout.Summary[1].GroupIds);
        Assert.Contains("请求失败 1", layout.Summary[1].Detail);
        Assert.Contains("有归档 / 未确认补齐 1", layout.Summary[1].Detail);
        Assert.Equal("学习 · 2 个会话", layout.Summary[0].Title);

        var second = layout.Rows["2"];
        Assert.Equal([CoverageTimelineState.RequestFinished, CoverageTimelineState.Archived], second.Select(item => item.State));
        Assert.Equal(["2"], second[1].GroupIds);
        Assert.Contains("本段归档 5 条", second[1].Detail);
        Assert.Equal("请求失败\n本段归档 0 条", layout.Rows["1"][1].Detail);
    }

    [Fact]
    public void StartingBackfillForThreeChatsKeepsTheCategoryGreenUntilItsUnfinishedTail()
    {
        var members = new (string GroupId, string DisplayName)[] { ("1", "会话一"), ("2", "会话二"), ("3", "会话三"), ("4", "会话四") };
        var greenEnd = Start.AddHours(3);
        var end = Start.AddHours(4);
        var archive = new ArchiveCoverageTimeline("10000", Start, end, 4,
            members.Select(member => new ArchiveTimelineConversation(member.GroupId, member.DisplayName)).ToArray(),
            [new("1", 2, Messages: 3, Conflicts: 1)],
            members.Select(member => new ArchiveTimelineReceipt(member.GroupId, Start, member.GroupId == "1" ? greenEnd : end,
                ArchiveTimelineReceiptState.Finished, ArchiveTimelineReason.None, Start.AddDays(1))).ToArray());
        var before = CoverageBoardRuns.Build(CoverageTimelinePlanner.Build(new(archive, [])), "分组", members);
        var activities = members.Take(3).Select(member => new CoverageTimelineActivity(member.GroupId, Start, end, IsActive: true)).ToArray();
        var active = CoverageBoardRuns.Build(CoverageTimelinePlanner.Build(new(archive, activities)), "分组", members);

        var previousGreen = before.Summary[0];
        var currentGreen = active.Summary[0];
        Assert.Equal(CoverageTimelineState.RequestFinished, previousGreen.State);
        Assert.Equal((previousGreen.StartUtc, previousGreen.EndUtc, previousGreen.State, previousGreen.Detail),
            (currentGreen.StartUtc, currentGreen.EndUtc, currentGreen.State, currentGreen.Detail));
        Assert.Equal(previousGreen.GroupIds, currentGreen.GroupIds);
        Assert.Equal("来源核对请求结束 4", currentGreen.Detail);
        Assert.Equal(CoverageTimelineState.Synchronizing, active.Summary[1].State);
        Assert.Equal(greenEnd, active.Summary[1].StartUtc);
        Assert.Equal(end, active.Summary[1].EndUtc);
        Assert.Equal(CoverageTimelineState.RequestFinished, Assert.Single(active.Rows["2"]).State);
        Assert.Equal(CoverageTimelineState.RequestFinished, Assert.Single(active.Rows["4"]).State);

        var green = active.Rows["1"][0];
        Assert.Equal(CoverageTimelineState.RequestFinished, green.State);
        Assert.Equal(greenEnd, green.EndUtc);
        Assert.Contains("同 ID 内容冲突", green.Detail);
        Assert.Contains("本段归档 3 条", green.Detail);
    }

    [Fact]
    public void IgnoredChatsAreLeftOutOfTheSummaryButKeepTheirOwnBar()
    {
        static CoverageTimelineConversationStatus Status(string key, CoverageTimelineState state) =>
            new(key, "合成会话" + key, state, 0, 0, state == CoverageTimelineState.Failed ? "请求失败" : string.Empty);
        CoverageTimelineSegment Bucket(int hour, params CoverageTimelineConversationStatus[] states) =>
            new(Start.AddHours(hour), Start.AddHours(hour + 1), CoverageTimelinePlanner.Aggregate(states), states);
        var segments = new[]
        {
            Bucket(0, Status("1", CoverageTimelineState.RequestFinished), Status("2", CoverageTimelineState.RequestFinished)),
            Bucket(1, Status("1", CoverageTimelineState.RequestFinished), Status("2", CoverageTimelineState.RequestFinished)),
            Bucket(2, Status("1", CoverageTimelineState.Failed), Status("2", CoverageTimelineState.RequestFinished)),
            Bucket(3, Status("1", CoverageTimelineState.Failed), Status("2", CoverageTimelineState.RequestFinished))
        };
        var members = new[] { ("1", "合成会话1"), ("2", "合成会话2") };

        var counted = CoverageBoardRuns.Build(segments, "学习", members);
        Assert.Equal([CoverageTimelineState.RequestFinished, CoverageTimelineState.Failed], counted.Summary.Select(item => item.State));

        // Chat 1 is ignored: the failure no longer reaches the summary, which merges into one finished run over chat 2 alone.
        var layout = CoverageBoardRuns.Build(segments, "学习", members, new HashSet<string> { "1" });
        var summary = Assert.Single(layout.Summary);
        Assert.Equal(CoverageTimelineState.RequestFinished, summary.State);
        Assert.Equal(Start, summary.StartUtc);
        Assert.Equal(Start.AddHours(4), summary.EndUtc);
        Assert.Equal(["2"], summary.GroupIds);
        Assert.Contains("已忽略 1", summary.Title);
        // The ignored chat still has its own bar, failure included.
        Assert.Equal([CoverageTimelineState.RequestFinished, CoverageTimelineState.Failed], layout.Rows["1"].Select(item => item.State));

        // Nothing left to count: one unknown run that names no chats, so it cannot be retried.
        var none = Assert.Single(CoverageBoardRuns.Build(segments, "学习", members, new HashSet<string> { "1", "2" }).Summary);
        Assert.Equal(CoverageTimelineState.Unknown, none.State);
        Assert.Empty(none.GroupIds);
        Assert.Equal(Start.AddHours(4), none.EndUtc);
    }

    [Fact]
    public async Task TogglingIgnoreMarksTheCategoryLoadingAndReadsItAgainWithoutTheIgnoredChat()
    {
        using var vm = Create();
        var source = new Source();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Gate = gate;
        vm.ConfigureCoverageTimeline(source);
        await vm.CoverageTimelineRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        vm.IsCoverageBoardVisible = true;
        var category = vm.CoverageBoardCategories.First(item => item.Rows.Count > 1);
        var failing = category.Rows[0].Conversation;
        source.FailedKeys.Add(failing.GroupId);
        gate.SetResult();
        await vm.CoverageBoardRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        var calls = source.Calls;
        Assert.Equal(vm.CoverageBoardCategories.Count, calls);
        Assert.Equal(CoverageTimelineState.Failed, Assert.Single(category.Summary).State);

        failing.IsBulkSelectionIgnored = true;
        // At once: this category's summary is loading again, while its chats keep their own bars.
        Assert.Equal(CoverageTimelineState.Loading, Assert.Single(category.Summary).State);
        Assert.Equal(CoverageTimelineState.Failed, Assert.Single(category.Rows[0].Segments).State);
        Assert.All(vm.CoverageBoardCategories.Where(item => !ReferenceEquals(item, category)),
            other => Assert.Equal(CoverageTimelineState.RequestFinished, Assert.Single(other.Summary).State));

        await vm.CoverageBoardRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        // Only this category was read again, and still with every chat so the ignored one keeps its bar.
        Assert.Equal(calls + 1, source.Calls);
        // QueryScope keeps its ids in a set, so compare them without order.
        Assert.Equal(category.Rows.Select(row => row.Conversation.GroupId).Order(StringComparer.Ordinal),
            source.Scopes[^1].Order(StringComparer.Ordinal));
        var summary = Assert.Single(category.Summary);
        Assert.Equal(CoverageTimelineState.RequestFinished, summary.State);
        Assert.DoesNotContain(failing.GroupId, summary.GroupIds);
        Assert.Equal(CoverageTimelineState.Failed, Assert.Single(category.Rows[0].Segments).State);

        // Un-ignoring counts the chat again after another read.
        failing.IsBulkSelectionIgnored = false;
        Assert.Equal(CoverageTimelineState.Loading, Assert.Single(category.Summary).State);
        await vm.CoverageBoardRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(calls + 2, source.Calls);
        Assert.Equal(CoverageTimelineState.Failed, Assert.Single(category.Summary).State);
        Assert.Contains(failing.GroupId, Assert.Single(category.Summary).GroupIds);
    }

    [Fact]
    public async Task HidingTheBoardMidPassReadsNoFurtherCategoryAndShowingItAgainRefreshesEveryCategoryOnce()
    {
        using var vm = Create();
        var source = new Source();
        vm.ConfigureCoverageTimeline(source);
        await vm.CoverageTimelineRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        source.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.IsCoverageBoardVisible = true;
        // The first category's read is in flight and held.
        await WaitUntil(() => source.Calls == 1);

        vm.IsCoverageBoardVisible = false;
        await vm.CoverageBoardRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(1, source.Calls);
        // While hidden, new receipts cause no reads.
        source.Emit();
        await Task.Delay(700);
        await vm.CoverageBoardRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(1, source.Calls);

        source.Gate = null;
        vm.IsCoverageBoardVisible = true;
        await vm.CoverageBoardRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(1 + vm.CoverageBoardCategories.Count, source.Calls);
        Assert.All(vm.CoverageBoardCategories, category =>
            Assert.Equal(CoverageTimelineState.RequestFinished, Assert.Single(category.Summary).State));
    }

    [Fact]
    public async Task TheBoardIsHiddenForTheViewModelItWasShownForEvenAfterTheWindowSwitchedToAnother()
    {
        using var workspace = Create();
        using var chat = Create();
        var source = new Source();
        workspace.ConfigureCoverageTimeline(source);
        await workspace.CoverageTimelineRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        var viewer = new CoverageBoardViewer();

        viewer.Show(workspace);
        Assert.True(workspace.IsCoverageBoardVisible);
        await workspace.CoverageBoardRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        var calls = source.Calls;
        Assert.True(calls > 0);

        // Returning to a chat thread: the page hides while the window already shows the chat's view model.
        viewer.Hide();
        Assert.False(workspace.IsCoverageBoardVisible);
        Assert.False(chat.IsCoverageBoardVisible);
        Assert.Null(viewer.Current);
        source.Emit();
        await Task.Delay(700);
        await workspace.CoverageBoardRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(calls, source.Calls);

        // Shown for one view model, then for another: the first is released.
        viewer.Show(chat);
        viewer.Show(workspace);
        Assert.False(chat.IsCoverageBoardVisible);
        Assert.True(workspace.IsCoverageBoardVisible);
        viewer.Hide();
        await workspace.CoverageBoardRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(4);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The synthetic coverage read did not start.");
            await Task.Delay(10);
        }
    }

    private static MainWindowViewModel Create() => new(new LocalMessageQueryService(new InMemoryMessageCatalog()),
        [new GroupOptionViewModel("10001", "合成甲群"), new GroupOptionViewModel("10002", "合成乙群"), new GroupOptionViewModel("10003", "合成丙群")],
        new TimeRangeViewModel(Start, Start.AddDays(2), TimeZoneInfo.Utc));

    private sealed class Source : ICoverageTimelineSource
    {
        public event Action? CoverageTimelineChanged;
        public int Calls { get; private set; }
        public List<string[]> Scopes { get; } = [];
        public HashSet<string> FailedKeys { get; } = [];
        public TaskCompletionSource? Gate { get; set; }
        public void Emit() => CoverageTimelineChanged?.Invoke();
        public async Task<CoverageTimelineSnapshot> ReadCoverageTimelineAsync(QueryScope scope, int buckets, CancellationToken token)
        {
            Calls++;
            Scopes.Add(scope.GroupIds.ToArray());
            if (Gate is { } gate) await gate.Task.WaitAsync(token);
            var conversations = scope.GroupIds.Select(key => new ArchiveTimelineConversation(key, "合成群")).ToArray();
            var receipts = conversations.Select(item => new ArchiveTimelineReceipt(item.ScopeKey, scope.StartUtcInclusive,
                scope.EndUtcExclusive, FailedKeys.Contains(item.ScopeKey) ? ArchiveTimelineReceiptState.Failed : ArchiveTimelineReceiptState.Finished,
                ArchiveTimelineReason.None, Start.AddDays(3))).ToArray();
            return new(new ArchiveCoverageTimeline("12345", scope.StartUtcInclusive, scope.EndUtcExclusive, buckets,
                conversations, [], receipts), []);
        }
    }
}
