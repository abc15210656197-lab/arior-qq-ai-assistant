using System.Collections.ObjectModel;
using System.Xml.Linq;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicGroupBackgroundPresentationTests
{
    private static readonly DateTimeOffset First = new(2026, 11, 8, 16, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Only_the_visible_group_whitelist_can_display_saved_backgrounds_and_notes()
    {
        var snapshot = Snapshot() with
        {
            AllVisibleGroups = [new("visible", "可见课程群"), new("not-read", "尚未阅读群")],
            GroupBackgrounds = [Background("visible"), Background("hidden")],
            GroupBackgroundNotes = new Dictionary<string, string>
            {
                ["visible"] = "我已选这门课。", ["hidden"] = "旧的隐藏群补充", ["not-read"] = "暂时还没参加。"
            }
        };
        ObservableCollection<AcademicDrawer.GroupBackgroundRow> rows = [];

        AcademicDrawer.SynchronizeGroupBackgroundRows(rows, snapshot);

        Assert.Equal(2, rows.Count);
        Assert.DoesNotContain(rows, row => row.GroupId == "hidden");
        Assert.Equal("我已选这门课。", Assert.Single(rows, row => row.GroupId == "visible").Note);
        var waiting = Assert.Single(rows, row => row.GroupId == "not-read");
        Assert.Equal("尚未生成背景", waiting.CompletionLabel);
        Assert.Equal("暂时还没参加。", waiting.Note);
        Assert.False(waiting.HasUnsavedNote);

        AcademicDrawer.SynchronizeGroupBackgroundRows(rows, snapshot with { AllVisibleGroups = [new("not-read", "尚未阅读群")] });
        Assert.Same(waiting, Assert.Single(rows));
    }

    [Fact]
    public void Progress_keeps_archived_and_read_counts_distinct_and_labels_only_local_coverage()
    {
        var background = Background("visible") with { ArchivedMessageCount = 100, ReadMessageCount = 12, IsComplete = false };
        var row = new AcademicDrawer.GroupBackgroundRow("visible", "课程群", background, "", false);

        Assert.Equal("已读 12 条 / 本机归档 100 条", row.ReadCountLabel);
        Assert.Equal("本机归档尚未读完", row.CompletionLabel);
        Assert.Contains("2026-11-09 00:00", row.RangeLabel);
        Assert.DoesNotContain("北京时间", row.RangeLabel);
        Assert.Single(row.Questions);
        var citation = Assert.Single(row.Citations);
        Assert.Equal("message", citation.Source.MessageId);
        Assert.Equal("visible", citation.Source.GroupId);
        Assert.Equal("课程群", citation.Source.GroupName);
        Assert.Equal("通知中的原句。", citation.Quote);
        Assert.Equal(First, citation.Source.SentAtUtc);

        row.Update("课程群", background with { ReadMessageCount = 100, IsComplete = true }, "", false);
        Assert.Equal("本轮本机归档已读完", row.CompletionLabel);
        Assert.Equal("已读 100 条 / 本机归档 100 条", row.ReadCountLabel);
    }

    [Fact]
    public void Background_refresh_preserves_an_unsaved_note_and_the_same_editor_row()
    {
        var background = Background("visible");
        var snapshot = Snapshot() with
        {
            AllVisibleGroups = [new("visible", "课程群")],
            GroupBackgrounds = [background],
            GroupBackgroundNotes = new Dictionary<string, string> { ["visible"] = "原来的补充" }
        };
        ObservableCollection<AcademicDrawer.GroupBackgroundRow> rows = [];
        AcademicDrawer.SynchronizeGroupBackgroundRows(rows, snapshot);
        var row = Assert.Single(rows);
        row.Note = "正在编辑，还没保存";

        AcademicDrawer.SynchronizeGroupBackgroundRows(rows, snapshot with
        {
            GroupBackgrounds = [background with { Summary = "新批次的背景", ReadMessageCount = 20 }],
            GroupBackgroundNotes = new Dictionary<string, string> { ["visible"] = "另一处已保存的补充" }
        });

        Assert.Same(row, Assert.Single(rows));
        Assert.Equal("新批次的背景", row.Summary);
        Assert.Equal("正在编辑，还没保存", row.Note);
        Assert.True(row.HasUnsavedNote);
        Assert.Equal("尚未保存", row.NoteStatus);
        row.AcceptSavedNote("正在编辑，还没保存");
        Assert.False(row.HasUnsavedNote);
        Assert.Equal("已保存", row.NoteStatus);

        row.Note = "";
        Assert.True(row.HasUnsavedNote);
        row.AcceptSavedNote("");
        Assert.False(row.HasUnsavedNote);
        Assert.Equal("", row.Note);
        Assert.Equal("已保存", row.NoteStatus);
    }

    [Fact]
    public void Memory_prose_and_evidence_labels_omit_reference_numbers_but_keep_source_actions()
    {
        var background = Background("visible") with
        {
            Summary = "课程通知 [message_id:msg_native_first]\n尚需确认 [message_id:msg_native_second] [message_id:missing]",
            Citations = [new("msg_native_first", "第一段原文", First), new("msg_native_second", "第二条原文", First.AddHours(1)),
                new("msg_native_first", "同一消息的另一段", First)]
        };
        var row = new AcademicDrawer.GroupBackgroundRow("visible", "课程群", background, "", false);

        Assert.Equal("课程通知\n尚需确认", row.Summary);
        Assert.DoesNotContain("message_id", row.Summary);
        Assert.DoesNotContain("msg_native", row.Summary);
        Assert.DoesNotContain("missing", row.Summary);
        Assert.Equal(3, row.Citations.Length);
        Assert.All(row.Citations, citation => Assert.DoesNotContain("[", citation.Label));
        Assert.Equal("msg_native_second", row.Citations[1].Source.MessageId);
    }

    [Fact]
    public void Confirmed_background_is_primary_and_generation_never_promotes_its_own_text()
    {
        var background = Background("visible");
        var row = new AcademicDrawer.GroupBackgroundRow("visible", "班级群", background, "我是本班普通同学。", false);

        Assert.Equal("我是本班普通同学。", row.ConfirmedBackground);
        Assert.True(row.HasConfirmedBackground);
        Assert.Equal("修改说明", row.BackgroundEditorLabel);
        Assert.DoesNotContain(background.Summary, row.ReferenceSummary);
        Assert.Contains("尚未完成", row.ReferenceSummary);

        row.Update("班级群", background with { IsComplete = true, Summary = "自动推测我担任班委。" }, "我是本班普通同学。", false);
        Assert.Equal("我是本班普通同学。", row.ConfirmedBackground);
        Assert.Equal("自动推测我担任班委。", row.ReferenceSummary);

        var unconfirmed = new AcademicDrawer.GroupBackgroundRow("other", "其他群", background, "", true);
        Assert.Equal("尚未确认", unconfirmed.ConfirmedBackground);
        Assert.False(unconfirmed.HasConfirmedBackground);
        Assert.Equal("补充说明", unconfirmed.BackgroundEditorLabel);
        unconfirmed.Note = "还没保存的个人关系";
        Assert.Equal("尚未确认", unconfirmed.ConfirmedBackground);
    }

    [Fact]
    public void Clearing_generated_reference_preserves_confirmed_background_and_unsaved_editor()
    {
        var row = new AcademicDrawer.GroupBackgroundRow("visible", "社团群", Background("visible"), "只关注活动，尚未报名。", true);
        row.Note = "我正在补充感兴趣的活动。";

        row.Update("社团群", null, "只关注活动，尚未报名。", true);

        Assert.False(row.HasAutomaticReference);
        Assert.Empty(row.Citations);
        Assert.Equal("只关注活动，尚未报名。", row.ConfirmedBackground);
        Assert.Equal("我正在补充感兴趣的活动。", row.Note);
        Assert.True(row.HasUnsavedNote);
        row.AcceptSavedNote("我正在补充感兴趣的活动。");
        Assert.Equal("我正在补充感兴趣的活动。", row.ConfirmedBackground);
    }

    [Fact]
    public void Recent_context_shows_brief_derived_updates_separately_from_confirmed_relation_and_archive_coverage()
    {
        var recent = new AcademicGroupRecentContext("visible", "本群交流课程安排。 [message_id:old-source]",
            [RecentUpdate("同一活动", 1), RecentUpdate("另一活动", 2), RecentUpdate("第三项安排", 3),
             RecentUpdate("同一活动", 4), RecentUpdate("隐藏群消息", 5, "hidden")], First.AddDays(2));
        var snapshot = Snapshot() with
        {
            AllVisibleGroups = [new("visible", "当前群名")],
            RecentGroupContexts = [recent, recent with { GroupId = "hidden", Overview = "隐藏群背景" }],
            GroupBackgroundNotes = new Dictionary<string, string> { ["visible"] = "我是普通同学。" }
        };
        ObservableCollection<AcademicDrawer.GroupBackgroundRow> rows = [];

        AcademicDrawer.SynchronizeGroupBackgroundRows(rows, snapshot);

        var row = Assert.Single(rows);
        Assert.Equal("本群交流课程安排。", row.Overview);
        Assert.Equal("我是普通同学。", row.ConfirmedBackground);
        Assert.Equal("尚未生成背景", row.CompletionLabel);
        Assert.False(row.HasAutomaticReference);
        Assert.Equal(new[] { "同一活动", "第三项安排", "另一活动" }, row.RecentUpdates.Select(update => update.Text));
        Assert.All(row.RecentUpdates, update => Assert.Equal("当前群名", update.Source.GroupName));
        Assert.Equal("04的原文", row.RecentUpdates[0].Citation.Quote);
        Assert.Equal("message-4", row.RecentUpdates[0].Citation.Source.MessageId);
        Assert.True(row.HasRecentUpdatedLabel);
        Assert.Contains("2026-11-11", row.RecentUpdatedLabel);
        Assert.DoesNotContain("隐藏", string.Join(" ", row.RecentUpdates.Select(update => update.Text)));
    }

    [Fact]
    public void Recent_context_refresh_retains_the_group_editor_and_unsaved_note_and_respects_scope_removal()
    {
        var snapshot = Snapshot() with
        {
            AllVisibleGroups = [new("visible", "课程群")],
            RecentGroupContexts = [new("visible", "原群况", [RecentUpdate("原动态", 1)], First)]
        };
        ObservableCollection<AcademicDrawer.GroupBackgroundRow> rows = [];
        AcademicDrawer.SynchronizeGroupBackgroundRows(rows, snapshot);
        var row = Assert.Single(rows);
        row.Note = "未保存说明";

        AcademicDrawer.SynchronizeGroupBackgroundRows(rows, snapshot with
        {
            RecentGroupContexts = [new("visible", "新群况", [RecentUpdate("新动态", 2)], First.AddHours(1))]
        });

        Assert.Same(row, Assert.Single(rows));
        Assert.Equal("新群况", row.Overview);
        Assert.Equal("新动态", Assert.Single(row.RecentUpdates).Text);
        Assert.Equal("未保存说明", row.Note);
        Assert.Equal("尚未确认", row.ConfirmedBackground);
        Assert.True(row.HasUnsavedNote);
        AcademicDrawer.SynchronizeGroupBackgroundRows(rows, snapshot with { AllVisibleGroups = [] });
        Assert.Empty(rows);
    }

    [Fact]
    public void Background_page_keeps_confirmed_text_primary_and_model_neutral_reference_collapsed()
    {
        XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var layout = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AcademicDrawer.layout.xaml"));
        var page = Assert.Single(layout.Descendants(ui + "ScrollViewer"), element =>
            (string?)element.Attribute(xaml + "Name") == "GroupBackgroundPage");
        Assert.Contains(page.Descendants(ui + "Button"), button => (string?)button.Attribute("Click") == "BuildGroupBackgrounds_OnClick");
        Assert.Contains(page.Descendants(ui + "Button"), button => (string?)button.Attribute("Click") == "PauseGroupBackgrounds_OnClick");
        Assert.Contains(page.Descendants(ui + "Button"), button => (string?)button.Attribute("Click") == "ClearGeneratedGroupBackgrounds_OnClick");
        Assert.Contains(page.Descendants(ui + "Button"), button => (string?)button.Attribute("Click") == "SaveGroupBackgroundNote_OnClick");
        Assert.Contains(page.Descendants(ui + "Button"), button => (string?)button.Attribute("Click") == "OpenEvidence_OnClick");
        var editor = Assert.Single(page.Descendants(ui + "TextBox"), element =>
            ((string?)element.Attribute("Text"))?.StartsWith("{Binding Note,", StringComparison.Ordinal) == true);
        Assert.Equal("4000", (string?)editor.Attribute("MaxLength"));
        Assert.Equal("True", (string?)editor.Attribute("AcceptsReturn"));
        var primary = Assert.Single(page.Descendants(ui + "TextBox"), element =>
            (string?)element.Attribute("Text") == "{Binding ConfirmedBackground, Mode=OneWay}");
        Assert.DoesNotContain(primary.Ancestors(), element => element.Name == ui + "Expander");
        var overview = Assert.Single(page.Descendants(ui + "TextBox"), element =>
            (string?)element.Attribute("Text") == "{Binding Overview, Mode=OneWay}");
        Assert.DoesNotContain(overview.Ancestors(), element => element.Name == ui + "Expander");
        Assert.Contains(page.Descendants(ui + "TextBlock"), element => (string?)element.Attribute("Text") == "与你的关系");
        var updates = Assert.Single(page.Descendants(ui + "ItemsControl"), element =>
            (string?)element.Attribute("ItemsSource") == "{Binding RecentUpdates}");
        Assert.Contains(updates.Descendants(ui + "TextBox"), element => (string?)element.Attribute("Text") == "{Binding Text, Mode=OneWay}");
        Assert.Equal("False", (string?)Assert.Single(updates.Descendants(ui + "Expander")).Attribute("IsExpanded"));
        var reference = Assert.Single(page.Descendants(ui + "Expander"), element =>
            (string?)element.Attribute("Header") == "自动整理参考");
        Assert.Equal("False", (string?)reference.Attribute("IsExpanded"));
        Assert.Contains(reference.Descendants(ui + "TextBox"), element => (string?)element.Attribute("Text") == "{Binding ReferenceSummary, Mode=OneWay}");
        Assert.Contains(reference.Descendants(ui + "TextBox"), element => (string?)element.Attribute("Text") == "{Binding Quote, Mode=OneWay}");
        Assert.DoesNotContain("Terra", page.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("gpt-6", page.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private static AcademicDrawerSnapshot Snapshot() => new(null, [new("visible", "课程群")], "", false);

    private static AcademicGroupRecentUpdate RecentUpdate(string text, int hour, string groupId = "visible") =>
        new(text, new("message-" + hour, groupId, "旧群名", First.AddHours(hour)), $"{hour:00}的原文", false);

    private static AcademicGroupBackground Background(string groupId) => new(groupId, "旧群名称", "模型归纳出的群背景。",
        ["是否已经选修这门课？"], [new("message", "通知中的原句。", First)], 100, 12,
        First, First.AddDays(1), First.AddDays(2), false);
}
