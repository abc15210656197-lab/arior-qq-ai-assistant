using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicWorkflowInputRegressionTests
{
    private const string Account = "10001";
    private const string Group = "10002";
    private const string OtherGroup = "10003";
    private static readonly DateTimeOffset Sent = new(2026, 11, 21, 7, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArchivedSourceKeepsImagesAndFilesWithOrWithoutACaption(bool caption)
    {
        var elements = new List<MessageElement>
        {
            new(0, MessageElementKind.Image, "[图片]"),
            new(1, MessageElementKind.File, "[文件 场地表.pdf]")
        };
        if (caption) elements.Add(new(2, MessageElementKind.Text, "请查看场地安排。"));
        var message = new CanonicalMessage(MessageIdentity.CreateStableNative(Group, "synthetic-media:notice"), Group, "合成通知群", "10008",
            "合成发布者", Sent, Sent, Sent, elements);
        var source = new AcademicSource(message.MessageId, Group, message.GroupDisplayName, Sent);
        var options = AcademicReadingOptions.OfficialDefaults;
        var notice = AcademicWorkflowController.CreateArchivedNotice(source, message, options);
        Assert.True(AcademicWorkflowController.HasReadableSource(notice, options));
        Assert.Equal(new[] { AcademicMediaKind.Image, AcademicMediaKind.File }, notice.MediaReferences.Select(media => media.Kind));

        var reader = new AcademicNoticeMediaReader((media, _, _) => Task.FromResult(new AcademicMediaText(
            media.Kind == AcademicMediaKind.Image ? "海报文字" : "场地表正文", null)));
        var prepared = Assert.Single(await reader.AttachAsync([notice], _ => options, default));
        Assert.Equal(caption ? "请查看场地安排。" : "海报文字", prepared.Text);
        Assert.Equal(!caption, prepared.IsImageText);
        Assert.Contains(prepared.AttachedMaterials, material => material.Text == "场地表正文");
        if (caption) Assert.Contains(prepared.AttachedMaterials, material => material.Text == "海报文字");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadablePdfWithoutCaptionProvidesTheSavedNoticeEvidence(bool singleItem)
    {
        const string pdfText = "观测活动定于11月24日19:00在东区操场举行。";
        var message = new CanonicalMessage(MessageIdentity.CreateStableNative(Group, "synthetic-media:pdf"), Group, "合成通知群", "10008",
            "合成发布者", Sent, Sent, Sent, [new(0, MessageElementKind.File, "[文件 活动安排.pdf]")]);
        var source = new AcademicSource(message.MessageId, Group, message.GroupDisplayName, Sent);
        var options = AcademicReadingOptions.OfficialDefaults;
        var notice = AcademicWorkflowController.CreateArchivedNotice(source, message, options);
        Assert.False(AcademicWorkflowController.HasReadableSource(notice, options));
        Assert.True(AcademicWorkflowController.HasReadableSource(notice, options, allowStandaloneFile: true));
        Assert.False(AcademicWorkflowController.HasReadableSource(notice, options with { ReadFiles = false }, allowStandaloneFile: true));
        var reads = 0;
        var reader = new AcademicNoticeMediaReader((media, _, _) =>
        {
            reads++;
            Assert.Equal("活动安排.pdf", media.FileName);
            return Task.FromResult(new AcademicMediaText(pdfText, null));
        });
        var automatic = Assert.Single(await reader.AttachAsync([notice], _ => options, default));
        Assert.Empty(automatic.Text);
        Assert.False(automatic.IsFileText);
        Assert.Empty(automatic.AttachedMaterials);
        Assert.Equal(0, reads);
        var prepared = Assert.Single(await reader.AttachAsync([notice], _ => options, default, promoteFileOnly: true));
        Assert.True(prepared.IsFileText);
        Assert.Equal(1, reads);
        if (singleItem) prepared = prepared with { RecheckTarget = new("event", "occurrence", "观测活动") };

        var model = new RecordingModel();
        var result = await new AcademicNoticeExtractor(model).ExtractAsync([prepared], recheckExisting: true);
        var evidence = Assert.Single(model.Request!.Evidence);
        Assert.Contains("本机读取的文件正文", evidence.SourceLabel, StringComparison.Ordinal);
        Assert.Equal(pdfText, Assert.Single(result[source.MessageId]).Evidence);
    }

    [Fact]
    public async Task ExhaustedAttachmentTextBudgetDefersAnImageOnlyNoticeWithoutMarkingItUnread()
    {
        var document = new AcademicSource("document", Group, "合成通知群", Sent);
        var image = new AcademicSource("image", Group, "合成通知群", Sent.AddMinutes(1));
        var notices = new AcademicNotice[]
        {
            new(document, "查看附件") { MediaReferences = [new(document, 0, AcademicMediaKind.File, "活动安排.pdf")] },
            new(image, "") { MediaReferences = [new(image, 0, AcademicMediaKind.Image)] }
        };
        var reads = new List<AcademicMediaKind>();
        var reader = new AcademicNoticeMediaReader((media, maximum, _) =>
        {
            reads.Add(media.Kind);
            return Task.FromResult(new AcademicMediaText(
                media.Kind == AcademicMediaKind.File ? new string('甲', maximum) : "海报文字", null));
        });
        AcademicNotice? deferred = null;
        var first = await reader.AttachAsync(notices, _ => AcademicReadingOptions.OfficialDefaults, default,
            deferAtBatchBoundary: notice => deferred = notice);
        Assert.Equal(document, Assert.Single(first).Source);
        Assert.Equal(image, deferred?.Source);
        Assert.Equal(AcademicMediaKind.File, Assert.Single(reads));

        var second = await reader.AttachAsync([deferred!], _ => AcademicReadingOptions.OfficialDefaults, default,
            deferAtBatchBoundary: _ => throw new InvalidOperationException("One notice cannot be deferred."));
        var prepared = Assert.Single(second);
        Assert.Equal("海报文字", prepared.Text);
        Assert.True(prepared.IsImageText);
        Assert.Equal(new[] { AcademicMediaKind.File, AcademicMediaKind.Image }, reads);
    }

    [Fact]
    public async Task SegmentedNoticeStillRequestsLookupAndKeepsNewAndResolvedFragments()
    {
        var source = new AcademicSource("long", Group, "合成通知群", Sent);
        var text = new string('甲', AcademicNoticeExtractor.MaximumBatchCharacters / 2 - 1) + "𠀀乙";
        var notice = new AcademicNotice(source, text);
        var seen = new List<string>();
        var noticeBatch = new List<AcademicNotice> { notice };
        var lookupCount = 0;
        var final = await AcademicContextExpansion.RunAsync(noticeBatch,
            part => AcademicWorkflowController.ExtractNoticeSegmentsAsync(Assert.Single(part), ExtractSegment, default),
            (anchor, request, _) =>
            {
                lookupCount++;
                Assert.Equal(AcademicLookupDirection.Earlier, request.Direction);
                return Task.FromResult<AcademicNotice?>(anchor);
            }, default);

        Assert.Equal(1, lookupCount);
        Assert.Equal(new[] { text[..(AcademicNoticeExtractor.MaximumBatchCharacters / 2 - 1)], "𠀀乙" }, seen.Take(2));
        Assert.Equal(("甲", "缺地点"), AcademicExtractionResult.LeftFragments(final)["long"]);
        Assert.Equal(new[] { "id1", "id2" }, AcademicExtractionResult.CompletedFragments(final)["long"]);
        Assert.NotNull(Assert.Single(final["long"]).ReviewReason);

        Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> ExtractSegment(IReadOnlyList<AcademicNotice> part)
        {
            var segment = Assert.Single(part);
            seen.Add(segment.Text);
            var result = new AcademicExtractionResult { ["long"] = [] };
            if (segment.Text[0] == '甲')
            {
                result.NewFragments["long"] = ("甲", "缺地点");
                if (segment.LookupStatus is null)
                    result.Lookups["long"] = new(false, AcademicInformationGap.Location, AcademicLookupDirection.Earlier, []);
                result.ResolvedFragments["long"] = ["id1"];
            }
            else
            {
                result["long"] = [new("安排", AcademicItemKind.Event, "乙")];
                result.Lookups["long"] = AcademicLookupRequest.Done;
                result.ResolvedFragments["long"] = ["id1", "id2"];
            }
            return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>>(result);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MediaBoundaryReadsOnlyOneDeferredNoticeAndReusesItInTheNextBatch(bool interleaveOtherGroup)
    {
        const int imageBytes = 2 * 1024 * 1024;
        var notices = new[] { Notice("a"), Notice("b"), Notice("c"), Notice("d") };
        var readAhead = new AcademicMediaReadAhead(preserveEarlierDeferrals: interleaveOtherGroup);
        var reads = new List<string>();
        var reader = new AcademicNoticeMediaReader((media, maximum, visualLimit, token) =>
            readAhead.ReadAsync(media, maximum, visualLimit, Decode, token));
        AcademicNotice? deferred = null;
        var counters = new AcademicLookupCounters();
        var first = await reader.AttachAsync(notices, _ => AcademicReadingOptions.OfficialDefaults, default, counters,
            deferAtBatchBoundary: notice => deferred = notice);
        Assert.Equal(new[] { "a", "b" }, first.Select(notice => notice.Source.MessageId));
        Assert.Equal("c", deferred?.Source.MessageId);
        Assert.Equal(new[] { "a", "b", "c" }, reads);
        Assert.Equal(2, counters.ImagesRead);
        readAhead.KeepOnly(deferred);

        if (interleaveOtherGroup)
        {
            var other = await reader.AttachAsync([Notice("e", OtherGroup)], _ => AcademicReadingOptions.OfficialDefaults, default,
                deferAtBatchBoundary: _ => throw new InvalidOperationException("One notice cannot be deferred."));
            readAhead.KeepOnly(null);
            Assert.Single(Assert.Single(Assert.Single(other).AttachedMaterials).VisualImages).Dispose();
        }
        deferred = null;
        var second = await reader.AttachAsync(notices[2..], _ => AcademicReadingOptions.OfficialDefaults, default, counters,
            deferAtBatchBoundary: notice => deferred = notice);
        readAhead.KeepOnly(deferred);
        Assert.Equal(interleaveOtherGroup ? new[] { "a", "b", "c", "e", "d" } : new[] { "a", "b", "c", "d" }, reads);
        Assert.Equal(4, counters.ImagesRead);
        Assert.Equal(new[] { "c", "d" }, second.Select(notice => notice.Source.MessageId));
        foreach (var notice in first.Concat(second))
        {
            var image = Assert.Single(Assert.Single(notice.AttachedMaterials).VisualImages);
            Assert.Equal((byte)42, image.EncodedBytes.Span[0]);
            image.Dispose();
        }

        static AcademicNotice Notice(string id, string group = Group)
        {
            var source = new AcademicSource(id, group, "合成通知群", Sent);
            return new(source, "查看附件") { MediaReferences = [new(source, 0, AcademicMediaKind.Image)] };
        }

        Task<AcademicMediaText> Decode(AcademicMediaReference media, int maximumCharacters, long maximumImageBytes, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            reads.Add(media.Source.MessageId);
            var id = new string(media.Source.MessageId[0], 64);
            var bytes = new byte[imageBytes];
            bytes[0] = 42;
            return Task.FromResult(new AcademicMediaText(null, null,
                [new HarnessImageAsset(id, "attachment_" + id + "_1", "image/png", bytes, 1024)]));
        }
    }

    [Fact]
    public async Task QuietPreviewReappearsAfterResumeAndDropsGroupsWhenScopeChanges()
    {
        var path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"academic-quiet-preview-{Guid.NewGuid():N}.db");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(path, key);
            archive.BindAccount(Account);
            var now = DateTimeOffset.UtcNow;
            var store = new AcademicWorkflowStore(archive, Account);
            store.Enable([Group, OtherGroup], now.AddHours(-1));
            store.SeedPreview([], store.Snapshot(includeTimetableItems: false).AuthorizationVersion);
            store.ConfirmPreview();
            store.EnqueueBatch([new("one", Group, "保留群", now.AddMinutes(-1)), new("two", OtherGroup, "移除群", now.AddMinutes(-1))],
                receivedAtUtc: now);

            var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
            typeof(LiveDesktopSession).GetField("_archive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, archive);
            await using var controller = new AcademicWorkflowController(session, null!, _ => Task.CompletedTask,
                deferBackgroundWorkers: true);
            var kept = new AcademicDrawerGroup(Group, "保留群");
            var removed = new AcademicDrawerGroup(OtherGroup, "移除群");
            controller.SetContext(Account, [kept, removed]);
            var process = typeof(AcademicWorkflowController).GetMethod("ProcessAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

            await Pass();
            Assert.Equal(new[] { "one", "two" }, PreviewIds());
            await controller.SetPausedAsync(true);
            Assert.Empty(PreviewIds());
            await controller.SetPausedAsync(false);
            await Pass();
            Assert.Equal(new[] { "one", "two" }, PreviewIds());

            controller.SetContext(Account, [kept]);
            Assert.Empty(PreviewIds());
            await Pass();
            Assert.Equal(new[] { "one" }, PreviewIds());

            Task<bool> Pass() => (Task<bool>)process.Invoke(controller, [CancellationToken.None])!;
            string[] PreviewIds() => (controller.GetScheduleSnapshot().ProcessingLiveState?.QuietWaitingMessages ?? [])
                .Select(message => message.MessageId).Order(StringComparer.Ordinal).ToArray();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(path + suffix);
        }
    }

    private sealed class RecordingModel : ILocalAiClient
    {
        internal AiRequest? Request { get; private set; }

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            return Task.FromResult(new AiCompletion("""
                [{"source":"m1","items":[{"title":"观测活动","kind":"event","change":"create",
                "evidence":"观测活动定于11月24日19:00在东区操场举行。"}]}]
                """, AiCompletionStatus.Completed, "stop"));
        }
    }
}
