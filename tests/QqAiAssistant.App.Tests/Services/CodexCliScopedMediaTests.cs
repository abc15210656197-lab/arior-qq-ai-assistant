using System.Security.Cryptography;
using System.Text;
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

        // Two images (4 MiB) fit one request; four (8 MiB) do not, which the full read answers by splitting.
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
            Assert.True(client.GetInputTokenUpperBound(request) <= client.GetInputTokenLimit(request));

            var wire = CodexCliAiClient.Prepare(request, selected);
            Assert.Contains("\"read_only_overlap\"", wire.Prompt, StringComparison.Ordinal);
            Assert.Contains("第 1 张图像", wire.Prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("第 2 张图像", wire.Prompt, StringComparison.Ordinal);

            var withoutOverlap = request with
            {
                Evidence = evidence.Select(item => item with { IsReadOnlyOverlapContext = false }).ToArray()
            };
            Assert.Equal(4, client.ImagesFor(withoutOverlap).Length);
            Assert.True(client.GetInputTokenUpperBound(withoutOverlap) > client.GetInputTokenLimit(withoutOverlap));
        }
        finally
        {
            foreach (var image in images) image.Dispose();
        }
    }

    private static HarnessImageAsset Visual(string id) => new(id, "attachment_" + id + "_1", "image/png", Png, 100);

    private static string Id(string seed) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed)));
}
