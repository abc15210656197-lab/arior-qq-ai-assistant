using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Synthetic catalogs only; no QQ download, archive or model call.</summary>
public sealed class CodexCliScopedMediaTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 10, 2, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    [Fact]
    public async Task StreamingSharesOneTextAllowanceAcrossUnitsAndKeepsOriginalSource()
    {
        var generation = Guid.NewGuid();
        var body = new string('中', 128);
        var parent = new AiEvidence("limited-message", "原文", Metadata:
            new AiSourceMetadata("群", "发言人", Start, []) { GroupId = "group-a" });
        var file = new HarnessFileMaterialDescriptor(Id("limited-file"), parent.MessageId, "资料.txt", "群", Start, 0)
        { GroupId = "group-a" };
        var visited = new List<int>();
        var files = new HarnessFileMaterialSource(generation, [file], true, (_, _, _, _, _) =>
            throw new InvalidOperationException("Full read should open a streaming lease."))
        {
            FileTokenLimit = checked((int)AttachmentReadBudget.EstimateText(body) + 16),
            OpenFullReadFile = (_, _, _) => Task.FromResult(new HarnessFileReadLease((unit, _, _, _) =>
            {
                visited.Add(unit);
                return Task.FromResult(new HarnessFileMaterialPage(file.Id, file.SourceMessageId, unit, $"第 {unit} 段",
                    body, null, unit == 3 ? null : unit + 1, 3, false, ""));
            }, (_, _) => throw new InvalidOperationException()))
        };
        using var media = CodexCliScopedMedia.CreateStreaming(generation, null, files, [], [], default);
        var result = new List<AiEvidence>();
        await foreach (var item in media.PrepareForMessageAsync(parent, default)) result.Add(item);

        Assert.Equal(new[] { 1, 2 }, visited);
        Assert.Equal(2, result.Count);
        Assert.All(result, item => Assert.Equal(parent.MessageId, item.FullReadAnchorMessageId));
        Assert.StartsWith(body, result[0].Text);
        Assert.DoesNotContain(body, result[1].Text);
        Assert.Contains("读取上限", result[1].Text);
        Assert.Contains("读取上限", media.FileNotice);
    }

    [Fact]
    public async Task StreamingCatalogReadsOnlyTheCurrentGroupsMessageAndPreservesElementOrder()
    {
        var generation = Guid.NewGuid();
        var firstImage = new HarnessImageMaterialDescriptor(Id("first-image"), "msg-same-id", "合成甲群", Start, 3)
            { GroupId = "group-a" };
        var otherImage = new HarnessImageMaterialDescriptor(Id("other-image"), "msg-same-id", "合成乙群", Start, 0)
            { GroupId = "group-b" };
        var file = new HarnessFileMaterialDescriptor(Id("first-file"), "msg-same-id", "说明.txt", "合成甲群", Start, 0)
            { GroupId = "group-a" };
        var reads = new List<string>();
        var images = new HarnessImageMaterialSource(generation, [otherImage, firstImage], true, (item, _) =>
        {
            reads.Add(item.Id);
            return Task.FromResult(Visual(item.Id));
        });
        var files = new HarnessFileMaterialSource(generation, [file], true, (item, number, _, _, _) =>
        {
            reads.Add(item.Id);
            return Task.FromResult(new HarnessFileMaterialPage(item.Id, item.SourceMessageId, number, "第一段", "文件正文",
                null, null, 1, false, string.Empty));
        });
        var selected = new AiEvidence("attachment_" + Id("selected") + "_1", "所选附件", "附件来源");
        using var media = CodexCliScopedMedia.CreateStreaming(generation, images, files, [], [selected], CancellationToken.None);
        var firstParent = new AiEvidence("msg-same-id", "第一条原文", Metadata:
            new AiSourceMetadata("合成甲群", "发言人", Start, []) { GroupId = "group-a" });

        Assert.Empty(reads);
        await using (var reader = media.PrepareForMessageAsync(firstParent, CancellationToken.None).GetAsyncEnumerator())
        {
            Assert.True(await reader.MoveNextAsync());
            Assert.Equal("msg-same-id", reader.Current.FullReadAnchorMessageId);
            Assert.Equal("发言人", reader.Current.Metadata!.SenderDisplayName);
            Assert.Equal("group-a", reader.Current.Metadata.GroupId);
            Assert.Equal(file.Id, Assert.Single(reads));
            Assert.True(await reader.MoveNextAsync());
            Assert.Equal(firstImage.Id, media.FindImage(reader.Current.MessageId)!.Id);
            Assert.Equal(new[] { file.Id, firstImage.Id }, reads);
            Assert.False(await reader.MoveNextAsync());
        }
        var secondParent = firstParent with { Metadata = firstParent.Metadata! with { GroupId = "group-b" } };
        await foreach (var item in media.PrepareForMessageAsync(secondParent, CancellationToken.None))
            Assert.Equal(otherImage.Id, media.FindImage(item.MessageId)!.Id);
        await using var trailing = media.PrepareTrailingAsync(CancellationToken.None).GetAsyncEnumerator();
        Assert.False(await trailing.MoveNextAsync());
        Assert.Equal(new[] { file.Id, firstImage.Id, otherImage.Id }, reads);
    }

    [Fact]
    public async Task SelectedQqFileStreamsAtItsOriginalMessageAndOnlyOnce()
    {
        var generation = Guid.NewGuid();
        var author = new AiSourceMetadata("合成群", "合成发言人", Start, []) { GroupId = "group-a" };
        var parent = new AiEvidence("qq-message", "原消息", Metadata: author);
        var marker = new AiEvidence("attachment_" + Id("selected-qq") + "_1", "待逐段读取", Metadata:
            author with { Resources = [new("同名文件.txt", null, "文件", 1)] })
        {
            FullReadAnchorMessageId = parent.MessageId,
            LocalAttachment = new(Id("selected-qq"), "同名文件.txt", IsImage: false)
        };
        var localFirst = new AiEvidence("attachment_" + Id("local-first") + "_1", "待逐段读取");
        var localSecond = new AiEvidence("attachment_" + Id("local-second") + "_1", "待逐段读取");
        var selected = new HarnessFileMaterialDescriptor(Id("explicit-qq"), marker.MessageId, "同名文件.txt", "手动选中",
            Start.AddHours(1), 0) { IsExplicitAttachment = true, IsStreamingText = true };
        var autoDuplicate = new HarnessFileMaterialDescriptor(Id("auto-same"), parent.MessageId, "同名文件.txt", "QQ",
            Start, 1) { GroupId = "group-a" };
        var differentFile = autoDuplicate with { Id = Id("auto-different"), ElementPosition = 2 };
        var first = selected with { Id = Id("local-first-read"), SourceMessageId = localFirst.MessageId };
        var second = selected with { Id = Id("local-second-read"), SourceMessageId = localSecond.MessageId };
        var reads = new List<string>();
        var earlierImage = new HarnessImageMaterialDescriptor(Id("earlier-image"), parent.MessageId, "QQ", Start, 0)
            { GroupId = "group-a" };
        var laterImage = earlierImage with { Id = Id("later-image"), ElementPosition = 3 };
        var images = new HarnessImageMaterialSource(generation, [laterImage, earlierImage], true, (image, _) =>
        {
            reads.Add(image.Id);
            return Task.FromResult(Visual(image.Id));
        });
        var files = new HarnessFileMaterialSource(generation, [first, selected, second, autoDuplicate, differentFile], true,
            (file, unit, _, _, _) =>
            {
                reads.Add(file.Id);
                return Task.FromResult(new HarnessFileMaterialPage(file.Id, file.SourceMessageId, unit, "正文", "文件正文",
                    null, null, 1, false, ""));
            });
        using var media = CodexCliScopedMedia.CreateStreaming(generation, images, files, [], [localFirst, marker, localSecond],
            CancellationToken.None);

        var atOrigin = new List<AiEvidence>();
        await foreach (var item in media.PrepareForMessageAsync(parent, CancellationToken.None)) atOrigin.Add(item);
        Assert.Equal(new[] { earlierImage.Id, selected.Id, differentFile.Id, laterImage.Id }, reads);
        Assert.Equal([0, 1, 2, 3], atOrigin.Select(item => Assert.Single(item.Metadata!.Resources).ElementPosition!.Value));
        Assert.All(atOrigin, item =>
        {
            Assert.Equal(parent.MessageId, item.FullReadAnchorMessageId);
            Assert.Equal("group-a", item.Metadata?.GroupId);
        });
        Assert.DoesNotContain(atOrigin, item => item.MessageId == marker.MessageId);
        Assert.Contains("文件正文", atOrigin[1].Text, StringComparison.Ordinal);
        Assert.Equal(marker.LocalAttachment, atOrigin[1].LocalAttachment);
        Assert.Empty(media.IndependentEvidence);

        var trailing = new List<AiEvidence>();
        await foreach (var item in media.PrepareTrailingAsync(CancellationToken.None)) trailing.Add(item);
        Assert.Equal(new[] { earlierImage.Id, selected.Id, differentFile.Id, laterImage.Id, first.Id, second.Id }, reads);
        Assert.Equal(2, trailing.Count);
        Assert.All(trailing, item => Assert.Null(item.FullReadAnchorMessageId));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task SelectedDeferredFileProvidesOnlyReadableContentOrAFailureReceipt(bool explicitRead, bool readable)
    {
        var generation = Guid.NewGuid();
        var parent = new AiEvidence("archived-message", "原文", Metadata:
            new AiSourceMetadata("合成群", "合成作者", Start, [new("待查文件.txt", null, "文件", 1)]) { GroupId = "group-a" });
        var local = new AiLocalAttachmentSource(Id("selected-file"), "待查文件.txt", IsImage: false);
        var marker = new AiEvidence("attachment_" + local.DocumentId + "_1", "附件正文尚待读取",
            Metadata: explicitRead ? null : parent.Metadata)
        {
            FullReadAnchorMessageId = explicitRead ? null : parent.MessageId,
            LocalAttachment = local
        };
        var file = new HarnessFileMaterialDescriptor(Id("missing-file"), explicitRead ? marker.MessageId : parent.MessageId,
            "待查文件.txt", "用户附件", Start, 1)
        {
            IsExplicitAttachment = explicitRead, IsStreamingText = explicitRead,
            GroupId = explicitRead ? null : parent.Metadata!.GroupId
        };
        var files = new HarnessFileMaterialSource(generation, [file], true, (item, unit, _, _, _) =>
            Task.FromResult(new HarnessFileMaterialPage(item.Id, item.SourceMessageId, unit, "文件",
                readable ? "文件的真正正文" : "", null, null, 1, false, readable ? "" : "原件无法解析")));
        using var media = CodexCliScopedMedia.CreateStreaming(generation, null, files, [], [marker], CancellationToken.None,
            cachedAttachmentIds: new HashSet<string>(StringComparer.Ordinal));

        Assert.Empty(media.IndependentEvidence);
        var output = explicitRead ? media.PrepareTrailingAsync(CancellationToken.None) :
            media.PrepareForMessageAsync(parent, CancellationToken.None);
        await using var reader = output.GetAsyncEnumerator();
        if (readable)
        {
            Assert.True(await reader.MoveNextAsync());
            Assert.Contains("文件的真正正文", reader.Current.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("尚待读取", reader.Current.Text, StringComparison.Ordinal);
            Assert.Equal(local, reader.Current.LocalAttachment);
            Assert.Equal(parent.MessageId, reader.Current.FullReadAnchorMessageId);
            Assert.False(await reader.MoveNextAsync());
        }
        else
        {
            Assert.False(await reader.MoveNextAsync());
            Assert.Contains("待查文件.txt", media.FileNotice, StringComparison.Ordinal);
            Assert.Contains("读取未完成", media.FileNotice, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task CachedPdfBodyIsUsedOnceAndThePhysicalPageImageStillFollowsIt()
    {
        const string documentId = "cached-pdf";
        var generation = Guid.NewGuid();
        var metadata = new AiSourceMetadata("合成群", "发言人", Start, []) { GroupId = "group-a" };
        var original = new AiEvidence("qq-message-pdf", "原消息", Metadata: metadata);
        var selected = new AiEvidence("input-pdf", "PDF 原文字段", Metadata: metadata with
        {
            Resources = [new("资料.pdf", null, "文件", 2)]
        })
        {
            FullReadAnchorMessageId = original.MessageId,
            LocalAttachment = new(documentId, "资料.pdf", IsImage: false)
        };
        var image = new HarnessImageMaterialDescriptor(Id("prior-image"), original.MessageId, "图片来源", Start, 1)
        { GroupId = metadata.GroupId };
        var file = new HarnessFileMaterialDescriptor(Id("pdf-source"), original.MessageId, "资料.pdf", "PDF 来源", Start, 2)
        { GroupId = metadata.GroupId };
        var imageReads = new List<int>();
        var files = new HarnessFileMaterialSource(generation, [file], true,
            (descriptor, unit, _, _, _) => Task.FromResult(new HarnessFileMaterialPage(
                descriptor.Id, descriptor.SourceMessageId, unit, "物理第 4 页", selected.Text, null, null, 1, true, "")
                { VisualPageNumber = 4 }),
            (descriptor, position, _) =>
            {
                imageReads.Add(position);
                return Task.FromResult(Visual(descriptor.Id));
            });
        var images = new HarnessImageMaterialSource(generation, [image], true,
            (descriptor, _) => Task.FromResult(Visual(descriptor.Id)));
        using var scoped = CodexCliScopedMedia.CreateStreaming(generation, images, files, [], [selected],
            CancellationToken.None, cachedAttachmentIds: new HashSet<string>(StringComparer.Ordinal) { documentId });

        Assert.Empty(scoped.IndependentEvidence);
        var prepared = new List<AiEvidence>();
        await foreach (var evidence in scoped.PrepareForMessageAsync(original, CancellationToken.None))
            prepared.Add(evidence);
        Assert.Equal(3, prepared.Count);
        Assert.Equal(image.Id, scoped.FindImage(prepared[0].MessageId)?.Id);
        Assert.Same(selected, prepared[1]);
        Assert.Contains("PDF 第 4 页", prepared[2].Text, StringComparison.Ordinal);
        Assert.NotNull(scoped.FindImage(prepared[2].MessageId));
        Assert.Equal(4, Assert.Single(imageReads));
        Assert.Single(prepared, item => item.Text.Contains(selected.Text, StringComparison.Ordinal));
        Assert.Equal(1, scoped.FileUnits);
    }

    [Fact]
    public async Task CancellationStopsPendingVisualReadAndANewScopeCanReadTheSameImage()
    {
        var generation = Guid.NewGuid();
        var item = new HarnessImageMaterialDescriptor(Id("pending-visual"), "msg-stream-cancel", "合成群", Start, 0);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new HarnessImageMaterialSource(generation, [item], true, async (_, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("This fixture requires cancellation.");
        });
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var media = CodexCliScopedMedia.CreateStreaming(generation, held, null, [], [], cancellation.Token);
        var parent = new AiEvidence(item.SourceMessageId, "群聊原文");
        await using var reader = media.PrepareForMessageAsync(parent, cancellation.Token).GetAsyncEnumerator();
        var pending = reader.MoveNextAsync().AsTask();
        await started.Task.WaitAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(0, media.PreparedImageCount);

        var retryGeneration = Guid.NewGuid();
        var retry = new HarnessImageMaterialSource(retryGeneration, [item], true,
            (descriptor, _) => Task.FromResult(Visual(descriptor.Id)));
        using var retryMedia = CodexCliScopedMedia.CreateStreaming(retryGeneration, retry, null, [], [], CancellationToken.None);
        await using var retried = retryMedia.PrepareForMessageAsync(parent, CancellationToken.None).GetAsyncEnumerator();
        Assert.True(await retried.MoveNextAsync());
        Assert.NotNull(retryMedia.FindImage(retried.Current.MessageId));
    }

    [Fact]
    public async Task EveryScopedImageAndEveryFileSegmentIsStagedNotOnlyTheNewestFew()
    {
        var generation = Guid.NewGuid();
        var images = Enumerable.Range(0, 10).Select(index => new HarnessImageMaterialDescriptor(Id("image" + index),
            "msg-image-" + index, "11-10（北京时间） · 合成群 · 图片 1", Start.AddMinutes(index), 0)).ToArray();
        var imageSource = new HarnessImageMaterialSource(generation, images, true, (item, _) =>
            Task.FromResult(new HarnessImageAsset(item.Id, "attachment_" + item.Id + "_1", "image/png", Png, 100)));
        var file = new HarnessFileMaterialDescriptor(Id("file"), "msg-file", "课程说明.docx",
            "11-10（北京时间） · 合成群 · 文件 1", Start, 0);
        // The second unit is longer than one read, so it arrives in several pieces.
        string[] units = ["第一段", "第二段开头" + new string('文', 3000) + "第二段结尾", "第三段"];
        var fileSource = new HarnessFileMaterialSource(generation, [file], true, (item, unit, offset, maxBytes, _) =>
        {
            var text = units[unit - 1];
            var length = Math.Min(text.Length - offset, maxBytes / 3);
            var end = offset + length;
            return Task.FromResult(new HarnessFileMaterialPage(item.Id, item.SourceMessageId, unit, "第 " + unit + " 段",
                text.Substring(offset, length), end < text.Length ? end : null,
                end >= text.Length && unit < units.Length ? unit + 1 : null, units.Length, false, ""));
        });

        using var media = await CodexCliScopedMedia.PrepareAsync(generation, imageSource, fileSource, [], [],
            CancellationToken.None, "说明里写了什么");

        Assert.Equal(10, media.Images.Count);
        Assert.Equal(10, media.CandidateImages);
        Assert.Equal(3, media.FileUnits);
        var second = Assert.Single(media.Evidence, evidence => evidence.Text.StartsWith("第二段开头", StringComparison.Ordinal));
        Assert.Contains(new string('文', 3000) + "第二段结尾", second.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("未发送", media.ImageNotice(media.Images.Select(image => image.SourceEvidenceId).ToHashSet()),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task CountsWholeFilesAndStagedImagesSeparatelyFromSkippedOrFailedCandidates()
    {
        var generation = Guid.NewGuid();
        var reachedLastPdfPage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowLastPdfPage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reachedImages = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowImages = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(5);
        using var cancellation = new CancellationTokenSource(timeout);
        var files = new[] { "扫描.pdf", "有文字.txt", "空文件.txt", "失效.txt" }.Select((name, index) =>
            new HarnessFileMaterialDescriptor(Id(name), "msg-file-" + index, name, "合成群", Start.AddMinutes(-index), 0)
            { IsExplicitAttachment = index == 0 }).ToArray();
        var fileSource = new HarnessFileMaterialSource(generation, files, true, (file, unit, _, _, _) =>
        {
            if (file == files[3]) throw new HarnessMaterialReadException("file_unavailable");
            return Task.FromResult(new HarnessFileMaterialPage(file.Id, file.SourceMessageId, unit, "分段",
                file == files[1] ? "文件正文" : string.Empty, null, null, file == files[0] ? 2 : 1, false, string.Empty));
        }, async (file, page, token) =>
        {
            if (page == 2)
            {
                reachedLastPdfPage.TrySetResult();
                await allowLastPdfPage.Task.WaitAsync(token);
            }
            return Visual(Id(file.Id + page));
        });
        var images = Enumerable.Range(0, 2).Select(index => new HarnessImageMaterialDescriptor(Id("count-image" + index),
            "msg-image-" + index, "合成群", Start.AddMinutes(-index), 0)).ToArray();
        var imageSource = new HarnessImageMaterialSource(generation, images, false, async (item, token) =>
        {
            reachedImages.TrySetResult();
            await allowImages.Task.WaitAsync(token);
            if (item == images[1]) throw new HarnessMaterialReadException("image_unavailable");
            return Visual(item.Id);
        });
        var progress = new CodexScopedMediaProgress();
        var preparation = CodexCliScopedMedia.PrepareAsync(generation, imageSource, fileSource, [], [],
            cancellation.Token, progress: progress);

        await reachedLastPdfPage.Task.WaitAsync(timeout);
        Assert.Equal(6, progress.Snapshot.Listed);
        Assert.Null(progress.Snapshot.Total);
        Assert.DoesNotContain("/", progress.Snapshot.ActiveText, StringComparison.Ordinal);
        Assert.Equal(0, progress.Snapshot.ReadyFiles);
        Assert.Equal(1, progress.Snapshot.ScannedPdfPages);
        Assert.Contains("扫描 PDF 1 页", progress.Snapshot.ActiveDetail, StringComparison.Ordinal);
        allowLastPdfPage.SetResult();
        await reachedImages.Task.WaitAsync(timeout);

        var filesReady = progress.Snapshot;
        Assert.Equal(4, filesReady.Processed);
        Assert.Equal(2, filesReady.ReadyFiles);
        Assert.Equal(0, filesReady.ReadyImages);
        Assert.Equal(1, filesReady.Skipped);
        Assert.Equal(1, filesReady.Failed);
        Assert.Equal(1, filesReady.FileTextChunks);
        Assert.Equal(2, filesReady.ScannedPdfPages);
        allowImages.SetResult();
        using var media = await preparation;

        var final = progress.Snapshot;
        Assert.Equal(6, final.Processed);
        Assert.Equal(0, final.AwaitingStaging);
        Assert.Equal(1, final.ReadyImages);
        Assert.Equal(2, final.ReadyFiles);
        Assert.Equal(1, final.Skipped);
        Assert.Equal(2, final.Failed);
        Assert.Equal(3, media.Images.Count);
        Assert.Equal(1, media.FileUnits);
        Assert.Contains("目录未完整列出", final.CompletedDetail, StringComparison.Ordinal);
    }

    [Fact]
    public void ParsedAttachmentTotalUnionsStagedAndOnDemandOriginals()
    {
        var progress = new CodexScopedMediaProgress();
        var pdf = new FullReadAttachmentSlot("group", "message", 2, IsImage: false);
        var differentFile = pdf with { Position = 3 };
        var demand = new HashSet<FullReadAttachmentSlot> { pdf };
        progress.SetCatalog(2, complete: true);
        Assert.Equal(1, progress.CountParsedWith(demand));
        progress.RecordOutcome(image: false, CodexMediaPreparationOutcome.Ready, sourceSlot: pdf);
        progress.RecordOutcome(image: false, CodexMediaPreparationOutcome.Ready, countsAsNewAttachment: false, sourceSlot: pdf);
        Assert.Equal(1, progress.CountParsedWith(demand));
        progress.RecordOutcome(image: false, CodexMediaPreparationOutcome.Failed, sourceSlot: differentFile);
        Assert.Equal(1, progress.CountParsedWith(demand));
        progress.RecordOutcome(image: false, CodexMediaPreparationOutcome.Ready, sourceSlot: differentFile);
        Assert.Equal(2, progress.CountParsedWith(demand));
    }

    [Fact]
    public async Task CancellationLeavesPendingItemsUncountedAndDoesNotAlterConcurrentProgress()
    {
        var generation = Guid.NewGuid();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new HarnessImageMaterialDescriptor(Id("cancel-item"), "msg-cancel-item", "合成群", Start, 0);
        var heldSource = new HarnessImageMaterialSource(generation, [item], true, async (_, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("This fixture can only complete by cancellation.");
        });
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var canceledProgress = new CodexScopedMediaProgress();
        var canceled = CodexCliScopedMedia.PrepareAsync(generation, heldSource, null, [], [],
            cancellation.Token, progress: canceledProgress);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var secondGeneration = Guid.NewGuid();
        var secondSource = new HarnessImageMaterialSource(secondGeneration, [item], true,
            (descriptor, _) => Task.FromResult(Visual(descriptor.Id)));
        var secondProgress = new CodexScopedMediaProgress();
        using var second = await CodexCliScopedMedia.PrepareAsync(secondGeneration, secondSource, null, [], [],
            CancellationToken.None, progress: secondProgress);

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        Assert.Equal(1, canceledProgress.Snapshot.Total);
        Assert.Equal(0, canceledProgress.Snapshot.Processed);
        Assert.Equal(1, secondProgress.Snapshot.ReadyImages);
        Assert.Equal(0, secondProgress.Snapshot.Failed);
        Assert.Single(second.Images);
    }

    [Fact]
    public void ARequestCarriesOnlyItsOwnImagesAndOneOverTheVisualSizeIsReportedTooLargeSoItIsSplit()
    {
        var big = Enumerable.Range(0, 4).Select(index =>
        {
            var id = Id("big" + index);
            return new HarnessImageAsset(id, "attachment_" + id + "_1", "image/png", new byte[2 * 1024 * 1024 - 1], 100);
        }).ToArray();
        var client = new CodexCliAiClient().WithImages(big);
        AiRequest Request(IEnumerable<HarnessImageAsset> images) => new(CodexCliAiClient.ModelId, "看图",
            images.Select(image => new AiEvidence(image.SourceEvidenceId, "[图片]")).ToArray());

        // Outside of full reading, four images (8 MiB) still exceed the request limit.
        Assert.True(client.GetInputUtf8ByteUpperBound(Request(big.Take(2))) <= client.GetInputUtf8ByteLimit(Request(big.Take(2))));
        Assert.True(client.GetInputUtf8ByteUpperBound(Request(big)) > client.GetInputUtf8ByteLimit(Request(big)));
        Assert.True(client.GetPlanningInputByteBudget(640 * 1024) > 0);
        foreach (var image in big) image.Dispose();
    }

    [Fact]
    public void ReadOnlyOverlapKeepsTheOriginalTextButDoesNotCarryItsImagesOrUseTheirBudget()
    {
        var images = Enumerable.Range(0, 4).Select(index =>
        {
            var id = Id("overlap-image-" + index);
            return new HarnessImageAsset(id, "attachment_" + id + "_1", "image/png",
                new byte[2 * 1024 * 1024 - 1], 100);
        }).ToArray();
        try
        {
            var client = new CodexCliAiClient().WithImages(images);
            var evidence = images.Select((image, index) => new AiEvidence(image.SourceEvidenceId, "[图片]")
            {
                IsReadOnlyOverlapContext = index < 3
            }).ToArray();
            var request = new AiRequest(CodexCliAiClient.ModelId, "看图", evidence)
            {
                FullReadResponse = FullReadResponseKind.Findings
            };

            var selected = client.ImagesFor(request);
            Assert.Same(images[3], Assert.Single(selected));

            var wire = CodexCliAiClient.Prepare(request, selected);
            var useCalibratedTokens = client.UsesCalibratedFullReadEstimate(request.ModelId);
            Assert.Equal(100, client.GetInputTokenUpperBound(request) - RequestTokenEstimator.CodexCliBasePromptTokenReserve -
                RequestTokenEstimator.EstimateFullReadSendTextTokens(wire.Prompt, useCalibratedTokens));
            Assert.Contains("\"read_only_overlap\"", wire.Prompt, StringComparison.Ordinal);
            Assert.Contains("第 1 张图像", wire.Prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("第 2 张图像", wire.Prompt, StringComparison.Ordinal);

            var withoutOverlap = request with
            {
                Evidence = evidence.Select(item => item with { IsReadOnlyOverlapContext = false }).ToArray()
            };
            var all = client.ImagesFor(withoutOverlap);
            Assert.Equal(4, all.Length);
            var allTokenEstimate = client.GetInputTokenUpperBound(withoutOverlap);
            var allWire = CodexCliAiClient.Prepare(withoutOverlap, all);
            Assert.True(allTokenEstimate <= client.GetInputTokenLimit(withoutOverlap));
            Assert.Equal(400, allTokenEstimate - RequestTokenEstimator.CodexCliBasePromptTokenReserve -
                RequestTokenEstimator.EstimateFullReadSendTextTokens(allWire.Prompt, useCalibratedTokens));
        }
        finally
        {
            foreach (var image in images) image.Dispose();
        }
    }

    private static HarnessImageAsset Visual(string id) => new(id, "attachment_" + id + "_1", "image/png", Png, 100);

    private static string Id(string seed) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed)));
}
