using System.Windows.Media;
using System.Windows.Media.Imaging;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class InboxImagePreviewViewModelTests
{
    private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-10-27T00:00:00Z");
    private static readonly Lazy<byte[]> Png = new(() => CreatePng(24, 12));

    [Fact]
    public void AttachmentOptionsKeepStableIdentityAndDistinguishImagesFromFiles()
    {
        var identity = new ConversationRef("55555", ConversationKind.Group, "20001");
        var message = new CanonicalMessage(MessageIdentity.CreateStableNative(identity.ScopeKey, "synthetic-stable-options"),
            identity.ScopeKey, "合成群", "30001", "合成成员", At, At, At,
            [new(0, MessageElementKind.Image, "[图片]"), new(1, MessageElementKind.File, "[文件 synthetic.pdf]")], identity);
        var row = new InboxMessageViewModel(message, TimeZoneInfo.Utc);
        Assert.Same(row.AttachmentOptions, row.AttachmentOptions);
        Assert.Same(row.AttachmentOptions[0], row.AttachmentOptions[0]);
        Assert.True(row.AttachmentOptions[0].IsImage);
        Assert.False(row.AttachmentOptions[1].IsImage);
        Assert.Equal(message.GroupId, row.AttachmentOptions[0].ConversationId);
        Assert.Equal(message.MessageId, row.AttachmentOptions[0].MessageId);
        Assert.Equal(0, row.AttachmentOptions[0].Position);
        Assert.True(row.AttachmentOptions[0].NeedsPreview);
    }

    [Fact]
    public async Task CurrentVisiblePngIsDecodedFrozenAndDoesNotCreateAiScopeOrSelectAnAttachment()
    {
        var session = new PreviewSession();
        var workspace = new NoImportWorkspace();
        using var model = Create(session);
        model.ConfigureAttachmentWorkspace(workspace);
        var option = await Open(model, 0);
        await model.LoadInboxImagePreviewAsync(option);

        Assert.True(option.HasPreview); Assert.False(option.NeedsPreview); Assert.False(option.IsPreviewLoading);
        Assert.True(option.PreviewSource!.IsFrozen);
        Assert.Equal(24, option.PreviewSource.PixelWidth); Assert.Equal(12, option.PreviewSource.PixelHeight);
        Assert.Empty(option.PreviewStatus);
        Assert.Null(session.ScopeManager.GetCurrent()); Assert.Equal(0, model.SelectedCount);
        Assert.Empty(model.AttachedDocuments); Assert.Empty(model.ChatTurns);
        Assert.Equal(0, workspace.Calls); Assert.Equal(0, session.ConnectCalls);
        var request = Assert.Single(session.Requests);
        Assert.Equal(option.ConversationId, request.Conversation);
        Assert.Equal(option.MessageId, request.Message); Assert.Equal(option.Position, request.Position);
        await model.LoadInboxImagePreviewAsync(option);
        Assert.Single(session.Requests); // Existing image is not fetched twice.
    }

    [Fact]
    public async Task ForgedDetachedFileAndHiddenTabOptionsCannotStartAPreview()
    {
        var session = new PreviewSession(); using var model = Create(session);
        var actual = await Open(model, 0);
        var forged = new InboxAttachmentOption(actual.MessageId, actual.Position, actual.DisplayName, true, actual.ConversationId);
        await model.LoadInboxImagePreviewAsync(forged);
        await model.LoadInboxImagePreviewAsync(new(actual.MessageId, 0, "合成文件", false, actual.ConversationId));
        await model.LoadInboxImagePreviewAsync(new(actual.MessageId, 0, "合成图片", true, session.Catalog[1].GroupId));
        model.ShowAiCommand.Execute(null);
        await model.LoadInboxImagePreviewAsync(actual);
        model.ShowInboxCommand.Execute(null); await model.InboxRefreshTask;
        await model.LoadInboxImagePreviewAsync(actual); // Refresh replaced the row's actual option identity.
        Assert.Empty(session.Requests);
        await model.LoadInboxImagePreviewAsync(Assert.Single(Assert.Single(model.InboxMessages).AttachmentOptions));
        Assert.Single(session.Requests);
    }

    [Fact]
    public async Task FailuresStayInlineAndCanBeRetriedUntilThePreviewSucceeds()
    {
        var session = new PreviewSession(); var calls = 0;
        session.Preview = (_, _, _, _) => ++calls switch
        {
            1 => Task.FromResult(new QqImagePreview([], QqImagePreviewState.Unavailable, "合成预览暂不可用，请重试。")),
            2 => Task.FromException<QqImagePreview>(new IOException("synthetic raw diagnostic must not appear")),
            _ => Task.FromResult(Ready())
        };
        using var model = Create(session); var option = await Open(model, 0);
        await model.LoadInboxImagePreviewAsync(option);
        Assert.False(option.HasPreview); Assert.False(option.IsPreviewLoading);
        Assert.Contains("合成预览暂不可用", option.PreviewStatus, StringComparison.Ordinal);
        Assert.Equal("重试加载图片", option.PreviewActionLabel);
        await model.LoadInboxImagePreviewAsync(option);
        Assert.Contains("可重试", option.PreviewStatus, StringComparison.Ordinal);
        Assert.DoesNotContain("raw diagnostic", option.PreviewStatus, StringComparison.Ordinal);
        await model.LoadInboxImagePreviewAsync(option);
        Assert.True(option.HasPreview); Assert.False(option.IsPreviewLoading);
        Assert.Empty(option.PreviewStatus); Assert.Equal(3, session.Requests.Count);
        Assert.Empty(model.ChatTurns); Assert.Null(session.ScopeManager.GetCurrent());
    }

    [Fact]
    public async Task InvalidEncodedBytesAreHandledInlineInsteadOfPublishingAnImage()
    {
        var session = new PreviewSession { Preview = (_, _, _, _) => Task.FromResult(new QqImagePreview([1, 2, 3], QqImagePreviewState.Ready, "")) };
        using var model = Create(session); var option = await Open(model, 0);
        await model.LoadInboxImagePreviewAsync(option);
        Assert.False(option.HasPreview); Assert.False(option.IsPreviewLoading);
        Assert.Equal("重试加载图片", option.PreviewActionLabel);
        Assert.Contains("可重试", option.PreviewStatus, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("release")]
    [InlineData("tab")]
    [InlineData("conversation")]
    [InlineData("dispose")]
    [InlineData("background")]
    public async Task LeavingTheVisibleRowCancelsItsReadAndDiscardsLateResults(string action)
    {
        var delayed = NewPreview();
        var session = new PreviewSession { Preview = (_, _, _, _) => delayed.Task };
        using var model = Create(session); var option = await Open(model, 0);
        var read = model.LoadInboxImagePreviewAsync(option);
        var request = Assert.Single(session.Requests);
        Assert.True(option.IsPreviewLoading);
        switch (action)
        {
            case "release": model.ReleaseInboxImagePreview(option); break;
            case "tab": model.ShowAiCommand.Execute(null); break;
            case "conversation": model.ActiveConversation = model.Groups[1]; await model.InboxRefreshTask; break;
            case "dispose": model.Dispose(); break;
            case "background": model.IsInboxForeground = false; break;
        }
        Assert.True(request.Token.IsCancellationRequested);
        Assert.False(option.IsPreviewLoading);
        delayed.SetResult(Ready()); await read;
        Assert.Null(option.PreviewSource); Assert.False(option.HasPreview);
        if (action is "tab" or "conversation") Assert.True(session.ClearCalls > 0);
        if (action == "background") Assert.Equal(1, session.PauseCalls);
        Assert.Empty(model.AttachedDocuments); Assert.Empty(model.ChatTurns);
    }

    [Fact]
    public async Task OldReadFinallyCannotClearNewReadLoadingFlagForTheSameStableOption()
    {
        var first = NewPreview(); var second = NewPreview(); var calls = 0;
        var session = new PreviewSession { Preview = (_, _, _, _) => ++calls == 1 ? first.Task : second.Task };
        using var model = Create(session); var option = await Open(model, 0);
        var oldRead = model.LoadInboxImagePreviewAsync(option);
        var oldRequest = Assert.Single(session.Requests);
        model.ReleaseInboxImagePreview(option);
        var newRead = model.LoadInboxImagePreviewAsync(option);
        Assert.True(oldRequest.Token.IsCancellationRequested);
        Assert.True(option.IsPreviewLoading);
        first.SetResult(Ready()); await oldRead;
        Assert.True(option.IsPreviewLoading);
        Assert.Null(option.PreviewSource);
        Assert.False(session.Requests[1].Token.IsCancellationRequested);
        second.SetResult(Ready()); await newRead;
        Assert.True(option.HasPreview); Assert.False(option.IsPreviewLoading);
        Assert.Equal(2, session.Requests.Count);
    }

    [Fact]
    public async Task RowReplacementInTheSameConversationRejectsAnOldPendingResult()
    {
        var delayed = NewPreview();
        var session = new PreviewSession { Preview = (_, _, _, _) => delayed.Task };
        using var model = Create(session); var old = await Open(model, 0);
        var oldRead = model.LoadInboxImagePreviewAsync(old);
        model.RefreshInboxCommand.Execute(null); await model.InboxRefreshTask;
        var current = Assert.Single(Assert.Single(model.InboxMessages).AttachmentOptions);
        Assert.NotSame(old, current);
        delayed.SetResult(Ready()); await oldRead;
        Assert.Null(old.PreviewSource); Assert.Null(current.PreviewSource);
        Assert.False(old.IsPreviewLoading); Assert.False(current.IsPreviewLoading);
    }

    [Fact]
    public async Task ReleasingAPreviewFreesTheRowBitmapAndAllowsAFreshLoad()
    {
        var session = new PreviewSession(); using var model = Create(session);
        var option = await Open(model, 0);
        await model.LoadInboxImagePreviewAsync(option); Assert.True(option.HasPreview);
        model.ReleaseInboxImagePreview(option);
        Assert.Null(option.PreviewSource); Assert.True(option.NeedsPreview);
        await model.LoadInboxImagePreviewAsync(option);
        Assert.True(option.HasPreview); Assert.Equal(2, session.Requests.Count);
    }

    [Fact]
    public void DecoderRejectsOversizeOrEmptyCopiesAndFreezesAValidSmallPng()
    {
        Assert.Throws<InvalidDataException>(() => MainWindowViewModel.DecodeInboxPreview([]));
        Assert.Throws<InvalidDataException>(() => MainWindowViewModel.DecodeInboxPreview(new byte[2 * 1024 * 1024 + 1]));
        Assert.Throws<InvalidDataException>(() => MainWindowViewModel.DecodeInboxPreview(CreatePng(1025, 1)));
        var bitmap = MainWindowViewModel.DecodeInboxPreview(Png.Value);
        Assert.True(bitmap.IsFrozen); Assert.Equal(24, bitmap.PixelWidth); Assert.Equal(12, bitmap.PixelHeight);
    }

    private static TaskCompletionSource<QqImagePreview> NewPreview() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static QqImagePreview Ready() => new(Png.Value.ToArray(), QqImagePreviewState.Ready, "");
    private static MainWindowViewModel Create(PreviewSession session) => new(new LocalMessageQueryService(new EmptyStore()),
        session.Catalog.Select(item => new GroupOptionViewModel(item)),
        new TimeRangeViewModel(At, At.AddDays(1), TimeZoneInfo.Utc, allowSampleFallback: false), liveSession: session);
    private static async Task<InboxAttachmentOption> Open(MainWindowViewModel model, int conversation)
    {
        model.ActiveConversation = model.Groups[conversation]; await model.InboxRefreshTask;
        return Assert.Single(Assert.Single(model.InboxMessages).AttachmentOptions);
    }

    private sealed class EmptyStore : IMessageQueryStore
    { public IReadOnlyList<CanonicalMessage> SnapshotMessages() => []; }
    private sealed class NoImportWorkspace : IAttachmentWorkspace, IExplicitAttachmentGrantStore
    {
        internal int Calls;
        public Task<AttachmentDocumentInfo> ImportLocalAsync(string path, CancellationToken cancellationToken = default)
        { Calls++; throw new InvalidOperationException("Preview cannot import attachments."); }
        public IReadOnlyList<AiEvidence> ReadEvidence(IReadOnlyList<string> ids, CancellationToken cancellationToken = default)
        { Calls++; throw new InvalidOperationException("Preview cannot read AI evidence."); }
        public AttachmentTextUnit ReadUnit(string id, int unit) { Calls++; throw new InvalidOperationException(); }
        public void GrantLibrarySelection(string id) { Calls++; throw new InvalidOperationException(); }
        public void RevokeLibrarySelection(string id) { Calls++; }
        public void ClearLibrarySelections() { Calls++; }
    }
    private sealed class PreviewSession : IConversationDesktopSession, IDesktopQqImageSession
    {
        internal IReadOnlyList<DesktopGroup> Catalog { get; } = Enumerable.Range(1, 2).Select(index =>
        {
            var identity = new ConversationRef("55555", ConversationKind.Group, (20000 + index).ToString());
            return new DesktopGroup(identity.ScopeKey, "合成群 " + index, new(identity, "合成群 " + index));
        }).ToArray();
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public event Action<DesktopSessionStatus>? StatusChanged { add { } remove { } }
        public event Action<IReadOnlyList<DesktopGroup>>? CatalogChanged { add { } remove { } }
        internal int ConnectCalls;
        internal int ClearCalls;
        internal int PauseCalls;
        internal List<PreviewRequest> Requests { get; } = [];
        internal Func<string, string, int, CancellationToken, Task<QqImagePreview>> Preview { get; set; } = (_, _, _, _) => Task.FromResult(Ready());
        public IReadOnlyList<DesktopGroup> GetCachedConversations() => Catalog;
        public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken cancellationToken)
        { ConnectCalls++; return Task.FromResult(Catalog); }
        public Task StartAllCollectionAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups, DateTimeOffset startUtcInclusive,
            DateTimeOffset endUtcExclusive, CancellationToken cancellationToken) => Task.CompletedTask;
        public void StopCollection() { }
        public Task<DesktopInboxPage> ReadInboxPageAsync(string scopeKey, string? olderCursor, CancellationToken cancellationToken)
        {
            var conversation = Catalog.Single(item => item.GroupId == scopeKey).Conversation!.Identity;
            var message = new CanonicalMessage(MessageIdentity.CreateStableNative(scopeKey, "synthetic-image-row"),
                scopeKey, "合成群", "30001", "合成成员", At, At, At,
                [new(0, MessageElementKind.Image, "[图片]")], conversation);
            return Task.FromResult(new DesktopInboxPage([message], null));
        }
        public Task<QqImagePreview> ReadQqImagePreviewAsync(string conversationId, string messageId, int elementPosition,
            CancellationToken cancellationToken = default)
        { Requests.Add(new(conversationId, messageId, elementPosition, cancellationToken)); return Preview(conversationId, messageId, elementPosition, cancellationToken); }
        public void ClearQqImagePreviews() => ClearCalls++;
        public void PauseQqImagePreviews() => PauseCalls++;
    }
    private sealed record PreviewRequest(string Conversation, string Message, int Position, CancellationToken Token);
    private static byte[] CreatePng(int width, int height)
    {
        byte[]? bytes = null; Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var pixels = new byte[width * height * 4];
                for (var index = 0; index < pixels.Length; index += 4) pixels[index + 3] = 255;
                var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = new MemoryStream(); encoder.Save(output); bytes = output.ToArray();
            }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        if (failure is not null) throw failure;
        return bytes!;
    }
}
