using System.Collections.ObjectModel;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Xml.Linq;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicCardDesignTests
{
    private static readonly XNamespace Ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Theory]
    [InlineData(68)]
    [InlineData(108)]
    [InlineData(236)]
    [InlineData(320)]
    [InlineData(620)]
    public void ChordOffsetHaloKeepsConstantHorizontalSpanAndConstrainedVerticalBoundaryLightness(double height)
    {
        const double d = AcademicCardHaloSurface.DefaultHorizontalSpan;
        const double l = AcademicCardHaloSurface.DefaultVerticalBound;

        var (cx, cy, r0, rEnd) = AcademicCardHaloSurface.ComputeHaloGeometry(height, d, l);

        Assert.Equal(height * 0.5, cy, precision: 8);
        Assert.Equal(d, rEnd - r0, precision: 8);
        Assert.True(cx <= 0);
        Assert.Equal(-cx, r0, precision: 8);

        var halfH = height * 0.5;
        var distToTopLeft = Math.Sqrt(cx * cx + halfH * halfH);
        if (halfH <= l)
        {
            Assert.Equal(0.0, cx, precision: 8);
            Assert.Equal(halfH, distToTopLeft - r0, precision: 8);
        }
        else
        {
            Assert.True(cx < 0);
            Assert.Equal(l, distToTopLeft - r0, precision: 8);
        }
    }

    [Theory]
    [InlineData(68, false)]
    [InlineData(112, false)]
    [InlineData(210, false)]
    [InlineData(320, true)]
    [InlineData(620, true)]
    public void SingleStrokeSCurveMaintainsHorizontalTangentsAndSafeLeftClearance(double height, bool isGroup)
    {
        var leftWidth = isGroup ? 120.0 : 116.0;
        var baseSpan = isGroup ? 64.0 : 60.0;
        var minLeft = isGroup ? 102.0 : 98.0;

        var (p0, p1, p2, p3) = AcademicCardLightBackdrop.ComputeSCurve(height, leftWidth, baseSpan, isGroup);

        Assert.Equal(height, p0.Y, precision: 6);
        Assert.Equal(height, p1.Y, precision: 6); // Bottom tangent strictly horizontal
        Assert.Equal(0.5, p2.Y, precision: 6);    // Top tangent strictly horizontal
        Assert.Equal(0.5, p3.Y, precision: 6);
        Assert.True(p0.X >= minLeft - 1e-6);
        Assert.Equal(leftWidth + baseSpan, p3.X, precision: 6);
        Assert.True(p1.X > p0.X && p2.X < p3.X);
    }

    [Fact]
    public void LightBackdropReturnsZeroDesiredSizeAndDividerSpansFullHeight() => InSta(() =>
    {
        var backdrop = new AcademicCardLightBackdrop { Tone = AcademicCardTone.Official };
        backdrop.Measure(new Size(860, 500));
        Assert.Equal(new Size(0, 0), backdrop.DesiredSize);

        var divider = new AcademicSlantedDivider { Width = 16, TopInset = 4, BottomInset = 4 };
        var (top, bottom) = divider.ComputeEndpoints(16, 180);
        Assert.Equal(4, top.Y, precision: 6);
        Assert.Equal(176, bottom.Y, precision: 6);
        Assert.True(top.X > bottom.X);

        var fading = new AcademicSlantedDivider { Width = 17, TopInset = 0, BottomInset = 0,
            TopXRatio = 0.66, BottomXRatio = 0.34, FadeEnds = true };
        var shortLine = fading.ComputeEndpoints(17, 66);
        var tallLine = fading.ComputeEndpoints(17, 180);
        Assert.Equal(shortLine.Top.X, tallLine.Top.X, precision: 6);
        Assert.Equal(shortLine.Bottom.X, tallLine.Bottom.X, precision: 6);
        Assert.Equal(0, tallLine.Top.Y, precision: 6);
        Assert.Equal(180, tallLine.Bottom.Y, precision: 6);

        fading.Measure(new Size(17, 180));
        fading.Arrange(new Rect(0, 0, 17, 180));
        fading.UpdateLayout();
        var line = Assert.IsType<GeometryDrawing>(Assert.Single(VisualTreeHelper.GetDrawing(fading)!.Children));
        var gradient = Assert.IsType<LinearGradientBrush>(line.Pen.Brush);
        Assert.Equal(new byte[] { 0, 255, 255, 0 }, gradient.GradientStops.Select(stop => stop.Color.A));
        Assert.Single(gradient.GradientStops.Select(stop => (stop.Color.R, stop.Color.G, stop.Color.B)).Distinct());
    });

    [Fact]
    public void AttachmentStripKeepsSingleRowPagersAndEdgeFadesSynchronized() => InSta(() =>
    {
        var attachments = new ObservableCollection<AcademicCardAttachment>(
            Enumerable.Range(1, 5).Select(i => new AcademicCardAttachment(
                AcademicCardAttachmentKind.Pdf,
                $"讲义附件_{i:00}.pdf",
                $"PDF · {i}.2 MB")));

        var strip = new AcademicAttachmentStrip { Width = 360, ItemsSource = attachments };
        strip.Measure(new Size(360, 46));
        strip.Arrange(new Rect(0, 0, 360, 46));
        strip.UpdateLayout();

        Assert.True(strip.HasOverflowForTest);
        Assert.False(strip.CanScrollLeftForTest);
        Assert.True(strip.CanScrollRightForTest);
        Assert.Equal(0.0, strip.LeftFadeOpacityForTest, precision: 6);
        Assert.Equal(1.0, strip.RightFadeOpacityForTest, precision: 6);

        strip.PageNextForTest();
        Assert.True(strip.ScrollOffsetForTest > 0);
        Assert.True(strip.CanScrollLeftForTest);
        Assert.Equal(1.0, strip.LeftFadeOpacityForTest, precision: 6);

        for (var step = 0; step < 8 && strip.CanScrollRightForTest; step++)
            strip.PageNextForTest();
        Assert.False(strip.CanScrollRightForTest);
        Assert.Equal(0.0, strip.RightFadeOpacityForTest, precision: 6);
        Assert.Equal(1.0, strip.LeftFadeOpacityForTest, precision: 6);

        // Recycling to a single-item collection resets scroll and hides pagers/fades.
        strip.ItemsSource = new ObservableCollection<AcademicCardAttachment> { attachments[0] };
        strip.Measure(new Size(360, 46));
        strip.Arrange(new Rect(0, 0, 360, 46));
        strip.UpdateLayout();
        Assert.False(strip.HasOverflowForTest);
        Assert.Equal(0.0, strip.ScrollOffsetForTest, precision: 6);
        Assert.Equal(0.0, strip.LeftFadeOpacityForTest, precision: 6);
        Assert.Equal(0.0, strip.RightFadeOpacityForTest, precision: 6);
    });

    [Fact]
    public void ActivityEvidenceKeepsSeparateFieldsWithOneActionPerMaterialAndOriginal()
    {
        var source = new AcademicSource("notice", "group", "工作坊群", DateTimeOffset.UnixEpoch);
        var article = new AcademicLinkedScheduleMaterial("https://mp.weixin.qq.com/s/fixture-material", "工作坊通知", false);
        AcademicScheduleEvidence Cite(string quote) => new(source, quote) { LinkedMaterial = article };
        var day = new DateOnly(2026, 11, 28);
        var session = new AcademicRegistrationSession(day, new TimeOnly(11, 0), new TimeOnly(12, 0),
            "新教202", null, Cite("第一场 11:00–12:00")) { LocationEvidence = Cite("第一场在新教202"), Title = "第一场" };
        var next = session with
        {
            Time = new TimeOnly(14, 0), EndTime = new TimeOnly(15, 0), Location = "新教203",
            Evidence = Cite("第二场 14:00–15:00"), LocationEvidence = Cite("第二场在新教203"), Title = "第二场"
        };
        var value = new AcademicCandidate("工作坊报名", AcademicItemKind.Task, "活动群发布报名通知",
            Details: "先完成课前任务", ScheduleEvidence: Cite("11月26日17点截止"))
        { Registration = new("工作坊") { Sessions = [session, next] } };
        var item = new AcademicItem("item", value, AcademicItemStatus.Active, [source, source]);
        var row = new AcademicDrawer.AcademicDrawerRow(item, null);

        Assert.Contains("先完成课前任务", row.Title);
        Assert.Null(row.OrganizedEvidenceDetails);
        var fields = row.DistinctFieldEvidence.Select(evidence => evidence.Quote).ToArray();
        Assert.Equal(new[] { "11月26日17点截止", "第一场 11:00–12:00", "第二场 14:00–15:00", "第一场在新教202", "第二场在新教203" }, fields);
        Assert.Single(row.CardAttachments.Items, attachment => attachment.WebUri?.AbsoluteUri == article.Url);
        Assert.Empty(row.DistinctEvidenceMaterials);
        Assert.Equal(source, Assert.Single(row.DistinctEvidenceOriginals).Source);

        var compactRow = new AcademicDrawer.AcademicDrawerRow(item with
        {
            Value = value with { Course = "材料力学", Audience = "本科新生" }
        }, null);
        Assert.Empty(compactRow.CardContextPills);
    }

    [Fact]
    public void CardViewModelDistinguishesOfficialAndCommunityTonesAndSeparatesEventFromMessageTime()
    {
        var sentUtc = DateTimeOffset.Parse("2026-11-09T05:42:00Z"); // 13:42 Beijing
        var official = new AcademicSource("m1", "g-off", "微积分1通知群", sentUtc, IsCommunity: false);
        var community = new AcademicSource("m2", "g-com", "同学水群", sentUtc.AddHours(1), IsCommunity: true);

        var officialUndated = new AcademicDrawer.AcademicDrawerRow(
            new AcademicItem("off-1", new("预习 Session 2.3", AcademicItemKind.Task, "请看 https://table.nju.edu.cn/forms/abc"),
                AcademicItemStatus.Review, [official]), null);
        Assert.Equal(AcademicCardTone.Official, officialUndated.CardTone);
        Assert.False(officialUndated.IsDarkCardHeader);
        Assert.Equal("未设截止", officialUndated.CardEventDateLabel);
        Assert.Equal("11-09 13:42", officialUndated.CardMessageTimeLabel);
        Assert.Single(officialUndated.CardAttachments.Items);
        Assert.Equal(AcademicCardAttachmentKind.Link, officialUndated.CardAttachments.Items[0].Kind);

        var communityOnly = new AcademicDrawer.AcademicDrawerRow(
            new AcademicItem("com-1", new("听说教202空调坏了", AcademicItemKind.Notice, "刚回来"),
                AcademicItemStatus.Review, [community]), null);
        Assert.Equal(AcademicCardTone.Community, communityOnly.CardTone);
        Assert.False(communityOnly.IsDarkCardHeader);
        Assert.Empty(communityOnly.CardAttachments.Items);
        Assert.Contains(communityOnly.CardContextPills, pill => pill.IsWarn && pill.Text.Contains("未获官方确认"));

        var dualSource = new AcademicDrawer.AcademicDrawerRow(
            new AcademicItem("dual-1", new("C语言上机改期", AcademicItemKind.Event, "改至周四", Date: new(2026, 11, 26), Time: new(18, 30)),
                AcademicItemStatus.Review, [community, official]), null);
        Assert.Equal(AcademicCardTone.Official, dualSource.CardTone);
        Assert.False(dualSource.IsDarkCardHeader);

        var archived = new AcademicDrawer.AcademicDrawerRow(
            new AcademicItem("read-1", new("已完成问卷", AcademicItemKind.Task, "原文"),
                AcademicItemStatus.Active, [official], IsCompleted: true)
            { Disposition = AcademicItemDisposition.Read }, null);
        Assert.Equal(AcademicCardTone.Archive, archived.CardTone);
        Assert.False(archived.IsDarkCardHeader);

        var manual = new AcademicDrawer.AcademicDrawerRow(
            new AcademicItem("man-1", new("手动事项", AcademicItemKind.Task, ""),
                AcademicItemStatus.Active, [], IsManual: true), null);
        Assert.Equal(AcademicCardTone.Official, manual.CardTone);
        Assert.Equal("手动添加", manual.CardMessageTimeLabel);

        // Merging local QQ archive PDF + image metadata appends without duplicates.
        officialUndated.CardAttachments.MergeArchiveMedia([
            new AcademicEvidenceMediaItem(official, 1, AcademicMediaKind.File, "讲义第3章.pdf", 1_536_000),
            new AcademicEvidenceMediaItem(official, 2, AcademicMediaKind.Image, null, null)
        ]);
        Assert.Equal(3, officialUndated.CardAttachments.Items.Count);
        Assert.Equal(AcademicCardAttachmentKind.Pdf, officialUndated.CardAttachments.Items[1].Kind);
        Assert.Equal(AcademicCardAttachmentKind.Image, officialUndated.CardAttachments.Items[2].Kind);
        Assert.Equal(2, Assert.Single(officialUndated.CardAttachments.ArchivedImages).ImagePosition);
    }

    [Fact]
    public void ItemListTemplatesOmitCheckboxesAndPurpleAndUseUnifiedSingleStrokeGroupAndCenteredClarification()
    {
        var layout = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AcademicDrawer.layout.xaml"));
        var list = Assert.Single(layout.Descendants(Ui + "ListBox"), e => (string?)e.Attribute(Xaml + "Name") == "ItemList");
        var resources = Assert.Single(list.Elements(Ui + "ListBox.Resources"));

        // No completion checkboxes inside ItemList card templates.
        Assert.DoesNotContain(resources.Descendants(Ui + "Button"),
            b => (string?)b.Attribute("Click") == "CompleteItem_OnClick" || (string?)b.Attribute("Style") == "{StaticResource ChecklistCompletion}");

        // No purple hues inside ItemList card templates, and AcademicDrawer right surface uses zero AccentBrush purple text.
        var xmlText = resources.ToString();
        foreach (var forbidden in new[] { "#610C58", "#6A005E", "#542B6E", "#E9E2F5", "#F0DFEE", "#EAD8E7", "#8E24AA" })
            Assert.DoesNotContain(forbidden, xmlText, StringComparison.OrdinalIgnoreCase);

        var academicAction = Assert.Single(layout.Descendants(Ui + "Style"),
            e => (string?)e.Attribute(Xaml + "Key") == "AcademicAction");
        Assert.Contains(academicAction.Elements(Ui + "Setter"),
            s => (string?)s.Attribute("Property") == "Foreground" &&
                 (string?)s.Attribute("Value") == "{StaticResource AcademicGoldInk}");
        var checkBoxStyle = Assert.Single(layout.Descendants(Ui + "Style"),
            e => (string?)e.Attribute("TargetType") == "CheckBox" && e.Attribute(Xaml + "Key") is null);
        Assert.Contains(checkBoxStyle.Elements(Ui + "Setter"),
            s => (string?)s.Attribute("Property") == "Foreground" &&
                 (string?)s.Attribute("Value") == "{StaticResource InkBrush}");
        foreach (var primaryName in new[] { "SaveProfileButton", "SaveItemButton" })
        {
            var button = Assert.Single(layout.Descendants(Ui + "Button"), e => (string?)e.Attribute(Xaml + "Name") == primaryName);
            Assert.Equal("{StaticResource AcademicPrimaryAction}", (string?)button.Attribute("Style"));
        }
        Assert.DoesNotContain("AccentBrush", layout.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("#8E24AA", layout.ToString(), StringComparison.OrdinalIgnoreCase);

        // Main chat "正在整理回答" active step indicator uses warm gold/yellow instead of purple.
        var mainLayout = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));
        var loadingSteps = Assert.Single(mainLayout.Descendants(Ui + "ItemsControl"),
            e => (string?)e.Attribute("ItemsSource") == "{Binding AiLoadingSteps}");
        var loadingXml = loadingSteps.ToString();
        Assert.DoesNotContain("AccentSoftBrush", loadingXml, StringComparison.Ordinal);
        Assert.DoesNotContain("AccentBrush", loadingXml, StringComparison.Ordinal);
        Assert.DoesNotContain("6A005E", loadingXml, StringComparison.OrdinalIgnoreCase);

        // Completed chat turns display a collapsed-by-default processing steps toggle right above the answer.
        var turnStepsToggle = Assert.Single(mainLayout.Descendants(Ui + "ToggleButton"),
            e => (string?)e.Attribute(Xaml + "Name") == "TurnStepsToggle");
        Assert.Equal("False", (string?)turnStepsToggle.Attribute("IsChecked"));
        var turnStepsList = Assert.Single(mainLayout.Descendants(Ui + "ItemsControl"),
            e => (string?)e.Attribute("ItemsSource") == "{Binding ProcessingStepItems}");
        Assert.NotNull(turnStepsList);

        // ProposalGroup renders a single unbroken outer S-curve across all sub-rows.
        var groupTemplate = Assert.Single(resources.Elements(Ui + "DataTemplate"),
            e => (string?)e.Attribute(Xaml + "Key") == "ChecklistProposalGroupTemplate");
        var groupBackdrop = Assert.Single(groupTemplate.Descendants(), e => e.Name.LocalName == "AcademicCardLightBackdrop");
        Assert.Equal("True", (string?)groupBackdrop.Attribute("IsGroupStroke"));

        // Clarification uses a full-height slanted divider and vertically centered right metadata.
        var clarification = Assert.Single(resources.Elements(Ui + "DataTemplate"),
            e => (string?)e.Attribute(Xaml + "Key") == "ChecklistClarificationTemplate");
        var clarifyDivider = Assert.Single(clarification.Descendants(), e => e.Name.LocalName == "AcademicSlantedDivider");
        Assert.Equal("Stretch", (string?)clarifyDivider.Attribute("VerticalAlignment"));
        var rightColumn = Assert.Single(clarification.Descendants(Ui + "StackPanel"),
            e => (string?)e.Attribute("Grid.Column") == "2");
        Assert.Equal("Center", (string?)rightColumn.Attribute("VerticalAlignment"));
    }

    [Fact]
    public void MainChatCompactAttachmentCardsUseUnifiedPurpleBadgeAndCompletedTrailSnapshotFinalizesActiveStep() => InSta(() =>
    {
        foreach (var kind in Enum.GetValues<LinkText.CompactCardIconKind>())
        {
            var button = LinkText.CreateCompactIconCard("附件示例", "图片", kind, showExternalArrow: false,
                toolTip: "tip", automationName: "name", academicPalette: false);
            var grid = Assert.IsType<Grid>(button.Content);
            var badge = Assert.IsType<Border>(grid.Children[0]);
            var path = Assert.IsType<System.Windows.Shapes.Path>(badge.Child);
            Assert.Equal("#FFF3EBF6", Assert.IsType<System.Windows.Media.SolidColorBrush>(badge.Background).Color.ToString());
            Assert.Equal("#FF6A005E", Assert.IsType<System.Windows.Media.SolidColorBrush>(path.Stroke).Color.ToString());
        }

        long ticks = 0;
        var trail = new QqAiAssistant.App.ViewModels.AiLoadingTrail(
            () => ticks,
            (start, end) => TimeSpan.FromSeconds(end - start));
        trail.Reset("正在准备本次请求");
        ticks = 1;
        trail.EnterStep("memory", QqAiAssistant.App.ViewModels.AiLoadingStepKind.Memory, "正在载入背景…", "已载入背景");
        ticks = 4;
        trail.EnterStep("render", QqAiAssistant.App.ViewModels.AiLoadingStepKind.Render, "正在呈现最终回答…", "已完成回答");
        ticks = 6;

        var snapshot = trail.CaptureCompletedSnapshot(TimeSpan.FromSeconds(6), "已完成");
        Assert.Equal(2, snapshot.Length);
        Assert.Equal("Memory", snapshot[0].Kind);
        Assert.Equal("已载入背景", snapshot[0].Title);
        Assert.Equal("3.0s", snapshot[0].Elapsed);
        Assert.Equal("Render", snapshot[1].Kind);
        Assert.Equal("已完成回答", snapshot[1].Title);
        Assert.Equal("2.0s", snapshot[1].Elapsed);

        var turn = new QqAiAssistant.App.ViewModels.ChatTurnViewModel("问题", "回答", "", "", "model")
        {
            Elapsed = TimeSpan.FromSeconds(6),
            ProcessingSteps = snapshot
        };
        Assert.True(turn.HasProcessingSteps);
        Assert.Equal("处理步骤（2 步）", turn.ProcessingStepsHeaderText);
        Assert.Equal(2, turn.ProcessingStepItems.Count);
        Assert.False(turn.ProcessingStepItems[0].ShowTopLine);
        Assert.True(turn.ProcessingStepItems[0].ShowBottomLine);
        Assert.True(turn.ProcessingStepItems[1].ShowTopLine);
        Assert.False(turn.ProcessingStepItems[1].ShowBottomLine);
    });

    private static void InSta(Action action)
    {
        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        error?.Throw();
    }
}
