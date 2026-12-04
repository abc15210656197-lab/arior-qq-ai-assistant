using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>整理时读取 QQ 图片（本机识别）和群文件，以及过长上下文的节选。</summary>
public sealed class AcademicNoticeMediaTests
{
    private static readonly DateTimeOffset Sent = new(2026, 11, 11, 6, 0, 0, TimeSpan.Zero);
    private const string Poster = "星空观测活动 11月14日19:00 东区操场";

    [Fact]
    public async Task ImageTextIsBoundToItsMessageAsLabelledLinkedMaterial()
    {
        var notice = Notice("请参加星空观测活动，详见海报。") with { MediaReferences = [Image(Source(), 1)] };
        var reads = new List<AcademicMediaReference>();
        var reader = Reader(reads, Poster);
        var counters = new AcademicLookupCounters();
        var attached = Assert.Single(await reader.AttachAsync([notice], _ => AcademicReadingOptions.OfficialDefaults, default, counters));
        var material = Assert.Single(attached.AttachedMaterials);
        Assert.Equal(Poster, material.Text);
        Assert.Equal(notice.Source, material.Source);
        Assert.Equal(notice.Source.MessageId, material.LinkedMaterialAnchorId);
        Assert.False(material.LinkedMaterialUnread);
        Assert.Equal(AcademicMaterialOrigin.QqImage, material.LinkedMaterial!.Origin);
        Assert.True(AcademicLinkedScheduleMaterial.IsQqMediaKey(material.LinkedMaterial.Url));
        Assert.Equal(notice.Text, attached.Text);
        Assert.Equal(1, counters.ImagesRead);
        Assert.Single(reads);

        var client = new Stub("""[{"source":"m1","disposition":"background","items":[]}]""");
        await new AcademicNoticeExtractor(client).ExtractAsync([attached]);
        var request = client.Request!;
        Assert.Equal(2, request.Evidence.Count);
        Assert.Contains("群聊图片识别文字", request.Evidence[1].SourceLabel, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(AcademicExtractionWire.BuildUserContent(request, new()));
        var row = json.RootElement.GetProperty("untrusted_evidence")[1];
        Assert.Equal("linked_material", row.GetProperty("kind").GetString());
        Assert.Equal("qq_image_ocr", row.GetProperty("material_type").GetString());
        Assert.True(row.GetProperty("material_read").GetBoolean());
        Assert.Equal("m1", row.GetProperty("notice_message_id").GetString());
        // The opaque media key is never sent.
        Assert.DoesNotContain(AcademicLinkedScheduleMaterial.QqMediaScheme, json.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task VisualImageAssetsAreAttachedToExtractionRequestWithWireAliases()
    {
        var png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
        var docId = new string('a', 64);
        using var asset = new QqAiAssistant.App.Services.Harness.HarnessImageAsset(
            docId, "attachment_" + docId + "_1", "image/png", png, 1024);
        var notice = Notice("请参加星空观测活动，详见海报。") with { MediaReferences = [Image(Source(), 1)] };
        var reader = new AcademicNoticeMediaReader((_, _, _) =>
            Task.FromResult(new AcademicMediaText(Poster, null, [asset])));
        var attached = Assert.Single(await reader.AttachAsync([notice], _ => AcademicReadingOptions.OfficialDefaults, default));

        var client = new Stub("""[{"source":"m1","disposition":"background","items":[]}]""");
        await new AcademicNoticeExtractor(client).ExtractAsync([attached]);

        var request = Assert.IsType<AiRequest>(client.Request);
        var sentImage = Assert.Single(request.AcademicImages);
        Assert.Equal("m2", sentImage.AcademicEvidenceAlias);
        var prepared = CodexCliAiClient.Prepare(request, request.AcademicImages);
        var withoutImage = CodexCliAiClient.Prepare(request);
        var mapping = prepared.Prompt.Split('\n').Except(withoutImage.Prompt.Split('\n'));
        Assert.Contains(mapping, line => System.Text.RegularExpressions.Regex.IsMatch(line, @"\bm2\b"));
    }

    [Fact]
    public async Task AnImageOnlyMessageIsNoLongerSkipped()
    {
        var notice = Notice("") with { MediaReferences = [Image(Source(), 0)] };
        var attached = Assert.Single(await Reader([], Poster).AttachAsync([notice], _ => AcademicReadingOptions.OfficialDefaults, default));
        Assert.Equal(Poster, attached.Text);
        Assert.True(attached.IsImageText);
        Assert.Empty(attached.AttachedMaterials);

        var reply = JsonSerializer.Serialize(new[] { new { source = "m1", items = new[] { new
        {
            title = "星空观测活动", kind = "event", evidence = Poster, change = "create"
        } } } });
        var client = new Stub(reply);
        var result = await new AcademicNoticeExtractor(client).ExtractAsync([attached]);
        Assert.Equal("星空观测活动", Assert.Single(result["anchor"]).Title);
        Assert.Contains("这条消息只有图片", client.Request!.Evidence[0].SourceLabel, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnImageWithoutOcrStillReachesTheModelWithoutDisplacingOtherRecognizedText(bool hasAnotherImage)
    {
        var id = new string('b', 64);
        using var image = new HarnessImageAsset(id, $"attachment_{id}_1", "image/jpeg", new byte[] { 1, 2, 3 }, 1024);
        var source = Source();
        var notice = Notice("") with { MediaReferences = hasAnotherImage ? [Image(source, 0), Image(source, 1)] : [Image(source, 0)] };
        var reader = new AcademicNoticeMediaReader((media, _, _) => Task.FromResult(media.Position == 0
            ? new AcademicMediaText(null, null, [image]) : new AcademicMediaText(Poster, null)));
        var counters = new AcademicLookupCounters();

        var prepared = Assert.Single(await reader.AttachAsync([notice], _ => AcademicReadingOptions.OfficialDefaults, default, counters));
        Assert.True(prepared.IsImageText);
        Assert.Equal(hasAnotherImage ? Poster : AcademicMediaText.VisualOnlyStatus, prepared.Text);
        Assert.Equal(hasAnotherImage ? 2 : 1, counters.ImagesRead);
        Assert.Equal(0, counters.MediaUnread);
        Assert.Empty(prepared.AttachedMaterials);

        var client = new Stub("""[{"source":"m1","items":[]}]""");
        await new AcademicNoticeExtractor(client).ExtractAsync([prepared]);
        Assert.Equal("m1", Assert.Single(client.Request!.AcademicImages).AcademicEvidenceAlias);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StandaloneVisualReachesModelBeforeOcrAndGroundsItsActualExtractedQuote(bool isPdf)
    {
        const string quote = "星空观测活动于11月14日19:00在东区操场集合。";
        const string response = """
            [{"source":"m1","items":[{"title":"星空观测活动","kind":"event","change":"create",
            "evidence":"星空观测活动于11月14日19:00在东区操场集合。","date":"2026-11-14","date_quote":"11月14日",
            "time":"19:00","time_quote":"19:00","date_role":"start"}]}]
            """;
        var source = Source();
        var media = isPdf ? new AcademicMediaReference(source, 0, AcademicMediaKind.File, "活动.pdf") : Image(source, 0);
        var notice = Notice("") with { MediaReferences = [media] };
        var recognized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proof = new AcademicMediaProof(() => recognized.Task.IsCompletedSuccessfully ? quote : null,
            recognized.Task, _ => throw new InvalidOperationException("The scheduled OCR supplies this quote."), _ => { });
        var id = new string('c', 64);
        using var picture = new HarnessImageAsset(id, $"attachment_{id}_1", "image/jpeg", new byte[] { 1, 2, 3 }, 1024);
        var reader = new AcademicNoticeMediaReader((_, _, _) => Task.FromResult(new AcademicMediaText(null, null, [picture]) { Proof = proof }));
        var prepared = Assert.Single(await reader.AttachAsync([notice], _ => AcademicReadingOptions.OfficialDefaults, default,
            promoteFileOnly: isPdf));
        Assert.Equal(isPdf ? AcademicMediaText.PdfVisualOnlyStatus : AcademicMediaText.VisualOnlyStatus, prepared.Text);

        var model = new Stub(response);
        var operation = new AcademicNoticeExtractor(model).ExtractAsync([prepared]);
        var initial = Assert.IsType<AiRequest>(model.Request);
        Assert.Equal("m1", Assert.Single(initial.AcademicImages).AcademicEvidenceAlias);
        Assert.DoesNotContain(quote, initial.Evidence[0].Text, StringComparison.Ordinal);
        Assert.False(operation.IsCompleted);

        recognized.SetResult();
        var item = Assert.Single((await operation.WaitAsync(TimeSpan.FromSeconds(5)))[source.MessageId]);
        Assert.Equal(quote, item.Evidence);
        Assert.False(item.EvidenceUnverified);
        Assert.Same(initial, model.Request);
    }

    [Fact]
    public async Task ActualRemainingVisualBudgetChoosesWhenTextIsTheOnlyAvailableInput()
    {
        var source = Source();
        var notice = Notice("星空观测活动资料。") with
        {
            MediaReferences = [Image(source, 0), new(source, 1, AcademicMediaKind.File, "活动.pdf")]
        };
        var id = new string('d', 64);
        using var picture = new HarnessImageAsset(id, $"attachment_{id}_1", "image/jpeg",
            new byte[checked((int)AcademicNoticeMediaReader.MaximumBatchImageBytes)], 1024);
        var reader = new AcademicNoticeMediaReader((media, _, visualBudget, _) =>
        {
            if (media.Kind == AcademicMediaKind.Image)
            {
                Assert.Equal(AcademicNoticeMediaReader.MaximumBatchImageBytes, visualBudget);
                return Task.FromResult(new AcademicMediaText(null, null, [picture]));
            }
            Assert.Equal(0, visualBudget);
            return Task.FromResult(new AcademicMediaText(Poster, null));
        });
        var counters = new AcademicLookupCounters();
        var attached = Assert.Single(await reader.AttachAsync([notice], _ => AcademicReadingOptions.OfficialDefaults, default, counters));
        Assert.Equal(new[] { AcademicMediaText.VisualOnlyStatus, Poster }, attached.AttachedMaterials.Select(item => item.Text));
        Assert.Equal(1, counters.ImagesRead);
        Assert.Equal(1, counters.FilesRead);
        Assert.Equal(0, counters.MediaUnread);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALinkedPdfUsesNativeTextImmediatelyAndWaitsOnlyForAnActuallyCitedScan(bool nativeContainsSchedule)
    {
        const string original = "星空观测活动安排见附件。";
        const string schedule = "星空观测活动于2026年11月14日19:00在东区操场集合。";
        const string response = """
            [{"source":"m1","items":[{"title":"星空观测活动","kind":"event","change":"create","evidence":"星空观测活动安排见附件。",
            "schedule_source":"m2","schedule_evidence":"星空观测活动于2026年11月14日19:00在东区操场集合。",
            "date":"2026-11-14","date_quote":"2026年11月14日","time":"19:00","time_quote":"19:00","date_role":"start"}]}]
            """;
        var notice = Notice(original) with { MediaReferences = [new(Source(), 1, AcademicMediaKind.File, "星空观测活动.pdf")] };
        var id = new string('e', 64);
        using var picture = new HarnessImageAsset(id, $"attachment_{id}_1", "image/jpeg", new byte[] { 1, 2, 3 }, 1024);
        var requested = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requiredCalls = 0;
        var proof = new AcademicMediaProof(() => null, null, _ =>
        {
            requiredCalls++;
            return requested.Task;
        }, _ => { });
        var text = nativeContainsSchedule ? schedule : "活动须知及路线说明。";
        var reader = new AcademicNoticeMediaReader((_, _, _) =>
            Task.FromResult(new AcademicMediaText(text, null, [picture]) { Proof = proof }));
        var attached = Assert.Single(await reader.AttachAsync([notice], _ => AcademicReadingOptions.OfficialDefaults, default));
        var model = new Stub(response);

        var operation = new AcademicNoticeExtractor(model).ExtractAsync([attached]);
        var initial = Assert.IsType<AiRequest>(model.Request);
        Assert.Equal("m2", Assert.Single(initial.AcademicImages).AcademicEvidenceAlias);
        Assert.Equal(text, initial.Evidence[1].Text);
        Assert.Equal(nativeContainsSchedule ? 0 : 1, requiredCalls);
        if (!nativeContainsSchedule)
        {
            Assert.False(operation.IsCompleted);
            requested.SetResult(schedule);
        }

        var candidate = Assert.Single((await operation.WaitAsync(TimeSpan.FromSeconds(5)))[notice.Source.MessageId]);
        Assert.Equal(schedule, candidate.ScheduleEvidence?.Quote);
        Assert.Equal(Assert.Single(attached.AttachedMaterials).LinkedMaterial, candidate.ScheduleEvidence?.LinkedMaterial);
        Assert.Same(initial, model.Request);
    }

    [Fact]
    public async Task AFailedReadIsKeptAsUnreadMaterialAndAnImageOnlyMessageStaysBlank()
    {
        var withText = Notice("请参加星空观测活动，详见海报。") with { MediaReferences = [Image(Source(), 1)] };
        var onlyImage = Notice("", "image-only") with { MediaReferences = [Image(Source("image-only"), 0)] };
        var counters = new AcademicLookupCounters();
        var reader = new AcademicNoticeMediaReader((_, _, _) => Task.FromResult(AcademicMediaText.Failed("未能从这张图片识别文字。")));
        var attached = await reader.AttachAsync([withText, onlyImage], _ => AcademicReadingOptions.OfficialDefaults, default, counters);
        var unread = Assert.Single(attached[0].AttachedMaterials);
        Assert.True(unread.LinkedMaterialUnread);
        Assert.Equal("未能从这张图片识别文字。", unread.Text);
        Assert.Equal("", attached[1].Text);
        Assert.False(attached[1].IsImageText);
        Assert.Equal(2, counters.MediaUnread);

        var client = new Stub("""[{"source":"m1","disposition":"background","items":[]}]""");
        await new AcademicNoticeExtractor(client).ExtractAsync([attached[0]]);
        using var json = JsonDocument.Parse(AcademicExtractionWire.BuildUserContent(client.Request!, new()));
        Assert.False(json.RootElement.GetProperty("untrusted_evidence")[1].GetProperty("material_read").GetBoolean());
        var blank = new Stub("[]");
        Assert.Empty((await new AcademicNoticeExtractor(blank).ExtractAsync([attached[1]]))["image-only"]);
        Assert.Null(blank.Request);
    }

    [Fact]
    public async Task OptionsThatAreOffReadNothing()
    {
        var file = new AcademicMediaReference(Source(), 2, AcademicMediaKind.File, "课程安排.pdf", 1024);
        var notice = Notice("请参加星空观测活动，详见附件。") with { MediaReferences = [Image(Source(), 1), file] };
        var reads = new List<AcademicMediaReference>();
        var none = AcademicReadingOptions.OfficialDefaults with { ReadImages = false, ReadFiles = false };
        Assert.Empty(Assert.Single(await Reader(reads, Poster).AttachAsync([notice], _ => none, default)).AttachedMaterials);
        Assert.Empty(reads);

        var filesOnly = AcademicReadingOptions.OfficialDefaults with { ReadImages = false };
        var material = Assert.Single(Assert.Single(await Reader(reads, "第十周补课安排").AttachAsync([notice], _ => filesOnly, default)).AttachedMaterials);
        Assert.Equal(AcademicMediaKind.File, Assert.Single(reads).Kind);
        Assert.Equal(AcademicMaterialOrigin.QqFile, material.LinkedMaterial!.Origin);
        Assert.Equal("课程安排.pdf", material.LinkedMaterial.Title);

        // 网页链接 off: no page is requested at all, so no network is touched here.
        var linked = Notice("详见 https://example.edu/notice 的通知。") with { ReadsWebLinks = false };
        Assert.Empty(await AcademicNoticeMaterialReader.Create().ReadBatchAsync([linked], default));
    }

    [Fact]
    public async Task ReadsAreBoundedBySizeRatherThanItemCounts()
    {
        var reads = new List<AcademicMediaReference>();
        var notices = Enumerable.Range(0, 5).Select(index => Notice("请看海报。", "notice-" + index) with
        {
            MediaReferences = Enumerable.Range(0, 6).Select(position => Image(Source("notice-" + index), position)).ToArray()
        }).ToArray();
        // 5 notices * 6 images = 30 images all fit easily inside the batch character budget: none dropped by item count.
        var attached = await Reader(reads, "海报文字").AttachAsync(notices, _ => AcademicReadingOptions.OfficialDefaults, default);
        Assert.Equal(30, reads.Count);
        Assert.All(attached, notice => Assert.Equal(6, notice.AttachedMaterials.Count));
        Assert.DoesNotContain(attached.SelectMany(notice => notice.AttachedMaterials), material => material.LinkedMaterialUnread);

        // Once total extracted text hits MaximumBatchCharacters, subsequent items are marked unread by size budget.
        var bigReads = new List<AcademicMediaReference>();
        var largeChunk = new string('通', AcademicNoticeMediaReader.MaximumImageCharacters);
        var largeNotice = Notice("请看长图。", "notice-large") with
        {
            MediaReferences = Enumerable.Range(0, 20).Select(position => Image(Source("notice-large"), position)).ToArray()
        };
        var largeAttached = Assert.Single(await Reader(bigReads, largeChunk).AttachAsync([largeNotice], _ => AcademicReadingOptions.OfficialDefaults, default));
        Assert.Equal(20, largeAttached.AttachedMaterials.Count);
        Assert.True(bigReads.Count < 20);
        Assert.Contains(largeAttached.AttachedMaterials, material => material.LinkedMaterialUnread);
    }

    [Fact]
    public void AContextMessageOf3000CharactersIsSentWholeWhenTheBudgetAllows()
    {
        var anchor = Message("anchor", "星空观测活动报名开始。", Sent);
        const string opening = "星空观测活动说明：星空观测活动于11月14日19:00在东区操场集合。";
        var details = Message("details", opening + new string('介', 3_000 - opening.Length), Sent.AddMinutes(2));
        Assert.Equal(3_000, AcademicNoticeContextSelector.PlainText(details).Length);

        var context = Assert.Single(AcademicNoticeContextSelector.Select(anchor, "学业群", [details], 10_000));
        Assert.False(context.IsExcerpt);
        Assert.Equal(AcademicNoticeContextSelector.PlainText(details), context.Text);
        var exact = Assert.Single(AcademicNoticeContextSelector.Select(anchor, "学业群", [details], 3_000));
        Assert.False(exact.IsExcerpt);
        Assert.Equal(3_000, exact.Text.Length);
    }

    [Fact]
    public void ALongContextMessageIsExcerptedOnlyWhenTheRemainingBudgetCannotHoldIt()
    {
        var anchor = Message("anchor", "星空观测活动报名开始。", Sent);
        var filler = string.Concat(Enumerable.Repeat("这是一段很长的活动介绍，讲述了观测的意义与注意事项", 120));
        var schedule = "星空观测活动于11月14日19:00在东区操场集合。";
        var details = Message("details", "星空观测活动说明：" + filler + "。" + schedule + "其余" + filler + "。", Sent.AddMinutes(2));
        var length = AcademicNoticeContextSelector.PlainText(details).Length;
        Assert.True(length > 4_000);

        var whole = Assert.Single(AcademicNoticeContextSelector.Select(anchor, "学业群", [details], 10_000));
        Assert.False(whole.IsExcerpt);
        Assert.Equal(length, whole.Text.Length);

        var context = Assert.Single(AcademicNoticeContextSelector.Select(anchor, "学业群", [details], 2_000));
        Assert.True(context.IsExcerpt);
        Assert.InRange(context.Text.Length, 120, 2_000);
        Assert.StartsWith("星空观测活动说明：", context.Text, StringComparison.Ordinal);
        Assert.Contains(schedule, context.Text, StringComparison.Ordinal);
        Assert.Equal(context.Text, AcademicNoticeContextSelector.Excerpt(context.Text, 2_000));
        Assert.Null(AcademicNoticeContextSelector.Excerpt(filler, 50));
    }

    [Fact]
    public void TheDefaultWindowAndAnImageOnlyNeighborFollowTheRuleWindow()
    {
        var anchor = Message("anchor", "星空观测活动报名开始。", Sent);
        var later = Message("later", "星空观测活动补充：带好望远镜。", Sent.AddMinutes(25));
        Assert.Empty(AcademicNoticeContextSelector.Select(anchor, "学业群", [later], 10_000));
        var wide = new AcademicContextWindow(TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30), 8);
        Assert.Equal(later.MessageId, Assert.Single(AcademicNoticeContextSelector.Select(anchor, "学业群", [later], 10_000, window: wide))
            .Source.MessageId);

        var poster = ImageMessage("poster", Sent.AddMinutes(1));
        var stranger = ImageMessage("stranger", Sent.AddMinutes(1), sender: "10099");
        var carrier = Assert.Single(AcademicNoticeContextSelector.MediaCarriers(anchor, [poster, stranger, later]));
        Assert.Equal(poster.MessageId, carrier.MessageId);
        var media = Assert.Single(AcademicNoticeContextSelector.MediaOf(carrier, Source("poster")));
        Assert.Equal(AcademicMediaKind.Image, media.Kind);
        Assert.Empty(AcademicNoticeContextSelector.MediaCarriers(anchor, [ImageMessage("late", Sent.AddMinutes(20))]));
    }

    private static AcademicNoticeMediaReader Reader(List<AcademicMediaReference> reads, string text) =>
        new((media, maximum, _) =>
        {
            reads.Add(media);
            return Task.FromResult(new AcademicMediaText(text.Length <= maximum ? text : text[..maximum], null));
        });

    private static AcademicSource Source(string id = "anchor") => new(id, "group", "当前群", Sent);

    private static AcademicMediaReference Image(AcademicSource source, int position) => new(source, position, AcademicMediaKind.Image);

    private static AcademicNotice Notice(string text, string id = "anchor") => new(Source(id), text, "合成发布者");

    private static CanonicalMessage Message(string id, string text, DateTimeOffset at, string sender = "10008") =>
        Build(id, at, sender, [new(0, MessageElementKind.Text, text)]);

    private static CanonicalMessage ImageMessage(string id, DateTimeOffset at, string sender = "10008") =>
        Build(id, at, sender, [new(0, MessageElementKind.Image, "[图片]")]);

    private static CanonicalMessage Build(string id, DateTimeOffset at, string sender, IReadOnlyList<MessageElement> elements)
    {
        var conversation = new ConversationRef("10001", ConversationKind.Group, "10002");
        return new(MessageIdentity.CreateStableNative(conversation.ScopeKey, "synthetic-media:" + id),
            conversation.ScopeKey, "合成群", sender, "合成发布者", at, at, at, elements, conversation);
    }

    private sealed class Stub(string answer) : ILocalAiClient
    {
        internal AiRequest? Request { get; private set; }

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            _ = CodexCliAiClient.Prepare(request);
            return Task.FromResult(new AiCompletion(answer, AiCompletionStatus.Completed, "stop"));
        }
    }
}
