using QqAiAssistant.App.Models;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class MainWindowViewModelTests
{
    private static readonly TimeZoneInfo UtcPlusEight =
        TimeZoneInfo.CreateCustomTimeZone(
            "qq-ai-main-test-utc-plus-eight",
            TimeSpan.FromHours(8),
            "UTC+08 test",
            "UTC+08 test");

    [Fact]
    public void DefaultsToNoGroupsAndBlankQueryCannotSearch()
    {
        var viewModel = CreateViewModel([]);

        Assert.All(viewModel.Groups, group =>
        {
            Assert.False(group.IsSelected);
            Assert.Equal(GroupCollectionMode.None, group.CollectionMode);
        });
        Assert.Equal(0, viewModel.SelectedCount);
        Assert.False(viewModel.CanSearch);
        Assert.False(viewModel.SearchCommand.CanExecute(null));

        viewModel.Groups[0].IsSelected = true;
        viewModel.SearchText = "   ";

        Assert.False(viewModel.CanSearch);
        Assert.False(viewModel.SearchCommand.CanExecute(null));
    }

    [Fact]
    public void FourthGroupIsAllowedWithoutArtificialThreeGroupLimit()
    {
        var viewModel = CreateViewModel([]);
        foreach (var group in viewModel.Groups.Take(3))
        {
            group.CollectionMode = GroupCollectionMode.Continuous;
        }

        viewModel.Groups[3].CollectionMode = GroupCollectionMode.Continuous;

        Assert.Equal(4, viewModel.SelectedCount);
        Assert.Equal(GroupCollectionMode.Continuous, viewModel.Groups[3].CollectionMode);
        Assert.True(viewModel.Groups[3].IsSelected);
    }

    [Fact]
    public async Task SearchUsesSelectedGroupsAndHalfOpenUtcRange()
    {
        var start = DateTimeOffset.Parse("2026-08-20T00:00:00Z");
        var end = DateTimeOffset.Parse("2026-08-20T02:00:00Z");
        var messages = new[]
        {
            CreateMessage("native-start", "group-a", start, "课程通知"),
            CreateMessage("native-middle", "group-a", start.AddHours(1), "课程通知"),
            CreateMessage("native-end", "group-a", end, "课程通知"),
            CreateMessage("native-other", "group-b", start, "课程通知")
        };
        var viewModel = CreateViewModel(messages, start, end);
        viewModel.Groups[0].IsSelected = true;
        viewModel.SearchText = "课程通知";

        viewModel.SearchCommand.Execute(null);
        await viewModel.SearchTask;

        Assert.Equal(2, viewModel.Results.Count);
        Assert.All(viewModel.Results, hit => Assert.Equal("group-a", hit.GroupId));
        Assert.DoesNotContain(
            viewModel.Results,
            hit => hit.TimestampLocal.ToUniversalTime() == end);
        Assert.All(
            viewModel.Results,
            hit => Assert.Equal(TimeSpan.FromHours(8), hit.TimestampLocal.Offset));
        Assert.Contains("结束时刻不包含", viewModel.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RangeAndQueryChangesClearPreviousResults()
    {
        var start = DateTimeOffset.Parse("2026-08-20T00:00:00Z");
        var end = DateTimeOffset.Parse("2026-08-20T02:00:00Z");
        var viewModel = CreateViewModel(
            [CreateMessage("native-middle", "group-a", start.AddHours(1), "作业")],
            start,
            end);
        viewModel.Groups[0].IsSelected = true;
        viewModel.SearchText = "作业";
        viewModel.SearchCommand.Execute(null);
        await viewModel.SearchTask;
        Assert.Single(viewModel.Results);

        viewModel.TimeRange.EndSliderValue = 90;

        Assert.Empty(viewModel.Results);
        Assert.Contains("时间范围已更改", viewModel.StatusMessage, StringComparison.Ordinal);

        viewModel.SearchCommand.Execute(null);
        await viewModel.SearchTask;
        Assert.Single(viewModel.Results);
        viewModel.SearchText = "考试";
        Assert.Empty(viewModel.Results);
    }

    [Fact]
    public void InvalidRangeAndOversizedQueryDisableSearch()
    {
        var viewModel = CreateViewModel([]);
        viewModel.Groups[0].IsSelected = true;
        viewModel.SearchText = "作业";
        viewModel.TimeRange.SetRange(
            DateTimeOffset.Parse("2026-08-20T02:00:00Z"),
            DateTimeOffset.Parse("2026-08-20T01:00:00Z"));

        Assert.False(viewModel.CanSearch);

        viewModel.SearchText = "考试";
        Assert.Contains("晚于", viewModel.StatusMessage, StringComparison.Ordinal);

        viewModel.Groups[1].IsSelected = true;
        Assert.Contains("晚于", viewModel.StatusMessage, StringComparison.Ordinal);

        viewModel.TimeRange.SetRange(
            DateTimeOffset.Parse("2026-08-20T00:00:00Z"),
            DateTimeOffset.Parse("2026-08-20T02:00:00Z"));
        viewModel.SearchText = new string('x', MainWindowViewModel.MaximumQueryLength + 1);

        Assert.False(viewModel.CanSearch);
        Assert.Contains("不能超过", viewModel.StatusMessage, StringComparison.Ordinal);

        viewModel.TimeRange.EndSliderValue = 90;
        Assert.Contains("不能超过", viewModel.StatusMessage, StringComparison.Ordinal);

        viewModel.Groups[2].IsSelected = true;
        Assert.Contains("不能超过", viewModel.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidVisibleTimeAndChangedValidQueryCannotReuseOldResults()
    {
        var start = DateTimeOffset.Parse("2026-08-20T00:00:00Z");
        var end = DateTimeOffset.Parse("2026-08-20T02:00:00Z");
        var viewModel = CreateViewModel(
            [CreateMessage("native-middle", "group-a", start.AddHours(1), "作业")],
            start,
            end);
        viewModel.Groups[0].IsSelected = true;
        viewModel.SearchText = "作业";
        viewModel.SearchCommand.Execute(null);
        await viewModel.SearchTask;
        Assert.Single(viewModel.Results);

        viewModel.SearchText = "考试";

        Assert.Empty(viewModel.Results);
        Assert.Contains("重新搜索", viewModel.StatusMessage, StringComparison.Ordinal);

        viewModel.TimeRange.StartLocalText = "无效时间";

        Assert.False(viewModel.CanSearch);
        Assert.False(viewModel.SearchCommand.CanExecute(null));
        Assert.Contains("yyyy-MM-dd HH:mm", viewModel.StatusMessage, StringComparison.Ordinal);
    }

    private static MainWindowViewModel CreateViewModel(
        IReadOnlyList<CanonicalMessage> messages,
        DateTimeOffset? availableStart = null,
        DateTimeOffset? availableEnd = null)
    {
        var start = availableStart ??
            DateTimeOffset.Parse("2026-08-20T00:00:00Z");
        var end = availableEnd ??
            DateTimeOffset.Parse("2026-08-20T04:00:00Z");
        var groups = new[]
        {
            new GroupOptionViewModel("group-a", "A 群", "1001"),
            new GroupOptionViewModel("group-b", "B 群", "1002"),
            new GroupOptionViewModel("group-c", "C 群", "1003"),
            new GroupOptionViewModel("group-d", "D 群", "1004")
        };
        var service = new LocalMessageQueryService(new StaticStore(messages));
        var range = new TimeRangeViewModel(start, end, UtcPlusEight);
        return new MainWindowViewModel(service, groups, range, UtcPlusEight);
    }

    private static CanonicalMessage CreateMessage(
        string nativeMessageId,
        string groupId,
        DateTimeOffset timestamp,
        string text)
    {
        var identity = MessageIdentity.CreateStableNative(groupId, nativeMessageId);
        return new CanonicalMessage(
            identity,
            groupId,
            $"{groupId} display",
            "sender-a",
            "课程助教",
            timestamp,
            timestamp.AddMinutes(1),
            timestamp.AddMinutes(1),
            [new MessageElement(0, MessageElementKind.Text, text)]);
    }

    private sealed class StaticStore(IReadOnlyList<CanonicalMessage> messages) :
        IMessageQueryStore
    {
        private readonly IReadOnlyList<CanonicalMessage> _messages = messages;

        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => _messages;
    }
}
