using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.Presentation;

[Collection(WpfLayoutCollection.Name)]
public sealed class InboxQqStyleTests
{
    private static readonly XNamespace Ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly DateTimeOffset BaseUtc = DateTimeOffset.Parse("2026-11-26T04:00:00Z");

    [Fact]
    public void InboxMessageViewModel_classifies_self_other_group_private_and_elements_for_qq_rendering()
    {
        var groupConv = new ConversationRef("10001", ConversationKind.Group, "20001");
        var privateConv = new ConversationRef("10001", ConversationKind.Private, "30001");

        var original = new CanonicalMessage(
            MessageIdentity.CreateStableNative(groupConv.ScopeKey, "m1"),
            groupConv.ScopeKey, "2026级技术科学班", "30002", "李明",
            BaseUtc, BaseUtc, BaseUtc,
            [
                new(0, MessageElementKind.Mention, "@全体成员", new Dictionary<string, string> { ["target_id"] = "all" }),
                new(1, MessageElementKind.Text, " 下周三期中考试通知 https://jw.nju.edu.cn/notice/123"),
                new(2, MessageElementKind.File, "[文件 2026期中安排.pdf]", new Dictionary<string, string> { ["size"] = "2097152" }),
                new(3, MessageElementKind.Image, "[图片]")
            ], groupConv);

        var replyFromSelf = new CanonicalMessage(
            MessageIdentity.CreateStableNative(groupConv.ScopeKey, "m2"),
            groupConv.ScopeKey, "2026级技术科学班", "10001", "我",
            BaseUtc.AddMinutes(3), BaseUtc.AddMinutes(3), BaseUtc.AddMinutes(3),
            [
                new(0, MessageElementKind.ReplyReference, "[回复 m1]", new Dictionary<string, string> { ["message_id"] = original.MessageId, ["native_id"] = "m1" }),
                new(1, MessageElementKind.Text, "收到，谢谢通知！")
            ], groupConv);

        var imageOnly = new CanonicalMessage(
            MessageIdentity.CreateStableNative(privateConv.ScopeKey, "m3"),
            privateConv.ScopeKey, "同学甲", "30001", "同学甲",
            BaseUtc.AddMinutes(5), BaseUtc.AddMinutes(5), BaseUtc.AddMinutes(5),
            [new(0, MessageElementKind.Image, "[图片]")], privateConv);

        var forwardAndVoice = new CanonicalMessage(
            MessageIdentity.CreateStableNative(groupConv.ScopeKey, "m4"),
            groupConv.ScopeKey, "2026级技术科学班", "30003", "王芳",
            BaseUtc.AddMinutes(8), BaseUtc.AddMinutes(8), BaseUtc.AddMinutes(8),
            [
                new(0, MessageElementKind.Unknown, "[合并转发]", new Dictionary<string, string> { ["forward_id"] = "fwd-1" }),
                new(1, MessageElementKind.Unknown, "[未解析消息段]", new Dictionary<string, string> { ["segment_type"] = "record" }),
                new(2, MessageElementKind.Unknown, "[未解析消息段]", new Dictionary<string, string> { ["segment_type"] = "face" })
            ], groupConv);

        var origVm = new InboxMessageViewModel(original, TimeZoneInfo.Utc);
        var replyVm = new InboxMessageViewModel(replyFromSelf, TimeZoneInfo.Utc);
        var imageVm = new InboxMessageViewModel(imageOnly, TimeZoneInfo.Utc, isPrivateConversation: true);
        var specialVm = new InboxMessageViewModel(forwardAndVoice, TimeZoneInfo.Utc);
        replyVm.ResolveReplyQuote(new Dictionary<string, InboxMessageViewModel> { [origVm.MessageId] = origVm });

        // Self vs other + group vs private sender header rules
        Assert.False(origVm.IsSelf);
        Assert.True(origVm.ShowSenderName);
        Assert.Equal("李", origVm.AvatarInitial);
        Assert.True(replyVm.IsSelf);
        Assert.False(replyVm.ShowSenderName);
        Assert.Equal("#6A005E", replyVm.AvatarColorHex);
        Assert.False(imageVm.IsSelf);
        Assert.False(imageVm.ShowSenderName);

        // Per-message timestamps present on every message
        Assert.False(string.IsNullOrWhiteSpace(origVm.TimestampLabel));
        Assert.False(string.IsNullOrWhiteSpace(replyVm.TimestampLabel));
        Assert.False(string.IsNullOrWhiteSpace(imageVm.TimestampLabel));
        Assert.Contains("04:00:00", origVm.FullTimestampText);

        // Structured rich runs, link card, file card, image card
        Assert.Contains(origVm.BodyRuns, r => r.Kind == InboxTextRunKind.Mention && r.Text == "@全体成员");
        Assert.Contains(origVm.BodyRuns, r => r.Kind == InboxTextRunKind.Link && r.Uri?.Host == "jw.nju.edu.cn");
        var linkCard = Assert.Single(origVm.LinkCards);
        Assert.Equal("jw.nju.edu.cn", linkCard.Host);
        Assert.Equal("南大教务", linkCard.SiteName);
        var fileCard = Assert.Single(origVm.FileAttachments);
        Assert.Equal("2026期中安排.pdf", fileCard.FileName);
        Assert.Equal("PDF", fileCard.ExtensionBadge);
        Assert.Equal("#C43E3E", fileCard.BadgeColorHex);
        Assert.Contains("2", fileCard.SizeText);
        Assert.Same(origVm.AttachmentOptions[0], fileCard.Option);
        Assert.Same(origVm.AttachmentOptions[1], Assert.Single(origVm.ImageAttachments));

        // Image-only omits empty text bubble (QQ NT borderless image style)
        Assert.False(imageVm.HasTextBubble);
        Assert.True(imageVm.HasImageAttachments);

        // Reply quote resolved against loaded window
        Assert.True(replyVm.HasReplyQuote);
        Assert.Equal("李明", replyVm.ReplyQuote!.SenderName);
        Assert.Contains("期中考试通知", replyVm.ReplyQuote.PreviewText);
        Assert.True(replyVm.ReplyQuote.CanJumpToQuoted);

        // Special cards: forward, voice, and friendly emoji badge
        Assert.Contains(specialVm.SpecialCards, c => c.Kind == InboxSpecialCardKind.Forward && c.Title.Contains("王芳"));
        Assert.Contains(specialVm.SpecialCards, c => c.Kind == InboxSpecialCardKind.Voice);
        Assert.Contains(specialVm.BodyRuns, r => r.Kind == InboxTextRunKind.Badge && r.Text == "[QQ 表情]");
    }

    [Fact]
    public void Inbox_uses_resolved_group_cards_in_body_clipboard_and_reply_preview()
    {
        var conversation = new ConversationRef("10001", ConversationKind.Group, "20001");
        var message = new CanonicalMessage(
            MessageIdentity.CreateStableNative(conversation.ScopeKey, "original"),
            conversation.ScopeKey, "课程群", "40001", "老师", BaseUtc, BaseUtc, BaseUtc,
            [
                new(0, MessageElementKind.Mention, "@30001", new Dictionary<string, string> { ["target_id"] = "30001" }),
                new(1, MessageElementKind.Text, " "),
                new(2, MessageElementKind.Mention, "@30002", new Dictionary<string, string> { ["target_id"] = "30002" }),
                new(3, MessageElementKind.Text, " "),
                new(4, MessageElementKind.Mention, "@30003", new Dictionary<string, string> { ["target_id"] = "30003" }),
                new(5, MessageElementKind.Text, " 到教室")
            ], conversation);
        var row = new InboxMessageViewModel(message, TimeZoneInfo.Utc);
        var quote = new InboxReplyQuoteViewModel(message.MessageId, "original");
        var elements = message.Elements.ToArray();
        elements[0] = elements[0].WithQqMentionDisplayName("11111101 同学甲", currentGroupCard: true);
        elements[2] = elements[2].WithQqMentionDisplayName("11111102 同学乙");
        var resolved = new CanonicalMessage(message.Identity, message.GroupId, message.GroupDisplayName,
            message.SenderId, message.SenderDisplayName, BaseUtc, BaseUtc, BaseUtc, elements, conversation);

        Assert.Equal("@30001 @30002 @30003 到教室", row.CopyableText);
        Assert.True(row.ApplyMentionDisplayNames(message, resolved));
        Assert.False(row.ApplyMentionDisplayNames(message, resolved));
        quote.ApplyResolved(row);

        Assert.Equal(new[] { "@11111101 同学甲", "@11111102 同学乙", "@30003" },
            row.BodyRuns.Where(run => run.Kind == InboxTextRunKind.Mention).Select(run => run.Text));
        Assert.Equal("@11111101 同学甲", Assert.Single(row.BodyRuns, run => run.IsCurrentGroupCard).Text);
        Assert.Equal("@11111101 同学甲 @11111102 同学乙 @30003 到教室", row.CopyableText);
        Assert.Equal(row.CopyableText, quote.PreviewText);
        Assert.Equal("@30001 @30002 @30003 到教室", row.OriginalText);
        Assert.True(quote.CanJumpToQuoted);
    }

    [Fact]
    public void InboxRichText_populates_runs_and_hyperlinks_with_bubble_contrast() => InSta(() =>
    {
        var uri = new Uri("https://table.nju.edu.cn/forms/test");
        var runs = new InboxTextRun[]
        {
            new(InboxTextRunKind.Mention, "@11111101 同学甲") { IsCurrentGroupCard = true },
            new(InboxTextRunKind.Text, " 请填写 "),
            new(InboxTextRunKind.Link, uri.AbsoluteUri, uri)
        };

        var incoming = new TextBlock();
        InboxRichText.SetIsSelf(incoming, false);
        InboxRichText.SetRuns(incoming, runs);
        Assert.Equal(3, incoming.Inlines.Count);
        var incomingMention = Assert.IsType<Run>(incoming.Inlines.FirstInline);
        Assert.Equal("当前群名片", incomingMention.ToolTip);
        Assert.Equal(Color.FromRgb(0x6A, 0x00, 0x5E), Assert.IsType<SolidColorBrush>(incomingMention.Foreground).Color);
        var incomingLink = Assert.IsType<Hyperlink>(incoming.Inlines.LastInline);
        Assert.Equal(uri, incomingLink.NavigateUri);

        var outgoing = new TextBlock();
        InboxRichText.SetIsSelf(outgoing, true);
        InboxRichText.SetRuns(outgoing, runs);
        var outgoingMention = Assert.IsType<Run>(outgoing.Inlines.FirstInline);
        Assert.Equal(Color.FromRgb(0xF6, 0xDF, 0xB0), Assert.IsType<SolidColorBrush>(outgoingMention.Foreground).Color);
    });

    [Fact]
    public void InboxPanel_production_xaml_renders_qq_bubbles_cards_and_timestamps_without_errors() => InSta(() =>
    {
        var layout = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));
        var markup = new XElement(layout.Descendants(Ui + "Grid")
            .Single(g => (string?)g.Attribute(Xaml + "Name") == "InboxPanel"));
        WpfFixtureMarkup.LinkApplicationControls(markup);
        var events = new HashSet<string> { "Click", "Loaded", "Unloaded", "IsVisibleChanged", "ScrollViewer.ScrollChanged" };
        foreach (var attr in markup.DescendantsAndSelf().Attributes().Where(a => events.Contains(a.Name.LocalName)).ToArray())
            attr.Remove();
        markup.SetAttributeValue(XNamespace.Xmlns + "x", Xaml.NamespaceName);
        var appStyles = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.styles.xaml"));
        var wrapper = new XElement(Ui + "Grid",
            new XAttribute(XNamespace.Xmlns + "x", Xaml.NamespaceName),
            new XElement(Ui + "Grid.Resources",
                new XElement(Ui + "ResourceDictionary",
                    appStyles.Root!.Element(Ui + "Application.Resources")!.Elements().Select(e => new XElement(e)))),
            markup);
        var root = Assert.IsType<Grid>(XamlReader.Parse(wrapper.ToString()));
        var groupConv = new ConversationRef("10001", ConversationKind.Group, "20001");
        var m1 = new CanonicalMessage(MessageIdentity.CreateStableNative(groupConv.ScopeKey, "x1"),
            groupConv.ScopeKey, "课程通知群", "30001", "助教", BaseUtc, BaseUtc, BaseUtc,
            [
                new(0, MessageElementKind.Text, "请查看本周实验指导书"),
                new(1, MessageElementKind.File, "[文件 实验3.pdf]", new Dictionary<string, string> { ["size"] = "524288" })
            ], groupConv);
        var m2 = new CanonicalMessage(MessageIdentity.CreateStableNative(groupConv.ScopeKey, "x2"),
            groupConv.ScopeKey, "课程通知群", "10001", "我", BaseUtc.AddMinutes(2), BaseUtc.AddMinutes(2), BaseUtc.AddMinutes(2),
            [
                new(0, MessageElementKind.ReplyReference, "[回复 x1]", new Dictionary<string, string> { ["message_id"] = m1.MessageId, ["native_id"] = "x1" }),
                new(1, MessageElementKind.Text, "好的，马上下载")
            ], groupConv);
        var row1 = new InboxMessageViewModel(m1, TimeZoneInfo.Utc);
        var row2 = new InboxMessageViewModel(m2, TimeZoneInfo.Utc) { IsMonitorBatchTarget = true };
        row1.SetDateDivider(true, "今天");
        row2.ResolveReplyQuote(new Dictionary<string, InboxMessageViewModel> { [row1.MessageId] = row1 });

        root.DataContext = new SyntheticInboxState([row1, row2]);
        root.Measure(new Size(900, 640));
        root.Arrange(new Rect(0, 0, 900, 640));
        root.UpdateLayout();

        var list = Assert.IsType<ListBox>(root.FindName("InboxMessagesList"));
        Assert.Equal(2, list.Items.Count);
        Assert.Same(row1, list.Items[0]);
        Assert.Same(row2, list.Items[1]);
        Assert.Equal(Colors.Transparent, RowBackground(row1));
        Assert.Equal(Color.FromRgb(0xFF, 0xF1, 0xAB), RowBackground(row2));
        row2.IsMonitorBatchTarget = false;
        root.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
        Assert.Equal(Colors.Transparent, RowBackground(row2));
        Color RowBackground(InboxMessageViewModel row)
        {
            list.ScrollIntoView(row);
            root.UpdateLayout();
            var container = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromItem(row));
            var surface = Assert.Single(VisualDescendants(container).OfType<Border>(), border => border.Name == "MessageRowSurface");
            Assert.Same(row, surface.DataContext);
            return Assert.IsType<SolidColorBrush>(surface.Background).Color;
        }

        // Regression checks: no leading header initial circle, floating InboxOlderBar shares row 0 with InboxMessagesList,
        // and sender display name is explicitly left-aligned inside MessageColumn.
        var markupText = markup.ToString();
        Assert.DoesNotContain("InboxHeaderInitial", markupText, StringComparison.Ordinal);
        Assert.IsType<StackPanel>(root.FindName("InboxOlderBar"));
        Assert.Equal(0, Grid.GetRow(list));
        var senderBlock = markup.Descendants(Ui + "TextBlock")
            .Single(tb => (string?)tb.Attribute("Text") == "{Binding SenderDisplayName}");
        Assert.Equal("Left", (string?)senderBlock.Attribute("HorizontalAlignment"));
    });

    internal static void AssertMonitorInboxRoundTrip()
    {
        var group = new ConversationRef("10001", ConversationKind.Group, "20001");
        var rows = new[] { "第一条批次原消息", "两条原消息之间的普通聊天", "第二条批次原消息" }
            .Select((text, index) =>
            {
                var time = BaseUtc.AddMinutes(index);
                return new CanonicalMessage(MessageIdentity.CreateStableNative(group.ScopeKey, $"roundtrip{index}"),
                    group.ScopeKey, "合成课程通知群", "30002", "助教", time, time, time,
                    [new(0, MessageElementKind.Text, text)], group);
            }).ToArray();
        string[] sources = [rows[0].MessageId, rows[2].MessageId];
        var archiveBatchReads = 0;
        var session = new StubInboxSession(group, rows, [])
        {
            BatchContext = (scope, ids, _) =>
            {
                archiveBatchReads++;
                Assert.Equal(group.ScopeKey, scope);
                Assert.Equal(sources, ids);
                return new DesktopInboxMessageContext(scope, new(rows, null))
                {
                    AnchorMessageId = sources[0],
                    BatchMessageIds = sources
                };
            }
        };
        using var vm = new MainWindowViewModel(
            new LocalMessageQueryService(new InMemoryMessageCatalog()),
            session.GetCachedConversations().Select(descriptor => new GroupOptionViewModel(descriptor)),
            new(BaseUtc.AddDays(-1), BaseUtc.AddDays(1), TimeZoneInfo.Utc, allowSampleFallback: false),
            displayTimeZone: TimeZoneInfo.Utc, liveSession: session);
        var hub = new ModelActivityHub();
        var evidence = Enumerable.Range(1, 9).Select(index =>
            new AiEvidence($"other{index}", "合成群消息")
            {
                QqMessageSources = [new($"21{index:D3}", $"合成群 {index}", $"other{index}")]
            }).Concat(sources.Select(id => new AiEvidence(id, "合成课程群原消息")
                { QqMessageSources = [new(group.ScopeKey, "合成课程通知群", id)] })).ToArray();
        using var call = hub.BeginCall(TokenAuditProvider.CodexCli,
            new AiRequest("gpt-6.1-terra", "整理合成群消息", evidence) { IsAcademicExtraction = true },
            "gpt-6.1-terra", "medium", 1200, 560, 200, null, false, true, CancellationToken.None, out _);
        var window = new MainWindow
        {
            DataContext = vm,
            Width = 1280,
            Height = 820,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000,
            Top = -10000,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        try
        {
            window.ConfigureModelMonitor(hub);
            window.Show();
            window.OpenModelMonitor();
            SettleLayout();
            var monitor = Assert.IsType<ModelMonitorView>(window.FindName("ModelMonitorPanel"));
            var monitorHost = Assert.IsType<Grid>(window.FindName("ModelMonitorHost"));
            WaitUntil(() => monitorHost.IsHitTestVisible && monitor.MonitorSidebarRail.OpacityMask is null);
            var selection = new MonitorSelection(MonitorSelectionKind.Material, Material: ModelMaterialKind.QqMessages);
            var detail = monitor.OpenDetail(selection);
            SettleLayout();
            var groupList = Assert.IsType<StackPanel>(detail.FindName("MaterialQqGroupsHost"));
            var groupAction = Assert.Single(groupList.Children.OfType<Button>(),
                button => button.Tag is ModelActivityQqMessageGroup source && source.GroupId == group.ScopeKey);
            var inspector = Assert.IsType<ScrollViewer>(detail.FindName("MonitorInspectorScroll"));
            inspector.ScrollToEnd();
            SettleLayout();
            var previousOffset = inspector.VerticalOffset;
            Assert.True(previousOffset > 0);
            ModelMonitorSourceRowsTests.AssertQqGroupRowIsReadable(groupAction);

            ModelMonitorSourceRowsTests.ActivateAtLabel(window, groupAction, "合成课程通知群");
            SettleLayout();
            Assert.False(window.IsModelMonitorOpen);
            Assert.True(vm.IsInboxMode);
            Assert.Equal(group.ScopeKey, vm.ActiveConversation?.GroupId);
            Assert.Equal(sources, vm.InboxTimelineMessages.Where(row => row.IsMonitorBatchTarget).Select(row => row.MessageId));
            var back = Assert.IsType<Button>(window.FindName("InboxMonitorReturnButton"));
            Assert.True(back.IsVisible);
            SaveOptionalInboxCapture();

            back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, back));
            SettleLayout();
            Assert.True(window.IsModelMonitorOpen);
            Assert.False(window.CanReturnToModelMonitor);
            Assert.True(detail.IsVisible);
            Assert.Same(groupAction, Assert.Single(groupList.Children.OfType<Button>(),
                button => button.Tag is ModelActivityQqMessageGroup source && source.GroupId == group.ScopeKey));
            Assert.Equal(previousOffset, inspector.VerticalOffset, 2);

            var usage = Assert.IsType<Button>(monitor.FindName("HeaderUsageButton"));
            usage.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, usage));
            SettleLayout();
            Assert.False(window.IsModelMonitorOpen);
            Assert.True(vm.IsSettingsVisible);
            Assert.True(window.ReturnToModelMonitor());
            SettleLayout();
            Assert.False(vm.IsSettingsVisible);
            Assert.True(window.IsModelMonitorOpen);
            Assert.True(detail.IsVisible);
            Assert.Equal(previousOffset, inspector.VerticalOffset, 2);

            var realReads = archiveBatchReads;
            Assert.True(realReads > 0);
            VerifySimulatedGroups("single", 1);
            VerifySimulatedGroups("split3", 3);
            Assert.Equal(realReads, archiveBatchReads);

            void VerifySimulatedGroups(string scenario, int expectedGroups)
            {
                monitor.SelectDemoScenario(scenario);
                var qq = monitor.OpenDetail(selection);
                SettleLayout();
                var list = Assert.IsType<StackPanel>(qq.FindName("MaterialQqGroupsHost"));
                var buttons = list.Children.OfType<Button>().ToArray();
                Assert.Equal(expectedGroups, buttons.Length);
                foreach (var button in buttons)
                {
                    var source = Assert.IsType<ModelActivityQqMessageGroup>(button.Tag);
                    button.BringIntoView();
                    SettleLayout();
                    ModelMonitorSourceRowsTests.ActivateAtLabel(window, button, source.GroupName);
                    SettleLayout();
                    var preview = Assert.IsType<ModelMonitorDemoInbox>(window.FindName("ModelMonitorDemoInboxPanel"));
                    WaitUntil(() => !qq.IsVisible && preview.Opacity >= 0.999);
                    Assert.True(preview.IsVisible);
                    Assert.False(qq.IsVisible);
                    Assert.Equal("测试模式 · 模拟收件", Assert.IsType<TextBlock>(preview.FindName("DemoInboxModeLabel")).Text);
                    Assert.Equal(source.GroupName, Assert.IsType<TextBlock>(preview.FindName("DemoInboxGroupName")).Text);
                    var messages = Assert.IsType<ListBox>(preview.FindName("DemoInboxMessagesList"));
                    var targets = messages.Items.Cast<ModelMonitorDemoInbox.MessageRow>().Where(row => row.IsMonitorBatchTarget).ToArray();
                    Assert.Equal(source.MessageIds, targets.Select(row => row.MessageId));
                    var container = Assert.IsType<ListBoxItem>(messages.ItemContainerGenerator.ContainerFromItem(targets[0]));
                    var background = Assert.Single(VisualDescendants(container).OfType<Border>(), part => part.Name == "DemoInboxMessageSurface").Background;
                    Assert.Equal(Color.FromRgb(255, 241, 171), Assert.IsType<SolidColorBrush>(background).Color);
                    if (scenario == "single") SaveOptionalInboxCapture("demo-group-inbox.png");
                    var backToMonitor = Assert.IsType<Button>(preview.FindName("DemoInboxReturnButton"));
                    Assert.True(backToMonitor.IsVisible);
                    backToMonitor.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, backToMonitor));
                    SettleLayout();
                    WaitUntil(() => !preview.IsVisible && qq.IsVisible);
                    Assert.True(monitor.IsDemoMode);
                    Assert.True(qq.IsVisible);
                    Assert.Contains(button, list.Children.Cast<UIElement>());
                }
            }
        }
        finally { window.Close(); }

        void SettleLayout()
        {
            window.UpdateLayout();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        }

        void WaitUntil(Func<bool> ready)
        {
            var timeout = System.Diagnostics.Stopwatch.StartNew();
            while (!ready() && timeout.Elapsed < TimeSpan.FromSeconds(3))
                window.Dispatcher.Invoke(() => Thread.Sleep(8), DispatcherPriority.ApplicationIdle);
            Assert.True(ready(), "The monitor navigation did not settle.");
        }

        void SaveOptionalInboxCapture(string filename = "inbox.png")
        {
            var capture = Environment.GetEnvironmentVariable("ARIOR_CAPTURE_MONITOR_PNG");
            if (string.IsNullOrWhiteSpace(capture) || window.Content is not FrameworkElement root ||
                Path.GetDirectoryName(capture) is not { Length: > 0 } directory) return;
            Directory.CreateDirectory(directory);
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth),
                (int)Math.Ceiling(root.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(root);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(directory, filename));
            encoder.Save(file);
        }
    }

    [Fact]
    public void FormatInboxDateDivider_formats_today_yesterday_same_year_and_prior_year()
    {
        var today = new DateTime(2026, 11, 27);
        Assert.Equal("今天", MainWindowViewModel.FormatInboxDateDivider(today, today));
        Assert.Equal("昨天", MainWindowViewModel.FormatInboxDateDivider(today.AddDays(-1), today));
        Assert.Equal("11月20日 周五", MainWindowViewModel.FormatInboxDateDivider(new DateTime(2026, 11, 20), today));
        Assert.Equal("2025年12月31日", MainWindowViewModel.FormatInboxDateDivider(new DateTime(2025, 12, 31), today));
    }

    [Fact]
    public async Task InboxTimelineMessages_orders_oldest_top_to_newest_bottom_and_resolves_cross_message_replies()
    {
        var conv = new ConversationRef("10001", ConversationKind.Group, "20001");
        var older = new CanonicalMessage(MessageIdentity.CreateStableNative(conv.ScopeKey, "p1"),
            conv.ScopeKey, "测试群", "30001", "同学A", BaseUtc.AddDays(-1), BaseUtc.AddDays(-1), BaseUtc.AddDays(-1),
            [new(0, MessageElementKind.Text, "昨天的消息")], conv);
        var mid = new CanonicalMessage(MessageIdentity.CreateStableNative(conv.ScopeKey, "p2"),
            conv.ScopeKey, "测试群", "30002", "同学B", BaseUtc, BaseUtc, BaseUtc,
            [new(0, MessageElementKind.Text, "今天第一条")], conv);
        var newest = new CanonicalMessage(MessageIdentity.CreateStableNative(conv.ScopeKey, "p3"),
            conv.ScopeKey, "测试群", "10001", "我", BaseUtc.AddMinutes(2), BaseUtc.AddMinutes(2), BaseUtc.AddMinutes(2),
            [
                new(0, MessageElementKind.ReplyReference, "[回复 p2]", new Dictionary<string, string> { ["message_id"] = mid.MessageId, ["native_id"] = "p2" }),
                new(1, MessageElementKind.Text, "回复今天第一条")
            ], conv);

        var session = new StubInboxSession(conv, [mid, newest], [older]);
        using var vm = new MainWindowViewModel(
            new LocalMessageQueryService(new InMemoryMessageCatalog()),
            session.GetCachedConversations().Select(g => new GroupOptionViewModel(g)),
            new(BaseUtc.AddDays(-2), BaseUtc.AddDays(1), TimeZoneInfo.Utc, allowSampleFallback: false),
            displayTimeZone: TimeZoneInfo.Utc,
            liveSession: session);
        vm.ActiveConversation = vm.Groups[0];
        await vm.InboxRefreshTask;

        // InboxMessages keeps newest-first contract; InboxTimelineMessages renders QQ chronological order (oldest -> newest).
        Assert.Equal([newest.MessageId, mid.MessageId], vm.InboxMessages.Select(m => m.MessageId));
        Assert.Equal([mid.MessageId, newest.MessageId], vm.InboxTimelineMessages.Select(m => m.MessageId));
        Assert.True(vm.InboxTimelineMessages[0].ShowDateDivider);
        Assert.False(vm.InboxTimelineMessages[1].ShowDateDivider);
        Assert.True(vm.InboxTimelineMessages[1].IsSelf);
        Assert.Equal("同学B", vm.InboxTimelineMessages[1].ReplyQuote!.SenderName);
        Assert.True(vm.CanLoadOlderInbox);

        vm.LoadOlderInboxCommand.Execute(null);
        await vm.InboxRefreshTask;
        Assert.Equal([older.MessageId, mid.MessageId, newest.MessageId], vm.InboxTimelineMessages.Select(m => m.MessageId));
        Assert.True(vm.InboxTimelineMessages[0].ShowDateDivider);
        Assert.True(vm.InboxTimelineMessages[1].ShowDateDivider);
        Assert.False(vm.InboxTimelineMessages[2].ShowDateDivider);
        Assert.False(vm.CanLoadOlderInbox);
        Assert.True(vm.ShowNoOlderInboxHint);
    }

    private sealed class StubInboxSession(ConversationRef conv, CanonicalMessage[] firstPage, CanonicalMessage[] olderPage)
        : IConversationDesktopSession, IInboxBatchMessageContextSession
    {
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public event Action<DesktopSessionStatus>? StatusChanged { add { } remove { } }
        public event Action<IReadOnlyList<DesktopGroup>>? CatalogChanged { add { } remove { } }
        public IReadOnlyList<DesktopGroup> GetCachedConversations() =>
            [new DesktopGroup(conv.ScopeKey, "测试群", new ConversationDescriptor(conv, "测试群"))];
        public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken cancellationToken) =>
            Task.FromResult(GetCachedConversations());
        public Task StartAllCollectionAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StartCollectionAsync(IReadOnlyList<DesktopCollectionChoice> groups, CancellationToken cancellationToken) => Task.CompletedTask;
        public void StopCollection() { }
        public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups, DateTimeOffset startUtc, DateTimeOffset endUtc, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<DesktopInboxPage> ReadInboxPageAsync(string scopeKey, string? olderCursor, CancellationToken cancellationToken) =>
            Task.FromResult(olderCursor is null
                ? new DesktopInboxPage(firstPage, "older-1")
                : new DesktopInboxPage(olderPage, null));
        internal Func<string, IReadOnlyList<string>, string?, DesktopInboxMessageContext?>? BatchContext { get; init; }
        public Task<DesktopInboxMessageContext?> ReadInboxBatchMessageContextAsync(string scopeKey,
            IReadOnlyList<string> messageIds, string? requestedAnchor, CancellationToken cancellationToken) =>
            Task.FromResult(BatchContext?.Invoke(scopeKey, messageIds, requestedAnchor));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SyntheticInboxState(IReadOnlyList<InboxMessageViewModel> timeline)
    {
        public bool IsInboxMode => true;
        public bool HasActiveConversation => true;
        public bool IsInboxMessageContext => false;
        public bool HasInboxMonitorBatch => false;
        public bool CanGoToPreviousInboxBatchMessage => false;
        public bool CanGoToNextInboxBatchMessage => false;
        public string InboxMonitorBatchPosition => string.Empty;
        public bool HasAttachmentNotice => false;
        public bool IsAttachmentBusy => false;
        public bool CanLoadOlderInbox => true;
        public bool ShowNoOlderInboxHint => false;
        public bool IsInboxEmpty => timeline.Count == 0;
        public string InboxTitle => "课程通知群";
        public string InboxKindBadge => "群聊";
        public string InboxHeaderInitial => "课";
        public string InboxStatus => "已显示 2 条本地原文";
        public string AttachmentStatus => string.Empty;
        public IReadOnlyList<InboxMessageViewModel> InboxTimelineMessages => timeline;
    }

    private static void InSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Inbox QQ layout test timed out.");
        failure?.Throw();
    }

    private static IEnumerable<DependencyObject> VisualDescendants(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var descendant in VisualDescendants(child)) yield return descendant;
        }
    }
}
