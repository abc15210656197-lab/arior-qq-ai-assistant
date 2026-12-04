using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Tests.Services;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed partial class FullReadMainWindowViewModelTests
{
    [Fact]
    public async Task SpentRoutingAllowanceCannotBecomeAnUnlimitedSecondSession()
    {
        using var test = new Fixture(harness: true);
        await PrepareAsync(test);
        var vm = test.ViewModel;
        foreach (var group in vm.Groups) group.IsSelected = false;
        vm.EnableAutomaticChatRouting();
        vm.PublicWebEnabled = true;
        vm.ConfigureAiBudgetPreferences(AiQuestionBudgetSettings.MinimumTokenLimit, null);
        test.Client.CompletionHandler = (_, _) => Task.FromResult(new AiCompletion("""{"route":"web"}""", AiCompletionStatus.Completed, "stop"));
        vm.AiQuestion = "查询一条公开信息";
        await RunAsync(vm, vm.AskAiCommand);
        Assert.Single(test.Harness!.Questions);
        Assert.Single(test.Client.Requests);
        Assert.Empty(vm.ChatTurns);
        Assert.Contains("预算不足", vm.LastAiFailureMessage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnscopedRoutingHandsTheRemainingBudgetToOnlyTheSelectedInput(bool publicWeb)
    {
        using var test = new Fixture(harness: true);
        var vm = test.ViewModel;
        await PrepareAsync(test);
        foreach (var group in vm.Groups) group.IsSelected = false;
        vm.EnableAutomaticChatRouting();
        vm.ConfigureAiBudgetPreferences(1_000_000, null);
        vm.PublicWebEnabled = publicWeb;
        if (!publicWeb)
        {
            var workspace = new LocalMaterialWorkspace();
            vm.ConfigureAttachmentWorkspace(workspace);
            Assert.True(vm.AddPreparedAttachment(workspace.Info));
        }
        test.Client.CompletionHandler = (request, _) => Task.FromResult(new AiCompletion(request.IsChatRouting
            ? (publicWeb ? """{"route":"web"}""" : """{"route":"full"}""") : "合成回答", AiCompletionStatus.Completed, "stop"));
        vm.AiQuestion = publicWeb ? "请查询一份公开资料" : "解释附加的文档";
        await RunAsync(vm, vm.AskAiCommand);
        var turns = test.Harness!.Questions;
        Assert.Equal(2, turns.Count);
        Assert.Empty(turns[0].Options.ExplicitInputIds!);
        Assert.Equal(1_000_000, turns[0].Options.TokenLimit);
        Assert.Equal(999_985, turns[1].Options.TokenLimit);
        Assert.Equal(publicWeb, turns[1].Options.EnablePublicWeb);
        if (!publicWeb)
        {
            Assert.Single(turns[1].Options.ExplicitInputIds!);
            Assert.Equal("本机合成正文", Assert.Single(test.Client.Requests.Last().Evidence).Text);
        }
        var saved = Assert.Single(vm.ChatTurns);
        Assert.Equal(2, saved.ModelRequests);
        Assert.Equal(30, saved.TokenUsage?.TotalTokens);
        Assert.Equal(0, test.Store.FullReads);
        Assert.Equal(0, test.Harness.LegacyCalls);
    }

    [Fact]
    public async Task ALocalMaterialQuestionNeverInvokesQqImageOrFileCatalogFactoriesWithoutSelectedQqConversations()
    {
        using var test = new Fixture(harness: true); var workspace = new LocalMaterialWorkspace();
        test.ViewModel.ConfigureAttachmentWorkspace(workspace); test.ViewModel.SyncBeforeAsk = false;
        Assert.True(test.ViewModel.AddPreparedAttachment(workspace.Info));
        await ModelCatalogTestSupport.RefreshAsync(test.ViewModel);
        var localScope = new QueryScope(["synthetic-local-materials"], Start, Start.AddDays(1));
        var proposal = test.Session.ScopeManager.Propose(localScope);
        test.Session.ScopeManager.Apply(proposal, proposal.RequiresExplicitConsent ? test.Session.ScopeManager.Confirm(proposal) : null);
        var images = 0; var files = 0;
        test.ViewModel.ConfigureHarnessImageMaterials((_, _) => { images++; throw new InvalidOperationException("QQ image catalog must not be used for local material."); });
        test.ViewModel.ConfigureHarnessFileMaterials((_, _) => { files++; throw new InvalidOperationException("QQ file catalog must not be used for local material."); });
        test.ViewModel.AiQuestion = "总结本机附件"; Assert.Equal(0, test.ViewModel.SelectedCount); Assert.True(test.ViewModel.CanAskAi);
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        var original = Assert.Single(test.ViewModel.ChatTurns);
        Assert.Equal(1, test.Client.CompletionCalls);
        Assert.Equal(0, images); Assert.Equal(0, files);
        var question = Assert.Single(test.Harness!.Questions); Assert.Null(question.Options.ImageMaterials); Assert.Null(question.Options.FileMaterials);
        Assert.True(question.Disposed);
        var extraction = Assert.Single(test.Client.Requests);
        Assert.True(FullReadReviewTestReply.IsExtraction(extraction));
        Assert.Equal("本机合成正文", Assert.Single(extraction.Evidence).Text);

        await test.ViewModel.ReviewAnswerAsync(original);

        var reviewed = Assert.Single(test.ViewModel.ChatTurns);
        Assert.True(reviewed.IsReviewed);
        Assert.Equal(original.TurnId, reviewed.TurnId);
        var review = Assert.Single(test.Client.Requests, request => request.IsEvidenceReview);
        FullReadReviewTestReply.AssertSameOriginals(extraction.Evidence, review.Evidence);
        Assert.Equal(2, test.Client.CompletionCalls);
        var reviewQuestion = Assert.Single(test.Harness.Questions, item => !ReferenceEquals(item, question));
        Assert.True(reviewQuestion.Disposed);
        Assert.Equal(question.Options.ScopeGeneration, reviewQuestion.Options.ScopeGeneration);
        Assert.Null(reviewQuestion.Options.ImageMaterials);
        Assert.Null(reviewQuestion.Options.FileMaterials);
        Assert.Null(reviewQuestion.Options.ExplicitInputIds);
        Assert.False(reviewQuestion.Options.EnablePublicWeb);
        Assert.Equal(0, images);
        Assert.Equal(0, files);
        Assert.Equal(0, test.Harness.LegacyCalls);
        Assert.True(test.Session.ScopeManager.GetCurrent()!.Scope.HasSameCoverage(localScope)); AssertNoQqOperations(test);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("explicit-qq-pdf")]
    public async Task ExplicitScanSuppliesPagePixelsWithoutEnablingOtherFileTools(string? sourceMessageId)
    {
        using var test = new Fixture(harness: true);
        var info = new AttachmentDocumentInfo(new string('B', 64), "合成扫描件.pdf", "pdf", 1, 0, true,
            "图片型文档待阅读", sourceMessageId, IsStatusOnly: true);
        var workspace = new LocalMaterialWorkspace(info);
        test.ViewModel.ConfigureAttachmentWorkspace(workspace);
        test.ViewModel.SyncBeforeAsk = false;
        await ModelCatalogTestSupport.RefreshAsync(test.ViewModel);
        var localScope = new QueryScope(["synthetic-local-materials"], Start, Start.AddDays(1));
        var proposal = test.Session.ScopeManager.Propose(localScope);
        test.Session.ScopeManager.Apply(proposal, proposal.RequiresExplicitConsent ? test.Session.ScopeManager.Confirm(proposal) : null);
        Assert.True(test.ViewModel.AddPreparedAttachment(info));
        var calls = 0;
        var pageReads = 0;
        var sentVisual = false;
        var imageId = new string('D', 64);
        HarnessImageAsset ReadPage(int page)
        {
            Assert.Equal(1, page);
            pageReads++;
            return new(imageId, "attachment_" + imageId + "_1", "image/jpeg", new byte[] { 1, 2, 3 }, 200);
        }
        test.ViewModel.ConfigureHarnessFileMaterials((generation, mediaGroups, selected, _) =>
        {
            calls++;
            Assert.Empty(mediaGroups);
            Assert.Equal(info, Assert.Single(selected));
            return Task.FromResult(new HarnessFileMaterialSource(generation,
                [new(new string('C', 64), "attachment_" + info.Id + "_1", info.DisplayName, "选定的 PDF", Start, 0)
                    { IsExplicitAttachment = true }], true,
                (_, _, _, _, _) => throw new InvalidOperationException("not read"),
                (_, page, _) => Task.FromResult(ReadPage(page)))
            {
                OpenFullReadFile = (descriptor, vision, _) =>
                {
                    Assert.True(vision);
                    return Task.FromResult(new HarnessFileReadLease(
                        (unit, _, _, _) => Task.FromResult(new HarnessFileMaterialPage(descriptor.Id,
                            descriptor.SourceMessageId, unit, "第 1 页", "", null, null, 1, true, "") { VisualPageNumber = 1 }),
                        (page, _) => Task.FromResult(ReadPage(page))) { PdfPageCount = 1 });
                }
            });
        });
        test.Client.CompletionHandler = (request, _) =>
        {
            if (FullReadReviewTestReply.IsExtraction(request))
            {
                var scoped = Assert.Single(test.Harness!.Questions).Options.FullReadImageLookup;
                var source = Assert.Single(request.Evidence, item => item.Text.Contains("以画面提供", StringComparison.Ordinal));
                Assert.NotNull(scoped?.Invoke(source.MessageId));
                Assert.Equal(info.Id, source.LocalAttachment?.DocumentId);
                sentVisual = true;
            }
            return Task.FromResult(CompletionFor(request));
        };
        Assert.False(test.ViewModel.SelectionHasMediaAssociation);
        test.ViewModel.AiQuestion = "看一下这个 PDF";
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.Equal(1, calls);
        Assert.Equal(1, pageReads);
        Assert.True(sentVisual);
        var question = Assert.Single(test.Harness!.Questions);
        Assert.Null(question.Options.ImageMaterials);
        Assert.Null(question.Options.FileMaterials);
        AssertNoQqOperations(test);
    }

    [Fact]
    public async Task AttachmentOnlyQuestionSuppliesScanPagesWithoutAnActiveQqScope()
    {
        using var test = new Fixture(harness: true);
        var model = test.ViewModel;
        var info = new AttachmentDocumentInfo(new string('B', 64), "合成扫描件.pdf", "pdf", 1, 0,
            true, "文字识别待完成", IsStatusOnly: true) { PdfPageCount = 2, PendingOcrId = Guid.NewGuid() };
        model.ConfigureAttachmentWorkspace(new LocalMaterialWorkspace(info));
        var pages = new List<int>();
        model.ConfigureSelectedPdfVisualOpen((document, _) =>
        {
            Assert.Equal(info.Id, document.Id);
            return Task.FromResult(new HarnessFileReadLease(
                (_, _, _, _) => throw new InvalidOperationException("Scan has no text to read."),
                (page, _) =>
                {
                    pages.Add(page);
                    var id = new string(page == 1 ? 'C' : 'D', 64);
                    return Task.FromResult(new HarnessImageAsset(id, $"attachment_{id}_1", "image/jpeg", new byte[] { 1 }, 100));
                }) { PdfPageCount = 2 });
        });
        await ModelCatalogTestSupport.RefreshAsync(model);
        Assert.Null(test.Session.ScopeManager.GetCurrent());
        Assert.True(model.AddPreparedAttachment(info));
        model.AiQuestion = "读一下附件";
        test.Client.CompletionHandler = (request, _) =>
        {
            var session = Assert.Single(test.Harness!.Questions);
            Assert.Equal(request.Evidence.Select(item => item.MessageId), session.Options.Assets!.Select(image => image.SourceEvidenceId));
            Assert.All(request.Evidence, item => Assert.Equal(info.Id, item.LocalAttachment?.DocumentId));
            return Task.FromResult(new AiCompletion("读到扫描页。", AiCompletionStatus.Completed, "stop"));
        };

        await RunAsync(model, model.AskAiCommand);

        Assert.Equal([1, 2], pages);
        Assert.Equal("读到扫描页。", model.AiAnswer);
        AssertNoQqOperations(test);
    }

    [Fact]
    public async Task ComposerSendsRetainedPictureAndAnswersWhileOcrIsStillBlocked()
    {
        var ocr = new FileLibraryWorkspaceIntegrationTests.GatedWorkspaceOcr();
        var worker = new BackgroundAttachmentOcr();
        using var retained = new FileLibraryWorkspaceIntegrationTests.Fixture(new LocalAttachmentParser(ocr), worker);
        await using var stopWorker = worker;
        using var test = new Fixture(harness: true);
        var model = test.ViewModel;
        model.ConfigureAttachmentWorkspace(retained.Workspace);
        model.ConfigureHarnessImagePreparation(retained.Library.PrepareImageAssetsAsync);
        await ModelCatalogTestSupport.RefreshAsync(model);
        Assert.Null(test.Session.ScopeManager.GetCurrent());
        var source = retained.Input("clipboard-screenshot.png", Convert.FromBase64String(FileLibraryWorkspaceIntegrationTests.TinyPng));
        var timeout = TimeSpan.FromSeconds(20);
        await model.AddLocalAttachmentsAsync([source]).WaitAsync(timeout);
        var attachment = Assert.Single(model.AttachedDocuments);
        await ocr.Entered.Task.WaitAsync(timeout);
        Assert.True(attachment.Info.IsOcrPending);
        model.AiQuestion = "看这张截图";
        test.Client.CompletionHandler = (request, _) =>
        {
            Assert.False(ocr.Release.Task.IsCompleted);
            var image = Assert.Single(Assert.Single(test.Harness!.Questions).Options.Assets!);
            Assert.Equal(attachment.Id, image.Id);
            Assert.Equal("image/jpeg", image.MimeType);
            Assert.Equal((1, 1), (image.PixelWidth, image.PixelHeight));
            Assert.Equal(new byte[] { 0xff, 0xd8 }, image.EncodedBytes.Span[..2].ToArray());
            var evidence = Assert.Single(request.Evidence);
            Assert.Equal(image.SourceEvidenceId, evidence.MessageId);
            Assert.False(evidence.LocalAttachmentHasText);
            return Task.FromResult(new AiCompletion("收到截图画面。", AiCompletionStatus.Completed, "stop"));
        };

        await RunAsync(model, model.AskAiCommand).WaitAsync(timeout);

        Assert.Equal("收到截图画面。", model.AiAnswer);
        Assert.True(retained.Workspace.RequireInfo(attachment.Id).IsOcrPending);
        Assert.False(ocr.Release.Task.IsCompleted);
        ocr.Release.TrySetResult();
    }

    [Theory]
    [InlineData(ConversationMediaMode.None)]
    [InlineData(ConversationMediaMode.OnDemand)]
    [InlineData(ConversationMediaMode.All)]
    public async Task TheConversationIconDecidesHowSelectedConversationImagesAndFilesAreProvided(ConversationMediaMode mode)
    {
        var associated = mode != ConversationMediaMode.None;
        using var test = new Fixture(harness: true);
        var imageGroups = new List<IReadOnlySet<string>>(); var fileGroups = new List<IReadOnlySet<string>>();
        test.ViewModel.ConfigureHarnessImageMaterials((generation, groups, _) =>
        {
            imageGroups.Add(groups);
            return Task.FromResult(new HarnessImageMaterialSource(generation, [], true, (_, _) => throw new InvalidOperationException("not read")));
        });
        test.ViewModel.ConfigureHarnessFileMaterials((generation, groups, _, _) =>
        {
            fileGroups.Add(groups);
            return Task.FromResult(new HarnessFileMaterialSource(generation, [], true, (_, _, _, _, _) => throw new InvalidOperationException("not read")));
        });
        // The synthetic groups are not official, so they start off.
        Assert.All(test.ViewModel.Groups, group => Assert.False(group.IsMediaAssociated));
        test.ViewModel.Groups[0].MediaMode = mode;
        await PrepareAsync(test);
        Assert.True(test.ViewModel.SelectedCount > 0);
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        var question = Assert.Single(test.Harness!.Questions);
        Assert.Equal(associated ? 1 : 0, imageGroups.Count);
        Assert.Equal(associated ? 1 : 0, fileGroups.Count);
        if (associated)
        {
            Assert.Equal(new[] { test.ViewModel.Groups[0].GroupId }, Assert.Single(imageGroups));
            Assert.Equal(new[] { test.ViewModel.Groups[0].GroupId }, Assert.Single(fileGroups));
        }
        Assert.Equal(mode == ConversationMediaMode.OnDemand, question.Options.ImageMaterials is not null);
        Assert.Equal(mode == ConversationMediaMode.OnDemand, question.Options.FileMaterials is not null);
        Assert.Equal(mode == ConversationMediaMode.All, question.Options.FullReadImageLookup is not null);
    }

    private sealed class LocalMaterialWorkspace(AttachmentDocumentInfo? info = null) : IAttachmentWorkspace
    {
        internal AttachmentDocumentInfo Info { get; } = info ?? new(new string('A', 64), "合成笔记.txt", "txt", 1, 6, false, "");
        public Task<AttachmentDocumentInfo> ImportLocalAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(Info);
        public IReadOnlyList<AiEvidence> ReadEvidence(IReadOnlyList<string> ids, CancellationToken cancellationToken = default) =>
            [new("attachment_" + Info.Id + "_1", "本机合成正文", "用户选择的本机附件")
            {
                LocalAttachment = new(Info.Id, Info.DisplayName, IsImage: false),
                LocalAttachmentHasText = !Info.IsStatusOnly
            }];
        public AttachmentTextUnit ReadUnit(string id, int unit) => new(1, "正文", "本机合成正文");
    }
    [Fact]
    public async Task HarnessLifecycleUsesBoundQuestionAndSavesAllUsageIncludingOlderDialogueCompaction()
    {
        using var test = new Fixture(harness: true);
        // Long enough that not every earlier turn fits the history allowance, so the older ones are compacted.
        var history = new HarnessHistory(12, answerCharacters: 60_000);
        test.ViewModel.ConfigureChatHistory(history);
        await test.ViewModel.HistoryRefreshTask;
        test.ViewModel.OpenSelectedHistoryCommand.Execute(null);
        await test.ViewModel.HistoryRefreshTask;
        await PrepareAsync(test);
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        var facade = test.Harness!;
        var question = Assert.Single(facade.Questions);
        Assert.InRange(question.Older.Count, 1, 11);
        var extraction = Assert.Single(test.Client.Requests);
        Assert.True(FullReadReviewTestReply.IsExtraction(extraction));
        Assert.InRange(extraction.ConversationTurns.Count, 1, 12 - question.Older.Count);
        Assert.Equal(5_000_000, question.Options.TokenLimit);
        Assert.True(question.Disposed);
        Assert.Equal(0, facade.LegacyCalls);
        var original = Assert.Single(test.ViewModel.ChatTurns, turn => turn.Question == "课程的具体要求是什么？");
        Assert.Equal(105, original.TokenUsage!.TotalTokens);
        Assert.Equal(105, history.LastSaved!.TokenUsage!.TotalTokens);
        Assert.Equal(2, history.LastSaved.ModelRequests);
        Assert.Equal(2, history.LastSaved.UsageReportedRequests);
        Assert.Equal(15, test.ViewModel.ContextUsedTokens);
        Assert.False(test.ViewModel.ContextUsageIsEstimated);

        await test.ViewModel.ReviewAnswerAsync(original);

        var review = Assert.Single(test.Client.Requests, request => request.IsEvidenceReview);
        Assert.Equal(extraction.ConversationTurns, review.ConversationTurns);
        var reviewQuestion = Assert.Single(facade.Questions, item => !ReferenceEquals(item, question));
        Assert.Empty(reviewQuestion.Older);
        Assert.True(reviewQuestion.Disposed);
        var reviewed = Assert.Single(test.ViewModel.ChatTurns, turn => turn.Question == original.Question);
        Assert.True(reviewed.IsReviewed);
        Assert.Equal(original.TurnId, reviewed.TurnId);
        var saved = Assert.IsType<ChatHistoryTurn>(history.LastSaved);
        Assert.Equal(original.TurnId, saved.TurnId);
        Assert.Equal(120, saved.TokenUsage!.TotalTokens);
        Assert.Equal(3, saved.ModelRequests);
        Assert.Equal(3, saved.UsageReportedRequests);
        Assert.Equal(0, facade.LegacyCalls);
        AssertNoQqOperations(test);
    }

    [Fact]
    public async Task OptionalPersistenceFailureIsSavedAlongsideTheCompletedAnswer()
    {
        using var test = new Fixture(harness: true);
        var history = new HarnessHistory(0);
        test.ViewModel.ConfigureChatHistory(history);
        await test.ViewModel.HistoryRefreshTask;
        await PrepareAsync(test);
        test.Harness!.Notice = HarnessLocalAiClient.CachePersistenceNotice;
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        Assert.Equal(ChatHistoryTurnStatus.Completed, history.LastSaved!.Status);
        Assert.Contains(HarnessLocalAiClient.CachePersistenceNotice, history.LastSaved.EvidenceNotice);
        Assert.Single(test.ViewModel.ChatTurns);
        Assert.True(Assert.Single(test.Harness.Questions).Disposed);
    }

    [Fact]
    public async Task QueuedProgressCannotReplaceTheFinalPersistenceNoticeBeforeHistoryIsSaved()
    {
        // Run on an isolated worker so this context never replaces the test runner's.
        await Task.Run(async () =>
        {
            var previous = SynchronizationContext.Current;
            var context = new DeferredFullReadProgressContext();
            SynchronizationContext.SetSynchronizationContext(context);
            try
            {
                using var test = new Fixture(harness: true);
                var history = new HarnessHistory(0);
                test.ViewModel.ConfigureChatHistory(history);
                await test.ViewModel.HistoryRefreshTask;
                await PrepareAsync(test);
                test.Harness!.Notice = HarnessLocalAiClient.CachePersistenceNotice;
                var drained = false;
                var deliveredWhileBusy = false;
                ChatHistoryTurnStatus? historyStatusAtDelivery = null;
                test.ViewModel.PropertyChanged += (_, args) =>
                {
                    if (drained || args.PropertyName != nameof(test.ViewModel.AiEvidenceNotice) ||
                        !test.ViewModel.AiEvidenceNotice.Contains(HarnessLocalAiClient.CachePersistenceNotice, StringComparison.Ordinal)) return;
                    drained = true;
                    deliveredWhileBusy = test.ViewModel.IsAiBusy;
                    historyStatusAtDelivery = history.LastSaved?.Status;
                    // Deliver the already-posted reports exactly when the final
                    // notice has been set, while the question is still busy.
                    context.DeliverProgress();
                };

                var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var started = false;
                EventHandler finished = (_, _) =>
                {
                    if (test.ViewModel.IsAiBusy) started = true;
                    else if (started) completed.TrySetResult();
                };
                test.ViewModel.CancelAiCommand.CanExecuteChanged += finished;
                try
                {
                    // The shared RunAsync helper deliberately installs an inline
                    // context; invoke this question directly to retain our queue.
                    Assert.True(test.ViewModel.AskAiCommand.CanExecute(null));
                    test.ViewModel.AskAiCommand.Execute(null);
                    await completed.Task.WaitAsync(TimeSpan.FromSeconds(20));
                }
                finally { test.ViewModel.CancelAiCommand.CanExecuteChanged -= finished; }

                Assert.True(drained);
                Assert.True(deliveredWhileBusy);
                Assert.Equal(ChatHistoryTurnStatus.Pending, historyStatusAtDelivery);
                Assert.True(context.DeliveredReports > 0, "The regression must actually deliver queued progress.");
                Assert.Contains(HarnessLocalAiClient.CachePersistenceNotice, test.ViewModel.AiEvidenceNotice);
                Assert.Contains(HarnessLocalAiClient.CachePersistenceNotice, history.LastSaved!.EvidenceNotice);
                Assert.DoesNotContain("全量阅读进度：", history.LastSaved.EvidenceNotice);
                Assert.Equal(ChatHistoryTurnStatus.Completed, history.LastSaved.Status);
            }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
        });
    }

    private sealed class DeferredFullReadProgressContext : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _reports = new();
        internal int DeliveredReports { get; private set; }
        public override void Post(SendOrPostCallback callback, object? state)
        {
            if (state is FullReadProgress) { _reports.Enqueue((callback, state)); return; }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var previous = Current;
                SetSynchronizationContext(this);
                try { callback(state); }
                finally { SetSynchronizationContext(previous); }
            });
        }
        internal void DeliverProgress()
        {
            while (_reports.TryDequeue(out var report))
            {
                DeliveredReports++;
                report.Callback(report.State);
            }
        }
    }

    [Theory]
    [InlineData(HarnessBudgetState.BudgetExceeded)]
    [InlineData(HarnessBudgetState.UsageUnknown)]
    public async Task WrappedEngineFailureStillReportsTheRootQuestionAccounting(HarnessBudgetState failure)
    {
        using var test = new Fixture(harness: true);
        var history = new HarnessHistory(0);
        test.ViewModel.ConfigureChatHistory(history);
        await test.ViewModel.HistoryRefreshTask;
        await PrepareAsync(test);
        test.Harness!.Failure = failure;
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        Assert.Empty(test.ViewModel.ChatTurns);
        Assert.Equal(ChatHistoryTurnStatus.Interrupted, history.LastSaved!.Status);
        Assert.Equal(120, history.LastSaved.TokenUsage!.TotalTokens);
        Assert.Equal(2, history.LastSaved.ModelRequests);
        Assert.Equal(1, history.LastSaved.UsageReportedRequests);
        Assert.Contains(failure == HarnessBudgetState.UsageUnknown ? "未确定" : "总预算不足", test.ViewModel.WorkspaceNoticeMessage);
        Assert.DoesNotContain("synthetic internal", test.ViewModel.WorkspaceNoticeMessage);
        Assert.True(Assert.Single(test.Harness.Questions).Disposed);
    }

    [Fact]
    public async Task ChangingTheNextRangeLetsTheBoundQuestionFinishAndKeepsTheOriginalRangeInHistory()
    {
        using var test = new Fixture(harness: true);
        var history = new HarnessHistory(0);
        test.ViewModel.ConfigureChatHistory(history);
        await test.ViewModel.HistoryRefreshTask;
        await PrepareAsync(test);

        var originalScope = test.Session.ScopeManager.GetCurrent()!.Scope;
        var entered = new TaskCompletionSource<AiRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<AiCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Client.CompletionHandler = (request, _) => entered.TrySetResult(request)
            ? release.Task : Task.FromResult(CompletionFor(request));
        var operation = RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        var captured = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        test.ViewModel.TimeRange.SetRange(Start.AddHours(2), Start.AddHours(12));
        var tokenWasCancelled = test.Client.LastCompletionToken.IsCancellationRequested;
        var question = Assert.Single(test.Harness!.Questions);
        var wasDisposed = question.Disposed;
        release.SetResult(CompletionFor(captured));
        await operation;
        await test.ViewModel.ChatHistorySaveTask;

        Assert.False(tokenWasCancelled);
        Assert.False(wasDisposed);
        Assert.True(question.Disposed);
        Assert.Single(test.ViewModel.ChatTurns);
        Assert.Equal(ChatHistoryTurnStatus.Completed, history.LastSaved!.Status);
        Assert.True(originalScope.HasSameCoverage(history.LastSaved.Scope!.ToQueryScope()));
        Assert.Equal(0, test.Harness.LegacyCalls);
        AssertNoQqOperations(test);
    }

    [Fact]
    public async Task ExplicitlyRevokingScopeCancelsAndDisposesTheBoundQuestion()
    {
        using var test = new Fixture(harness: true);
        await PrepareAsync(test);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Client.CompletionHandler = async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        };
        var operation = RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        test.ViewModel.RevokeCommand.Execute(null);
        await operation;
        Assert.Empty(test.ViewModel.ChatTurns);
        Assert.True(Assert.Single(test.Harness!.Questions).Disposed);
        Assert.Equal(0, test.Harness.LegacyCalls);
        AssertNoQqOperations(test);
    }

    private sealed class FakeHarnessFacade(FakeClient client) : ILocalAiClient, IHarnessQuestionLifecycle
    {
        internal List<FakeHarnessQuestion> Questions { get; } = [];
        internal int LegacyCalls;
        internal string? Notice;
        internal HarnessBudgetState? Failure;
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) => client.GetModelsAsync(cancellationToken);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        { LegacyCalls++; throw new InvalidOperationException("Catalog facade cannot complete."); }
        public Task<IHarnessQuestionSession> BeginQuestionAsync(HarnessQuestionOptions options, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var question = new FakeHarnessQuestion(client, options, this);
            Questions.Add(question);
            return Task.FromResult<IHarnessQuestionSession>(question);
        }
    }

    private sealed class FakeHarnessQuestion(FakeClient client, HarnessQuestionOptions options, FakeHarnessFacade facade) : IHarnessQuestionSession
    {
        internal HarnessQuestionOptions Options => options;
        internal bool Disposed;
        internal IReadOnlyList<AiConversationTurn> Older = [];
        private int _calls;
        private long _used;
        private long? _latestContext;
        private HarnessBudgetState _state = HarnessBudgetState.Open;
        public HarnessQuestionBudgetStatus BudgetStatus => new(_state, options.TokenLimit,
            _used == 0 ? null : new(_used - 10, 10, _used), _calls, _state is HarnessBudgetState.BudgetExceeded or HarnessBudgetState.UsageUnknown ? 1 : _calls,
            0, _state == HarnessBudgetState.UsageUnknown ? 9000 : 0, 9000)
            { ScopeGeneration = options.ScopeGeneration, ContextWindowTokens = 1_000_000, CurrentContextTokens = _latestContext };
        public string? DerivedConversationMemory { get; private set; }
        public string? PersistenceNotice => facade.Notice;
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) => client.GetModelsAsync(cancellationToken);
        public long GetInputUtf8ByteUpperBound(AiRequest request) => 8192 + request.Evidence.Sum(item => (long)item.Text.Length * 4);
        public Task<string?> CompactHistoryAsync(IReadOnlyList<AiConversationTurn> olderHistory, CancellationToken cancellationToken = default)
        {
            Older = olderHistory; _calls++; _used += 90; _latestContext = 90;
            DerivedConversationMemory = "合成旧问答记忆";
            return Task.FromResult<string?>(DerivedConversationMemory);
        }
        public Task<AiCompletion> CompleteStreamingAsync(AiRequest request, IProgress<AiStreamingProgress>? progress = null,
            CancellationToken cancellationToken = default) => CompleteAsync(request, cancellationToken);
        public async Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            if (facade.Failure is { } state)
            { _state = state; _calls = 2; _used = 120; throw new LocalAiException("engine_model", "synthetic internal"); }
            var answer = await client.CompleteAsync(request, cancellationToken);
            _calls++; _used += 15; _latestContext = 15;
            return answer with { Usage = new(10, 5, 15) };
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class HarnessHistory(int count, int answerCharacters = 0) : IChatHistoryStore
    {
        private readonly int _count = count;
        private readonly ChatHistorySession _session = new(Guid.NewGuid().ToString("N"), "合成历史", Start, Start.AddHours(1), count);
        public string AccountId => "10001";
        internal ChatHistoryTurn? LastSaved;
        public IReadOnlyList<ChatHistorySession> ListSessions(int offset = 0, int count = 50) => [_session];
        public ChatHistoryPage ReadTurns(string sessionId, long? beforeSequence = null, int count = 50) => new(
            Enumerable.Range(0, Math.Min(count, _count)).Select(index => new ChatHistoryTurn(Guid.NewGuid().ToString("N"),
                "旧问题" + index, "旧答案" + index + new string('x', answerCharacters), "", "", "synthetic", [],
                ChatHistoryScope.Capture(AccountId, new QueryScope(["10001"], Start, Start.AddDays(1))),
                Start.AddSeconds(index), Start.AddSeconds(index + 1), 0, null, 0, 0, ChatHistoryTurnStatus.Completed)).ToArray(), null);
        public void SaveTurn(ChatHistorySession session, ChatHistoryTurn turn) => LastSaved = turn;
    }
}
