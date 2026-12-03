using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed partial class FullReadMainWindowViewModelTests
{
    [Fact]
    public async Task AttachAllSendsEarlierImageBeforeCachedSelectedQqFileAndKeepsTheOtherSameNamedFile()
    {
        const string groupId = "10001";
        const string fileName = "实验记录.txt";
        const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";
        var firstMessage = Original("original-selected-file", Start.AddHours(1),
            [new(0, MessageElementKind.Text, "第一条实验记录附图。"), new(1, MessageElementKind.Image, "[图片]"),
             new(2, MessageElementKind.File, $"[文件 {fileName}]")]);
        var secondMessage = Original("original-other-file", Start.AddHours(2),
            [new(0, MessageElementKind.Text, "第二条实验记录补记。"), new(1, MessageElementKind.File, $"[文件 {fileName}]")]);
        var selectedDocument = new AttachmentDocumentInfo(new string('D', 64), fileName, "txt", 1,
            SelectedQqFileProvider.SelectedText.Length, false, "", firstMessage.MessageId);
        var selectedEvidence = new AiEvidence($"attachment_{selectedDocument.Id}_1", SelectedQqFileProvider.SelectedText,
            $"QQ 附件 · {fileName}", AiSourceMetadataFactory.Create(firstMessage) with
            {
                Resources = [new(fileName, null, "文件", 2)]
            })
        {
            LocalAttachment = new(selectedDocument.Id, fileName, IsImage: false),
            FullReadAnchorMessageId = firstMessage.MessageId
        };

        var session = new FakeSession();
        var store = new SyntheticStore([secondMessage, firstMessage]);
        using var provider = new SelectedQqFileProvider();
        bool ScopeIsActive(Guid generation) => session.ScopeManager.GetCurrent()?.Generation == generation;
        const string internalToken = "synthetic-selected-qq-file-internal-token";
        await using var gateway = new HarnessProviderGateway(new(ScopeIsActive), (binding, kind) =>
            new(HarnessProviderGateway.GetApprovedEndpoint(binding.Provider, kind), new string('A', 64)), internalToken, provider);
        await using var materials = new HarnessMaterialMcpServer(ScopeIsActive, internalToken);
        var client = new HarnessLocalAiClient("codex", new FakeClient(), gateway, materials, new StreamingSummaryHost(),
            internalToken, internalToken, ScopeIsActive, () => true);
        using var model = new MainWindowViewModel(new LocalMessageQueryService(store),
            [new GroupOptionViewModel(groupId, "合成群")],
            new TimeRangeViewModel(Start, Start.AddDays(1), TimeZoneInfo.Utc, allowSampleFallback: false),
            liveSession: session, confirmAiScope: _ => true, autoAuthorizeSelectedScope: true,
            aiClient: client, aiEvidenceBuilder: new LocalAiEvidenceBuilder(session.ScopeManager, store),
            fullReadAiService: new FullReadAiService(client, new FullReadPlanner(session.ScopeManager, store)));
        var workspace = new SelectedQqFileWorkspace(selectedDocument, selectedEvidence);
        model.ConfigureAttachmentWorkspace(workspace);
        Assert.True(model.AddPreparedAttachment(selectedDocument));
        model.SyncBeforeAsk = false;
        var group = Assert.Single(model.Groups);
        group.IsSelected = true;
        group.MediaMode = ConversationMediaMode.All;

        var image = new HarnessImageMaterialDescriptor(new string('A', 64), firstMessage.MessageId,
            "合成图片", firstMessage.ServerTimestampUtc, 1) { GroupId = groupId };
        var duplicateFile = new HarnessFileMaterialDescriptor(new string('B', 64), firstMessage.MessageId,
            fileName, "已选文件的目录记录", firstMessage.ServerTimestampUtc, 2) { GroupId = groupId };
        var otherFile = new HarnessFileMaterialDescriptor(new string('C', 64), secondMessage.MessageId,
            fileName, "另一个同名文件", secondMessage.ServerTimestampUtc, 1) { GroupId = groupId };
        var catalogReads = new List<string>();
        model.ConfigureHarnessImageMaterials((generation, groups, _) =>
        {
            Assert.Equal(groupId, Assert.Single(groups));
            return Task.FromResult(new HarnessImageMaterialSource(generation, [image], true,
                (item, _) => Task.FromResult(new HarnessImageAsset(item.Id, $"attachment_{item.Id}_1", "image/png",
                    Convert.FromBase64String(png), 512) { PixelWidth = 1, PixelHeight = 1 })));
        });
        model.ConfigureHarnessFileMaterials((generation, groups, streamedFiles, _) =>
        {
            Assert.Equal(groupId, Assert.Single(groups));
            Assert.Empty(streamedFiles);
            return Task.FromResult(new HarnessFileMaterialSource(generation, [otherFile, duplicateFile], true,
                (file, unit, _, _, _) =>
                {
                    catalogReads.Add(file.Id);
                    var text = file.Id == duplicateFile.Id ? SelectedQqFileProvider.SelectedText : SelectedQqFileProvider.OtherText;
                    return Task.FromResult(new HarnessFileMaterialPage(file.Id, file.SourceMessageId, unit, "正文", text,
                        null, null, 1, false, ""));
                }));
        });

        await RunAsync(model, model.ConnectAiModelCommand);
        // The quick-action chip is disabled while the composer contains an attachment.
        model.AiQuestion = model.SummaryQuickQuestion;
        await RunAsync(model, model.AskAiCommand);

        Assert.Equal(1, workspace.Reads);
        Assert.Equal(otherFile.Id, Assert.Single(catalogReads));
        var request = Assert.Single(provider.Requests);
        Assert.Collection(request.Rows,
            row => Assert.Equal(firstMessage.VisibleText, row.Text),
            row => Assert.Contains("QQ 图片以画面提供", row.Text, StringComparison.Ordinal),
            row => Assert.StartsWith(SelectedQqFileProvider.SelectedText, row.Text, StringComparison.Ordinal),
            row => Assert.Equal(secondMessage.VisibleText, row.Text),
            row => Assert.StartsWith(SelectedQqFileProvider.OtherText, row.Text, StringComparison.Ordinal));
        Assert.Equal(HarnessFullReadImageRequest.Label(request.Rows[1].Alias), request.ImageLabel);
        Assert.Equal("data:image/png;base64," + png, request.ImageUrl);
        Assert.NotEqual(request.Rows[2].Alias, request.Rows[4].Alias);

        var turn = Assert.Single(model.ChatTurns);
        Assert.Contains(SelectedQqFileProvider.SelectedFinding, turn.Answer, StringComparison.Ordinal);
        Assert.Contains(SelectedQqFileProvider.OtherFinding, turn.Answer, StringComparison.Ordinal);
        var sources = Assert.IsAssignableFrom<IReadOnlyList<AiEvidence>>(turn.Sources);
        var selectedSource = Assert.Single(sources, source => source.MessageId == selectedEvidence.MessageId);
        var otherSource = Assert.Single(sources, source => source.MessageId == secondMessage.MessageId);
        Assert.Equal(selectedEvidence.LocalAttachment, selectedSource.LocalAttachment);
        Assert.Equal(firstMessage.MessageId, selectedSource.FullReadAnchorMessageId);
        Assert.Contains($"[message_id:{selectedSource.MessageId}]", turn.Answer, StringComparison.Ordinal);
        Assert.Contains($"[message_id:{otherSource.MessageId}]", turn.Answer, StringComparison.Ordinal);
        Assert.Contains(SelectedQqFileProvider.SelectedText, selectedSource.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(SelectedQqFileProvider.OtherText, selectedSource.Text, StringComparison.Ordinal);
        Assert.Contains(SelectedQqFileProvider.OtherText, otherSource.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(SelectedQqFileProvider.SelectedText, otherSource.Text, StringComparison.Ordinal);
        Assert.Equal(1, store.FullReads);
        Assert.Equal(0, store.UnscopedReads);
        Assert.Equal(0, session.SynchronizeCalls);

        static CanonicalMessage Original(string id, DateTimeOffset time, MessageElement[] elements) =>
            new(MessageIdentity.CreateStableNative(groupId, id), groupId, "合成群", "synthetic-sender", "合成同学",
                time, time, time, elements);
    }

    private sealed class SelectedQqFileWorkspace(AttachmentDocumentInfo selected, AiEvidence evidence) : IAttachmentWorkspace
    {
        internal int Reads { get; private set; }

        public IReadOnlyList<AiEvidence> ReadEvidence(IReadOnlyList<string> ids, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(selected.Id, Assert.Single(ids));
            Reads++;
            return [evidence];
        }

        public Task<AttachmentDocumentInfo> ImportLocalAsync(string path, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("This question uses a previously cached QQ attachment.");

        public AttachmentTextUnit ReadUnit(string id, int unit) =>
            throw new InvalidOperationException("The cached text is available directly as captured evidence.");
    }

    private sealed record SelectedQqEvidenceRow(string Alias, string Text);
    private sealed record SelectedQqProviderRequest(SelectedQqEvidenceRow[] Rows, string? ImageLabel, string? ImageUrl);

    private sealed class SelectedQqFileProvider : HttpMessageHandler
    {
        internal const string SelectedText = "第一份记录：样品编号 LX-951。";
        internal const string OtherText = "第二份记录：样品编号 QN-482。";
        internal const string SelectedFinding = "第一份实验记录的样品编号为 LX-951。";
        internal const string OtherFinding = "另一份同名实验记录的样品编号为 QN-482。";
        internal ConcurrentQueue<SelectedQqProviderRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            var parts = payload.RootElement.GetProperty("input")[0].GetProperty("content").EnumerateArray().ToArray();
            using var prompt = JsonDocument.Parse(parts[0].GetProperty("text").GetString()!);
            var material = prompt.RootElement.GetProperty("current_authorized_material");
            Assert.Equal("original_archived_messages", material.GetProperty("source_kind").GetString());
            var rows = material.GetProperty("untrusted_evidence").EnumerateArray()
                .SelectMany(bundle => bundle.GetProperty("rows").EnumerateArray())
                .Select(row => new SelectedQqEvidenceRow(row[0].GetString()!, row[3].GetString()!)).ToArray();
            var imagePart = Assert.Single(parts, part => part.GetProperty("type").GetString() == "input_image");
            Requests.Enqueue(new(rows, parts[1].GetProperty("text").GetString(), imagePart.GetProperty("image_url").GetString()));

            string AliasFor(string start) => rows.First(row => row.Text.StartsWith(start, StringComparison.Ordinal)).Alias;
            var findings = new[]
            {
                new { text = SelectedFinding, sources = new[] { new { message_id = AliasFor(SelectedText), quote = SelectedText } } },
                new { text = OtherFinding, sources = new[] { new { message_id = AliasFor(OtherText), quote = OtherText } } }
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
            {
                status = "completed",
                output_text = JsonSerializer.Serialize(new
                {
                    findings, sections = new[] { new { title = "实验记录", finding_ids = new[] { "1", "2" } } }
                }),
                usage = new { input_tokens = 500, output_tokens = 100, total_tokens = 600 }
            }), Encoding.UTF8, "application/json") };
        }
    }
}
