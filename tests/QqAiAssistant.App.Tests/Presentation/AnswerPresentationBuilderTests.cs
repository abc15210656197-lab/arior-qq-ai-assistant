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
    public void SourceBackedBareUrlsStayClickableWhenChineseTextImmediatelyFollows()
    {
        const string article = "https://example.com/blog/posts/long-article-name/";
        const string resource = "https://school.example.com/module?name=AI&level=2#start";
        var source = Source("a", $"原文链接{article}。另见{resource}，这是配套资料。");
        var result = AnswerPresentationBuilder.Build(
            $"文章{article}。还有资源{resource}，后文继续。[message_id:a]", [source]);
        var inlines = Assert.Single(result.Sections).Blocks.SelectMany(block => block.Inlines).ToArray();

        Assert.Equal(new[] { article, resource }, inlines.Select(inline => inline.Url).OfType<string>());
        var body = string.Concat(inlines.Select(inline => inline.Text));
        Assert.DoesNotContain("https://", body);
        Assert.Contains("。还有资源", body);
        Assert.Contains("，后文继续。", body);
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
        Assert.Contains("课程资料.pdf：QQ 附件", result.CopyText);
        Assert.DoesNotContain("file:///", result.CopyText);
        Assert.Contains(result.Sections[0].Resources, value => value.Url == "https://docs.example.com/a");
    }

    [Fact]
    public void QqAttachmentsKeepExactArchiveIdentityAndNeverBecomeBrowserLinks()
    {
        const string fileUrl = "https://tjc-download.ftn.qq.com/opaque-file?token=private-download-ticket";
        const string imageUrl = "https://images.example.com/opaque-image";
        const string schoolUrl = "https://campus.example.com/notice";
        var result = AnswerPresentationBuilder.Build(
            $"[文件]({fileUrl}) [图片]({imageUrl}) [校方通知]({schoolUrl}) [message_id:a] [message_id:b]",
            [Source("a", $"附件 {fileUrl} {imageUrl}", [new("讲义.pdf", fileUrl, "群文件", 2), new("[图片]", imageUrl, "图片", 3)]),
             Source("b", schoolUrl, [new("讲义.pdf", null, "群文件", 1)])]);

        var section = Assert.Single(result.Sections);
        Assert.Equal([new("a", 2, "讲义.pdf", false), new("a", 3, "[图片]", true), new("b", 1, "讲义.pdf", false)],
            section.Resources.Where(resource => resource.Attachment is not null).Select(resource => resource.Attachment!));
        Assert.All(section.Resources.Where(resource => resource.Attachment is not null), resource => Assert.Null(resource.Url));
        Assert.Equal(schoolUrl, Assert.Single(section.Blocks.SelectMany(block => block.Inlines),
            inline => inline.Url is not null).Url);
        Assert.DoesNotContain("private-download-ticket", result.CopyText);
    }

    [Fact]
    public void LocalDocumentPagesShareOneOriginalLinkButSameNamedDocumentsStayDistinct()
    {
        var id = new string('a', 64);
        var otherId = new string('b', 64);
        var page1 = new AiEvidence($"attachment_{id}_1", "第一页正文", "用户附件 · 讲义.pdf · 第1页")
        {
            LocalAttachment = new(id, "讲义.pdf", false)
        };
        var page2 = page1 with { MessageId = $"attachment_{id}_2", Text = "第二页正文", SourceLabel = "用户附件 · 讲义.pdf · 第2页" };
        var other = page1 with { MessageId = $"attachment_{otherId}_1", LocalAttachment = new(otherId, "讲义.pdf", false) };
        var result = AnswerPresentationBuilder.Build($"[message_id:{page1.MessageId}] [message_id:{page2.MessageId}] [message_id:{other.MessageId}]",
            [page1, page2, other]);
        var resources = Assert.Single(result.Sections).Resources;
        Assert.Equal(2, resources.Count);
        Assert.Equal([id, otherId], resources.Select(resource => resource.Attachment!.DocumentId));
        Assert.All(resources, resource => Assert.Null(resource.Url));
        Assert.Equal(3, result.Citations.Count);
        Assert.All(result.Citations, citation => Assert.True(citation.IsLocalAttachment));
    }

    [Fact]
    public void CitationLabelsUseBeijingTimeAndMetadataNotUnsafeSourceLabel()
    {
        var source = new AiEvidence("native-secret", "完整原文", "native-secret 不该显示",
            new AiSourceMetadata("南哪群", "小南", DateTimeOffset.Parse("2026-10-19T02:05:00Z"), []));
        var result = AnswerPresentationBuilder.Build("[message_id:native-secret]", [source]);
        var citation = Assert.Single(result.Citations);
        Assert.Equal("南哪群 · 小南 · 2026-10-19 10:05", citation.Label);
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
        Assert.Contains("[1] 合成群 · 同学 · 2026-10-19 08:00", result.CopyText);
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

    [Fact]
    public void PipeTableBecomesAGridWithHeaderCitationsAndBoldCellsInsteadOfRawPipes()
    {
        var result = AnswerPresentationBuilder.Build(
            "## 期中考试\n| 课程 | 考试安排 | 备注 |\n|---|:---:|---|\n| **C语言** | 暂定11月22号 [message_id:a] | — |\n| 线性代数 | 同一天下午 | 含`a|b`与\\|号 |",
            [Source("a", "C语言期中暂定11月22号")]);

        var table = Assert.Single(Assert.Single(result.Sections).Blocks);
        Assert.True(table.TableHasHeader);
        var rows = table.TableRows!;
        Assert.Equal(3, rows.Count);
        Assert.All(rows, row => Assert.Equal(3, row.Count));
        Assert.Equal("考试安排", string.Concat(rows[0][1].Select(inline => inline.Text)));
        Assert.Contains(rows[1][0], inline => inline.Text == "C语言" && inline.Bold);
        Assert.Contains(rows[1][1], inline => inline.CitationNumber == 1);
        // A pipe inside code or escaped stays in its cell.
        Assert.Equal("含a|b与|号", string.Concat(rows[2][2].Select(inline => inline.Text)));
        Assert.DoesNotContain(rows.SelectMany(row => row).SelectMany(cell => cell), inline => inline.Text.Contains("---"));
        Assert.Contains("C语言 | 暂定11月22号 [1] | —", result.CopyText);
        Assert.DoesNotContain("message_id", result.CopyText);
    }

    [Fact]
    public void BlankLineSeparatesTablesAndAHeaderlessContinuationKeepsItsRows()
    {
        var result = AnswerPresentationBuilder.Build(
            "| A | B |\n|---|---|\n| 1 | 2 |\n\n| 甲 | 乙 | 丙 |\n| 3 | 4 | 5 |\n正文",
            []);

        var blocks = Assert.Single(result.Sections).Blocks;
        Assert.Equal(3, blocks.Count);
        Assert.True(blocks[0].TableHasHeader);
        Assert.Equal(2, blocks[0].TableRows!.Count);
        Assert.False(blocks[1].TableHasHeader);
        Assert.Equal(2, blocks[1].TableRows!.Count);
        Assert.Equal(3, blocks[1].TableRows![0].Count);
        Assert.Null(blocks[2].TableRows);
    }

    [Theory]
    [InlineData("| 只是一个竖线开头的句子")]
    [InlineData("|x - 1| < 2 的解集是 (-1, 3)\n|A ∩ B| = 3")]
    [InlineData("if (a > 0\n    || b > 0)")]
    [InlineData("| 甲 | 乙 |\n| 丙 |")]
    public void PipeLinesThatAreNotTablesStayVerbatim(string answer)
    {
        // Absolute values, a C "||" line or ragged rows must keep every character, pipes included.
        var blocks = Assert.Single(AnswerPresentationBuilder.Build(answer, []).Sections).Blocks;
        Assert.All(blocks, block => Assert.Null(block.TableRows));
        Assert.Equal(answer.Split('\n').Where(line => line.Length > 0),
            blocks.Select(block => string.Concat(block.Inlines.Select(inline => inline.Text))));
    }

    [Fact]
    public void DashDataRowsAndUnbalancedBackticksDoNotBreakATable()
    {
        var result = AnswerPresentationBuilder.Build(
            "| 作业 | 截止 |\n|---|---|\n| 作业1 | 周五 |\n| - | - |\n| ` | 反引号 |", []);
        var table = Assert.Single(Assert.Single(result.Sections).Blocks);
        var rows = table.TableRows!;
        // A "-" cell means "none" and stays a data row, not a second header; a lone backtick is literal.
        Assert.Equal(4, rows.Count);
        Assert.Equal("-", string.Concat(rows[2][0].Select(inline => inline.Text)));
        Assert.Equal("`", string.Concat(rows[3][0].Select(inline => inline.Text)));
        Assert.Equal("反引号", string.Concat(rows[3][1].Select(inline => inline.Text)));
    }

    [Fact]
    public void TableCellsGainNoLinkAuthorityAndNeverShowInternalIds()
    {
        var result = AnswerPresentationBuilder.Build(
            "| 资料 | 说明 |\n|---|---|\n| https://evil.example/x | [点这里](https://evil.example/y) |\n| [message_id:unknown] | file:///D:/a |\n| 课程页 https://example.com/course | 已核实 [message_id:a] |",
            [Source("a", "课程资料 https://example.com/course")]);
        var cells = Assert.Single(Assert.Single(result.Sections).Blocks).TableRows!.SelectMany(row => row).SelectMany(cell => cell).ToArray();
        // Only the verified source's URL may be a link; model-authored URLs stay text.
        Assert.Equal(["https://example.com/course"], cells.Where(inline => inline.Url is not null).Select(inline => inline.Url!));
        Assert.Contains(cells, inline => inline.Text == "未核实引用");
        Assert.Contains(cells, inline => inline.CitationNumber == 1);
        Assert.DoesNotContain(cells, inline => inline.Text.Contains("message_id", StringComparison.Ordinal));
        Assert.DoesNotContain("message_id", result.CopyText);
    }

    [Fact]
    public void TableCellsBeyondTheColumnCapAreKeptInTheLastColumn()
    {
        var row = "| " + string.Join(" | ", Enumerable.Range(1, 15)) + " |";
        var delimiter = "|" + string.Concat(Enumerable.Repeat("---|", 15));
        var table = Assert.Single(Assert.Single(AnswerPresentationBuilder.Build(row + "\n" + delimiter + "\n" + row, []).Sections).Blocks);
        Assert.Equal(2, table.TableRows!.Count);
        var cells = table.TableRows![1];
        Assert.Equal(12, cells.Count);
        Assert.Equal("12 | 13 | 14 | 15", string.Concat(cells[^1].Select(inline => inline.Text)));
    }

    [Fact]
    public void LeftoverTransportIdsInASavedAnswerAreHiddenAndDisclosed()
    {
        // An answer saved before prefix-less ids were restored showed "[qaafacab05e76_217]" as noise.
        var result = AnswerPresentationBuilder.Build(
            "- 考试开始于10:30[qaafacab05e76_217]，约12:30结束[qaafacab05e76_292][qaafacab05e76_293]\n- 已核实[message_id:a]",
            [Source("a", "已核实的原文")]);

        var text = string.Concat(result.Sections.SelectMany(section => section.Blocks).SelectMany(block => block.Inlines)
            .Select(inline => inline.Text));
        Assert.DoesNotMatch(@"[qd][0-9a-f]{12}_[0-9]+", text);
        Assert.DoesNotMatch(@"[qd][0-9a-f]{12}_[0-9]+", result.CopyText);
        Assert.Contains("[1]", text, StringComparison.Ordinal);
        Assert.Contains("3 处内部引用编号未能还原", result.Notice, StringComparison.Ordinal);
        Assert.Empty(AnswerPresentationBuilder.Build("普通回答[message_id:a]", [Source("a", "原文")]).Notice);
    }

    [Fact]
    public void AliasShapedTextFromACitedSourceStaysAndAnyOtherIsHiddenAndDisclosed()
    {
        // The cited message itself contains the alias-shaped text: it is that message's wording.
        var kept = AnswerPresentationBuilder.Build("附件 qaafacab05e76_2.pdf 已上传[message_id:a]",
            [Source("a", "附件 qaafacab05e76_2.pdf 已上传")]);
        Assert.Contains("qaafacab05e76_2.pdf", kept.CopyText, StringComparison.Ordinal);
        Assert.Empty(kept.Notice);

        // Bare, bracketed and comma-joined leftovers in a saved answer are all hidden and counted.
        var hidden = AnswerPresentationBuilder.Build(
            "见 qaafacab05e76_217 与（qaafacab05e76_218，qaafacab05e76_219）。已核实[message_id:a]", [Source("a", "已核实的原文")]);
        Assert.DoesNotMatch(@"[qd][0-9a-f]{12}_[0-9]+", hidden.CopyText);
        Assert.DoesNotContain("（，）", hidden.CopyText, StringComparison.Ordinal);
        Assert.Contains("3 处内部引用编号未能还原", hidden.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public void AStreamingDraftHidesEveryAliasShapeBecauseItIsNotRestoredYet()
    {
        var draft = AnswerPresentationBuilder.BuildStreaming("地点A101（qaafacab05e76_12，qaafacab05e76_15），见 qaafacab05e76_16 。");

        var text = string.Concat(draft.Sections.SelectMany(section => section.Blocks).SelectMany(block => block.Inlines)
            .Select(inline => inline.Text));
        Assert.DoesNotMatch(@"[qd][0-9a-f]{12}_[0-9]+", text);
        Assert.Contains("地点A101，见", text, StringComparison.Ordinal);
        Assert.Empty(draft.Notice);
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
