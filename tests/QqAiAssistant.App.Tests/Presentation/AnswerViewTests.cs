using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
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
    public void Streaming_formats_partial_answers_and_preserves_earlier_sections() => InSta(() =>
    {
        var start = "## 通知\n- **明天**上课\n\n## 课程\n";
        var initial = AnswerPresentationBuilder.BuildStreaming(
            StreamingPreviewText.Format(start + "正在[message_id:source1]继续[message_id:pending"));
        var view = new AnswerView(initial, streaming: true);
        Layout(view);
        var first = Descendants<Expander>(view).First();
        first.IsExpanded = false;
        Assert.DoesNotContain("message_id", DisplayedText(view));
        var draftRuns = Descendants<RichTextBox>(view).SelectMany(box => box.Document.Blocks.OfType<Paragraph>())
            .SelectMany(paragraph => paragraph.Inlines);
        Assert.DoesNotContain(draftRuns.OfType<Run>(), run => run.Text == "[1]");
        Assert.Empty(draftRuns.OfType<Hyperlink>());

        view.UpdateStreamingDocument(AnswerPresentationBuilder.BuildStreaming(start + "| 时间 | 内容 |\n| --- | --- |\n| 上午 | 讨论 |"));
        Layout(view);
        Assert.Same(first, Descendants<Expander>(view).First());
        Assert.False(first.IsExpanded);
        Assert.Contains(Descendants<RichTextBox>(view).SelectMany(box => box.Document.Blocks.OfType<Table>()),
            table => table.RowGroups[0].Rows.Count == 2);
        Assert.DoesNotContain(Descendants<Button>(view), button => Equals(button.Content, "复制回答"));
    });

    [Fact]
    public void Body_is_formatted_selectable_and_does_not_expose_internal_ids() => InSta(() =>
    {
        var view = CreateView();
        Layout(view);
        var rich = Descendants<RichTextBox>(view).Single();
        var displayed = new TextRange(rich.Document.ContentStart, rich.Document.ContentEnd).Text;
        Assert.Contains("请带教材", displayed);
        Assert.DoesNotContain("[1]", displayed);
        Assert.Contains("来源", displayed);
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
    public void Full_read_overview_is_visible_and_draft_and_forwarded_findings_expand_separately() => InSta(() =>
    {
        const string draftTitle = "完整原始发现底稿 · 共 2 条（点击展开核对）";
        const string duplicateTitle = "另有 1 处同内容转发";
        const string duplicateId = "msg_native_bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var firstSource = new PresentationCitation(1, NativeId, "通知来源", "原始通知");
        var duplicateSource = new PresentationCitation(2, duplicateId, "转发来源", "转发通知");
        PresentationSection Section(string? heading, string text, PresentationCitation source) =>
            new(heading, [new PresentationBlock([new(text), new($"[{source.Number}]", CitationNumber: source.Number)])],
                [source], []);
        var forward = new PresentationFullReadFinding([Section(null, "转发发现正文", duplicateSource)], []);
        var first = new PresentationFullReadFinding([Section(null, "原始发现正文", firstSource)], [forward]);
        var document = new PresentationDocument([Section("综合总览", "综合结论", firstSource)],
            [firstSource, duplicateSource], "综合结论[1]\n原始发现正文[1]\n转发发现正文[2]")
        {
            FullReadDraft = new PresentationFullReadDraft(2, [new PresentationFullReadSection("通知归档", [first])])
        };
        var opened = new List<PresentationCitation>();
        var view = new AnswerView(document, streaming: false, navigateSource: citation =>
        {
            opened.Add(citation);
            return Task.CompletedTask;
        });
        Layout(view);
        var draft = Assert.Single(Descendants<Expander>(view), control => AutomationProperties.GetName(control) == draftTitle);
        Assert.False(draft.IsExpanded);
        Assert.Null(draft.Content);
        Assert.Contains("综合总览", DisplayedText(view));
        Assert.Contains("综合结论", DisplayedText(view));
        Assert.DoesNotContain("原始发现正文", DisplayedText(view));
        ClickCitation(view, "综合结论");
        Assert.Equal([firstSource], opened);

        draft.IsExpanded = true;
        Layout(view);
        var duplicates = Assert.Single(Descendants<Expander>(draft), control => AutomationProperties.GetName(control) == duplicateTitle);
        Assert.False(duplicates.IsExpanded);
        Assert.Null(duplicates.Content);
        Assert.Contains("通知归档", DisplayedText(view));
        Assert.Contains("原始发现正文", DisplayedText(view));
        Assert.DoesNotContain("转发发现正文", DisplayedText(view));
        ClickCitation(draft, "原始发现正文");
        Assert.Equal([firstSource, firstSource], opened);

        duplicates.IsExpanded = true;
        Layout(view);
        Assert.Contains("转发发现正文", DisplayedText(view));
        ClickCitation(duplicates, "转发发现正文");
        Assert.Equal([firstSource, firstSource, duplicateSource], opened);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Review_button_is_hidden_without_a_reviewable_answer_or_while_streaming(bool streaming) => InSta(() =>
    {
        var view = new AnswerView(SampleDocument(), streaming,
            reviewAnswer: streaming ? () => Task.CompletedTask : null);
        Layout(view);

        Assert.DoesNotContain(Descendants<Button>(view), button => Equals(button.Content, "复核回答"));
    });

    [Fact]
    public void Review_click_prevents_duplicate_dispatch_while_running_and_allows_retry_on_error() => InSta(() =>
    {
        Button? review = null;
        var attempts = 0;
        var enabledDuringRequest = true;
        object? labelDuringRequest = null;
        var view = new AnswerView(SampleDocument(), streaming: false, reviewAnswer: () =>
        {
            attempts++;
            enabledDuringRequest = review!.IsEnabled;
            labelDuringRequest = review.Content;
            if (attempts == 1) review.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            return Task.FromException(new InvalidOperationException());
        });
        Layout(view);
        review = Assert.Single(Descendants<Button>(view), button => Equals(button.Content, "复核回答"));
        Assert.True(review.IsEnabled);
        Assert.Single(Descendants<Button>(view), button => Equals(button.Content, "复制回答"));
        review.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        Assert.Equal(1, attempts);
        Assert.False(enabledDuringRequest);
        Assert.Equal("正在复核…", labelDuringRequest);
        Assert.Contains("暂时无法复核回答，请再试一次。", DisplayedText(view));
        Assert.True(review.IsEnabled);
        Assert.Equal("复核回答", review.Content);
    });

    [Theory]
    [InlineData(true, false, "正在复核…", "正在对照原文")]
    [InlineData(false, true, "已复核", "复核完成：与原文一致，未发现遗漏")]
    public void Running_and_reviewed_answers_display_feedback_and_disable_dispatch(
        bool running, bool complete, string label, string feedback) => InSta(() =>
    {
        var dispatched = false;
        var view = new AnswerView(SampleDocument(), streaming: false, reviewAnswer: () =>
        {
            dispatched = true;
            return Task.CompletedTask;
        }, reviewFeedback: feedback, isReviewing: running, isReviewed: complete);
        Layout(view);
        var review = Assert.Single(Descendants<Button>(view), button => Equals(button.Content, label));
        Assert.False(review.IsEnabled);
        Assert.Contains(feedback, DisplayedText(view));
        review.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.False(dispatched);
    });

    [Fact]
    public void Paragraph_sources_expand_below_each_paragraph_and_deduplicate_only_within_it() => InSta(() =>
    {
        var evidence = new[] { new AiEvidence(NativeId, SourceText) }
            .Concat(Enumerable.Range(1, 8)
                .Select(index => new AiEvidence($"synthetic_source_{index}", $"合成原文 {index}。"))).ToArray();
        var citationRun = string.Join(" ", evidence.Select(source => $"[message_id:{source.MessageId}]"));
        var document = AnswerPresentationBuilder.Build(
            $"- 活动安排：请提前到场。 {citationRun} [message_id:{NativeId}]\n\n" +
            $"第二段。[message_id:{NativeId}]\n\n第三段没有引用。", evidence);
        var view = new AnswerView(document);
        Layout(view);
        var flow = Descendants<RichTextBox>(view).Single().Document;
        var paragraphs = flow.Blocks.OfType<Paragraph>().ToArray();
        Assert.Equal(3, paragraphs.Length);
        var first = SourceLink(paragraphs[0]);
        var second = SourceLink(paragraphs[1]);
        Assert.Empty(paragraphs[2].Inlines.OfType<Hyperlink>());
        Assert.Empty(flow.Blocks.OfType<BlockUIContainer>());
        Assert.Contains(paragraphs[0].Inlines.OfType<Run>(),
            run => run.Text == "活动安排" && run.FontWeight == FontWeights.SemiBold);
        Assert.DoesNotContain("[1]", DisplayedText(view));
        Assert.DoesNotContain("[2]", DisplayedText(view));

        first.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
        var firstSources = Assert.IsType<BlockUIContainer>(paragraphs[0].NextBlock);
        Assert.Same(paragraphs[1], firstSources.NextBlock);
        Assert.Equal(evidence.Select(source => source.Text), Descendants<TextBox>(firstSources.Child).Select(box => box.Text));
        Assert.Equal("收起来源", LinkText(first));
        first.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
        Assert.Equal("来源", LinkText(first));
        Assert.Same(paragraphs[1], paragraphs[0].NextBlock);

        second.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
        var secondSources = Assert.IsType<BlockUIContainer>(paragraphs[1].NextBlock);
        Assert.Same(paragraphs[2], secondSources.NextBlock);
        Assert.Equal(SourceText, Assert.Single(Descendants<TextBox>(secondSources.Child)).Text);
    });

    [Fact]
    public void Expanded_source_navigates_to_the_same_citation_in_the_inbox() => InSta(() =>
    {
        var document = AnswerPresentationBuilder.Build(
            $"明天上课。[message_id:{NativeId}]",
            [new AiEvidence(NativeId, SourceText,
                Metadata: new AiSourceMetadata("合成通知群", "发布通知的同学",
                    new DateTimeOffset(2026, 10, 19, 2, 0, 0, TimeSpan.Zero), []))]);
        PresentationCitation? opened = null;
        var view = new AnswerView(document, streaming: false, navigateSource: citation =>
        {
            opened = citation;
            return Task.CompletedTask;
        });
        Layout(view);
        Assert.DoesNotContain(Descendants<TextBox>(view), box => box.Text == SourceText);
        Assert.DoesNotContain(Descendants<Button>(view), button => Equals(button.Content, "[1]"));
        var paragraph = Assert.Single(Descendants<RichTextBox>(view).Single().Document.Blocks.OfType<Paragraph>());
        var sources = ExpandSources(paragraph);
        Assert.Null(opened);
        Assert.Equal(SourceText, Assert.Single(Descendants<TextBox>(sources.Child)).Text);
        Assert.Contains("合成通知群", DisplayedText(sources.Child));
        Assert.Contains("发布通知的同学", DisplayedText(sources.Child));
        ClickInbox(sources.Child);
        Assert.Same(Assert.Single(document.Citations), opened);
    });

    [Fact]
    public void Visible_source_action_keeps_its_position_when_focus_requests_scrolling() => InSta(() =>
    {
        const string otherId = "msg_native_bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var longOriginal = string.Join("\n", Enumerable.Repeat("第一条原文的合成正文。", 32));
        var followingText = string.Concat(Enumerable.Repeat("下面的回答还可以继续滚动。", 180));
        var document = AnswerPresentationBuilder.Build(
            $"课程说明。[message_id:{NativeId}][message_id:{otherId}]\n\n{followingText}",
            [new AiEvidence(NativeId, longOriginal), new AiEvidence(otherId, SourceText)]);
        var opened = new List<string>();
        var view = new AnswerView(document, streaming: false, navigateSource: citation =>
        {
            opened.Add(citation.MessageId);
            return Task.CompletedTask;
        });
        var outer = new ScrollViewer
        {
            Content = view,
            VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        outer.Measure(new Size(620, 250));
        outer.Arrange(new Rect(0, 0, 620, 250));
        outer.UpdateLayout();
        var body = Descendants<RichTextBox>(view).Single();
        var sources = ExpandSources(body.Document.Blocks.OfType<Paragraph>().First());
        outer.UpdateLayout();
        var action = Descendants<Button>(sources.Child)
            .Where(button => AutomationProperties.GetName(button) == "在收件查看").Last();
        var viewport = Descendants<ScrollContentPresenter>(outer).First();
        var targetTop = action.TranslatePoint(new Point(0, 0), viewport).Y;
        outer.ScrollToVerticalOffset(targetTop - viewport.ActualHeight + 5);
        outer.UpdateLayout();
        var position = action.TranslatePoint(new Point(0, 0), viewport).Y;
        Assert.InRange(viewport.ActualHeight - position, 1, action.ActualHeight - 1);
        var offset = outer.VerticalOffset;

        // WPF requests BringIntoView when mouse-down moves focus to the embedded action.
        action.BringIntoView();
        outer.UpdateLayout();

        Assert.Equal(offset, outer.VerticalOffset, precision: 3);
        Assert.Equal(position, action.TranslatePoint(new Point(0, 0), viewport).Y, precision: 3);
        action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal([otherId], opened);

        // Offscreen actions still need to scroll into view for keyboard navigation.
        outer.ScrollToTop();
        outer.UpdateLayout();
        action.BringIntoView();
        outer.UpdateLayout();
        Assert.True(outer.VerticalOffset > 0);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Paragraph_disclosure_shows_local_attachment_excerpt_and_QQ_inbox_action(bool hasAttachmentMetadata) => InSta(() =>
    {
        var documentId = new string('a', 64);
        var attachmentId = $"attachment_{documentId}_2";
        const string excerpt = "讲义第二页的原文片段";
        var local = new AiEvidence(attachmentId, excerpt, "用户附件 · 课程讲义.pdf · 第 2 页")
        {
            LocalAttachment = hasAttachmentMetadata ? new(documentId, "课程讲义.pdf", false) : null
        };
        var document = AnswerPresentationBuilder.Build(
            $"讲义里的原文 [message_id:{attachmentId}] 和 QQ 群通知 [message_id:{NativeId}]。",
            [local, new AiEvidence(NativeId, SourceText)]);
        PresentationCitation? opened = null;
        var view = new AnswerView(document, streaming: false, navigateSource: citation =>
        {
            opened = citation;
            return Task.CompletedTask;
        });
        Layout(view);
        var paragraph = Assert.Single(Descendants<RichTextBox>(view).Single().Document.Blocks.OfType<Paragraph>());
        var sources = ExpandSources(paragraph);
        Assert.Equal([excerpt, SourceText], Descendants<TextBox>(sources.Child).Select(box => box.Text));
        Assert.Null(opened);

        ClickInbox(sources.Child);
        Assert.Equal(NativeId, opened?.MessageId);
        if (hasAttachmentMetadata)
            Assert.Equal(documentId, Assert.Single(document.Sections.Single().Resources,
                resource => resource.Attachment is not null).Attachment?.DocumentId);
    });

    [Fact]
    public void Resources_show_public_domain_or_unavailable_state_under_topic_without_loading_them() => InSta(() =>
    {
        var document = SampleDocument();
        var attachment = new PresentationAttachment(NativeId, 1, "课程讲义.pdf", false);
        PresentationAttachment? opened = null;
        PresentationAttachment? shownInFolder = null;
        var section = document.Sections.Single() with
        {
            Resources = [
                new PresentationResource("课程主页", "https://example.com/course", "网页", 1),
                new PresentationResource("课程讲义.pdf", null, "群文件", 1) { Attachment = attachment },
                new PresentationResource("不得打开", "file:///D:/private.pdf", "群文件", 1)
            ],
            ResourceNotice = "资料较多，其余资料请查看原文。"
        };
        var view = new AnswerView(document with { Sections = [section] }, streaming: false, openAttachment: value =>
        {
            opened = value;
            return Task.FromResult<string?>(null);
        }, openAttachmentFolder: value =>
        {
            shownInFolder = value;
            return Task.FromResult<string?>("已在文件夹中选中附件。");
        });
        Layout(view);
        var displayed = DisplayedText(view);
        Assert.Contains("课程主页", displayed);
        Assert.Contains("example.com", displayed);
        Assert.Contains("群文件 · 查看原消息", displayed);
        Assert.Contains("其余资料请查看原文", displayed);
        Assert.DoesNotContain("原文 [1]", displayed);
        Assert.Empty(Descendants<Image>(view));
        Assert.Empty(Descendants<Frame>(view));
        Assert.Empty(Descendants<WebBrowser>(view));
        Assert.DoesNotContain("file:///", displayed);
        var webCard = Assert.Single(Descendants<Button>(view), button => ButtonHasText(button, "课程主页"));
        Assert.True(ButtonHasText(webCard, "example.com"));
        Assert.True(ButtonHasText(webCard, "↗"));
        var blockedCard = Assert.Single(Descendants<Button>(view), button => ButtonHasText(button, "不得打开"));
        Assert.False(ButtonHasText(blockedCard, "↗"));
        Assert.True(ButtonHasText(blockedCard, "群文件 · 查看原消息"));
        Assert.Null(opened);
        Assert.Null(shownInFolder);
        var openFile = Assert.Single(Descendants<Button>(view), button => ButtonHasText(button, "课程讲义.pdf"));
        var openFolder = Assert.Single(Descendants<Button>(view),
            button => AutomationProperties.GetName(button) == "打开所在文件夹：课程讲义.pdf");
        openFile.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(attachment, opened);
        Assert.Null(shownInFolder);
        openFolder.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(attachment, shownInFolder);
        Assert.Contains("已在文件夹中选中附件。", DisplayedText(view));
    });

    [Theory]
    [InlineData("IMG_8838.JPG", true)]
    [InlineData("DSCF7144.RAF", true)]
    [InlineData("课程资料.pdf", true)]
    [InlineData("IMG_8838.JPG.exe", false)]
    [InlineData("shortcut.lnk", false)]
    public void FileLibraryPassesDocumentsAndCameraFilesToTheWindowsAssociation(string name, bool direct)
    {
        var path = Path.Combine(@"D:\Arior Local Files\引用", name);
        var start = StorageView.FileLibraryStartInfo(path);

        Assert.Equal(direct, start.UseShellExecute);
        if (direct) Assert.Equal(path, start.FileName);
        else Assert.Equal("explorer.exe", Path.GetFileName(start.FileName));
    }

    [Theory]
    [InlineData("讲义.PDF", false, true)]
    [InlineData("讲义.PDF", true, false)]
    [InlineData("老师演示.mp4", false, true)]
    [InlineData("讲义.pdf.exe", false, false)]
    [InlineData("附件.url", false, false)]
    [InlineData("附件.lnk", false, false)]
    [InlineData("附件.cmd", false, false)]
    [InlineData("附件.docm", false, false)]
    [InlineData("无后缀", false, false)]
    public void Local_attachment_open_uses_the_default_app_only_for_allowed_file_types(string name, bool showFolder, bool direct)
    {
        var path = Path.Combine(@"D:\Arior Local Files\引用", name);
        var start = MainWindow.AnswerAttachmentStartInfo(path, showFolder);

        Assert.Equal(direct, start.UseShellExecute);
        if (direct)
        {
            Assert.Equal(path, start.FileName);
            Assert.Equal("open", start.Verb);
            Assert.Empty(start.Arguments);
        }
        else
        {
            Assert.Equal("explorer.exe", Path.GetFileName(start.FileName));
            Assert.Equal($"/select,\"{path}\"", start.Arguments);
        }
    }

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
    public void Completion_entrance_is_explicit_transient_and_consumed_once()
    {
        var turn = new ChatTurnViewModel("问题", "回答", "", "", "模型");
        Assert.False(turn.TryConsumeCompletionEntrance());
        turn.RequestCompletionEntrance();
        var restored = turn with { };
        Assert.Equal(turn, restored);
        Assert.False(restored.TryConsumeCompletionEntrance());
        Assert.True(turn.TryConsumeCompletionEntrance());
        Assert.False(turn.TryConsumeCompletionEntrance());
    }

    [Fact]
    public void Fresh_answer_entrance_settles_on_unload_and_does_not_replay() => InSta(() =>
    {
        var view = new AnswerView(SampleDocument(), streaming: false, animateEntrance: true);
        Assert.Equal(SystemParameters.ClientAreaAnimation ? 0 : 1, view.Opacity);
        Layout(view);
        var body = Descendants<RichTextBox>(view).Single();
        var size = view.DesiredSize;
        view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        Layout(view);

        Assert.Equal(1, view.Opacity);
        Assert.True(view.RenderTransform.Value.IsIdentity);
        Assert.Equal(size, view.DesiredSize);
        Assert.Same(body, Descendants<RichTextBox>(view).Single());
        Assert.True(body.IsReadOnly);
        Assert.True(body.IsDocumentEnabled);
        var sources = ExpandSources(Assert.Single(body.Document.Blocks.OfType<Paragraph>()));
        Assert.Equal(SourceText, Assert.Single(Descendants<TextBox>(sources.Child)).Text);
    });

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
            [new PresentationBlock([new PresentationInline("合成示例，展示段落、来源和资料卡。", Bold: true)]),
             new PresentationBlock([new PresentationInline("点击段落末尾的来源可查看群名、时间和原文。")], true)], [], []);
        var title = new TextBlock
        {
            Text = "合成示例 · 阅读展示检查",
            FontSize = 22,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 20)
        };
        var stack = new StackPanel();
        stack.Children.Add(title);
        var view = new AnswerView(document with { Sections = [section, second] });
        stack.Children.Add(view);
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
        var body = Descendants<RichTextBox>(view).First();
        ExpandSources(Assert.Single(body.Document.Blocks.OfType<Paragraph>()));
        canvas.Measure(new Size(760, double.PositiveInfinity));
        height = Math.Max(height, (int)Math.Ceiling(canvas.DesiredSize.Height));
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

    [Fact]
    public void Table_renders_as_a_grid_and_long_citation_and_resource_lists_are_folded() => InSta(() =>
    {
        PresentationAttachment? opened = null;
        var view = new AnswerView(DenseDocument(), streaming: false, openAttachment: attachment =>
        {
            opened = attachment;
            return Task.FromResult<string?>(null);
        }, openAttachmentFolder: _ => Task.FromResult<string?>(null));
        Layout(view);
        var rich = Descendants<RichTextBox>(view).Single();
        var table = Assert.Single(rich.Document.Blocks.OfType<Table>());
        Assert.Equal(3, table.Columns.Count);
        var header = table.RowGroups.Single().Rows[0];
        Assert.All(header.Cells, cell => Assert.All(((Paragraph)cell.Blocks.FirstBlock).Inlines.OfType<Run>(),
            run => Assert.Equal(FontWeights.SemiBold, run.FontWeight)));
        Assert.DoesNotContain("|", new TextRange(rich.Document.ContentStart, rich.Document.ContentEnd).Text);
        var rows = table.RowGroups.Single().Rows;
        Assert.Equal(7, rows.Count);
        var rowLinks = rows.Skip(1).Select(row => Assert.Single(row.Cells
            .SelectMany(cell => ((Paragraph)cell.Blocks.FirstBlock).Inlines.OfType<Hyperlink>()))).ToArray();
        Assert.All(rowLinks, link => Assert.Equal("来源", LinkText(link)));
        rowLinks[1].RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
        Assert.Equal(8, rows.Count);
        var detailCell = Assert.Single(rows[3].Cells);
        Assert.Equal(3, detailCell.ColumnSpan);
        var sources = Assert.Single(detailCell.Blocks.OfType<BlockUIContainer>());
        Assert.Equal(["合成原文 3", "合成原文 4"], Descendants<TextBox>(sources.Child).Select(box => box.Text));
        rowLinks[1].RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
        Assert.Equal(7, rows.Count);
        Assert.DoesNotContain(Descendants<Button>(view), button => button.Content is string text && text.StartsWith("原文依据", StringComparison.Ordinal));

        // Ten images become one summary line; six files show four compact cards and fold the rest.
        var displayed = DisplayedText(view);
        Assert.Contains("图片 10 张（未在此加载）", displayed);
        Assert.DoesNotContain("[图片]", displayed);
        // The verified image links stay reachable behind one toggle as compact icon cards (opened only on click).
        var imageToggle = Descendants<Button>(view).Single(button => Equals(button.Content, "查看图片附件（10）"));
        var imageLinks = Descendants<WrapPanel>(view).Single(panel => panel.Visibility == Visibility.Collapsed &&
            panel.Children.Count == 10);
        imageToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Layout(view);
        Assert.Equal(Visibility.Visible, imageLinks.Visibility);
        var imageButtons = Descendants<Button>(imageLinks).ToArray();
        Assert.Equal(10, imageButtons.Length);
        var imageButton = Assert.Single(imageButtons,
            button => AutomationProperties.GetName(button) == "打开相关资料：图片 1");
        imageButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(opened?.IsImage == true);
        Assert.Empty(Descendants<Image>(view));
        var more = Descendants<Button>(view).Single(button => Equals(button.Content, "+ 其余 2 项"));
        var hidden = Descendants<WrapPanel>(view).Single(panel => panel.Visibility == Visibility.Collapsed &&
            panel.Children.Count == 2);
        more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(Visibility.Visible, hidden.Visibility);
    });

    [Fact]
    public void Dense_table_answer_preview_is_rendered_for_visual_review() => InSta(() =>
    {
        var canvas = new Border { Background = Brushes.White, Padding = new Thickness(24), Child = new AnswerView(DenseDocument()), Width = 900 };
        canvas.Measure(new Size(900, double.PositiveInfinity));
        var height = (int)Math.Ceiling(canvas.DesiredSize.Height);
        canvas.Arrange(new Rect(0, 0, 900, height));
        canvas.UpdateLayout();
        var bitmap = new RenderTargetBitmap(900, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(canvas);
        var outputDirectory = @"D:\QQ-AI-Assistant\TestResults";
        Directory.CreateDirectory(outputDirectory);
        for (var folder = new DirectoryInfo(outputDirectory); folder is not null; folder = folder.Parent)
            Assert.False(folder.Attributes.HasFlag(FileAttributes.ReparsePoint), "Preview output must not follow a reparse point.");
        using var output = new FileStream(Path.Combine(outputDirectory, $"dense-table-answer-{Guid.NewGuid():N}.png"),
            FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(output);
        Assert.True(output.Length > 1000);
    });

    // Synthetic only: a course table citing twelve originals, ten images and six files.
    private static PresentationDocument DenseDocument()
    {
        var sources = Enumerable.Range(1, 12).Select(index => new AiEvidence($"{NativeId}_{index}", $"合成原文 {index}",
            Metadata: new AiSourceMetadata("合成课程群", "同学", new DateTimeOffset(2026, 10, 20, 2, 0, 0, TimeSpan.Zero),
                index <= 10
                    ? [new AiSourceResource("[图片]", "https://example.com/image" + index, "图片")]
                    : index == 11
                        ? [.. Enumerable.Range(1, 3).Select(file => new AiSourceResource($"第{file}周讲义.pdf", null, "群文件"))]
                        : [.. Enumerable.Range(4, 3).Select(file => new AiSourceResource($"第{file}周讲义.pdf", null, "群文件"))]))).ToArray();
        string Cite(int index) => $"[message_id:{NativeId}_{index}]";
        var answer = "## 期中考试安排\n| 课程 | 考试安排 | 备注 |\n|---|---|---|\n" + string.Join("\n", Enumerable.Range(0, 6).Select(row =>
            $"| **合成课程{row + 1}** | 暂定第{row + 9}周 {Cite(row * 2 + 1)} | 范围待老师确认，以群通知为准 {Cite(row * 2 + 2)} |"));
        return AnswerPresentationBuilder.Build(answer, sources);
    }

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

    private static bool ButtonHasText(Button button, string text) =>
        Descendants<TextBlock>(button).Any(block => block.Text == text);

    private static void ClickCitation(DependencyObject root, string body)
    {
        var rich = Assert.Single(Descendants<RichTextBox>(root), box =>
            new TextRange(box.Document.ContentStart, box.Document.ContentEnd).Text.StartsWith(body, StringComparison.Ordinal));
        ClickInbox(ExpandSources(Assert.Single(rich.Document.Blocks.OfType<Paragraph>())).Child);
    }

    private static string LinkText(Hyperlink link) => new TextRange(link.ContentStart, link.ContentEnd).Text;

    private static Hyperlink SourceLink(Paragraph paragraph)
    {
        var link = Assert.Single(paragraph.Inlines.OfType<Hyperlink>());
        Assert.Equal("来源", LinkText(link));
        return link;
    }

    private static BlockUIContainer ExpandSources(Paragraph paragraph)
    {
        SourceLink(paragraph).RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
        return Assert.IsType<BlockUIContainer>(paragraph.NextBlock);
    }

    private static void ClickInbox(DependencyObject sources)
    {
        var button = Assert.Single(Descendants<Button>(sources), item =>
            item.Content is string text && text.StartsWith("在收件查看", StringComparison.Ordinal));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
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
