using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AnswerPresentationBuilderTests
{
    [Fact]
    public void NativeCitationsBecomeStableShortNumbersInOrderOfAppearance()
    {
        var result = AnswerPresentationBuilder.Build("先 [message_id:two]，再 [message_id:one]，重复 [message_id:two]。",
            [Source("one", "第一条"), Source("two", "第二条")]);

        Assert.Equal(["two", "one"], result.Citations.Select(value => value.MessageId));
        Assert.Equal([1, 2, 1], result.Sections.SelectMany(value => value.Blocks)
            .SelectMany(value => value.Inlines).Where(value => value.CitationNumber is not null)
            .Select(value => value.CitationNumber!.Value));
        Assert.DoesNotContain("message_id", result.CopyText);
        Assert.DoesNotContain("two", result.CopyText);
        Assert.Equal("第二条", result.Citations[0].OriginalText);
    }

    [Fact]
    public void TopicHeadingsAndBulletsAreStructuredWithoutLeakingFormattingMarkers()
    {
        var result = AnswerPresentationBuilder.Build("概述🌸\n\n# 学习通知\n- **重要**：带上 `学生证`。[message_id:a]\n**校园生活**\n• 吃饭\n2. 相关提醒\n正文",
            [Source("a", "带学生证")]);

        Assert.Equal(4, result.Sections.Count);
        Assert.Null(result.Sections[0].Heading);
        Assert.Equal("学习通知", result.Sections[1].Heading);
        Assert.Equal("校园生活", result.Sections[2].Heading);
        Assert.Equal("2. 相关提醒", result.Sections[3].Heading);
        var block = Assert.Single(result.Sections[1].Blocks);
        Assert.True(block.IsBullet);
        Assert.Contains(block.Inlines, value => value.Text == "重要" && value.Bold);
        Assert.Contains(block.Inlines, value => value.Text == "学生证" && value.Code);
        Assert.Contains("概述🌸", result.CopyText);
        Assert.DoesNotContain("**", result.CopyText);
    }

    [Fact]
    public void SectionsReceiveOnlyTheirCitedSourcesAndLinks()
    {
        var a = Source("a", "课程安排 https://school.example.com/course", [new("课程.pdf", null, "file")]);
        var b = Source("b", "食堂 https://school.example.com/food");
        var result = AnswerPresentationBuilder.Build("# 学习\n见 [课表](https://school.example.com/course) [message_id:a]\n# 生活\n见 [食堂](https://school.example.com/food) [message_id:b]",
            [a, b, Source("not-cited", "https://school.example.com/secret")]);

        Assert.Equal("a", Assert.Single(result.Sections[0].Citations).MessageId);
        Assert.Equal("b", Assert.Single(result.Sections[1].Citations).MessageId);
        Assert.Equal(2, result.Sections[0].Resources.Count);
        Assert.Single(result.Sections[1].Resources);
        Assert.Contains(result.Sections[0].Resources, value => value.Title == "课程.pdf" && value.Url is null);
        Assert.DoesNotContain("secret", result.CopyText);
        Assert.Contains(result.Sections[0].Blocks.SelectMany(value => value.Inlines), value => value.Url == "https://school.example.com/course");
        Assert.All(result.Sections[0].Resources, value => Assert.Equal(1, value.CitationNumber));
        Assert.All(result.Sections[1].Resources, value => Assert.Equal(2, value.CitationNumber));
    }

    [Fact]
    public void LinkCanBeAuthorizedByCitationLaterInSameSectionButNotDifferentSection()
    {
        var result = AnswerPresentationBuilder.Build("# A\n[资料](https://school.example.com/a)\n后面引用 [message_id:a]\n# B\n[伪借引用](https://school.example.com/a)",
            [Source("a", "https://school.example.com/a")]);
        Assert.Contains(result.Sections[0].Blocks.SelectMany(value => value.Inlines), value => value.Url is not null);
        Assert.All(result.Sections[1].Blocks.SelectMany(value => value.Inlines), value => Assert.Null(value.Url));
        Assert.Empty(result.Sections[1].Resources);
    }

    [Fact]
    public void InventedUnknownAndMalformedCitationsNeverExposeTheirNativeIds()
    {
        var result = AnswerPresentationBuilder.Build("内容 [message_id:unknown-secret]，后续 [message_id:broken-secret 后文仍保留\n[message_id:" + new string('x', 20_000) + "]", []);
        Assert.Empty(result.Citations);
        Assert.Contains("未核实引用", result.CopyText);
        Assert.Contains("后文仍保留", result.CopyText);
        Assert.DoesNotContain("unknown-secret", result.CopyText);
        Assert.DoesNotContain("broken-secret", result.CopyText);
        Assert.DoesNotContain(new string('x', 20), result.CopyText);
    }

    [Fact]
    public void ForgedMarkdownAndRawHtmlStayLiteralAndCannotProvideLinkAuthority()
    {
        var result = AnswerPresentationBuilder.Build("# 通知\n<script>alert(1)</script> **正文**\n[恶意](javascript:alert(1)) [编造](https://evil.example.com/) https://evil.example.com/ [message_id:a]",
            [Source("a", "真正原文没有链接")]);
        Assert.Contains("<script>alert(1)</script>", result.CopyText);
        Assert.Contains("正文", result.CopyText);
        Assert.All(result.Sections.SelectMany(value => value.Blocks).SelectMany(value => value.Inlines), value => Assert.Null(value.Url));
        Assert.Empty(result.Sections[0].Resources);
    }

    [Fact]
    public void SourceUrlMustMatchExactlyNotJustShareHostnameOrNormalizedForm()
    {
        var result = AnswerPresentationBuilder.Build("[正常](https://school.example.com/a) [篡改](https://school.example.com/b) [大小写改写](https://SCHOOL.example.com/a) [message_id:a]",
            [Source("a", "https://school.example.com/a")]);
        Assert.Single(result.Sections[0].Blocks.SelectMany(value => value.Inlines), value => value.Url is not null);
    }

    [Fact]
    public void SharedUrlInMetadataAndVisibleTextShowsOneHumanReadableResourceCard()
    {
        var result = AnswerPresentationBuilder.Build("## 学习\n课程资料。[message_id:a]",
            [Source("a", "课程主页 https://school.example.com/course",
                [new("课程主页", "https://school.example.com/course", "网页")])]);
        var resource = Assert.Single(result.Sections[0].Resources);
        Assert.Equal("课程主页", resource.Title);
        Assert.Equal("https://school.example.com/course", resource.Url);
    }

    [Fact]
    public void MetadataResourcesRequireNoModelInventedDownloadAndInvalidFilesRemainUnavailable()
    {
        var result = AnswerPresentationBuilder.Build("# 资料\n文件见原文。[message_id:a]",
            [Source("a", "上传附件", [new("课程资料.pdf", null, "file"), new("外部文档", "https://docs.example.com/a", "web"), new("本机文件", "file:///D:/private.txt", "file")])]);
        Assert.Equal(3, result.Sections[0].Resources.Count);
        Assert.Equal(2, result.Sections[0].Resources.Count(value => value.Url is null));
        Assert.Contains("课程资料.pdf：暂无可用链接", result.CopyText);
        Assert.DoesNotContain("file:///", result.CopyText);
        Assert.Contains(result.Sections[0].Resources, value => value.Url == "https://docs.example.com/a");
    }

    [Fact]
    public void CitationLabelsUseBeijingTimeAndMetadataNotUnsafeSourceLabel()
    {
        var source = new AiEvidence("native-secret", "完整原文", "native-secret 不该显示",
            new AiSourceMetadata("南哪群", "小南", DateTimeOffset.Parse("2026-10-19T02:05:00Z"), []));
        var result = AnswerPresentationBuilder.Build("[message_id:native-secret]", [source]);
        var citation = Assert.Single(result.Citations);
        Assert.Equal("南哪群 · 小南 · 2026-10-19 10:05（北京时间）", citation.Label);
        Assert.DoesNotContain("native-secret", citation.Label);
        Assert.Equal("已核实原文", Assert.Single(AnswerPresentationBuilder.Build("[message_id:a]", [new AiEvidence("a", "原文", "id=a")]).Citations).Label);
    }

    [Fact]
    public void RepeatedSourceUrlsAndMetadataDoNotDuplicateResourceCards()
    {
        var result = AnswerPresentationBuilder.Build("[message_id:a] [message_id:b]",
            [Source("a", "https://school.example.com/a https://school.example.com/a", [new("课程网站", "https://school.example.com/a", "web")]),
             Source("b", "https://school.example.com/a")]);
        Assert.Single(result.Sections[0].Resources);
    }

    [Fact]
    public void ResourceListsAreBoundedButSubstantiveLongAnswerIsNotTruncated()
    {
        var text = new string('课', 100_000) + "🌸结尾仍完整";
        var files = Enumerable.Range(0, 100).Select(index => new AiSourceResource($"资料{index}.pdf", null, "file")).ToArray();
        var result = AnswerPresentationBuilder.Build(text + " [message_id:a]", [Source("a", "源", files)]);
        Assert.Equal(50, result.Sections[0].Resources.Count);
        Assert.Contains(text, result.CopyText);
        Assert.Contains("部分入口未展开", result.Sections[0].ResourceNotice);
        Assert.Contains(result.Sections[0].ResourceNotice, result.CopyText);
    }

    [Fact]
    public void EmptyAndMalformedMarkdownRemainSafeAndReadable()
    {
        Assert.Empty(AnswerPresentationBuilder.Build(string.Empty).Sections);
        var result = AnswerPresentationBuilder.Build("未闭合 **粗体 `代码 [链接](不完整\n🌸中文保留");
        Assert.Contains("未闭合 **粗体 `代码 [链接](不完整", result.CopyText);
        Assert.Contains("🌸中文保留", result.CopyText);
    }

    [Fact]
    public void CitationInHeadingIsNumberedAndResourcesBelongToThatSection()
    {
        var result = AnswerPresentationBuilder.Build("## 标题 [message_id:a]\n正文", [Source("a", "https://school.example.com")]);
        Assert.Equal("标题 [1]", result.Sections[0].Heading);
        Assert.Single(result.Sections[0].Citations);
        Assert.Single(result.Sections[0].Resources);
    }

    [Fact]
    public void CopyTextIncludesReadableCitationMappingWithoutNativeIds()
    {
        var result = AnswerPresentationBuilder.Build("通知 [message_id:native-secret]", [Source("native-secret", "原文")]);
        Assert.Contains("[1] 合成群 · 同学 · 2026-10-19 08:00（北京时间）", result.CopyText);
        Assert.DoesNotContain("native-secret", result.CopyText);
    }

    [Fact]
    public void ResourceDocumentLimitIsDisclosedInLaterSectionsWithoutLosingAnswer()
    {
        var sources = Enumerable.Range(0, 12).Select(section => Source($"source-{section}", "原文",
            Enumerable.Range(0, 50).Select(index => new AiSourceResource($"资料{section}-{index}.pdf", null, "file")).ToArray())).ToArray();
        var answer = string.Join("\n", Enumerable.Range(0, 12).Select(index => $"# 章节{index}\n正文完整{index} [message_id:source-{index}]"));
        var result = AnswerPresentationBuilder.Build(answer, sources);
        Assert.Equal(512, result.Sections.Sum(section => section.Resources.Count));
        Assert.Contains("部分入口未展开", result.Sections[^1].ResourceNotice);
        Assert.Contains("正文完整11", result.CopyText);
    }

    private static AiEvidence Source(string id, string text, IReadOnlyList<AiSourceResource>? resources = null) =>
        new(id, text, null, new AiSourceMetadata("合成群", "同学", DateTimeOffset.Parse("2026-10-19T00:00:00Z"), resources ?? []));
}

public sealed class AnswerLinkPolicyTests
{
    [Theory]
    [InlineData("https://school.example.com/course")]
    [InlineData("http://school.example.com:80/course")]
    [InlineData("https://docs.qq.com/doc/abc?x=1#chapter")]
    [InlineData("https://www.nju.edu.cn/")]
    public void AllowsPublicHttpAndHttpsWithoutFetching(string value)
    {
        Assert.True(AnswerLinkPolicy.TryGetWebUri(value, out var uri));
        Assert.NotNull(uri);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///D:/private.txt")]
    [InlineData("ftp://school.example.com/a")]
    [InlineData("https://user:password@school.example.com/")]
    [InlineData("https://localhost/")]
    [InlineData("https://local.test/")]
    [InlineData("https://host.local/")]
    [InlineData("http://127.0.0.1/")]
    [InlineData("http://10.1.2.3/")]
    [InlineData("http://192.168.0.1/")]
    [InlineData("http://[::1]/")]
    [InlineData("https://8.8.8.8/")]
    [InlineData("http://2130706433/")]
    [InlineData("https://school.example.com:8317/")]
    [InlineData("https://school.example.com\\evil")]
    [InlineData("https://school.example.com/%5cfoo")]
    [InlineData("https://school.example.com/%0afoo")]
    [InlineData("https://school.example.com/\nfoo")]
    [InlineData("https://school.example.com/a b")]
    public void RejectsUnsafeAndLocalNavigationTargets(string? value)
    {
        Assert.False(AnswerLinkPolicy.TryGetWebUri(value, out var uri));
        Assert.Null(uri);
    }
}
