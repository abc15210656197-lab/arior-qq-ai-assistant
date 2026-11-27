using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Xml.Linq;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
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
    public void InboxRichText_populates_runs_and_hyperlinks_with_bubble_contrast() => InSta(() =>
    {
        var uri = new Uri("https://table.nju.edu.cn/forms/test");
        var runs = new InboxTextRun[]
        {
            new(InboxTextRunKind.Mention, "@全体成员"),
            new(InboxTextRunKind.Text, " 请填写 "),
            new(InboxTextRunKind.Link, uri.AbsoluteUri, uri)
        };

        var incoming = new TextBlock();
        InboxRichText.SetIsSelf(incoming, false);
        InboxRichText.SetRuns(incoming, runs);
        Assert.Equal(3, incoming.Inlines.Count);
        var incomingMention = Assert.IsType<Run>(incoming.Inlines.FirstInline);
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
        var row2 = new InboxMessageViewModel(m2, TimeZoneInfo.Utc);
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
        : IConversationDesktopSession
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
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SyntheticInboxState(IReadOnlyList<InboxMessageViewModel> timeline)
    {
        public bool IsInboxMode => true;
        public bool HasActiveConversation => true;
        public bool IsInboxMessageContext => false;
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
}
