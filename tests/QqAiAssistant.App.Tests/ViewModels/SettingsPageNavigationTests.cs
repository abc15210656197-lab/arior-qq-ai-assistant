using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

/// <summary>The settings page number must always name a tab the navigation shows.</summary>
public sealed class SettingsPageNavigationTests
{
    // 搜索原文, 会话分组 and 文件库 are empty placeholders that keep the later page numbers.
    private static readonly int[] RetiredPages = [5, 6, 7];
    // QQ 与收件, 群组规则 and 个性化 are hidden in a window that cannot manage the workspace.
    private static readonly int[] WorkspaceOnlyPages = [0, 4, 9];

    [Theory]
    [InlineData(5, 8)]
    [InlineData(6, 4)]
    [InlineData(7, 8)]
    public void A_retired_page_number_opens_the_page_that_holds_it(int requested, int shown)
    {
        using var model = Model();
        model.SettingsPageIndex = requested;
        Assert.Equal(shown, model.SettingsPageIndex);
    }

    [Fact]
    public void No_page_number_rests_on_a_hidden_tab_in_the_workspace_window()
    {
        using var model = Model();
        for (var requested = -3; requested <= 13; requested++)
        {
            model.SettingsPageIndex = requested;
            Assert.DoesNotContain(model.SettingsPageIndex, RetiredPages);
            Assert.InRange(model.SettingsPageIndex, 0, 10);
        }
        foreach (var page in new[] { 0, 1, 2, 3, 4, 8, 9, 10 })
        {
            model.SettingsPageIndex = page;
            Assert.Equal(page, model.SettingsPageIndex);
        }
    }

    [Fact]
    public void An_additional_chat_window_never_rests_on_a_workspace_only_page()
    {
        using var model = Model();
        model.ConfigureChatWindows(() => true, isAdditionalChatWindow: true);
        Assert.Equal(1, model.SettingsPageIndex);
        for (var requested = 0; requested <= 10; requested++)
        {
            model.SettingsPageIndex = requested;
            Assert.DoesNotContain(model.SettingsPageIndex, RetiredPages);
            Assert.DoesNotContain(model.SettingsPageIndex, WorkspaceOnlyPages);
        }
        foreach (var page in new[] { 1, 2, 3, 8, 10 })
        {
            model.SettingsPageIndex = page;
            Assert.Equal(page, model.SettingsPageIndex);
        }
        model.SettingsPageIndex = 4;
        Assert.Equal(1, model.SettingsPageIndex);
    }

    private static MainWindowViewModel Model()
    {
        var start = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        return new(new LocalMessageQueryService(new Store()), [new("group-a", "甲群"), new("group-b", "乙群")],
            new TimeRangeViewModel(start, start.AddDays(1), TimeZoneInfo.Utc));
    }

    private sealed class Store : IMessageQueryStore { public IReadOnlyList<CanonicalMessage> SnapshotMessages() => []; }
}
