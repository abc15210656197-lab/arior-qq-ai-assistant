using System.Collections.ObjectModel;
using System.Xml.Linq;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicClarificationPresentationTests
{
    private static readonly DateTimeOffset Time = new(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Only_current_visible_sources_supply_pending_and_processed_questions()
    {
        var snapshot = Snapshot(Question("pending"), Question("done", status: AcademicClarificationStatus.Answered, answer: "普通同学"),
            Question("hidden", group: "hidden"));
        ObservableCollection<AcademicDrawer.ClarificationRow> rows = [];
        Dictionary<string, AcademicDrawer.ClarificationRow> editors = [];

        AcademicDrawer.SynchronizeClarificationRows(rows, editors, snapshot, processed: false);

        var pending = Assert.Single(rows);
        Assert.Equal("pending", pending.Id);
        Assert.Equal("来源群 · 当前群名", pending.SourceLabel);
        Assert.Equal("visible", pending.Source.GroupId);
        Assert.Equal("message-pending", pending.Source.MessageId);
        Assert.DoesNotContain("hidden", editors.Keys);
        Assert.Equal(2, AcademicDrawer.VisibleClarifications(snapshot).Length);

        AcademicDrawer.SynchronizeClarificationRows(rows, editors, snapshot, processed: true);
        var done = Assert.Single(rows);
        Assert.Equal("done", done.Id);
        Assert.Equal("普通同学", done.Answer);
        Assert.Equal("已回答", done.StatusLabel);
    }

    [Fact]
    public void Unsaved_answer_survives_model_refresh_and_filter_switch_but_hidden_material_is_removed()
    {
        var question = Question("draft");
        var snapshot = Snapshot(question);
        ObservableCollection<AcademicDrawer.ClarificationRow> rows = [];
        Dictionary<string, AcademicDrawer.ClarificationRow> editors = [];
        AcademicDrawer.SynchronizeClarificationRows(rows, editors, snapshot, processed: false);
        var row = Assert.Single(rows);
        row.Answer = "我是普通同学，正在补充说明。";
        snapshot = snapshot with { Clarifications = [question with { Reason = "新整理确认这会影响任务对象", UpdatedAtUtc = Time.AddMinutes(1) }] };

        AcademicDrawer.SynchronizeClarificationRows(rows, editors, snapshot, processed: true);
        Assert.Empty(rows);
        AcademicDrawer.SynchronizeClarificationRows(rows, editors, snapshot, processed: false);

        Assert.Same(row, Assert.Single(rows));
        Assert.Equal("我是普通同学，正在补充说明。", row.Answer);
        Assert.True(row.HasUnsavedAnswer);
        Assert.Equal("新整理确认这会影响任务对象", row.Reason);
        AcademicDrawer.SynchronizeClarificationRows(rows, editors, snapshot with { AllVisibleGroups = [] }, processed: false);
        Assert.Empty(rows);
        Assert.Empty(editors);
    }

    [Fact]
    public void Answered_and_dismissed_questions_can_be_answered_again_without_treating_blank_input_as_an_answer()
    {
        var answered = new AcademicDrawer.ClarificationRow(Question("done", status: AcademicClarificationStatus.Answered, answer: "普通同学"));
        Assert.False(answered.CanSaveAnswer);
        Assert.False(answered.CanDismiss);
        answered.Answer = "本周起担任班委";
        Assert.True(answered.CanSaveAnswer);
        Assert.Equal("更新回答", answered.SaveAnswerLabel);

        var dismissed = new AcademicDrawer.ClarificationRow(Question("later", status: AcademicClarificationStatus.Dismissed));
        Assert.Equal("已暂不回答", dismissed.StatusLabel);
        Assert.False(dismissed.CanSaveAnswer);
        dismissed.Answer = " \r\n ";
        Assert.False(dismissed.CanSaveAnswer);
        dismissed.Answer = "已报名参加";
        Assert.True(dismissed.CanSaveAnswer);
        Assert.Equal("保存回答", dismissed.SaveAnswerLabel);
    }

    [Fact]
    public void Resolved_questions_move_to_processed_without_implying_an_answer_and_allow_optional_unsaved_input()
    {
        var question = Question("resolved", status: AcademicClarificationStatus.Resolved) with { Options = ["普通同学", "班委"] };
        var snapshot = Snapshot(question);
        ObservableCollection<AcademicDrawer.ClarificationRow> rows = [];
        Dictionary<string, AcademicDrawer.ClarificationRow> editors = [];

        AcademicDrawer.SynchronizeClarificationRows(rows, editors, snapshot, processed: false);
        Assert.Empty(rows);
        AcademicDrawer.SynchronizeClarificationRows(rows, editors, snapshot, processed: true);
        var row = Assert.Single(rows);
        Assert.Equal("已无需回答", row.StatusLabel);
        Assert.Equal(question.Question, row.Question);
        Assert.Equal(question.Quote, row.Quote);
        Assert.Equal("message-resolved", row.Source.MessageId);
        Assert.True(row.IsProcessed);
        Assert.False(row.CanDismiss);
        Assert.Equal("", row.Answer);
        Assert.False(row.HasUnsavedAnswer);
        Assert.False(row.CanSaveAnswer);

        row.SelectOption("普通同学");
        Assert.Equal("普通同学", row.Answer);
        Assert.Equal("已无需回答", row.StatusLabel);
        Assert.True(row.HasUnsavedAnswer);
        Assert.True(row.CanSaveAnswer);
        Assert.Equal("保存回答", row.SaveAnswerLabel);
        Assert.Null(question.Answer);
    }

    [Fact]
    public void Automatic_resolution_preserves_a_pending_draft_in_the_processed_list()
    {
        var question = Question("draft");
        ObservableCollection<AcademicDrawer.ClarificationRow> rows = [];
        Dictionary<string, AcademicDrawer.ClarificationRow> editors = [];
        AcademicDrawer.SynchronizeClarificationRows(rows, editors, Snapshot(question), processed: false);
        var row = Assert.Single(rows);
        row.Answer = "尚未保存的说明";
        var resolved = Snapshot(question with { Status = AcademicClarificationStatus.Resolved, UpdatedAtUtc = Time.AddMinutes(1) });

        AcademicDrawer.SynchronizeClarificationRows(rows, editors, resolved, processed: false);
        Assert.Empty(rows);
        AcademicDrawer.SynchronizeClarificationRows(rows, editors, resolved, processed: true);

        Assert.Same(row, Assert.Single(rows));
        Assert.Equal("已无需回答", row.StatusLabel);
        Assert.Equal("尚未保存的说明", row.Answer);
        Assert.True(row.HasUnsavedAnswer);
        Assert.True(row.CanSaveAnswer);
    }

    [Fact]
    public void Suggested_options_start_unselected_and_only_fill_an_editable_unsaved_answer()
    {
        var question = Question("choice") with { Options = ["普通同学", "班委"] };
        var row = new AcademicDrawer.ClarificationRow(question);

        Assert.True(row.HasOptions);
        Assert.Equal(question.Options, row.Options);
        Assert.Equal("", row.Answer);
        Assert.False(row.CanSaveAnswer);
        Assert.False(row.HasUnsavedAnswer);

        row.SelectOption("普通同学");

        Assert.Equal("普通同学", row.Answer);
        Assert.True(row.HasUnsavedAnswer);
        Assert.True(row.CanSaveAnswer);
        Assert.True(row.CanDismiss);
        Assert.False(row.IsProcessed);
        Assert.Null(question.Answer);
        Assert.Equal("尚未保存", row.AnswerStatus);
        row.Answer += "，只临时帮忙收表。";
        row.SelectOption("不存在的选项");
        Assert.Equal("普通同学，只临时帮忙收表。", row.Answer);
    }

    [Fact]
    public void Suggested_option_refresh_and_filter_switch_preserve_freeform_edits_and_processed_answers_remain_editable()
    {
        var question = Question("choice") with { Options = ["普通同学", "班委"] };
        var snapshot = Snapshot(question);
        ObservableCollection<AcademicDrawer.ClarificationRow> rows = [];
        Dictionary<string, AcademicDrawer.ClarificationRow> editors = [];
        AcademicDrawer.SynchronizeClarificationRows(rows, editors, snapshot, processed: false);
        var row = Assert.Single(rows);
        row.SelectOption("普通同学");
        row.Answer += "，但临时负责收表。";

        var updated = question with { Options = ["普通同学", "班委或课程负责人"], UpdatedAtUtc = Time.AddMinutes(1) };
        snapshot = snapshot with { Clarifications = [updated] };
        AcademicDrawer.SynchronizeClarificationRows(rows, editors, snapshot, processed: true);
        AcademicDrawer.SynchronizeClarificationRows(rows, editors, snapshot, processed: false);

        Assert.Same(row, Assert.Single(rows));
        Assert.Equal("普通同学，但临时负责收表。", row.Answer);
        Assert.Equal(updated.Options, row.Options);
        var answered = new AcademicDrawer.ClarificationRow(updated with
        { Status = AcademicClarificationStatus.Answered, Answer = "普通同学" });
        Assert.False(answered.CanSaveAnswer);
        answered.SelectOption("班委或课程负责人");
        Assert.Equal("更新回答", answered.SaveAnswerLabel);
        Assert.True(answered.CanSaveAnswer);
        Assert.True(answered.HasUnsavedAnswer);

        var legacy = new AcademicDrawer.ClarificationRow(Question("legacy"));
        Assert.Empty(legacy.Options);
        Assert.False(legacy.HasOptions);
        Assert.Contains("只用于这件事", legacy.AnswerPrompt);
        legacy.Answer = "直接填写的回答";
        Assert.True(legacy.CanSaveAnswer);
    }

    [Theory]
    [InlineData("AcademicDrawer.layout.xaml", "ChecklistClarificationTemplate")]
    [InlineData("GroupMemoryManagementView.layout.xaml", "MemoryQuestionTemplate")]
    public void Each_question_editor_offers_a_separate_personal_editor_without_passing_an_answer(string fixture, string templateKey)
    {
        XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var layout = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture));
        var template = Assert.Single(layout.Descendants(ui + "DataTemplate"), node => (string?)node.Attribute(xaml + "Key") == templateKey);
        var buttons = template.Descendants(ui + "Button").ToList();
        Assert.Contains(buttons, button => (string?)button.Attribute("Content") == "{Binding SaveAnswerLabel}");
        var editor = Assert.Single(buttons, button => (string?)button.Attribute("Command") == "{x:Static p:ClarificationPreferenceNavigation.EditPreference}");
        Assert.Null(editor.Attribute("CommandParameter"));
        Assert.Contains(buttons, button => (string?)button.Attribute("Content") == "{Binding ReminderSourceLabel}");
    }

    [Fact]
    public void A_reopened_question_shows_its_new_reason_and_evidence_only_while_the_source_is_visible()
    {
        var updateSource = new AcademicSource("notice-2", "other", "新通知群", Time.AddDays(1));
        var question = Question("changed") with { Reminders = [new(updateSource, "提交时间已提前", "请在今晚提交。")] };
        var snapshot = Snapshot(question) with { AllVisibleGroups = [new("visible", "当前群名"), new("other", "新通知群")] };
        ObservableCollection<AcademicDrawer.ClarificationRow> rows = [];
        Dictionary<string, AcademicDrawer.ClarificationRow> editors = [];
        AcademicDrawer.SynchronizeClarificationRows(rows, editors, snapshot, processed: false);
        var row = Assert.Single(rows);
        Assert.Contains("提交时间已提前", row.ReminderDescription);
        Assert.Contains("请在今晚提交。", row.ReminderDescription);
        Assert.Contains("新通知群", row.ReminderSourceLabel);
        Assert.Equal(updateSource, row.CurrentReminderSource(snapshot));
        Assert.Equal(question.Source.MessageId, row.Source.MessageId);
        var hidden = Snapshot(question);
        Assert.Null(row.CurrentReminderSource(hidden));
        AcademicDrawer.SynchronizeClarificationRows(rows, editors, hidden, processed: true);
        Assert.False(Assert.Single(rows).HasReminder);
        Assert.Empty(row.ReminderDescription);
        row.Answer = "补充回答";
        Assert.True(row.CanSaveAnswer);
    }

    [Fact]
    public void Pending_list_contains_clarifications_and_keeps_answer_history_in_the_same_view()
    {
        XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var layout = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AcademicDrawer.layout.xaml"));
        Assert.DoesNotContain(layout.Descendants(ui + "ToggleButton"), element =>
            (string?)element.Attribute(xaml + "Name") == "ClarificationsTab");
        var filters = Assert.Single(layout.Descendants(ui + "Border"), element =>
            (string?)element.Attribute(xaml + "Name") == "ConfirmationFilters");
        Assert.Equal("1", (string?)filters.Attribute("Grid.Row"));
        Assert.Contains(filters.Descendants(ui + "ToggleButton"), element => (string?)element.Attribute("Content") == "待确认事项");
        Assert.Contains(filters.Descendants(ui + "ToggleButton"), element => (string?)element.Attribute("Content") == "补充记录");
        var list = Assert.Single(layout.Descendants(ui + "ListBox"), element =>
            (string?)element.Attribute(xaml + "Name") == "ItemList");
        Assert.Equal("2", (string?)list.Attribute("Grid.Row"));
        var page = Assert.Single(list.Descendants(ui + "DataTemplate"), element =>
            (string?)element.Attribute(xaml + "Key") == "ChecklistClarificationTemplate");
        var answer = Assert.Single(page.Descendants(ui + "TextBox"), element =>
            ((string?)element.Attribute("Text"))?.StartsWith("{Binding Answer,", StringComparison.Ordinal) == true);
        Assert.Equal("4000", (string?)answer.Attribute("MaxLength"));
        Assert.Contains(page.Descendants(ui + "Button"), element => (string?)element.Attribute("Click") == "SaveClarificationAnswer_OnClick");
        Assert.Contains(page.Descendants(ui + "Button"), element => (string?)element.Attribute("Click") == "DismissClarification_OnClick");
        var options = Assert.Single(page.Descendants(ui + "ItemsControl"), element => (string?)element.Attribute("ItemsSource") == "{Binding Options}");
        Assert.Contains(options.Descendants(ui + "Button"), element => (string?)element.Attribute("Click") == "SelectClarificationOption_OnClick");
        Assert.DoesNotContain(options.Descendants(), element => element.Name == ui + "RadioButton" || element.Name == ui + "ToggleButton");
        var originalAction = Assert.Single(page.Descendants(ui + "Button"), element =>
            (string?)element.Attribute("Content") == "相关原文");
        Assert.Equal("OpenCardPopup_OnClick", (string?)originalAction.Attribute("Click"));
        Assert.Equal("{StaticResource AcademicClarificationOriginalContent}", (string?)originalAction.Attribute("Tag"));
        var popup = Assert.Single(layout.Descendants(ui + "Popup"), element =>
            (string?)element.Attribute(xaml + "Name") == "CardInfoPopup");
        Assert.Equal("False", (string?)popup.Attribute("StaysOpen"));
        var original = Assert.Single(layout.Descendants(ui + "DataTemplate"), element =>
            (string?)element.Attribute(xaml + "Key") == "AcademicClarificationOriginalContent");
        Assert.Contains(original.Descendants(ui + "TextBox"), element =>
            (string?)element.Attribute("Text") == "{Binding QuoteDisplay, Mode=OneWay}");
        Assert.Contains(original.Descendants(ui + "Button"), element =>
            (string?)element.Attribute("Content") == "打开 QQ 原消息" &&
            (string?)element.Attribute("Click") == "OpenClarificationPopupEvidence_OnClick");
        var item = Assert.Single(list.Descendants(ui + "DataTemplate"), element =>
            (string?)element.Attribute(xaml + "Key") == "ChecklistItemTemplate");
        Assert.Equal(new[] { "{Binding ParticipationAction}", "{Binding DeclineAction}" }, item.Descendants(ui + "Button")
            .Where(element => (string?)element.Attribute("Click") == "Participation_OnClick")
            .Select(element => (string?)element.Attribute("Content")));
    }

    [Fact]
    public void Clarifications_sort_newest_source_message_first()
    {
        var older = Question("older") with { Source = new("m-old", "visible", "旧群名", Time.AddHours(-3)), CreatedAtUtc = Time.AddHours(-3) };
        var newer = Question("newer") with { Source = new("m-new", "visible", "旧群名", Time.AddHours(2)), CreatedAtUtc = Time.AddHours(2) };
        var snapshot = Snapshot(older, newer);
        ObservableCollection<AcademicDrawer.ClarificationRow> rows = [];
        Dictionary<string, AcademicDrawer.ClarificationRow> editors = [];

        AcademicDrawer.SynchronizeClarificationRows(rows, editors, snapshot, processed: false);

        Assert.Equal(new[] { "newer", "older" }, rows.Select(row => row.Id));
    }

    private static AcademicDrawerSnapshot Snapshot(params AcademicClarificationQuestion[] questions) =>
        new(null, [], "", false) { AllVisibleGroups = [new("visible", "当前群名")], Clarifications = questions };

    private static AcademicClarificationQuestion Question(string id, string group = "visible",
        AcademicClarificationStatus status = AcademicClarificationStatus.Pending, string? answer = null) =>
        new(id, "group_role", group, "群内身份", "你在群中是普通同学还是班委？", "通知同时提到同学和班委，需要区分任务对象。",
            new("message-" + id, group, "旧群名", Time), "请班委收齐本班同学的表格。", status, answer, Time, Time);
}
