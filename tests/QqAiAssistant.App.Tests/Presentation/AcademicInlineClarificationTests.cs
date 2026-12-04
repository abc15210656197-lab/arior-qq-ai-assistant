using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicInlineClarificationTests
{
    [Theory]
    [InlineData("你是否交了工业文明课程考试白卷？", "我交了工业文明课程考试白卷。", "我没有交工业文明课程考试白卷。", "我还不能确认是否交工业文明课程考试白卷。", "你交了工业文明课程考试白卷吗？")]
    [InlineData("你是否提交了课程作业？", "我提交了课程作业。", "我未提交课程作业。", "我还不能确认是否提交课程作业。", "你提交了课程作业吗？")]
    public void Submission_questions_offer_two_direct_choices(string prompt, string yes, string no, string uncertain, string simplified)
    {
        var row = new AcademicDrawer.ClarificationRow(Question(prompt, [no, uncertain, yes]));

        Assert.Equal(simplified, row.InlineQuestion);
        Assert.True(row.UsesShortInlineChoices);
        Assert.Equal(new[] { new AcademicDrawer.InlineClarificationChoice("是", yes), new("不是", no) }, row.InlineChoices);
    }

    [Theory]
    [InlineData("请确认你是否是本期橄榄球课的参与者，选择一句写入记忆。", "我是本期橄榄球课的参与者。", "我不是本期橄榄球课的参与者。", "你是本期橄榄球课的参与者吗？")]
    [InlineData("请确认是否参加实践课。", "我参加实践课。", "我不参加实践课。", "你参加实践课吗？")]
    [InlineData("你是否已报名参访？", "我已报名参访。", "我尚未报名参访。", "你已报名参访吗？")]
    [InlineData("请确认你本学期是否选修《工业文明的社会问题》，选择一句写入记忆。", "我本学期选修《工业文明的社会问题》。", "我本学期不选修《工业文明的社会问题》。", "你本学期选修《工业文明的社会问题》吗？")]
    [InlineData("你本学期选修《工业文明的社会问题》吗？", "我本学期选修《工业文明的社会问题》。", "我本学期不选修《工业文明的社会问题》。", "你本学期选修《工业文明的社会问题》吗？")]
    public void Binary_labels_use_the_complete_statements_independently_of_option_order(string prompt, string yes, string no, string simplified)
    {
        var row = new AcademicDrawer.ClarificationRow(Question(prompt, [no, "我还不能确认。", yes]));

        Assert.Equal(simplified, row.InlineQuestion);
        Assert.Equal(new[] { new AcademicDrawer.InlineClarificationChoice("是", yes), new("不是", no) }, row.InlineChoices);
        Assert.Equal("", row.Answer);
    }

    [Theory]
    [InlineData("你不参加实践课吗？", "我参加实践课。", "我不参加实践课。")]
    [InlineData("你是否不参加实践课？", "我参加实践课。", "我不参加实践课。")]
    [InlineData("你本学期是否不选修这门课？", "我本学期选修这门课。", "我本学期不选修这门课。")]
    [InlineData("你本学期是否选修这门课？", "我本学期选修这门课。", "我下学期不选修这门课。")]
    [InlineData("你是否参加实践课？", "我参加艺术课。", "我不参加英语课。")]
    [InlineData("你是否参加实践课？", "我参加艺术课。", "我不参加艺术课。")]
    [InlineData("你是否负责活动？", "我负责活动现场。", "我只协助前期宣传。")]
    [InlineData("你是否交了工业文明课程考试白卷？", "我交了工业文明课程考试白卷。", "我没有交物理课程考试白卷。")]
    public void Negative_questions_or_noncomplementary_options_keep_their_original_labels(string prompt, string first, string second)
    {
        var row = new AcademicDrawer.ClarificationRow(Question(prompt, [first, second]));

        Assert.Equal(new[] { first, second }, row.InlineChoices.Select(choice => choice.Label));
    }

    [Fact]
    public void Legacy_and_nonbinary_questions_retain_the_available_response_paths()
    {
        var legacy = new AcademicDrawer.ClarificationRow(Question("你能参加哪天的活动？", []) with { Options = null! });
        var multiple = new AcademicDrawer.ClarificationRow(Question("你能参加哪天的活动？", ["周一", "周三", "周五"]));

        Assert.True(legacy.HasInlineFreeText);
        Assert.False(legacy.HasInlineChoices);
        Assert.Equal(new[] { "周一", "周三", "周五" }, multiple.InlineChoices.Select(choice => choice.Label));
        Assert.False(multiple.HasInlineFreeText);
    }

    internal static AcademicClarificationQuestion Question(string prompt, string[] options)
    {
        var now = DateTimeOffset.UtcNow;
        return new("question", "参与身份", "实践课", "实践课", prompt, "确认是否需要到场。",
            new("notice", "10002", "课程群", now), "课程参与者请在群里确认。",
            AcademicClarificationStatus.Pending, null, now, now) { Options = options };
    }
}

public sealed partial class GroupMemoryManagementRenderTests
{
    [Theory]
    [InlineData("是", "我是本期橄榄球课的参与者。", false, false, false)]
    [InlineData("不是", "我不是本期橄榄球课的参与者。", true, true, false)]
    [InlineData("是", "我交了《工业文明的社会问题》课程考试白卷。", false, false, true)]
    public void Inline_question_saves_through_the_real_drawer_and_reopens_from_storage(
        string buttonLabel, string expectedAnswer, bool retry, bool withRegistration, bool exam) => host.Run(() =>
    {
        var title = exam ? "工业文明课程期末考试" : "橄榄球课参与者须到场";
        var question = exam
            ? AcademicInlineClarificationTests.Question("请确认你是否交了《工业文明的社会问题》课程考试白卷，选择一句写入记忆。",
                ["我交了《工业文明的社会问题》课程考试白卷。", "我没有交《工业文明的社会问题》课程考试白卷。",
                    "我还不能确认自己是否交了《工业文明的社会问题》课程考试白卷。"])
            : AcademicInlineClarificationTests.Question("请确认你是否是本期橄榄球课的参与者，选择一句写入记忆。",
                ["我不是本期橄榄球课的参与者。", "我还不能确认自己是否是本期橄榄球课的参与者。", "我是本期橄榄球课的参与者。"]);
        // Existing questions can have no stored parent ID. The single visible notification owns this source.
        var item = new AcademicItem("activity", new(title, AcademicItemKind.Notice, question.Quote)
        {
            Details = question.Quote,
            Registration = withRegistration ? new("橄榄球本周活动") : null
        }, AcademicItemStatus.Active, [question.Source])
            { Disposition = AcademicItemDisposition.Pending };
        var orphan = question with { SubjectKey = "不同活动", Question = "你能参加哪天？", Source = question.Source with { MessageId = "different" }, Options = [] };
        var directory = Path.Combine(FixedRuntimeLayout.ProductionRoot, "Temp", "AcademicReplay", Guid.NewGuid().ToString("N"));
        try
        {
            using (var replay = AcademicReplayDrawerSource.Open(directory, [item], [question, orphan]))
            {
                AsInApplication(() =>
                {
                    var drawer = new AcademicDrawer(replay);
                    var window = new Window
                    {
                        Content = drawer, Width = 1000, Height = 650, Left = -10000, Top = -10000,
                        WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false
                    };
                    try
                    {
                        window.Show();
                        Layout(drawer);
                        var list = Assert.IsType<ListBox>(drawer.FindName("ItemList"));
                        WaitFor(() => list.Items.Count == 2);
                        Assert.Equal(orphan.Question, Assert.Single(list.Items.OfType<AcademicDrawer.ClarificationRow>()).Question);
                        Assert.Equal("待确认 · 2 项", Assert.IsType<TextBlock>(drawer.FindName("ChecklistHeading")).Text);
                        var owner = Assert.Single(list.Items.OfType<AcademicDrawer.AcademicDrawerRow>(), row => row.Item.Id == item.Id);
                        Assert.Equal(title, owner.Item.Value.Title);
                        Assert.Equal(question.Source, Assert.Single(owner.Item.Sources));
                        list.ScrollIntoView(owner);
                        Layout(drawer);
                        var card = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromItem(owner));
                        var section = Find<Border>(card, "CardDecisionSection");
                        Assert.Equal(2, Grid.GetColumn(Assert.IsType<StackPanel>(VisualTreeHelper.GetParent(section))));
                        Assert.Equal(new Thickness(0, 1, 0, 0), section.BorderThickness);
                        Assert.Null(section.Background);
                        var inline = Find<ItemsControl>(section, "InlineClarifications");
                        Assert.True(inline.IsVisible);
                        var inlineRow = Find<DockPanel>(inline, "InlineClarificationRow");
                        var prompt = Find<TextBlock>(inlineRow, "InlineQuestionText");
                        Assert.True(prompt.IsVisible);
                        Assert.Equal(exam ? "你交了《工业文明的社会问题》课程考试白卷吗？" : "你是本期橄榄球课的参与者吗？", prompt.Text);
                        var buttons = Descendants(inline).OfType<Button>().Where(button => button.IsVisible).ToArray();
                        Assert.Equal(new[] { "是", "不是" }, buttons.Select(AutomationProperties.GetName));
                        Assert.All(buttons, button =>
                        {
                            var center = button.TranslatePoint(new(0, button.ActualHeight / 2), inlineRow);
                            Assert.True(center.X > inlineRow.ActualWidth / 2);
                            Assert.InRange(Math.Abs(center.Y - prompt.TranslatePoint(new(0, prompt.ActualHeight / 2), inlineRow).Y), 0, 1);
                        });
                        var registrationRow = Find<DockPanel>(section, "RegistrationDecisionRow");
                        Assert.Equal(withRegistration, registrationRow.IsVisible);
                        if (withRegistration)
                        {
                            var registrationPrompt = Find<TextBlock>(registrationRow, "RegistrationDecisionQuestion");
                            Assert.Equal("你要参加吗？", registrationPrompt.Text);
                            Assert.Same(registrationPrompt.Style, prompt.Style);
                            Assert.Equal(registrationRow.Margin, inlineRow.Margin);
                            Assert.InRange(Math.Abs(registrationPrompt.TranslatePoint(new(), section).X - prompt.TranslatePoint(new(), section).X), 0, 1);
                            var registrationButtons = Descendants(registrationRow).OfType<Button>().ToArray();
                            Assert.Equal(new[] { "我要参加", "不参加" }, registrationButtons.Select(button => button.Content));
                            Assert.All(buttons, button => Assert.Same(registrationButtons[0].Style, button.Style));
                            var rightEdge = registrationButtons[1].TranslatePoint(new(registrationButtons[1].ActualWidth, 0), section).X;
                            Assert.InRange(Math.Abs(rightEdge - buttons[1].TranslatePoint(new(buttons[1].ActualWidth, 0), section).X), 0, 1);
                        }
                        Assert.All(replay.GetSnapshot().Clarifications, entry => Assert.Null(entry.Answer));

                        var selected = Assert.Single(buttons, button => AutomationProperties.GetName(button) == buttonLabel);
                        if (retry)
                        {
                            // Simulate the question becoming unavailable in storage after its card was presented.
                            const string replayAccount = "10001";
                            using var archive = EncryptedMessageArchive.OpenAcademicReplay(directory);
                            archive.BindAccount(replayAccount);
                            var stored = Assert.IsType<string>(archive.ReadAcademicClarificationState(replayAccount));
                            archive.WriteAcademicClarificationState(replayAccount, stored, "[]");
                            ((IInvokeProvider)new ButtonAutomationPeer(selected)).Invoke();
                            WaitFor(() => selected.IsEnabled && Descendants(inline).OfType<TextBlock>().Any(text =>
                                text.IsVisible && text.Text == "回答未能保存，请重试。"));
                            Assert.All(replay.GetSnapshot().Clarifications, entry => Assert.Null(entry.Answer));
                            archive.WriteAcademicClarificationState(replayAccount, "[]", stored);
                        }
                        ((IInvokeProvider)new ButtonAutomationPeer(selected)).Invoke();
                        WaitFor(() => replay.GetSnapshot().Clarifications.Any(entry => entry.Answer == expectedAnswer));
                        var savedText = Find<TextBlock>(inline, "InlineSavedAnswerText");
                        WaitFor(() => savedText.IsVisible);
                        Assert.Equal("已保存：" + expectedAnswer, savedText.Text);
                        Assert.DoesNotContain(Descendants(inline).OfType<Button>(), button => button.IsVisible);
                        Assert.Null(Assert.Single(replay.GetSnapshot().Workflow!.Items).Participation);
                        Assert.Contains(list.Items.Cast<object>(), row => ReferenceEquals(row, owner));
                        Assert.DoesNotContain(LinkedActions(card), button => button.DataContext is AcademicDrawer.RelatedCard link && link.Title == question.Question);
                    }
                    finally { drawer.Detach(); window.Close(); }
                });
            }

            using var reopened = AcademicReplayDrawerSource.Open(directory, [item], [question, orphan]);
            var saved = Assert.Single(reopened.GetSnapshot().Clarifications, entry => entry.Question == question.Question);
            Assert.Equal(AcademicClarificationStatus.Answered, saved.Status);
            Assert.Equal(expectedAnswer, saved.Answer);
            Assert.Equal(AcademicClarificationStatus.Pending,
                Assert.Single(reopened.GetSnapshot().Clarifications, entry => entry.Question == orphan.Question).Status);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    });
}
