using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.Search.Authorization;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace QqAiAssistant.App.Tests.Services;

public sealed partial class FileLibraryWorkspaceIntegrationTests
{
    private static readonly TimeSpan OcrCheckTimeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task ImageImportReturnsRetainedOriginalBeforeOcrAndAtomicallyPublishesRecognizedText()
    {
        var ocr = new GatedWorkspaceOcr();
        var worker = new BackgroundAttachmentOcr();
        using var fixture = new Fixture(new LocalAttachmentParser(ocr), worker);
        await using var stopWorker = worker;
        var original = Convert.FromBase64String(TinyPng);
        var path = fixture.Input("screenshot.png", original);

        var initial = await fixture.Workspace.ImportLocalAsync(path).WaitAsync(OcrCheckTimeout);
        Assert.True(initial.IsOcrPending);
        var available = Assert.Single(await fixture.Workspace.ReadCurrentEvidenceAsync([initial.Id], waitForOcr: false, default));
        Assert.False(available.LocalAttachmentHasText);
        using (var retained = fixture.Library.OpenOriginal(initial.Id, default))
        {
            var bytes = new byte[original.Length];
            await retained.ReadExactlyAsync(bytes);
            Assert.Equal(original, bytes);
        }
        await ocr.Entered.Task.WaitAsync(OcrCheckTimeout);
        var needsText = fixture.Workspace.ReadCurrentEvidenceAsync([initial.Id], waitForOcr: true, default);
        Assert.False(needsText.IsCompleted);
        ocr.Release.TrySetResult();

        var enriched = Assert.Single(await needsText.WaitAsync(OcrCheckTimeout));
        Assert.Equal(available.MessageId, enriched.MessageId);
        Assert.True(enriched.LocalAttachmentHasText);
        Assert.Contains(GatedWorkspaceOcr.Recognized, enriched.Text, StringComparison.Ordinal);
        var final = fixture.Workspace.RequireInfo(initial.Id);
        Assert.False(final.IsOcrPending);
        Assert.Equal(final, await fixture.Library.PrepareForQuestionAsync(initial.Id));
        Assert.Equal(1, ocr.Calls);
    }

    [Fact]
    public async Task RevokedQqPdfOcrKeepsNativeCitationAndRetriesUnderAReauthorizedScope()
    {
        const string name = "mixed-scan.pdf";
        var ocr = new GatedWorkspaceOcr();
        var worker = new BackgroundAttachmentOcr();
        using var fixture = new Fixture(new LocalAttachmentParser(ocr), worker);
        await using var stopWorker = worker;
        var (sourceId, generation) = CreateScopedQqFile(fixture, name);
        var scope = fixture.Scopes.GetActive(generation).Scope;
        var builder = new PdfDocumentBuilder();
        builder.AddPage(PageSize.A4);
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        builder.AddPage(PageSize.A4).AddText("Synthetic native second page", 12, new PdfPoint(30, 700), font);
        using var pdf = new MemoryStream(builder.Build());
        var pending = await fixture.Workspace.ImportQqSnapshotAsync(pdf, name, sourceId, generation, default, 0)
            .WaitAsync(OcrCheckTimeout);
        Assert.True(pending.IsOcrPending);
        Assert.Equal(2, pending.PdfPageCount);
        var existing = Assert.Single(fixture.Workspace.ReadEvidence([pending.Id]));
        Assert.Equal(2, existing.LocalAttachmentPage);
        Assert.True(existing.LocalAttachmentHasText);

        await ocr.Entered.Task.WaitAsync(OcrCheckTimeout);
        fixture.Scopes.Revoke();
        Assert.Single(fixture.Archive.ReadAttachmentUnits("10001", pending.Id));
        Assert.Throws<AttachmentReadException>(() => fixture.Workspace.ReadEvidence([pending.Id]));

        var proposal = fixture.Scopes.Propose(scope);
        var active = fixture.Scopes.Apply(proposal, fixture.Scopes.Confirm(proposal));
        Assert.NotNull(await fixture.Workspace.TryReadPreparedQqAsync(sourceId, 0, active.Generation, default));
        var needsText = fixture.Workspace.ReadCurrentEvidenceAsync([pending.Id], waitForOcr: true, default);
        Assert.False(needsText.IsCompleted);
        ocr.Release.TrySetResult();
        var enriched = await needsText.WaitAsync(OcrCheckTimeout);
        Assert.Equal(new int?[] { 1, 2 }, enriched.Select(item => item.LocalAttachmentPage));
        Assert.Equal(existing.MessageId, enriched[1].MessageId);
        Assert.Equal("第 2 页", fixture.Workspace.ReadUnit(pending.Id, 1).Locator);
        Assert.Contains(GatedWorkspaceOcr.Recognized, enriched[0].Text, StringComparison.Ordinal);
        Assert.Equal(2, ocr.Calls);
    }

    [Fact]
    public async Task ImportBeyondInMemoryQueueCapacityDrainsFromArchiveWithoutReopeningTheFile()
    {
        var ocr = new GatedWorkspaceOcr();
        var worker = new BackgroundAttachmentOcr();
        using var fixture = new Fixture(new LocalAttachmentParser(ocr), worker);
        await using var stopWorker = worker;
        var releaseQueue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        for (var i = 0; i < 16; i++)
            Assert.NotNull(worker.TrySchedule(Guid.NewGuid(), token => releaseQueue.Task.WaitAsync(token)));
        var pending = await fixture.Workspace.ImportLocalAsync(fixture.Input("overflow.png", Convert.FromBase64String(TinyPng)))
            .WaitAsync(OcrCheckTimeout);
        Assert.True(pending.IsOcrPending);
        Assert.False(ocr.Entered.Task.IsCompleted);

        releaseQueue.TrySetResult();
        await ocr.Entered.Task.WaitAsync(OcrCheckTimeout);
        var barrier = worker.TrySchedule(Guid.NewGuid(), _ => Task.CompletedTask) ?? throw new InvalidOperationException();
        ocr.Release.TrySetResult();
        await barrier.WaitAsync(OcrCheckTimeout);
        Assert.False(fixture.Workspace.RequireInfo(pending.Id).IsOcrPending);
        Assert.Equal(1, ocr.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClearingOrDeletingAnOriginalDuringOcrDoesNotRestoreItsCache(bool deleteOriginal)
    {
        var ocr = new GatedWorkspaceOcr();
        var worker = new BackgroundAttachmentOcr();
        using var fixture = new Fixture(new LocalAttachmentParser(ocr), worker);
        await using var stopWorker = worker;
        var initial = await fixture.Workspace.ImportLocalAsync(fixture.Input("screenshot.png", Convert.FromBase64String(TinyPng)))
            .WaitAsync(OcrCheckTimeout);
        await ocr.Entered.Task.WaitAsync(OcrCheckTimeout);
        if (deleteOriginal) await fixture.Library.DeleteManagedCopyAsync(initial.Id).WaitAsync(OcrCheckTimeout);
        else await fixture.Library.ClearParsedCacheAsync(initial.Id).WaitAsync(OcrCheckTimeout);
        var barrier = worker.TrySchedule(Guid.NewGuid(), _ => Task.CompletedTask) ?? throw new InvalidOperationException();
        ocr.Release.TrySetResult();
        await barrier.WaitAsync(OcrCheckTimeout);

        Assert.Null(fixture.Archive.ReadAttachmentInfo("10001", initial.Id));
        var retained = fixture.Archive.ReadLibraryAsset("10001", initial.Id);
        if (deleteOriginal) Assert.Null(retained);
        else Assert.NotNull(retained?.BlobId);
    }

    [Fact]
    public async Task OcrQueueHasABoundAndDisposesWaitingJobsWithoutRunningThem()
    {
        await using var worker = new BackgroundAttachmentOcr();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = worker.TrySchedule(Guid.NewGuid(), async token =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }) ?? throw new InvalidOperationException();
        await entered.Task.WaitAsync(OcrCheckTimeout);
        var started = 0;
        var batch = Enumerable.Range(0, 16).Select(_ => worker.TrySchedule(Guid.NewGuid(), _ =>
        {
            Interlocked.Increment(ref started);
            return Task.CompletedTask;
        })).ToArray();
        Assert.Equal(15, batch.OfType<Task>().Count());
        Assert.Null(batch[^1]);
        await worker.DisposeAsync();
        await Task.WhenAll(batch.OfType<Task>().Append(running)).WaitAsync(OcrCheckTimeout);
        Assert.Equal(0, started);
    }

    internal sealed class GatedWorkspaceOcr : IAttachmentOcr
    {
        internal const string Recognized = "Synthetic OCR text from the retained original.";
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);

        public async Task<string?> ReadImageTextAsync(byte[] image, CancellationToken cancellationToken = default)
        {
            await WaitAsync(cancellationToken);
            return Recognized;
        }

        public async Task<IReadOnlyList<AttachmentOcrPage>> ReadPdfTextAsync(byte[] pdf, IReadOnlyList<int> pages,
            CancellationToken cancellationToken = default)
        {
            await WaitAsync(cancellationToken);
            return pages.Select(page => new AttachmentOcrPage(page, Recognized)).ToArray();
        }

        private async Task WaitAsync(CancellationToken token)
        {
            Interlocked.Increment(ref _calls);
            Entered.TrySetResult();
            await Release.Task.WaitAsync(token);
        }
    }
}
