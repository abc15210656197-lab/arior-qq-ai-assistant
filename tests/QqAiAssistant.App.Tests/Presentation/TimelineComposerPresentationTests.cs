using System.Runtime.ExceptionServices;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.Presentation;

[Collection(WpfLayoutCollection.Name)]
public sealed class TimelineComposerPresentationTests
{
    private static readonly XNamespace Ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly DateTimeOffset Start = new(2026, 10, 25, 0, 0, 0, TimeSpan.Zero);
    private const string Draft = "保留这份中文草稿\n第二行 😀，尚未发送。";

    [Fact]
    public void ComposerAcceptsAPngOnlyClipboardAndFileDropWithoutTakingOverText() => InSta(() =>
    {
        var screenshot = BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgra32, null, new byte[8], 8);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(screenshot));
        using var image = new MemoryStream();
        encoder.Save(image);
        var pngOnly = new DataObject("PNG", image);
        Assert.True(ComposerAttachmentInput.HasAttachment(pngOnly));
        Assert.Equal(2, ComposerAttachmentInput.ReadImage(pngOnly)?.PixelWidth);

        var bmpEncoder = new BmpBitmapEncoder();
        bmpEncoder.Frames.Add(BitmapFrame.Create(screenshot));
        using var bmp = new MemoryStream();
        bmpEncoder.Save(bmp);
        var dibOnly = new DataObject(DataFormats.Dib, bmp.ToArray()[14..]);
        Assert.True(ComposerAttachmentInput.HasAttachment(dibOnly));
        Assert.Equal(2, ComposerAttachmentInput.ReadImage(dibOnly)?.PixelWidth);

        var files = new DataObject(DataFormats.FileDrop, new[] { @"D:\Temp\图片.png", @"D:\Temp\文件.exe" });
        Assert.Equal(@"D:\Temp\图片.png", Assert.Single(ComposerAttachmentInput.ReadPaths(files)));
        Assert.False(ComposerAttachmentInput.HasAttachment(new DataObject(DataFormats.UnicodeText, Draft)));
    });

    [Fact]
    public void ImportTurnShowsImagesAboveItsLabelAndUsesPendingCardChrome()
    {
        var layout = ReadLayout();
        var editor = NamedMarkup(layout, "QuestionComposerEditor");
        Assert.Equal("True", (string?)editor.Attribute("AllowDrop"));
        Assert.Equal("QuestionComposer_OnPreviewDrop", (string?)editor.Attribute("PreviewDrop"));
        foreach (var binding in new[] { "{Binding QuestionImages}", "{Binding PendingQuestionImages}" })
        {
            var images = Assert.Single(layout.Descendants(Ui + "ContentControl"), item => (string?)item.Attribute("Content") == binding);
            Assert.Equal(Ui + "TextBox", images.ElementsAfterSelf().First().Name);
        }
        var proposals = Assert.Single(layout.Descendants(Ui + "ItemsControl"), item =>
            (string?)item.Attribute("ItemsSource") == "{Binding AcademicProposals}");
        var halo = Assert.Single(proposals.Descendants(), item => item.Name.LocalName == "AcademicCardHaloSurface");
        var backdrop = Assert.Single(proposals.Descendants(), item => item.Name.LocalName == "AcademicCardLightBackdrop");
        Assert.Equal("Official", (string?)halo.Attribute("Tone"));
        Assert.Equal("Official", (string?)backdrop.Attribute("Tone"));
    }

    [Theory]
    [InlineData("SidebarSearchInput", "搜索会话")]
    [InlineData("QuestionInput", "{Binding AiQuestionHint}")]
    [InlineData("FileLibrarySearchBox", "搜索文件名、格式或来源")]
    public void InputHintIsVisibleOnlyWhenItsEditorIsEmptyAndUnfocused(string inputName, string hintText)
    {
        var input = NamedMarkup(ReadLayout(), inputName);
        var hint = Assert.Single(input.Parent!.Elements(Ui + "TextBlock"), text => (string?)text.Attribute("Text") == hintText);
        Assert.Null(hint.Attribute("Visibility"));
        var style = Assert.Single(hint.Descendants(Ui + "Style"));
        Assert.Contains(style.Elements(Ui + "Setter"), setter =>
            (string?)setter.Attribute("Property") == "Visibility" && (string?)setter.Attribute("Value") == "Collapsed");
        var trigger = Assert.Single(style.Element(Ui + "Style.Triggers")!.Elements());
        Assert.Equal(Ui + "MultiDataTrigger", trigger.Name);
        Assert.Contains(trigger.Elements(Ui + "Setter"), setter =>
            (string?)setter.Attribute("Property") == "Visibility" && (string?)setter.Attribute("Value") == "Visible");
        var conditions = trigger.Descendants(Ui + "Condition").ToArray();
        Assert.Equal(2, conditions.Length);
        Assert.Contains(conditions, condition =>
            (string?)condition.Attribute("Binding") == $"{{Binding Text, ElementName={inputName}}}" &&
            (string?)condition.Attribute("Value") == "");
        Assert.Contains(conditions, condition =>
            (string?)condition.Attribute("Binding") == $"{{Binding IsKeyboardFocusWithin, ElementName={inputName}}}" &&
            (string?)condition.Attribute("Value") == "False");
        Assert.Equal("False", (string?)hint.Attribute("IsHitTestVisible"));
    }

    [Fact]
    public void LayoutKeepsOneMountedTimelineAndHidesRatherThanRemovesTheBoundEditor()
    {
        var document = ReadLayout();
        var composer = NamedMarkup(document, "TimelineComposer");
        var host = NamedMarkup(document, "TimelineHost");
        var editor = NamedMarkup(document, "QuestionComposerEditor");
        var help = NamedMarkup(document, "TimelineSelectionHelp");
        Assert.Equal(Ui + "Grid", composer.Name);
        Assert.Equal("184", (string?)composer.Attribute("Height"));
        Assert.Contains(composer, host.Ancestors());
        Assert.Contains(composer, editor.Ancestors());
        Assert.Contains(composer, help.Ancestors());
        Assert.Equal("{Binding TimeRange}", (string?)host.Attribute("DataContext"));
        Assert.Null(host.Attribute("Visibility"));
        foreach (var path in new[] { "TimeRange.IsTimelineInteracting", "HasCoverageTimelineDetails" })
        {
            Assert.Contains(editor.Descendants(Ui + "DataTrigger"), trigger =>
                (string?)trigger.Attribute("Binding") == "{Binding " + path + "}" &&
                trigger.Descendants(Ui + "Setter").Any(setter =>
                    (string?)setter.Attribute("Property") == "Visibility" && (string?)setter.Attribute("Value") == "Hidden"));
        }
        var input = NamedMarkup(document, "QuestionInput");
        Assert.Equal("{Binding AiQuestion, Mode=TwoWay, UpdateSourceTrigger=PropertyChanged}", (string?)input.Attribute("Text"));
        Assert.Contains(help, NamedMarkup(document, "TimelineLegend").Ancestors());
        Assert.Contains(help, NamedMarkup(document, "TimelineSelectedDetails").Ancestors());
        Assert.Contains(help.Descendants(Ui + "Button"), button => (string?)button.Attribute("Command") == "{Binding RetryCoverageSegmentCommand}");
        Assert.Contains(help.Descendants(Ui + "Button"), button => (string?)button.Attribute("Command") == "{Binding CloseCoverageDetailsCommand}");
        Assert.DoesNotContain(document.Descendants(), element => (string?)element.Attribute(Xaml + "Name") == "AiBudgetPreviewStrip");
        Assert.DoesNotContain(composer, NamedMarkup(document, "SelectionCostSummary").Ancestors());
    }

    [Theory]
    [InlineData(520)]
    [InlineData(900)]
    [InlineData(1240)]
    public void DragShowsHelpWithoutChangingDraftHeightOrNativeHandleInstances(double width) => InSta(() =>
    {
        using var fixture = CreateComposer(width);
        var (root, vm, timeline, host, editor, input, help) = fixture;
        vm.AiQuestion = Draft;
        Layout(root, width);
        input.SetCurrentValue(TextBox.TextProperty, Draft + "继续编辑");
        input.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
        var savedDraft = vm.AiQuestion;
        var oldHeight = root.ActualHeight;
        var editorHeight = editor.ActualHeight;
        var handles = Descendants(timeline).OfType<Thumb>().ToArray();
        var unloads = 0;
        timeline.Unloaded += (_, _) => unloads++;
        Assert.Equal(Visibility.Visible, editor.Visibility);
        Assert.Equal(Visibility.Collapsed, help.Visibility);
        AssertEditorControlsFit(editor, input);
        RenderWhenRequested(root, $"timeline-composer-normal-{width:0}.png");

        // Send and stop share a fixed slot. Replacing the action cannot push
        // the model menu or change the mounted timeline's layout.
        var stop = Named<Button>(editor, "ComposerStopButton");
        var send = Named<Button>(editor, "ComposerSendButton");
        stop.Visibility = Visibility.Visible;
        send.Visibility = Visibility.Collapsed;
        Layout(root, width);
        AssertEditorControlsFit(editor, input);
        stop.ClearValue(UIElement.VisibilityProperty);
        send.ClearValue(UIElement.VisibilityProperty);
        Layout(root, width);

        timeline.BeginInteraction(fine: false, end: false);
        timeline.MoveInteraction(timeline.OverviewX(Start.AddHours(2)));
        Layout(root, width);

        Assert.True(vm.TimeRange.IsTimelineInteracting);
        Assert.Equal(Visibility.Hidden, editor.Visibility);
        Assert.Equal(Visibility.Visible, help.Visibility);
        Assert.True(BoundsIn(help, root).Bottom <= 116.1,
            "The help body must leave the locator label's bottom band unobstructed while dragging.");
        Assert.Equal(savedDraft, vm.AiQuestion);
        Assert.Equal(savedDraft, input.Text);
        Assert.Equal(oldHeight, root.ActualHeight);
        Assert.Equal(editorHeight, editor.ActualHeight);
        Assert.Same(timeline, host.Content);
        Assert.Single(Descendants(root).OfType<RangeTimeline>());
        Assert.Equal(handles, Descendants(timeline).OfType<Thumb>().ToArray());
        Assert.Equal(0, unloads);
        Assert.True(BindingOperations.IsDataBound(input, TextBox.TextProperty));
        RenderWhenRequested(root, $"timeline-composer-drag-{width:0}.png");

        // A hidden editor remains the same bound draft, including changes made
        // while the help layer is visible; it is never cleared or recreated.
        vm.AiQuestion = savedDraft + "（拖动中仍保留）";
        Layout(root, width);
        timeline.EndInteraction();
        Layout(root, width);
        Assert.Equal(Visibility.Visible, editor.Visibility);
        Assert.Equal(Visibility.Collapsed, help.Visibility);
        Assert.Equal(vm.AiQuestion, input.Text);
        Assert.Contains("拖动中仍保留", input.Text, StringComparison.Ordinal);
        Assert.Equal(oldHeight, root.ActualHeight);
        Assert.Same(timeline, host.Content);
        Assert.Equal(0, unloads);
    });

    [Fact]
    public void SelectedDetailsAndDraggingShareTheBodyAndRetryActionsStayOutOfADrag() => InSta(() =>
    {
        using var fixture = CreateComposer(900);
        var (root, vm, timeline, host, editor, input, help) = fixture;
        vm.AiQuestion = Draft;
        Layout(root, 900);
        var details = Named<TextBlock>(root, "TimelineSelectedDetails");
        var actions = Named<StackPanel>(root, "TimelineDetailActions");
        var prompt = Named<StackPanel>(root, "TimelineSelectionPrompt");
        var originalHeight = root.ActualHeight;
        var button = Assert.Single(Descendants(timeline).OfType<Button>());
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Layout(root, 900);

        Assert.True(vm.HasCoverageTimelineDetails);
        Assert.Equal(Visibility.Hidden, editor.Visibility);
        Assert.Equal(Visibility.Visible, help.Visibility);
        Assert.Equal(Visibility.Visible, details.Visibility);
        Assert.Equal(Visibility.Visible, actions.Visibility);
        Assert.Equal(Visibility.Collapsed, prompt.Visibility);
        Assert.Equal(Draft, input.Text);

        timeline.BeginInteraction(fine: true, end: false);
        Layout(root, 900);
        Assert.Equal(Visibility.Collapsed, details.Visibility);
        Assert.Equal(Visibility.Collapsed, actions.Visibility);
        Assert.Equal(Visibility.Visible, prompt.Visibility);
        Assert.Equal(originalHeight, root.ActualHeight);
        Assert.Same(timeline, host.Content);
        timeline.EndInteraction();
        Layout(root, 900);
        Assert.Equal(Visibility.Visible, details.Visibility);
        Assert.Equal(Visibility.Visible, actions.Visibility);

        vm.SelectCoverageSegment(null);
        Layout(root, 900);
        Assert.Equal(Visibility.Visible, editor.Visibility);
        Assert.Equal(Visibility.Collapsed, help.Visibility);
        Assert.Equal(Draft, vm.AiQuestion);
        Assert.Equal(originalHeight, root.ActualHeight);
    });

    [Fact]
    public void KeyboardAdjustmentAndUnloadingRestoreTheEditorWithoutReplacingItsDraftOrTimeline() => InSta(() =>
    {
        using var fixture = CreateComposer(900);
        var (root, vm, timeline, host, editor, input, help) = fixture;
        vm.AiQuestion = Draft;
        Layout(root, 900);
        timeline.Nudge(fine: true, end: false, direction: 1, large: false);
        Layout(root, 900);
        Assert.False(vm.TimeRange.IsTimelineInteracting);
        Assert.Equal(Visibility.Visible, editor.Visibility);
        Assert.Equal(Draft, input.Text);
        Assert.Same(timeline, host.Content);

        timeline.BeginInteraction(fine: false, end: true);
        Layout(root, 900);
        Assert.Equal(Visibility.Hidden, editor.Visibility);
        timeline.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        Layout(root, 900);
        Assert.False(vm.TimeRange.IsTimelineInteracting);
        Assert.Equal(Visibility.Visible, editor.Visibility);
        Assert.Equal(Visibility.Collapsed, help.Visibility);
        Assert.Equal(Draft, vm.AiQuestion);
        Assert.Equal(Draft, input.Text);
        Assert.Equal(184, root.ActualHeight);
        Assert.Same(timeline, host.Content);
    });

    [Theory]
    [InlineData(520)]
    [InlineData(900)]
    [InlineData(1240)]
    public void SelectedAttachmentFitsInsideTheExistingComposerWithoutGrowingTheTimeline(double width) => InSta(() =>
    {
        using var fixture = CreateComposer(width);
        var (root, vm, _, _, editor, input, _) = fixture;
        vm.AiQuestion = "合成附件问题";
        vm.AddPreparedAttachment(new(new string('A',64), "合成讲义.pdf", "pdf", 2, 8000, false, ""));
        Layout(root, width);
        Assert.Equal(184, root.ActualHeight);
        Assert.True(input.ActualHeight >= 20);
        foreach (var control in Descendants(editor).OfType<Button>().Where(button => button.IsVisible))
            Assert.True(BoundsIn(control, editor).Bottom <= editor.ActualHeight + .1);
        AssertEditorControlsFit(editor, input);
        RenderWhenRequested(root, $"timeline-composer-attachment-{width:0}.png");
    });

    [Fact]
    public void ComposerMenusKeepAttachmentLibrarySyncAndModelBindingsBehindTwoCompactEntries()
    {
        var editor = NamedMarkup(ReadLayout(), "QuestionComposerEditor");
        var plus = NamedMarkup(editor, "ComposerPlusPopup");
        Assert.Contains(plus.Descendants(Ui + "Button"), button => (string?)button.Attribute("Click") == "AddAttachment_OnClick");
        Assert.Contains(plus.Descendants(Ui + "Button"), button => (string?)button.Attribute("Command") == "{Binding OpenFileLibraryCommand}");
        Assert.Contains(plus.Descendants(Ui + "CheckBox"), checkbox =>
            (string?)checkbox.Attribute("IsChecked") == "{Binding SyncBeforeAsk, Mode=TwoWay}");
        var web = NamedMarkup(plus, "ComposerPublicWebOption");
        Assert.Equal("{Binding PublicWebEnabled, Mode=TwoWay}", (string?)web.Attribute("IsChecked"));
        Assert.Single(editor.Descendants(), element =>
            (string?)element.Attribute("IsChecked") == "{Binding PublicWebEnabled, Mode=TwoWay}");
        // Images and files are no longer one switch for the whole question: each conversation and each category
        // in the sidebar has its own icon (11-15).
        Assert.DoesNotContain(plus.Descendants(Ui + "CheckBox"), checkbox =>
            ((string?)checkbox.Attribute("Content"))?.Contains("关联", StringComparison.Ordinal) == true);
        var sidebar = NamedMarkup(ReadLayout(), "GroupedConversationList");
        Assert.Contains(sidebar.Descendants(Ui + "Button"), button =>
            (string?)button.Attribute("Command") == "{Binding CycleMediaModeCommand}" &&
            (string?)button.Attribute("Style") == "{StaticResource SidebarMediaToggle}");
        Assert.Contains(sidebar.Descendants(Ui + "Button"), button =>
            (string?)button.Attribute("Command") == "{Binding ToggleMediaAssociationCommand}");
        var models = NamedMarkup(editor, "ComposerModelPopup");
        Assert.Empty(models.Descendants(Ui + "ComboBox"));
        Assert.Equal("{Binding ComposerProviderChoices}", (string?)NamedMarkup(models, "ComposerProviderChoices").Attribute("ItemsSource"));
        Assert.Equal("{Binding ComposerModelChoices}", (string?)NamedMarkup(models, "ComposerModelChoices").Attribute("ItemsSource"));
        Assert.Equal("{Binding AiReasoningOptions}", (string?)NamedMarkup(models, "ComposerReasoningLabels").Attribute("ItemsSource"));
        Assert.Equal("{Binding ComposerReasoningFraction, Mode=TwoWay, UpdateSourceTrigger=PropertyChanged}",
            (string?)NamedMarkup(models, "ComposerReasoningSlider").Attribute("Value"));
        var ring = NamedMarkup(editor, "ComposerContextRing");
        Assert.Equal(Ui + "ContentControl", ring.Name);
        Assert.Equal("ComposerContextRing_OnLoaded", (string?)ring.Attribute("Loaded"));
        Assert.Equal("{Binding ContextUsageText}", (string?)ring.Attribute("ToolTip"));
        Assert.Contains(editor.Descendants(Ui + "Button"), button => (string?)button.Attribute("Click") == "AttachmentPreview_OnClick");
        Assert.Contains(editor.Descendants(Ui + "Button"), button => (string?)button.Attribute("Command") == "{Binding RemoveCommand}");
        Assert.Equal("32", (string?)NamedMarkup(editor, "ComposerActionSlot").Attribute("Height"));
        Assert.Equal("32", (string?)NamedMarkup(editor, "ComposerActionSlot").Attribute("Width"));
    }

    [Fact]
    public void QuickPromptsShowTheirExactCaptionsAndAreDisabledWithoutAnArchiveQuestionScope() => InSta(() =>
    {
        using var fixture = CreateComposer(520);
        var (root, vm, _, _, editor, input, _) = fixture;
        var summary = Named<Button>(root, "ComposerSummaryPrompt");
        var unusual = Named<Button>(root, "ComposerUnusualPrompt");
        var options = Named<Popup>(root, "ComposerPlusPopup");
        var web = Assert.Single(Descendants(options.Child).OfType<CheckBox>(), item => item.Name == "ComposerPublicWebOption");
        Assert.Null(input.FocusVisualStyle);
        Assert.True(BoundsIn(summary, editor).Right <= BoundsIn(unusual, editor).Left);
        Assert.True(BoundsIn(unusual, editor).Right <= BoundsIn(Named<ContentControl>(root, "ComposerContextRing"), editor).Left);

        Assert.Equal("总结内容", summary.Content);
        Assert.Equal("最近有什么猎奇消息", unusual.Content);
        Assert.Same(vm.SendSummaryQuestionCommand, summary.Command);
        Assert.Same(vm.SendUnusualQuestionCommand, unusual.Command);
        Assert.False(summary.IsEnabled);
        Assert.False(unusual.IsEnabled);
        Assert.Empty(vm.ChatTurns);
        web.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        Assert.True(vm.PublicWebEnabled);
        Assert.False(summary.IsEnabled);
        web.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
        Assert.False(vm.PublicWebEnabled);
        Assert.False(summary.IsEnabled);
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RequestStateShowsExactlyOneRoundActionAndPreservesTheTimeline(bool busy, bool reviewing) => InSta(() =>
    {
        using var fixture = CreateComposer(900);
        var (root, vm, timeline, host, editor, input, _) = fixture;
        vm.AiQuestion = Draft;
        editor.DataContext = new ComposerActionState(vm.TimeRange, busy, Draft, reviewing);
        Layout(root, 900);
        var send = Named<Button>(root, "ComposerSendButton");
        var stop = Named<Button>(root, "ComposerStopButton");
        Assert.Equal(busy ? Visibility.Collapsed : Visibility.Visible, send.Visibility);
        Assert.Equal(busy ? Visibility.Visible : Visibility.Collapsed, stop.Visibility);
        var stopLabel = reviewing ? "停止复核" : "停止生成";
        Assert.Equal(stopLabel, stop.ToolTip);
        Assert.Equal(stopLabel, System.Windows.Automation.AutomationProperties.GetName(stop));
        Assert.Equal(32, (busy ? stop : send).ActualWidth);
        Assert.Equal(32, (busy ? stop : send).ActualHeight);
        Assert.Same(timeline, host.Content);
        Assert.Equal(184, root.ActualHeight);
        Assert.Equal(Draft, input.Text);
        AssertEditorControlsFit(editor, input);
    });

    [Fact]
    public void PlusMenuUsesSixAlignedRowsWithSixDistinctGlyphs() => InSta(() =>
    {
        using var fixture = CreateComposer(900);
        var popup = Named<Popup>(fixture.Root, "ComposerPlusPopup");
        var content = Assert.IsType<Border>(popup.Child);
        content.Measure(new Size(248, double.PositiveInfinity));
        content.Arrange(new Rect(content.DesiredSize));
        content.UpdateLayout();
        var rows = Assert.IsType<StackPanel>(content.Child).Children.OfType<ButtonBase>().ToArray();

        Assert.Equal(new[] { "添加图片或文件", "提及已有学业事项", "将输入内容整理为学业事项", "打开文件库", "联网搜索", "发送前先补查" },
            rows.Select(row => Assert.IsType<string>(row.Content)));
        Assert.Equal(2, rows.OfType<CheckBox>().Count());
        Assert.Equal(6, rows.Select(row => Assert.IsAssignableFrom<Geometry>(row.Tag)).Distinct().Count());
        Assert.False(content.Resources.Contains("ComposerReviewGlyph"));
        double? glyphLeft = null;
        foreach (var row in rows)
        {
            Assert.Equal(33, row.ActualHeight);
            var glyph = Assert.Single(Descendants(row).OfType<System.Windows.Shapes.Path>(), item => ReferenceEquals(item.Data, row.Tag));
            var glyphCenter = glyph.TranslatePoint(new Point(0, glyph.ActualHeight / 2), row);
            glyphLeft ??= glyphCenter.X;
            Assert.Equal(glyphLeft.Value, glyphCenter.X, 6);
            Assert.InRange(Math.Abs(glyphCenter.Y - row.ActualHeight / 2), 0, 1);
        }
        RenderWhenRequested(content, "plus-menu.png");
    });

    [Fact]
    public void ComposerShowsAnActualThumbnailWithoutResizingTheInput() => InSta(() =>
    {
        using var fixture = CreateComposer(900);
        var (root, vm, _, _, editor, input, _) = fixture;
        var strip = Named<DockPanel>(root, "ComposerAttachmentStrip");
        var originalEditorHeight = editor.ActualHeight;
        var originalInputHeight = input.ActualHeight;
        Assert.Equal(Visibility.Hidden, strip.Visibility);
        Assert.True(vm.AddPreparedAttachment(new AttachmentDocumentInfo("image-1", "截图.png", "png",
            1, 0, true, "", IsStatusOnly: true)));
        var preview = BitmapSource.Create(3, 2, 96, 96, PixelFormats.Gray8, null, new byte[6], 3);
        preview.Freeze();
        Assert.Single(vm.AttachedDocuments).Thumbnail = preview;
        Layout(root, 900);

        Assert.Equal(Visibility.Visible, strip.Visibility);
        var image = Assert.Single(Descendants(strip).OfType<Image>(), visual => visual.Source == preview);
        Assert.Equal(Stretch.Uniform, image.Stretch);
        Assert.Equal(Visibility.Visible, image.Visibility);
        Assert.Equal(28, image.ActualHeight);
        Assert.Equal(originalEditorHeight, editor.ActualHeight);
        Assert.Equal(originalInputHeight, input.ActualHeight);
        RenderWhenRequested(root, "attachment-composer.png");
        vm.RemoveAttachedDocument("image-1");
        Layout(root, 900);
        Assert.Equal(Visibility.Hidden, strip.Visibility);
        Assert.Equal(originalInputHeight, input.ActualHeight);
    });

    private sealed record ComposerActionState(TimeRangeViewModel TimeRange, bool IsAiBusy, string AiQuestion,
        bool IsAnswerReviewInProgress = false)
    {
        public bool HasCoverageTimelineDetails => false;
        public bool HasAttachmentStrip => false;
        public bool IsAiAvailable => true;
        public string SelectedAiModel { get; set; } = "gpt-6.1-sol";
        public string AiEffortLabel => "低";
    }

    private static ComposerFixture CreateComposer(double width)
    {
        var document = ReadLayout();
        var markup = new XElement(NamedMarkup(document, "TimelineComposer"));
        markup.SetAttributeValue(XNamespace.Xmlns + "x", Xaml);
        WpfFixtureMarkup.LinkApplicationControls(markup);
        // Use the production composer and its triggers. Only event hookups that
        // require the real Window are replaced; no Window is created or shown.
        NamedMarkup(markup, "TimelineHost").Attribute("Loaded")!.Remove();
        NamedMarkup(markup, "ComposerContextRing").Attribute("Loaded")!.Remove();
        NamedMarkup(markup, "QuestionInput").Attribute("PreviewKeyDown")!.Remove();
        var composer = NamedMarkup(markup, "QuestionComposerEditor");
        composer.Attribute("PreviewDragOver")!.Remove();
        composer.Attribute("PreviewDrop")!.Remove();
        foreach (var button in markup.Descendants(Ui + "Button")) button.Attribute("Click")?.Remove();
        // The model picker pages refresh through MainWindow handlers; the loose XAML has no such code-behind.
        foreach (var handler in markup.Descendants().Attributes("IsVisibleChanged").ToArray()) handler.Remove();
        foreach (var popup in markup.Descendants(Ui + "Popup"))
        {
            popup.Attribute("Loaded")?.Remove();
            popup.Attribute("Opened")?.Remove();
        }
        var application = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.styles.xaml"));
        var resources = new XElement(Ui + "ResourceDictionary",
            application.Root!.Element(Ui + "Application.Resources")!.Elements().Select(element => new XElement(element)),
            new XElement(document.Root!.Element(Ui + "Window.Resources")!.Elements(Ui + "Style")
                .Single(style => (string?)style.Attribute(Xaml + "Key") == "WorkspaceToggle")));
        markup.AddFirst(new XElement(Ui + "Grid.Resources", resources));
        var root = (Grid)XamlReader.Parse(markup.ToString());
        TextElement.SetFontFamily(root, new FontFamily("Microsoft YaHei UI, Segoe UI"));
        TextElement.SetFontSize(root, 13);
        var range = new TimeRangeViewModel(Start.AddDays(-30), Start.AddDays(30), Start, Start.AddDays(2),
            TimeZoneInfo.Utc, new Clock(), allowSampleFallback: false);
        var vm = new MainWindowViewModel(new LocalMessageQueryService(new InMemoryMessageCatalog()),
            [new GroupOptionViewModel("10001", "合成群")], range);
        vm.CoverageTimelineSegments.Add(new(Start, Start.AddDays(2), CoverageTimelineState.Failed, []));
        root.DataContext = vm;
        MainWindow.InstallContextRing(Named<ContentControl>(root, "ComposerContextRing"));
        var host = Named<ContentControl>(root, "TimelineHost");
        var timeline = new RangeTimeline { IsEmbeddedComposerLayout = true };
        timeline.SetBinding(RangeTimeline.SegmentsSourceProperty,
            new Binding(nameof(MainWindowViewModel.CoverageTimelineSegments)) { Source = vm });
        timeline.SegmentSelected += (_, args) => vm.SelectCoverageSegment(args.Segment);
        host.Content = timeline;
        Layout(root, width);
        timeline.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        Layout(root, width);
        return new(root, vm, timeline, host, Named<Border>(root, "QuestionComposerEditor"),
            Named<TextBox>(root, "QuestionInput"), Named<Grid>(root, "TimelineSelectionHelp"));
    }

    private sealed record ComposerFixture(Grid Root, MainWindowViewModel ViewModel, RangeTimeline Timeline,
        ContentControl Host, Border Editor, TextBox Input, Grid Help) : IDisposable
    { public void Dispose() => ViewModel.Dispose(); }
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => Start.AddDays(5); }
    private static void AssertEditorControlsFit(Border editor, TextBox input)
    {
        var plus = Descendants(editor).OfType<ToggleButton>().Single(toggle => toggle.Name == "ComposerPlusToggle");
        var model = Descendants(editor).OfType<ToggleButton>().Single(toggle => toggle.Name == "ComposerModelToggle");
        var context = Named<ContentControl>(editor, "ComposerContextRing");
        var send = Named<Button>(editor, "ComposerSendButton");
        var stop = Named<Button>(editor, "ComposerStopButton");
        var controls = new List<FrameworkElement> { input, plus, model };
        if (send.Visibility == Visibility.Visible) controls.Add(send);
        if (stop.Visibility == Visibility.Visible) controls.Add(stop);
        foreach (var control in controls)
        {
            var bounds = BoundsIn(control, editor);
            Assert.True(bounds.Left >= -.1 && bounds.Top >= -.1 &&
                bounds.Right <= editor.ActualWidth + .1 && bounds.Bottom <= editor.ActualHeight + .1,
                "Composer input and model/send controls must remain inside the editor border.");
        }
        Assert.True(input.ActualHeight >= 38, "The real application TextBox minimum must fit above the footer.");
        Assert.InRange(plus.ActualWidth, 31.9, 32.1);
        var action = stop.Visibility == Visibility.Visible ? stop : send;
        Assert.InRange(action.ActualWidth, 31.9, 32.1);
        Assert.InRange(action.ActualHeight, 31.9, 32.1);
        Assert.True(BoundsIn(input, editor).Bottom <= BoundsIn(action, editor).Top + .1);
        Assert.True(BoundsIn(plus, editor).Right <= BoundsIn(model, editor).Left + .1);
        Assert.True(BoundsIn(plus, editor).Right <= BoundsIn(context, editor).Left + .1);
        Assert.True(BoundsIn(context, editor).Right <= BoundsIn(model, editor).Left + .1);
        Assert.True(BoundsIn(model, editor).Right <= BoundsIn(action, editor).Left + .1,
            "The compact model menu must not overlap the shared send/stop slot.");
    }
    private static Rect BoundsIn(FrameworkElement element, Visual ancestor) =>
        element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));

    private static void RenderWhenRequested(FrameworkElement root, string fileName)
    {
        var requested = Environment.GetEnvironmentVariable("QQ_AI_COMPOSER_PREVIEW_DIR");
        if (string.IsNullOrWhiteSpace(requested)) return;
        if (!Path.IsPathFullyQualified(requested) ||
            !string.Equals(Path.GetPathRoot(requested), @"D:\", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Synthetic composer previews require an explicit absolute D-drive directory.");
        var directory = Path.GetFullPath(requested);
        Directory.CreateDirectory(directory);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth),
            (int)Math.Ceiling(root.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        var paper = new DrawingVisual();
        using (var drawing = paper.RenderOpen())
            drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
        bitmap.Render(paper);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(directory, fileName));
        encoder.Save(output);
    }
    private static XDocument ReadLayout() => XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));
    private static XElement NamedMarkup(XContainer document, string name) => document.Descendants()
        .Single(element => (string?)element.Attribute(Xaml + "Name") == name);
    private static T Named<T>(FrameworkElement root, string name) where T : FrameworkElement => Assert.IsType<T>(root.FindName(name));
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(root, index))) yield return child;
    }
    private static void Layout(FrameworkElement root, double width)
    {
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
        root.Measure(new Size(width, 184));
        root.Arrange(new Rect(0, 0, width, 184));
        root.UpdateLayout();
    }

    [Fact]
    public void AnswerGrowthKeepsTheSubmittedQuestionAndManualReadingPosition()
    {
        InSta(() =>
        {
            var content = new Border { Height = 900 };
            var scroll = new ScrollViewer { Content = content, CanContentScroll = false };
            Layout(scroll, 500);
            MainWindow.RevealLatestQuestion(scroll);
            Layout(scroll, 500);
            var submittedAt = scroll.VerticalOffset;
            Assert.True(submittedAt > 0);
            Assert.Equal(scroll.ScrollableHeight, submittedAt);
            content.Height += 600;
            Layout(scroll, 500);
            Assert.Equal(submittedAt, scroll.VerticalOffset);
            scroll.ScrollToVerticalOffset(90);
            Layout(scroll, 500);
            scroll.Content = new Border { Height = 2200 };
            Layout(scroll, 500);
            Assert.Equal(90d, scroll.VerticalOffset);
        });
    }

    [Fact]
    public void ComposerPlusKeyboardFocusDrawsNoOverlayFrame()
    {
        var layout = ReadLayout();
        var plus = NamedMarkup(layout, "ComposerPlusToggle");
        Assert.Equal("{StaticResource ComposerMenuToggle}", (string?)plus.Attribute("Style"));
        var styles = layout.Descendants(Ui + "Style");
        var toggle = styles.Single(style => (string?)style.Attribute(Xaml + "Key") == "ComposerMenuToggle");
        var focus = toggle.Elements(Ui + "Setter").Single(node => (string?)node.Attribute("Property") == "FocusVisualStyle");
        Assert.Equal("{StaticResource ComposerMenuFocus}", (string?)focus.Attribute("Value"));
        Assert.Empty(styles.Single(style => (string?)style.Attribute(Xaml + "Key") == "ComposerMenuFocus")
            .Descendants(Ui + "Border"));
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
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "The synthetic composer layout check timed out.");
        failure?.Throw();
    }
}
