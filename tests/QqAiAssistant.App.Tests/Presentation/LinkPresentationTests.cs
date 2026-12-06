using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Presentation;

[Collection(WpfLayoutCollection.Name)]
public sealed class LinkPresentationTests
{
    [Theory]
    [InlineData("https://table.nju.edu.cn/dtable/forms/12345678-abcd-efgh/", "南大表单")]
    [InlineData("https://table.nju.edu.cn/workspace/1/dtable/test/", "南大表格")]
    [InlineData("https://box.nju.edu.cn/f/abcdef123456/", "南大网盘")]
    [InlineData("https://wjx.cn/vm/abcdefg.aspx", "问卷星")]
    [InlineData("https://docs.qq.com/form/page/DU1234567890", "腾讯收集表")]
    [InlineData("https://docs.qq.com/sheet/DU1234567890", "腾讯表格")]
    [InlineData("http://xhslink.com/m/8fGq0Si0x1m", "小红书")]
    [InlineData("https://mp.weixin.qq.com/s/abcdef123456", "微信文章")]
    [InlineData("https://github.com/nju-cs/course-notes", "nju-cs/course-notes")]
    [InlineData("https://arxiv.org/abs/2501.12345", "arXiv 2501.12345")]
    [InlineData("https://www.example.com/very/long/path?foo=bar&baz=1", "example.com")]
    public void Friendly_site_names_are_short_and_recognizable(string url, string expected)
    {
        Assert.True(AnswerLinkPolicy.TryGetWebUri(url, out var uri));
        Assert.Equal(expected, LinkDisplayFormatter.FriendlySiteName(uri!));
    }

    [Fact]
    public void Clean_title_strips_embedded_raw_urls_from_share_titles()
    {
        const string dirty = "Gemini会员居然能领H http://xhslink.com/m/8fGq0Si0x1m";
        Assert.True(AnswerLinkPolicy.TryGetWebUri("http://xhslink.com/m/8fGq0Si0x1m", out var uri));
        Assert.Equal("Gemini会员居然能领H", LinkDisplayFormatter.CleanTitle(dirty));
        Assert.Equal("Gemini会员居然能领H", LinkDisplayFormatter.FormatCardTitle(dirty, uri));
        Assert.Equal("小红书", LinkDisplayFormatter.FormatCardTitle("http://xhslink.com/m/8fGq0Si0x1m", uri));
    }

    [Fact]
    public void Replace_raw_urls_keeps_plain_text_verbatim_and_shortens_only_verified_urls()
    {
        const string plain = "请于周五 18:00 前提交实验报告。";
        Assert.Same(plain, LinkDisplayFormatter.ReplaceRawUrlsWithCompactLabels(plain));

        const string withUrls = "请填写 https://table.nju.edu.cn/dtable/forms/1234567890?a=1 ，本地 file:///D:/secret.pdf 和 http://127.0.0.1/admin 不转换。";
        var formatted = LinkDisplayFormatter.ReplaceRawUrlsWithCompactLabels(withUrls);
        Assert.Contains("「南大表单」", formatted);
        Assert.DoesNotContain("https://table.nju.edu.cn", formatted);
        Assert.Contains("file:///D:/secret.pdf", formatted);
        Assert.Contains("http://127.0.0.1/admin", formatted);
    }

    [Fact]
    public void Extract_compact_links_deduplicates_and_filters_unsafe_and_qq_attachment_urls()
    {
        const string text =
            "报名 [活动报名表](https://table.nju.edu.cn/dtable/forms/111) " +
            "以及 https://table.nju.edu.cn/dtable/forms/111 " +
            "和 https://mp.weixin.qq.com/s/xyz " +
            "不要包含 https://tjc-download.ftn.qq.com/private?token=1 " +
            "与 http://127.0.0.1/local 与 file:///D:/a.txt";

        var links = LinkDisplayFormatter.ExtractCompactLinks(text);
        Assert.Equal(2, links.Count);
        Assert.Equal("活动报名表", links[0].Title);
        Assert.Equal("table.nju.edu.cn", links[0].Host);
        Assert.Equal("微信文章", links[1].Title);
        Assert.Equal("mp.weixin.qq.com", links[1].Host);
    }

    [Fact]
    public void Answer_presentation_cleans_share_titles_and_shortens_verified_inline_bare_urls()
    {
        const string shareUrl = "http://xhslink.com/m/8fGq0Si0x1m";
        const string formUrl = "https://table.nju.edu.cn/dtable/forms/abcdef1234567890";
        var sources = new[]
        {
            new AiEvidence("m1", $"分享 {shareUrl}", null, new AiSourceMetadata("闲聊群", "同学",
                DateTimeOffset.Parse("2026-11-24T00:00:00Z"),
                [new AiSourceResource($"Gemini会员居然能领H {shareUrl}", shareUrl, "网页")])),
            new AiEvidence("m2", $"请填表 {formUrl}", null, new AiSourceMetadata("课程群", "班长",
                DateTimeOffset.Parse("2026-11-24T00:01:00Z"), []))
        };

        var doc = AnswerPresentationBuilder.Build(
            $"## 分享与报名\n小红书链接见 {shareUrl} [message_id:m1]，报名表见 {formUrl} [message_id:m2]。",
            sources);

        var section = Assert.Single(doc.Sections);
        var xhsCard = Assert.Single(section.Resources, r => r.Url == shareUrl);
        Assert.Equal("Gemini会员居然能领H", xhsCard.Title);
        Assert.DoesNotContain("http://", xhsCard.Title);

        var formCard = Assert.Single(section.Resources, r => r.Url == formUrl);
        Assert.Equal("南大表单", formCard.Title);

        var inlineLinks = section.Blocks.SelectMany(b => b.Inlines).Where(i => i.Url is not null).ToArray();
        Assert.Equal(2, inlineLinks.Length);
        Assert.Equal("Gemini会员居然能领H", inlineLinks[0].Text);
        Assert.Equal(shareUrl, inlineLinks[0].Url);
        Assert.Equal("南大表单", inlineLinks[1].Text);
        Assert.Equal(formUrl, inlineLinks[1].Url);
    }

    [Fact]
    public void AnswerView_keeps_fallback_citation_bar_only_for_citations_missing_inline() => InSta(() =>
    {
        var citation1 = new PresentationCitation(1, "id1", "群A · 10:00", "第一条原文");
        var citation2 = new PresentationCitation(2, "id2", "群B · 10:05", "第二条原文");
        var section = new PresentationSection(
            "汇总",
            [new PresentationBlock([new PresentationInline("正文中仅内联了第一条 "), new PresentationInline("[1]", CitationNumber: 1)])],
            [citation1, citation2],
            [new PresentationResource("Gemini会员居然能领H http://xhslink.com/m/8fGq0Si0x1m", "http://xhslink.com/m/8fGq0Si0x1m", "网页", 1)]);
        var doc = new PresentationDocument([section], [citation1, citation2], "copy");
        var view = new AnswerView(doc);
        Layout(view);

        // Citations render as "来源" links, not numbered buttons (8eefd20). [1] is cited inline, so its link ends the
        // paragraph; only [2], which no paragraph cites, gets the fallback link under the section.
        Assert.DoesNotContain(Descendants<Button>(view), button => Equals(button.Content, "[1]") || Equals(button.Content, "[2]"));
        var paragraph = Assert.Single(Descendants<RichTextBox>(view).Single().Document.Blocks.OfType<Paragraph>());
        Assert.Equal("来源", LinkLabel(Assert.Single(paragraph.Inlines.OfType<Hyperlink>())));
        var fallback = Assert.Single(Descendants<TextBlock>(view).SelectMany(block => block.Inlines.OfType<Hyperlink>()));
        Assert.Equal("来源", LinkLabel(fallback));
        Assert.DoesNotContain(Descendants<TextBox>(view), box => box.Text is "第一条原文" or "第二条原文");
        fallback.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
        Layout(view);
        Assert.Equal("收起来源", LinkLabel(fallback));
        Assert.Contains(Descendants<TextBox>(view), box => box.Text == "第二条原文");
        Assert.DoesNotContain(Descendants<TextBox>(view), box => box.Text == "第一条原文");

        // Resource card strips the raw URL from its title and renders as a compact icon card.
        var card = Assert.Single(Descendants<Button>(view), button =>
            Descendants<TextBlock>(button).Any(tb => tb.Text == "Gemini会员居然能领H"));
        Assert.Contains(Descendants<TextBlock>(card), tb => tb.Text == "xhslink.com");
        Assert.DoesNotContain(Descendants<TextBlock>(card), tb => tb.Text.Contains("http://", StringComparison.OrdinalIgnoreCase));
    });

    [Fact]
    public void LinkText_renders_short_inline_hyperlinks_and_compact_card_panels_safely() => InSta(() =>
    {
        var plainBlock = new TextBlock();
        LinkText.SetText(plainBlock, "纯文本没有链接");
        Assert.Equal("纯文本没有链接", plainBlock.Text);

        var mixedBlock = new TextBlock();
        LinkText.SetText(mixedBlock,
            "请填 https://table.nju.edu.cn/dtable/forms/12345 和 [官方通知](https://jw.nju.edu.cn/news/1)，忽略 http://127.0.0.1/x。");
        var links = mixedBlock.Inlines.OfType<Hyperlink>().ToArray();
        Assert.Equal(2, links.Length);
        Assert.Equal("南大表单 ↗", new TextRange(links[0].ContentStart, links[0].ContentEnd).Text);
        Assert.Equal("https://table.nju.edu.cn/dtable/forms/12345", links[0].NavigateUri.AbsoluteUri);
        Assert.Equal("官方通知 ↗", new TextRange(links[1].ContentStart, links[1].ContentEnd).Text);
        Assert.Equal("https://jw.nju.edu.cn/news/1", links[1].NavigateUri.AbsoluteUri);
        var fullRendered = string.Concat(mixedBlock.Inlines.Select(inline =>
            inline is Run r ? r.Text : new TextRange(inline.ContentStart, inline.ContentEnd).Text));
        Assert.Contains("http://127.0.0.1/x", fullRendered);
        Assert.DoesNotContain("https://table.nju.edu.cn/dtable/forms/12345", fullRendered);

        var emptyPanel = new WrapPanel();
        LinkText.SetExtractedLinksFrom(emptyPanel, "没有任何网页链接");
        Assert.Equal(Visibility.Collapsed, emptyPanel.Visibility);
        Assert.Empty(emptyPanel.Children);

        var populatedPanel = new WrapPanel();
        LinkText.SetUseAcademicPalette(populatedPanel, true);
        LinkText.SetExtractedLinksFrom(populatedPanel, "附件地址 https://docs.qq.com/form/page/ABC123 详见群消息");
        Layout(populatedPanel);
        Assert.Equal(Visibility.Visible, populatedPanel.Visibility);
        var button = Assert.IsType<Button>(Assert.Single(populatedPanel.Children));
        Assert.Contains(Descendants<TextBlock>(button), tb => tb.Text == "腾讯收集表");
        Assert.Contains(Descendants<TextBlock>(button), tb => tb.Text == "docs.qq.com");
    });

    [Fact]
    public void Compact_prose_links_keep_Chinese_text_and_hide_unopenable_addresses() => InSta(() =>
    {
        const string formUrl = "https://table.nju.edu.cn/forms/活动%EF%BC%8C报名";
        const string noticeUrl = "https://jw.nju.edu.cn/news/活动，通知";
        const string attachmentUrl = "https://multimedia.nt.qq.com.cn/download?id=attachment";
        var block = new TextBlock();
        LinkText.SetCompactProseLinks(block, true);
        LinkText.SetText(block, $"填写 {formUrl}，随后查看[官方通知]({noticeUrl})。图片 {attachmentUrl}，详见群聊。");

        Assert.Collection(block.Inlines.OfType<Hyperlink>(),
            link => Assert.Equal(new Uri(formUrl), link.NavigateUri),
            link => Assert.Equal(new Uri(noticeUrl), link.NavigateUri));
        var rendered = string.Concat(block.Inlines.Select(inline =>
            inline is Run run ? run.Text : new TextRange(inline.ContentStart, inline.ContentEnd).Text));
        Assert.Equal("填写 南大表单 ↗，随后查看官方通知 ↗。图片 QQ 附件，详见群聊。", rendered);

        LinkText.SetText(block, "地址 http://127.0.0.1/example，请在原消息中核对。");
        Layout(block);
        var plainText = Assert.IsType<Run>(Assert.Single(block.Inlines));
        Assert.Equal("地址 链接，请在原消息中核对。", plainText.Text);
        Assert.True(block.DesiredSize.Width > 0);

        LinkText.SetText(block, "报名地址https://example.com。很好");
        var shortLink = Assert.Single(block.Inlines.OfType<Hyperlink>());
        Assert.Equal(new Uri("https://example.com"), shortLink.NavigateUri);
        Assert.Contains(block.Inlines.OfType<Run>(), run => run.Text == "。很好");
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LinkText_preserves_malformed_notice_links_and_keeps_valid_links_clickable(bool compact) => InSta(() =>
    {
        const string malformedUrl = "https://example.com\u200D报名/form";
        const string formUrl = "https://table.nju.edu.cn/dtable/forms/12345";
        const string noticeUrl = "https://例子.中国/报名通知";
        const string prefix = $"旧表单{malformedUrl}，如打不开，请保留[旧通知]({malformedUrl})。请填写";
        const string notice = $"{prefix}[活动报名表]({formUrl})后查看[报名通知]({noticeUrl})。";

        Assert.True(Uri.TryCreate(malformedUrl, UriKind.Absolute, out _));
        Assert.False(AnswerLinkPolicy.TryGetWebUri(malformedUrl, out var rejected));
        Assert.Null(rejected);

        var block = new TextBlock { TextWrapping = TextWrapping.Wrap };
        LinkText.SetCompactProseLinks(block, compact);
        LinkText.SetText(block, notice);
        Layout(block);

        Assert.Collection(block.Inlines.OfType<Hyperlink>(),
            link => Assert.Equal(new Uri(formUrl), link.NavigateUri),
            link => Assert.Equal(new Uri(noticeUrl), link.NavigateUri));
        var rendered = string.Concat(block.Inlines.Select(inline =>
            inline is Run run ? run.Text : new TextRange(inline.ContentStart, inline.ContentEnd).Text));
        Assert.Equal($"{prefix}活动报名表 ↗后查看报名通知 ↗。", rendered);
        Assert.True(block.DesiredSize.Width > 0);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Bare_notice_link_recovers_ascii_host_before_Chinese_full_stop(bool compact) => InSta(() =>
    {
        const string formUrl = "https://example.com";
        const string instructions = "。请携带身份证件准时到指定教室参加新生学期课程讲座。";
        const string chineseUrl = "https://例子。中国/报名通知";
        const string notice = $"报名地址{formUrl}{instructions} 官方材料 {chineseUrl}";
        Assert.True(Uri.TryCreate($"{formUrl}{instructions.TrimEnd('。')}", UriKind.Absolute, out var raw));
        Assert.Throws<UriFormatException>(() => raw!.IdnHost);

        var block = new TextBlock { TextWrapping = TextWrapping.Wrap };
        LinkText.SetCompactProseLinks(block, compact);
        LinkText.SetText(block, notice);
        Layout(block);

        Assert.Collection(block.Inlines.OfType<Hyperlink>(),
            link => Assert.Equal(new Uri(formUrl), link.NavigateUri),
            link => Assert.Equal(new Uri(chineseUrl), link.NavigateUri));
        Assert.Contains(block.Inlines.OfType<Run>(), run => run.Text.StartsWith(instructions, StringComparison.Ordinal));
        Assert.Collection(LinkDisplayFormatter.ExtractCompactLinks(notice),
            link => Assert.Equal(new Uri(formUrl), link.Uri),
            link => Assert.Equal(new Uri(chineseUrl), link.Uri));
        Assert.StartsWith($"报名地址「example.com」{instructions}", LinkDisplayFormatter.ReplaceRawUrlsWithCompactLabels(notice));
    });

    [Fact]
    public void Academic_drawer_rows_and_linked_materials_shorten_urls_without_losing_uri()
    {
        const string formUrl = "https://table.nju.edu.cn/dtable/forms/9876543210";
        var source = new AcademicSource("msg-1", "10001", "软件学院通知群", DateTimeOffset.Parse("2026-11-24T01:00:00Z"));
        var material = new AcademicLinkedScheduleMaterial(
            formUrl,
            $"报名表单 {formUrl}",
            IsImage: false);

        var linked = new AcademicDrawer.LinkedScheduleRow("报名截止依据", $"请填写 {formUrl}", material, source);
        Assert.Equal(formUrl, linked.Uri?.AbsoluteUri);
        Assert.Equal("报名表单", linked.ShortTitle);
        Assert.Equal("table.nju.edu.cn", linked.HostLabel);
        Assert.Equal("网页 · table.nju.edu.cn", linked.LinkSubtitle);
        Assert.Contains(formUrl, linked.LinkToolTip);
        Assert.DoesNotContain("https://", linked.ShortTitle);

        var evidence = new AcademicDrawer.AcademicDrawerEvidence(source, $"详见 {formUrl}");
        Assert.Equal("详见 「南大表单」", evidence.Quote);
        Assert.Equal($"详见 {formUrl}", evidence.RawQuote);
        var plainEvidence = new AcademicDrawer.AcademicDrawerEvidence(source, "无网址的纯文本依据");
        Assert.Equal("无网址的纯文本依据", plainEvidence.Quote);
    }

    private static void Layout(FrameworkElement element)
    {
        element.Measure(new Size(680, double.PositiveInfinity));
        element.Arrange(new Rect(0, 0, 680, element.DesiredSize.Height));
        element.UpdateLayout();
    }

    private static string LinkLabel(Hyperlink link) => string.Concat(link.Inlines.OfType<Run>().Select(run => run.Text));

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T matched) yield return matched;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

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
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "The WPF STA check timed out.");
        failure?.Throw();
    }
}
