using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.Tests.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class AttachmentWorkflowTests
{
    [Fact]
    public async Task AcceptedQuestionIncludesTheSelectedAttachmentInFullReadAndClearsTheDraft()
    {
        var start = DateTimeOffset.Parse("2026-10-26T00:00:00Z");
        var store = new Store(); var session = new Session(); var client = new Client(); var workspace = new Workspace();
        using var model = new MainWindowViewModel(new LocalMessageQueryService(store), [new GroupOptionViewModel("10001", "合成群")],
            new TimeRangeViewModel(start, start.AddDays(1), TimeZoneInfo.Utc), liveSession: session,
            confirmAiScope: _ => true, autoAuthorizeSelectedScope: true, aiClient: client,
            aiEvidenceBuilder: new LocalAiEvidenceBuilder(session.ScopeManager, store),
            fullReadAiService: new FullReadAiService(client, new FullReadPlanner(session.ScopeManager, store)));
        model.SyncBeforeAsk = false;
        model.ConfigureAttachmentWorkspace(workspace);
        model.Groups[0].IsSelected = true;
        await ModelCatalogTestSupport.RefreshAsync(model);
        await model.AddLocalAttachmentsAsync([@"D:\synthetic\document.txt"]);
        model.AiQuestion = "总结附件";
        Assert.True(model.AskAiCommand.CanExecute(null));
        model.AskAiCommand.Execute(null);
        var request = await client.Received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("合成正文", Assert.Single(request.Evidence).Text);
        Assert.StartsWith("attachment_", request.Evidence[0].MessageId);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (model.IsAiBusy) await Task.Delay(5, deadline.Token);
        Assert.Empty(model.AiQuestion);
        var original = Assert.Single(model.ChatTurns);
        Assert.Contains("附件已读", original.Answer);
        Assert.True(FullReadReviewTestReply.IsExtraction(Assert.Single(client.Requests)));
        var evidenceReads = workspace.EvidenceReads;

        await model.ReviewAnswerAsync(original);

        var review = Assert.Single(client.Requests, item => item.IsEvidenceReview);
        FullReadReviewTestReply.AssertSameOriginals(request.Evidence, review.Evidence);
        Assert.Equal(2, client.Requests.Count);
        Assert.Equal(evidenceReads, workspace.EvidenceReads);
        var reviewed = Assert.Single(model.ChatTurns);
        Assert.Equal(original.TurnId, reviewed.TurnId);
        Assert.Equal(original.Answer, reviewed.Answer);
        Assert.True(reviewed.IsReviewed);
    }

    [Fact]
    public async Task ImportAndPreviewAreLocalAndNewChatClearsTheSelection()
    {
        using var model = Model(); var workspace = new Workspace(); model.ConfigureAttachmentWorkspace(workspace);
        await model.AddLocalAttachmentsAsync([@"D:\synthetic\document.txt"]);
        Assert.Single(model.AttachedDocuments);
        Assert.Equal(0, workspace.EvidenceReads);
        Assert.Contains("随问题", model.AttachmentStatus);
        Assert.Equal("合成正文", (await model.ReadAttachedUnitAsync(workspace.Info.Id, 1)).Text);
        Assert.Single(await model.ReadSelectedAttachmentEvidenceAsync());
        model.NewChatCommand.Execute(null);
        Assert.Empty(model.AttachedDocuments);
        Assert.Empty(model.AttachmentStatus);
    }

    [Fact]
    public async Task FailedImportShowsSafeErrorAndNeverAddsAnUnreadFile()
    {
        using var model = Model(); var workspace = new Workspace { Failure = new IOException("SECRET_PATH_AND_TOKEN") };
        model.ConfigureAttachmentWorkspace(workspace);
        await model.AddLocalAttachmentsAsync([@"D:\synthetic\document.txt"]);
        Assert.Empty(model.AttachedDocuments);
        Assert.Contains("未读取", model.AttachmentStatus);
        Assert.DoesNotContain("SECRET", model.AttachmentStatus);
        Assert.False(model.IsAttachmentBusy);
    }

    [Fact]
    public async Task RepeatedQqAttachmentSelectionKeepsTheSelectedState()
    {
        const string conversation = "10001";
        var start = DateTimeOffset.Parse("2026-10-26T00:00:00Z");
        var session = new Session();
        using var model = new MainWindowViewModel(new LocalMessageQueryService(new Store()),
            [new GroupOptionViewModel(conversation, "合成群")],
            new TimeRangeViewModel(start, start.AddDays(1), TimeZoneInfo.Utc), liveSession: session);
        model.ConfigureAttachmentWorkspace(new Workspace());
        var proposal = session.ScopeManager.Propose(new QueryScope([conversation], start, start.AddDays(1)));
        session.ScopeManager.Apply(proposal, session.ScopeManager.Confirm(proposal));
        var option = new InboxAttachmentOption("synthetic-message", 0, "合成附件.txt", conversationId: conversation);

        await model.PrepareQqAttachmentAsync(option);
        var selected = Assert.Single(model.AttachedDocuments);
        Assert.Contains("已选 1 个附件", model.AttachmentStatus);
        var selectedStatus = model.AttachmentStatus;

        await model.PrepareQqAttachmentAsync(option);

        Assert.Same(selected, Assert.Single(model.AttachedDocuments));
        Assert.Equal(selectedStatus, model.AttachmentStatus);
        Assert.False(model.IsAttachmentBusy);
    }

    [Fact]
    public async Task CancelOrNewChatCannotAddALateImport()
    {
        using var model = Model(); var completion = new TaskCompletionSource<AttachmentDocumentInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var workspace = new Workspace { Pending = completion.Task }; model.ConfigureAttachmentWorkspace(workspace);
        var import = model.AddLocalAttachmentsAsync([@"D:\synthetic\document.txt"]);
        Assert.True(model.IsAttachmentBusy);
        Assert.False(model.CanAddLocalAttachments);
        model.NewChatCommand.Execute(null);
        completion.SetResult(workspace.Info);
        await import;
        Assert.Empty(model.AttachedDocuments);
        Assert.False(model.IsAttachmentBusy);
    }

    [Fact]
    public async Task MissingParsedChunkStopsQuestionPreparationInsteadOfDroppingFile()
    {
        using var model = Model(); var workspace = new Workspace { Missing = true }; model.ConfigureAttachmentWorkspace(workspace);
        await model.AddLocalAttachmentsAsync([@"D:\synthetic\document.txt"]);
        var error = await Assert.ThrowsAsync<LocalAiException>(() => model.ReadSelectedAttachmentEvidenceAsync());
        Assert.Equal("attachment_unavailable", error.Code);
        Assert.Contains("未发送", model.AttachmentStatus);
    }

    [Fact]
    public async Task UnreadableSelectedPictureReportsTheLocalFailureWithoutCallingAModel()
    {
        var start = DateTimeOffset.Parse("2026-10-26T00:00:00Z");
        var store = new Store();
        var session = new Session();
        var client = new Client();
        using var model = new MainWindowViewModel(new LocalMessageQueryService(store), [new GroupOptionViewModel("10001", "合成群")],
            new TimeRangeViewModel(start, start.AddDays(1), TimeZoneInfo.Utc), liveSession: session,
            confirmAiScope: _ => true, autoAuthorizeSelectedScope: true, aiClient: client,
            aiEvidenceBuilder: new LocalAiEvidenceBuilder(session.ScopeManager, store),
            fullReadAiService: new FullReadAiService(client, new FullReadPlanner(session.ScopeManager, store)));
        model.SyncBeforeAsk = false;
        model.ConfigureAttachmentWorkspace(new Workspace { Info = new(new string('B', 64), "合成图.png", "png", 1, 4, true, "") });
        model.ConfigureHarnessImagePreparation((_, _) => throw new AttachmentReadException("image_unavailable", "SECRET_PATH"));
        model.Groups[0].IsSelected = true;
        await ModelCatalogTestSupport.RefreshAsync(model);
        await model.AddLocalAttachmentsAsync([@"D:\synthetic\image.png"]);
        model.AiQuestion = "看附加图片";
        Assert.True(model.AskAiCommand.CanExecute(null));
        model.AskAiCommand.Execute(null);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (model.IsAiBusy) await Task.Delay(5, deadline.Token);

        Assert.Contains("无法读取这张图片的画面", model.AiRuntimeStatus);
        Assert.DoesNotContain("SECRET_PATH", model.AiRuntimeStatus);
        Assert.True(model.HasRecoverableAiDraft);
        Assert.Empty(client.Requests);
    }

    private static MainWindowViewModel Model()
    {
        var start = DateTimeOffset.Parse("2026-10-26T00:00:00Z");
        return new(new LocalMessageQueryService(new Store()), [], new TimeRangeViewModel(start, start.AddDays(1), TimeZoneInfo.Utc));
    }
    private sealed class Store : IMessageQueryStore { public IReadOnlyList<CanonicalMessage> SnapshotMessages() => []; }
    private sealed class Session : ILiveDesktopSession, IDesktopQqAttachmentSession
    {
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public event Action<DesktopSessionStatus>? StatusChanged { add { } remove { } }
        public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<DesktopGroup>>([]);
        public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups, DateTimeOffset start, DateTimeOffset end, CancellationToken token) => Task.CompletedTask;
        public void StopCollection() { }
        public Task<AttachmentDocumentInfo> PrepareQqAttachmentAsync(Guid generation, string messageId, int elementPosition,
            CancellationToken cancellationToken = default)
        {
            ScopeManager.GetActive(generation);
            return Task.FromResult(new AttachmentDocumentInfo(new string('B', 64), "合成附件.txt", "txt", 1, 4, false, ""));
        }
    }
    private sealed class Client : ILocalAiClient
    {
        public TaskCompletionSource<AiRequest> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public System.Collections.Concurrent.ConcurrentQueue<AiRequest> Requests { get; } = new();
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken token = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new(LocalAiDefaults.PreferredModelId)]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken token = default)
        {
            Requests.Enqueue(request);
            Received.TrySetResult(request);
            if (request.IsEvidenceReview) return Task.FromResult(FullReadReviewTestReply.NoChanges(request));
            Assert.True(FullReadReviewTestReply.IsExtraction(request));
            return Task.FromResult(new AiCompletion(JsonSerializer.Serialize(new
            {
                findings = new[] { new { text = "附件已读", sources = new[] {
                    new { message_id = request.Evidence[0].MessageId, quote = request.Evidence[0].Text } } } },
                sections = Array.Empty<object>()
            }), AiCompletionStatus.Completed, "stop"));
        }
    }
    private sealed class Workspace : IAttachmentWorkspace
    {
        public AttachmentDocumentInfo Info { get; init; } = new(new string('A',64), "合成文件.txt", "txt", 1, 4, false, "");
        public Exception? Failure { get; init; }
        public Task<AttachmentDocumentInfo>? Pending { get; init; }
        public bool Missing { get; init; }
        public int EvidenceReads { get; private set; }
        public Task<AttachmentDocumentInfo> ImportLocalAsync(string path, CancellationToken cancellationToken = default) =>
            Failure is not null ? Task.FromException<AttachmentDocumentInfo>(Failure) : Pending ?? Task.FromResult(Info);
        public IReadOnlyList<AiEvidence> ReadEvidence(IReadOnlyList<string> ids, CancellationToken cancellationToken = default)
        { EvidenceReads++; return Missing ? [] : [new("attachment_" + Info.Id + "_1", "合成正文", "用户附件 · 合成文件 · 正文")]; }
        public AttachmentTextUnit ReadUnit(string id, int unit) => new(1, "正文", "合成正文");
    }
}
