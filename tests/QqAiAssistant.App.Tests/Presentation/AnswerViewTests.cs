using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Tests.Presentation;

[Collection(WpfLayoutCollection.Name)]
public sealed class AnswerViewTests
{
    private const string NativeId = "msg_native_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string SourceText = "明天上课请带教材。课程资料 https://example.com/course ，另有一份讲义。";

    [Fact]
    public void Body_is_formatted_selectable_and_does_not_expose_internal_ids() => InSta(() =>
    {
        var view = CreateView();
        Layout(view);
        var rich = Descendants<RichTextBox>(view).Single();
        var displayed = new TextRange(rich.Document.ContentStart, rich.Document.ContentEnd).Text;
        Assert.Contains("请带教材", displayed);
        Assert.Contains("[1]", displayed);
        Assert.DoesNotContain("**", displayed);
        Assert.DoesNotContain("message_id", displayed);
        Assert.DoesNotContain(NativeId, DisplayedText(view));
        Assert.True(rich.IsReadOnly);
        Assert.True(rich.IsDocumentEnabled);
        Assert.Equal(ScrollBarVisibility.Disabled, rich.VerticalScrollBarVisibility);
        Assert.Contains(rich.Document.Blocks.OfType<Paragraph>().SelectMany(p => p.Inlines.OfType<Run>()),
            run => run.Text == "请带教材" && run.FontWeight == FontWeights.SemiBold);
    });

    [Fact]
    public void Topics_begin_expanded_and_can_be_collapsed() => InSta(() =>
    {
        var view = CreateView();
        Layout(view);
        var section = Descendants<Expander>(view).Single();
        Assert.True(section.IsExpanded);
        section.IsExpanded = false;
        Assert.False(section.IsExpanded);
        section.IsExpanded = true;
        Assert.True(section.IsExpanded);
    });

    [Fact]
    public void Citation_click_reveals_local_original_and_can_hide_it() => InSta(() =>
    {
        var view = CreateView();
        Layout(view);
        var original = Descendants<TextBox>(view).Single(box => box.Text == SourceText);
        var card = Ancestors<Border>(original).First(border => border.Child is StackPanel);
        Assert.Equal(Visibility.Collapsed, card.Visibility);
        var chip = Descendants<Button>(view).Single(button => Equals(button.Content, "[1]"));
        chip.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(Visibility.Visible, card.Visibility);
        chip.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(Visibility.Collapsed, card.Visibility);
        var inlineCitation = Descendants<RichTextBox>(view).Single().Document.Blocks.OfType<Paragraph>()
            .SelectMany(paragraph => paragraph.Inlines.OfType<Hyperlink>()).Single();
        inlineCitation.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
        Assert.Equal(Visibility.Visible, card.Visibility);
    });

    [Fact]
    public void Resources_show_public_domain_or_unavailable_state_under_topic_without_loading_them() => InSta(() =>
    {
        var document = SampleDocument();
        var section = document.Sections.Single() with
        {
            Resources = [
                new PresentationResource("课程主页", "https://example.com/course", "网页", 1),
                new PresentationResource("课程讲义.pdf", null, "群文件", 1),
                new PresentationResource("不得打开", "file:///D:/private.pdf", "群文件", 1)
            ],
            ResourceNotice = "资料较多，其余资料请查看原文。"
        };
        var view = new AnswerView(document with { Sections = [section] });
        Layout(view);
        var displayed = DisplayedText(view);
        Assert.Contains("相关资料", displayed);
        Assert.Contains("example.com", displayed);
        Assert.Contains("群文件 · 暂无可打开链接", displayed);
        Assert.Contains("其余资料请查看原文", displayed);
        Assert.Empty(Descendants<Image>(view));
        Assert.Empty(Descendants<Frame>(view));
        Assert.Empty(Descendants<WebBrowser>(view));
        Assert.DoesNotContain("file:///", displayed);
        Assert.Contains(Descendants<Button>(view), button =>
            button.Content is TextBlock title && title.Text == "课程主页  ↗");
        Assert.DoesNotContain(Descendants<Button>(view), button =>
            button.Content is TextBlock title && title.Text == "不得打开  ↗");
    });

    [Fact]
    public void Body_wraps_and_grows_within_one_outer_scroller() => InSta(() =>
    {
        var longText = string.Concat(Enumerable.Repeat("这一段较长的中文说明应当自动换行，并在外层统一滚动。", 35));
        var document = new PresentationDocument([
            new PresentationSection("课程安排", [new PresentationBlock([new PresentationInline(longText)])], [], [])
        ], [], longText);
        var view = new AnswerView(document);
        var outer = new ScrollViewer
        {
            Content = view,
            Width = 620,
            Height = 250,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        outer.Measure(new Size(620, 250));
        outer.Arrange(new Rect(0, 0, 620, 250));
        outer.UpdateLayout();
        var body = Descendants<RichTextBox>(view).Single();
        Assert.True(body.ActualHeight > 300, $"Body height was {body.ActualHeight}.");
        Assert.InRange(body.ActualWidth, 400, 620);
        Assert.True(outer.ScrollableHeight > 0);
        Assert.Equal(ScrollBarVisibility.Disabled, body.HorizontalScrollBarVisibility);
        Assert.Equal(ScrollBarVisibility.Disabled, body.VerticalScrollBarVisibility);
    });

    [Fact]
    public void Chat_turn_presentation_cache_is_stable_but_not_stale_in_record_clones()
    {
        var original = new ChatTurnViewModel("问题", "旧回答", "", "", "模型");
        Assert.Same(original.Presentation, original.Presentation);
        var updated = original with { Answer = "新回答" };
        Assert.NotSame(original.Presentation, updated.Presentation);
        Assert.Contains("新回答", updated.Presentation.CopyText);
        Assert.Equal(new ChatTurnViewModel("问题", "旧回答", "", "", "模型")
        {
            TurnId = original.TurnId
        }, original);
    }

    [Fact]
    public void Synthetic_showcase_can_be_rendered_without_opening_a_native_window() => InSta(() =>
    {
        var document = SampleDocument();
        var section = document.Sections.Single() with
        {
            Resources = [
                new PresentationResource("课程主页与安排", "https://example.com/course", "网页", 1),
                new PresentationResource("第一周课程讲义.pdf", null, "群文件", 1)
            ]
        };
        var second = new PresentationSection("2. 校园生活提醒",
            [new PresentationBlock([new PresentationInline("本图仅为合成示例，用于验证排版、原文编号和资料卡。", Bold: true)]),
             new PresentationBlock([new PresentationInline("章节默认展开；点击编号可查看对应的群名、时间和原文。")], true)], [], []);
        var title = new TextBlock
        {
            Text = "合成示例 · 阅读展示检查",
            FontSize = 22,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 20)
        };
        var stack = new StackPanel();
        stack.Children.Add(title);
        stack.Children.Add(new AnswerView(document with { Sections = [section, second] }));
        var canvas = new Border
        {
            Background = Brushes.White,
            Padding = new Thickness(32),
            Child = stack,
            Width = 760
        };
        canvas.Measure(new Size(760, double.PositiveInfinity));
        var height = Math.Max(650, (int)Math.Ceiling(canvas.DesiredSize.Height));
        canvas.Arrange(new Rect(0, 0, 760, height));
        canvas.UpdateLayout();
        var bitmap = new RenderTargetBitmap(760, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(canvas);
        var outputDirectory = @"D:\QQ-AI-Assistant\TestResults";
        Directory.CreateDirectory(outputDirectory);
        for (var folder = new DirectoryInfo(outputDirectory); folder is not null; folder = folder.Parent)
            Assert.False(folder.Attributes.HasFlag(FileAttributes.ReparsePoint), "Preview output must not follow a reparse point.");
        var path = Path.Combine(outputDirectory, $"readable-answer-synthetic-{Guid.NewGuid():N}.png");
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(output);
        Assert.True(output.Length > 1000);
    });

    private static AnswerView CreateView() => new(SampleDocument());

    private static PresentationDocument SampleDocument() => AnswerPresentationBuilder.Build(
        $"## 1. 课程通知\n- 明天上课，**请带教材**。[message_id:{NativeId}]",
        [new AiEvidence(NativeId, SourceText, "合成测试群 · 同学 · 2026-10-19 10:00（北京时间）")]);

    private static void Layout(FrameworkElement element)
    {
        element.Measure(new Size(680, double.PositiveInfinity));
        element.Arrange(new Rect(0, 0, 680, element.DesiredSize.Height));
        element.UpdateLayout();
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T matched) yield return matched;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static IEnumerable<T> Ancestors<T>(DependencyObject child) where T : DependencyObject
    {
        for (var parent = VisualTreeHelper.GetParent(child); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is T matched) yield return matched;
    }

    private static string DisplayedText(DependencyObject root) => string.Join("\n",
        Descendants<TextBlock>(root).Select(block => block.Text)
            .Concat(Descendants<TextBox>(root).Select(box => box.Text))
            .Concat(Descendants<RichTextBox>(root).Select(box => new TextRange(box.Document.ContentStart, box.Document.ContentEnd).Text)));

    private static void InSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception exception) { failure = ExceptionDispatchInfo.Capture(exception); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "The synthetic WPF layout check timed out.");
        failure?.Throw();
    }
}
