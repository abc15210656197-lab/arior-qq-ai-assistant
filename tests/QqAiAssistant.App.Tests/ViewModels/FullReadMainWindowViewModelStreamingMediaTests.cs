using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed partial class FullReadMainWindowViewModelTests
{
    [Fact]
    public async Task AskShowsSuccessfulAttachmentCountAndResetsItForTheNextQuestion()
    {
        var original = Message("media-round", "合成归档原文", Start.AddHours(1));
        using var test = new Fixture([original], harness: true);
        var vm = test.ViewModel;
        vm.SyncBeforeAsk = false;
        await PrepareAsync(test);
        vm.Groups[0].MediaMode = ConversationMediaMode.All;
        vm.ConfigureHarnessFileMaterials((generation, _) =>
            Task.FromResult(new HarnessFileMaterialSource(generation, [], true,
                (_, _, _, _, _) => throw new InvalidOperationException("The synthetic file catalog is empty."))));
        var timeout = TimeSpan.FromSeconds(5);

        for (var round = 1; round <= 2; round++)
        {
            var readyCount = round == 1 ? 1 : 0;
            var candidateCount = 1 + readyCount;
            var catalogStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowCatalog = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var archiveReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowArchiveRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockedReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finishRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            test.Store.BeforeFullRead = token =>
            {
                archiveReadStarted.TrySetResult();
                allowArchiveRead.Task.WaitAsync(token).GetAwaiter().GetResult();
            };
            var images = Enumerable.Range(0, candidateCount).Select(index =>
                new HarnessImageMaterialDescriptor(new string((char)('A' + index), 64), original.MessageId,
                    "合成群", original.ServerTimestampUtc, index) { GroupId = original.GroupId }).ToArray();
            vm.ConfigureHarnessImageMaterials(async (generation, groups, token) =>
            {
                Assert.Equal("10001", Assert.Single(groups));
                catalogStarted.TrySetResult();
                await allowCatalog.Task.WaitAsync(token);
                return new HarnessImageMaterialSource(generation, images, true, async (image, cancellation) =>
                {
                    if (readyCount > 0 && image == images[0])
                        return new HarnessImageAsset(image.Id, $"attachment_{image.Id}_1", "image/png", new byte[] { 1 }, 1);
                    blockedReadStarted.TrySetResult();
                    await finishRead.Task;
                    cancellation.ThrowIfCancellationRequested();
                    throw new InvalidOperationException("This fixture can only complete by cancellation.");
                });
            });
            vm.AiQuestion = $"合成问题 {round}";
            var operation = RunAsync(vm, vm.AskAiCommand);
            try
            {
                await catalogStarted.Task.WaitAsync(timeout);
                Assert.True(vm.ShowFullReadProgress);
                Assert.Equal("检查图片和文件目录", vm.AiStageLabel);
                Assert.Equal("已发送 0 批", vm.FullReadDispatchedBatchText);
                Assert.Equal("已解析附件 0 个", vm.FullReadParsedAttachmentText);
                allowCatalog.TrySetResult();
                await archiveReadStarted.Task.WaitAsync(timeout);
                Assert.Equal("读取所选归档", vm.AiStageLabel);
                Assert.Equal("已发送 0 批", vm.FullReadDispatchedBatchText);
                Assert.Equal("已解析附件 0 个", vm.FullReadParsedAttachmentText);
                allowArchiveRead.TrySetResult();
                await blockedReadStarted.Task.WaitAsync(timeout);
                using var phaseTimeout = new CancellationTokenSource(timeout);
                while (vm.FullReadParsedAttachmentText != $"已解析附件 {readyCount} 个")
                    await Task.Delay(20, phaseTimeout.Token);
                Assert.True(vm.ShowFullReadProgress);
                Assert.Equal("整理阅读材料", vm.AiStageLabel);
                Assert.Equal("已发送 0 批", vm.FullReadDispatchedBatchText);
                Assert.DoesNotContain(vm.AiLoadingSteps, row => row.Key is "media" or "plan");
            }
            finally
            {
                vm.CancelAiCommand.Execute(null);
                finishRead.TrySetResult();
                await operation;
            }
            Assert.False(vm.ShowFullReadProgress);
            Assert.True(vm.HasLastAiFailure);
            Assert.Empty(vm.AiLoadingSteps);
        }

        Assert.Equal(0, test.Client.CompletionCalls);
        Assert.Equal(0, test.Session.SynchronizeCalls);
    }

    [Fact]
    public async Task AttachAllSummarySendsFullBatchBeforeLaterGroupMediaIsReady()
    {
        const string groupA = "10001", groupB = "10002";
        const string providerId = "codex";
        const string modelId = LocalAiDefaults.PreferredModelId;
        var room = HarnessLocalAiClient.InputUtf8ByteLimit(providerId, new(Guid.Empty, modelId), default) -
            HarnessLocalAiClient.EngineOverheadBytes - HarnessProviderRequestPolicy.InputFramingReserve;
        var planningBudget = Math.Min(room,
            RequestTokenEstimator.PlanningInputTokenBudgetForWindow(HarnessModelContextPolicy.Window(providerId, modelId)));
        // Kana costs two planning tokens per character. Each original fills about
        // 60% of the actual budget, leaving room for its image and file.
        var capacityPadding = new string('あ', checked((int)(planningBudget * 3 / 10)));
        string[] notices = ["甲群原文：紫色样品放在三号柜。", "乙群原文：绿色样品放在四号柜。"];
        var originals = new[]
        {
            BudgetedMessage("offline-a", notices[0], Start.AddHours(1), groupA),
            BudgetedMessage("offline-b", notices[1], Start.AddHours(2), groupB)
        };
        string[] fileTexts = ["甲群附件正文：记录编号 LX-951。", "乙群附件正文：记录编号 QN-482。"];
        string[] pngs =
        [
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==",
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII="
        ];
        string[] imageIds = [new('A', 64), new('B', 64)];
        string[] fileIds = [new('C', 64), new('D', 64)];

        var session = new FakeSession();
        var store = new SyntheticStore(originals.Reverse().ToArray());
        var provider = new StreamingSummaryProvider(originals.Select(item => item.VisibleText).ToArray(), notices, fileTexts);
        bool ScopeIsActive(Guid generation) => session.ScopeManager.GetCurrent()?.Generation == generation;
        const string internalToken = "synthetic-streaming-summary-internal-token";
        await using var gateway = new HarnessProviderGateway(new(ScopeIsActive), (binding, kind) =>
            new(HarnessProviderGateway.GetApprovedEndpoint(binding.Provider, kind), new string('A', 64)), internalToken, provider);
        await using var materials = new HarnessMaterialMcpServer(ScopeIsActive, internalToken);
        var client = new HarnessLocalAiClient("codex", new FakeClient(), gateway, materials, new StreamingSummaryHost(),
            internalToken, internalToken, ScopeIsActive, () => true);
        using var model = new MainWindowViewModel(new LocalMessageQueryService(store),
            [new GroupOptionViewModel(groupA, "合成甲群"), new GroupOptionViewModel(groupB, "合成乙群")],
            new TimeRangeViewModel(Start, Start.AddDays(1), TimeZoneInfo.Utc, allowSampleFallback: false),
            liveSession: session, confirmAiScope: _ => true, autoAuthorizeSelectedScope: true,
            aiClient: client, aiEvidenceBuilder: new LocalAiEvidenceBuilder(session.ScopeManager, store),
            fullReadAiService: new FullReadAiService(client, new FullReadPlanner(session.ScopeManager, store)));

        var unlockSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstFileOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondImageLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondFileLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var selected = new[] { groupA, groupB };
        model.ConfigureHarnessImageMaterials((generation, groups, _) =>
        {
            Assert.Equal(selected, groups.Order(StringComparer.Ordinal));
            var items = originals.Select((item, index) => new HarnessImageMaterialDescriptor(imageIds[index], item.MessageId,
                "合成图片来源", item.ServerTimestampUtc, 1) { GroupId = item.GroupId }).ToArray();
            return Task.FromResult(new HarnessImageMaterialSource(generation, items, true, async (item, token) =>
            {
                var number = Array.IndexOf(imageIds, item.Id);
                if (number == 0)
                    await firstFileOpened.Task.WaitAsync(token);
                else
                {
                    await unlockSecond.Task.WaitAsync(token);
                    secondImageLoaded.TrySetResult();
                }
                return new(item.Id, "attachment_" + item.Id + "_1", "image/png", Convert.FromBase64String(pngs[number]), 512)
                { PixelWidth = 1, PixelHeight = 1 };
            }));
        });
        model.ConfigureHarnessFileMaterials((generation, groups, pdfs, _) =>
        {
            Assert.Equal(selected, groups.Order(StringComparer.Ordinal));
            Assert.Empty(pdfs);
            var items = originals.Select((item, index) => new HarnessFileMaterialDescriptor(fileIds[index], item.MessageId,
                $"sample-{index}.txt", "合成文件来源", item.ServerTimestampUtc, 2) { GroupId = item.GroupId }).ToArray();
            return Task.FromResult(new HarnessFileMaterialSource(generation, items, true,
                (item, unit, _, _, token) => ReadPageAsync(item, unit, token))
            {
                OpenFullReadFile = (item, _, _) =>
                {
                    if (item.Id == fileIds[0]) firstFileOpened.TrySetResult();
                    return Task.FromResult(new HarnessFileReadLease(
                        (unit, _, _, token) => ReadPageAsync(item, unit, token),
                        (_, _) => throw new InvalidOperationException("The synthetic file is plain text.")));
                }
            });

            async Task<HarnessFileMaterialPage> ReadPageAsync(HarnessFileMaterialDescriptor item, int unit, CancellationToken token)
            {
                var number = Array.IndexOf(fileIds, item.Id);
                if (number == 1)
                {
                    await unlockSecond.Task.WaitAsync(token);
                    secondFileLoaded.TrySetResult();
                }
                return new(item.Id, item.SourceMessageId, unit, "第一段", fileTexts[number], null, null, 1, false, "");
            }
        });
        foreach (var group in model.Groups)
        {
            group.IsSelected = true;
            group.MediaMode = ConversationMediaMode.All;
        }
        await RunAsync(model, model.ConnectAiModelCommand);
        Assert.Equal(LocalAiDefaults.PreferredModelId, model.SelectedAiModel);

        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = false;
        void NotifyCompletion(object? sender, EventArgs args)
        {
            if (model.CancelAiCommand.CanExecute(null)) started = true;
            else if (started) completed.TrySetResult();
        }
        model.CancelAiCommand.CanExecuteChanged += NotifyCompletion;
        try
        {
            Assert.True(model.SendSummaryQuestionCommand.CanExecute(null));
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new InlineContext());
            try { model.SendSummaryQuestionCommand.Execute(null); }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }

            var timeout = TimeSpan.FromSeconds(15);
            var arrival = await Task.WhenAny(provider.FirstOriginal.Task, completed.Task).WaitAsync(timeout);
            Assert.True(ReferenceEquals(arrival, provider.FirstOriginal.Task), model.LastAiFailureMessage);
            Assert.False(unlockSecond.Task.IsCompleted);
            Assert.False(secondImageLoaded.Task.IsCompleted);
            Assert.False(secondFileLoaded.Task.IsCompleted);
            var first = Assert.Single(provider.Originals);
            Assert.Equal(0, first.GroupIndex);
            Assert.Equal(pngs[0], first.Image);
            Assert.True(model.IsAiBusy);
            Assert.True(model.ShowFullReadProgress);
            Assert.Equal("已发送至第 1 批", model.FullReadDispatchedBatchText);
            using var phaseTimeout = new CancellationTokenSource(timeout);
            while (model.FullReadParsedAttachmentText != "已解析附件 2 个")
                await Task.Delay(20, phaseTimeout.Token);
            Assert.DoesNotContain(model.AiLoadingSteps, step => step.Key is "media" or "plan" or "read_parallel");

            unlockSecond.SetResult();
            await provider.SecondOriginal.Task.WaitAsync(timeout);
            while (model.FullReadParsedAttachmentText != "已解析附件 4 个")
                await Task.Delay(20, phaseTimeout.Token);
            Assert.Equal("已发送至第 2 批", model.FullReadDispatchedBatchText);
            provider.AllowSecondReply.SetResult();
            await completed.Task.WaitAsync(timeout);
            Assert.True(secondImageLoaded.Task.IsCompletedSuccessfully);
            Assert.True(secondFileLoaded.Task.IsCompletedSuccessfully);
            Assert.Equal(new[] { new StreamingSummaryRequest(0, pngs[0]), new StreamingSummaryRequest(1, pngs[1]) }, provider.Originals.ToArray());
            var turn = Assert.Single(model.ChatTurns);
            Assert.Equal(model.SummaryQuickQuestion, turn.Question);
            Assert.True(turn.Answer.IndexOf(StreamingSummaryProvider.FirstFinding, StringComparison.Ordinal) >= 0, turn.Answer);
            Assert.True(turn.Answer.IndexOf(StreamingSummaryProvider.SecondFinding, StringComparison.Ordinal) >
                turn.Answer.IndexOf(StreamingSummaryProvider.FirstFinding, StringComparison.Ordinal), turn.Answer);
            var evidence = Assert.IsAssignableFrom<IReadOnlyList<AiEvidence>>(turn.Sources);
            Assert.Equal(originals.Select(item => item.MessageId), evidence.Select(item => item.MessageId));
            for (var index = 0; index < originals.Length; index++)
            {
                var original = originals[index];
                var source = Assert.Single(evidence, item => item.MessageId == original.MessageId);
                var metadata = Assert.IsType<AiSourceMetadata>(source.Metadata);
                Assert.Equal(original.GroupId, metadata.GroupId);
                Assert.Contains(metadata.Resources, resource => resource is { Kind: "image", ElementPosition: 1 });
                Assert.Contains(metadata.Resources, resource => resource is { Kind: "file", ElementPosition: 2 });
                Assert.Contains(original.VisibleText, source.Text, StringComparison.Ordinal);
                Assert.Contains(fileTexts[index], source.Text, StringComparison.Ordinal);
            }
            Assert.Equal(2, turn.MediaReceipt?.SentQqImages);
            Assert.Equal(2, turn.MediaReceipt?.ReturnedFileTextPages);
            Assert.Equal(1, store.FullReads);
            Assert.Equal(0, store.UnscopedReads);
            Assert.Equal(0, session.ConnectCalls);
            Assert.Equal(0, session.SynchronizeCalls);
        }
        finally
        {
            if (model.CancelAiCommand.CanExecute(null)) model.CancelAiCommand.Execute(null);
            unlockSecond.TrySetResult();
            provider.AllowSecondReply.TrySetResult();
            model.CancelAiCommand.CanExecuteChanged -= NotifyCompletion;
        }

        CanonicalMessage BudgetedMessage(string id, string notice, DateTimeOffset time, string group) =>
            new(MessageIdentity.CreateStableNative(group, id), group, "合成群", "synthetic-student", "合成同学",
                time, time, time,
                [
                    new(0, MessageElementKind.Text, notice),
                    .. capacityPadding.Chunk(60_000).Select((part, index) =>
                        new MessageElement(index + 1, MessageElementKind.Text, new string(part)))
                ]);
    }

    private sealed record StreamingSummaryRequest(int GroupIndex, string Image);

    private sealed class StreamingSummaryProvider(string[] originalTexts, string[] notices, string[] fileTexts) : HttpMessageHandler
    {
        internal const string FirstFinding = "甲群记录了紫色样品的存放位置和编号。";
        internal const string SecondFinding = "乙群记录了绿色样品的存放位置和编号。";
        internal TaskCompletionSource FirstOriginal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource SecondOriginal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource AllowSecondReply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ConcurrentQueue<StreamingSummaryRequest> Originals { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            var input = body.RootElement.GetProperty("input");
            var content = input.ValueKind == JsonValueKind.String ? input : input[0].GetProperty("content");
            var parts = content.ValueKind == JsonValueKind.Array ? content.EnumerateArray().ToArray() : [];
            using var prompt = JsonDocument.Parse(parts.Length == 0 ? content.GetString()! : parts[0].GetProperty("text").GetString()!);
            var material = prompt.RootElement.GetProperty("current_authorized_material");
            var evidence = material.GetProperty("untrusted_evidence");
            object reply;
            if (material.GetProperty("source_kind").GetString() == "original_archived_messages")
            {
                var rows = evidence.EnumerateArray().SelectMany(group => group.GetProperty("rows").EnumerateArray()).ToArray();
                var original = Assert.Single(rows, row => originalTexts.Contains(row[3].GetString()!, StringComparer.Ordinal));
                var index = Array.IndexOf(originalTexts, original[3].GetString()!);
                var file = Assert.Single(rows, row => row[3].GetString()!.StartsWith(fileTexts[index], StringComparison.Ordinal));
                var image = Assert.Single(rows, row => row[3].GetString()!.Contains("QQ 图片以画面提供", StringComparison.Ordinal));
                Assert.Equal(3, rows.Length);
                Assert.Equal(HarnessFullReadImageRequest.Label(image[0].GetString()!), parts[1].GetProperty("text").GetString());
                var url = Assert.Single(parts, part => part.GetProperty("type").GetString() == "input_image").GetProperty("image_url").GetString()!;
                Assert.StartsWith("data:image/png;base64,", url, StringComparison.Ordinal);
                Originals.Enqueue(new(index, url[(url.IndexOf(',') + 1)..]));
                if (index == 0) FirstOriginal.TrySetResult();
                else
                {
                    SecondOriginal.TrySetResult();
                    await AllowSecondReply.Task.WaitAsync(token);
                }
                reply = new
                {
                    findings = new[] { new { text = index == 0 ? FirstFinding : SecondFinding, sources = new[]
                    {
                        new { message_id = original[0].GetString(), quote = (string?)notices[index] },
                        new { message_id = image[0].GetString(), quote = (string?)null },
                        new { message_id = file[0].GetString(), quote = (string?)fileTexts[index] }
                    } } },
                    sections = Array.Empty<object>()
                };
            }
            else
            {
                var ids = evidence.EnumerateArray().Select(item =>
                {
                    using var finding = JsonDocument.Parse(item.GetProperty("text").GetString()!);
                    return finding.RootElement.GetProperty("finding_id").GetString();
                }).ToArray();
                reply = new { sections = new[] { new { title = "样品记录", finding_ids = ids } } };
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
            {
                status = "completed", output_text = JsonSerializer.Serialize(reply),
                usage = new { input_tokens = 500, output_tokens = 100, total_tokens = 600 }
            }), Encoding.UTF8, "application/json") };
        }
    }

    private sealed class StreamingSummaryHost : IHarnessRuntimeHost
    {
        public Task<IHarnessEngineClient> StartAsync(HarnessRuntimeConfiguration configuration, CancellationToken token = default) =>
            Task.FromResult<IHarnessEngineClient>(new StreamingSummaryEngine(configuration));
        public Task SaveCheckpointAsync(string id, IHarnessEngineClient engine, CancellationToken token = default) => Task.CompletedTask;
        public Task<string?> ReadDerivedMemoryAsync(string key, CancellationToken token = default) => Task.FromResult<string?>(null);
        public Task SaveDerivedMemoryAsync(string key, string memory, CancellationToken token = default) => Task.CompletedTask;
    }

    private sealed class StreamingSummaryEngine(HarnessRuntimeConfiguration configuration) : IHarnessEngineClient
    {
        public Task StartAsync(ReadOnlyMemory<byte> restoredCheckpoint = default, CancellationToken token = default) => Task.CompletedTask;
        public Task<string> CreateSessionAsync(string title, CancellationToken token = default) => Task.FromResult("ses_" + Guid.NewGuid().ToString("N"));
        public async Task<HarnessEngineAnswer> PromptAsync(string sessionId, string messageId, string provider, string model,
            IReadOnlyList<object> parts, string instructions, string? variant = null, IProgress<HarnessEngineProgress>? progress = null,
            CancellationToken token = default)
        {
            var prompt = JsonSerializer.SerializeToElement(parts)[0].GetProperty("text").GetString();
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(configuration.GatewayBaseUri, "responses"))
            {
                Content = new StringContent(JsonSerializer.Serialize(new { model, input = prompt, stream = false }), Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", configuration.DummyBearerToken);
            request.Headers.Add("x-opencode-session-id", sessionId);
            request.Headers.Add("x-qqai-user-message-id", messageId);
            using var response = await http.SendAsync(request, token);
            response.EnsureSuccessStatusCode();
            using var result = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
            return new(result.RootElement.GetProperty("output_text").GetString()!, "stop");
        }
        public Task AdmitAsync(string sessionId, string messageId, string provider, string model, IReadOnlyList<object> parts,
            string instructions, string? variant = null, CancellationToken token = default) => Task.CompletedTask;
        public Task<HarnessEngineAnswer> CompactAsync(string sessionId, string originMessageId, string provider, string model,
            IProgress<HarnessEngineProgress>? progress = null, CancellationToken token = default) => throw new InvalidOperationException();
        public Task AbortAsync(string sessionId, CancellationToken token = default) => Task.CompletedTask;
        public Task<byte[]> CheckpointAsync(CancellationToken token = default) => Task.FromResult(Array.Empty<byte>());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
