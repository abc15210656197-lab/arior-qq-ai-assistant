using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using Xunit.Abstractions;

namespace QqAiAssistant.App.Tests.Services;

public sealed class CodexCliScopedMediaPrefetchTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset Start = new(2026, 11, 10, 2, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    [Fact]
    public async Task LaterAttachmentsCanFinishWhileHeadIsPendingAndOnlyPublishInScopeOrder()
    {
        var generation = Guid.NewGuid();
        var messages = Enumerable.Range(0, 12).Select(index => Message("group-a", $"qq-{index}", index)).ToList();
        messages.Add(Message("group-b", messages[0].MessageId, 0));
        var headImage = Image(messages[0], 1);
        var headFile = File(messages[0], 3);
        var followingMessage = messages[9];
        var followingImage = Image(followingMessage, 0);
        var failedFile = File(messages[10], 2);
        var farImage = Image(messages[^2], 0);
        var otherGroup = Image(messages[^1], 0);
        var headStarted = Gate();
        var releaseHead = Gate();
        var headFileOpened = Gate();
        var followingLoaded = Gate();
        var started = new ConcurrentBag<string>();
        using var cancel = new CancellationTokenSource(Deadline);
        var images = new HarnessImageMaterialSource(generation, [otherGroup, farImage, followingImage, headImage], true,
            async (item, token) =>
            {
                started.Add(item.Id);
                if (item == headImage)
                {
                    headStarted.TrySetResult();
                    await releaseHead.Task.WaitAsync(token);
                }
                var result = Visual(item.Id);
                if (item == followingImage) followingLoaded.TrySetResult();
                return result;
            });
        var files = Files(generation, [failedFile, headFile], (item, _) =>
        {
            started.Add(item.Id);
            if (item == failedFile) throw new HarnessMaterialReadException("file_source_changed");
            headFileOpened.TrySetResult();
            return Task.FromResult(TextLease(item, "synthetic text"));
        });

        using var media = CodexCliScopedMedia.CreateStreaming(generation, images, files, [], [], cancel.Token);
        await using var prefetch = media.BeginPrefetch(messages, cancel.Token);
        await using (var reader = media.PrepareForMessageAsync(messages[0], cancel.Token).GetAsyncEnumerator())
        {
            var first = reader.MoveNextAsync().AsTask();
            await Task.WhenAll(headStarted.Task, headFileOpened.Task, followingLoaded.Task).WaitAsync(cancel.Token);
            Assert.False(first.IsCompleted);
            Assert.Equal(0, media.StreamProgress.Snapshot.Processed);
            Assert.Equal(new[] { headImage.Id, headFile.Id, followingImage.Id }.Order(StringComparer.Ordinal),
                started.Order(StringComparer.Ordinal));
            releaseHead.SetResult();
            Assert.True(await first.WaitAsync(cancel.Token));
            AssertImage(media, reader.Current, messages[0], headImage);
            Assert.True(await reader.MoveNextAsync());
            Assert.Equal("attachment_" + headFile.Id + "_1", reader.Current.MessageId);
            AssertOrigin(reader.Current, messages[0], headFile.ElementPosition);
            Assert.StartsWith("synthetic text", reader.Current.Text, StringComparison.Ordinal);
            Assert.False(await reader.MoveNextAsync());
        }

        var available = new List<AiEvidence>();
        foreach (var message in messages.Skip(1))
            await foreach (var evidence in media.PrepareForMessageAsync(message, cancel.Token))
                available.Add(evidence);
        Assert.Collection(available,
            evidence => AssertImage(media, evidence, followingMessage, followingImage),
            evidence => AssertImage(media, evidence, messages[^2], farImage),
            evidence => AssertImage(media, evidence, messages[^1], otherGroup));
        await foreach (var evidence in media.PrepareTrailingAsync(cancel.Token))
            Assert.Fail("Every listed attachment belongs to a consumed original.");
        var progress = media.StreamProgress.Snapshot;
        Assert.Equal(6, progress.Total);
        Assert.Equal(6, progress.Processed);
        Assert.Equal(4, progress.ReadyImages);
        Assert.Equal(1, progress.ReadyFiles);
        Assert.Equal(1, progress.Failed);
        Assert.Equal(1, progress.FileTextChunks);
        Assert.True(progress.IsFinished);
    }

    [Fact]
    public async Task PrefetchDoesNotReadPdfPagesBeforeConsumption()
    {
        const int pages = 256;
        var generation = Guid.NewGuid();
        var messages = new[] { Message("group-a", "long-pdf", 0), Message("group-a", "later-image", 1) };
        var pdf = File(messages[0], 1, "scanned-record.pdf");
        var image = Image(messages[1], 0);
        var laterImageLoaded = Gate();
        var pdfOpened = Gate();
        var textReads = 0;
        var visualReads = 0;
        var closed = 0;
        using var cancel = new CancellationTokenSource(Deadline);

        var images = new HarnessImageMaterialSource(generation, [image], true, (item, _) =>
        {
            laterImageLoaded.SetResult();
            return Task.FromResult(Visual(item.Id));
        });
        var files = Files(generation, [pdf], (item, _) =>
        {
            pdfOpened.SetResult();
            return Task.FromResult(new HarnessFileReadLease((unit, _, _, token) =>
            {
                token.ThrowIfCancellationRequested();
                Interlocked.Increment(ref textReads);
                return Task.FromResult(new HarnessFileMaterialPage(item.Id, item.SourceMessageId, unit,
                    "page " + unit, "text for page " + unit, null, unit == pages ? null : unit + 1,
                    pages, true, "") { VisualPageNumber = unit });
            }, (page, token) =>
            {
                token.ThrowIfCancellationRequested();
                Interlocked.Increment(ref visualReads);
                return Task.FromResult(Visual(Id("pdf-page-" + page)));
            }, new DisposeAction(() => Interlocked.Increment(ref closed)), pages)
            { PdfPageCount = pages });
        }, pageImages: true);

        using var media = CodexCliScopedMedia.CreateStreaming(generation, images, files, [], [], cancel.Token);
        await using var prefetch = media.BeginPrefetch(messages, cancel.Token);
        await using (var reader = media.PrepareForMessageAsync(messages[0], cancel.Token).GetAsyncEnumerator())
        {
            Assert.True(await reader.MoveNextAsync());
            await Task.WhenAll(pdfOpened.Task, laterImageLoaded.Task).WaitAsync(cancel.Token);
            for (var page = 1; page <= pages; page++)
            {
                Assert.Equal(page, Volatile.Read(ref textReads));
                Assert.Equal(page, Volatile.Read(ref visualReads));
                Assert.Equal(page, media.StreamProgress.Snapshot.ScannedPdfPages);
                Assert.Equal(0, media.StreamProgress.Snapshot.Processed);
                Assert.StartsWith("text for page " + page + "\n", reader.Current.Text, StringComparison.Ordinal);
                AssertOrigin(reader.Current, messages[0], 1);
                Assert.True(await reader.MoveNextAsync());
                Assert.NotNull(media.FindImage(reader.Current.MessageId));
                AssertOrigin(reader.Current, messages[0], 1);
                Assert.Equal(page, Volatile.Read(ref visualReads));
                Assert.Equal(page < pages, await reader.MoveNextAsync());
            }
        }

        Assert.Equal(1, closed);
        await foreach (var evidence in media.PrepareForMessageAsync(messages[1], cancel.Token))
            AssertImage(media, evidence, messages[1], image);
        await foreach (var evidence in media.PrepareTrailingAsync(cancel.Token))
            Assert.Fail("The complete PDF and the later picture have already been consumed.");
        Assert.Equal(pages, media.StreamProgress.Snapshot.FileTextChunks);
        Assert.Equal(1, media.StreamProgress.Snapshot.ReadyFiles);
        Assert.Equal(1, media.StreamProgress.Snapshot.ReadyImages);
    }

    [Fact]
    public async Task CancellationReclaimsPendingWorkersAndUnpublishedAttachments()
    {
        var generation = Guid.NewGuid();
        var messages = new[] { Message("group-a", "pending", 0), Message("group-a", "prepared", 1) };
        var pending = Image(messages[0], 0);
        var preparedImage = Image(messages[1], 2);
        var preparedFile = File(messages[1], 1);
        var pendingStopped = Gate();
        var imageReady = new TaskCompletionSource<HarnessImageAsset>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fileReady = Gate();
        var closed = 0;
        using var cancel = new CancellationTokenSource(Deadline);
        var images = new HarnessImageMaterialSource(generation, [pending, preparedImage], true, async (item, token) =>
        {
            if (item == pending)
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                finally { pendingStopped.TrySetResult(); }
            }
            var asset = Visual(item.Id);
            imageReady.SetResult(asset);
            return asset;
        });
        var files = Files(generation, [preparedFile], (item, _) =>
        {
            fileReady.SetResult();
            return Task.FromResult(TextLease(item, "unpublished", new DisposeAction(() => Interlocked.Increment(ref closed))));
        });

        using var media = CodexCliScopedMedia.CreateStreaming(generation, images, files, [], [], cancel.Token);
        HarnessImageAsset ready;
        await using (var prefetch = media.BeginPrefetch(messages, cancel.Token))
        await using (var reader = media.PrepareForMessageAsync(messages[0], cancel.Token).GetAsyncEnumerator())
        {
            var first = reader.MoveNextAsync().AsTask();
            ready = await imageReady.Task.WaitAsync(cancel.Token);
            await fileReady.Task.WaitAsync(cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Deadline));
            await pendingStopped.Task.WaitAsync(Deadline);
        }

        Assert.Equal(1, Volatile.Read(ref closed));
        Assert.All(ready.EncodedBytes.ToArray(), value => Assert.Equal((byte)0, value));
        Assert.Equal(0, media.PreparedImageCount);
        Assert.Equal(0, media.StreamProgress.Snapshot.Processed);
        Assert.False(media.StreamProgress.Snapshot.IsFinished);
    }

    [Theory]
    [InlineData("source_changed")]
    [InlineData("outside_scope")]
    public async Task PrefetchedImageRechecksItsSourceBeforePublication(string failure)
    {
        var generation = Guid.NewGuid();
        var messages = new[] { Message("group-a", "earlier", 0), Message("group-a", "image", 1) };
        var image = Image(messages[1], 0);
        var prepared = new TaskCompletionSource<HarnessImageAsset>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sourceChanged = 0;
        using var cancel = new CancellationTokenSource(Deadline);
        var images = new HarnessImageMaterialSource(generation, [image], true, (item, _) =>
        {
            var result = Visual(item.Id);
            result.VerifySource = token =>
            {
                token.ThrowIfCancellationRequested();
                if (Volatile.Read(ref sourceChanged) != 0)
                    throw new AttachmentReadException(failure, "synthetic source revision");
            };
            prepared.SetResult(result);
            return Task.FromResult(result);
        });
        using var media = CodexCliScopedMedia.CreateStreaming(generation, images, null, [], [], cancel.Token);
        await using var prefetch = media.BeginPrefetch(messages, cancel.Token);
        await foreach (var evidence in media.PrepareForMessageAsync(messages[0], cancel.Token))
            Assert.Fail("The first original has no attachment.");
        var asset = await prepared.Task.WaitAsync(cancel.Token);
        Volatile.Write(ref sourceChanged, 1);

        await using var reader = media.PrepareForMessageAsync(messages[1], cancel.Token).GetAsyncEnumerator();
        if (failure == "outside_scope")
        {
            var rejected = await Assert.ThrowsAsync<AttachmentReadException>(() => reader.MoveNextAsync().AsTask());
            Assert.Equal(failure, rejected.Code);
            Assert.Equal(0, media.StreamProgress.Snapshot.Processed);
        }
        else
        {
            Assert.False(await reader.MoveNextAsync());
            Assert.Equal(1, media.StreamProgress.Snapshot.Failed);
        }
        Assert.Null(media.FindImage(asset.SourceEvidenceId));
        Assert.All(asset.EncodedBytes.ToArray(), value => Assert.Equal((byte)0, value));
    }

    [Fact]
    public async Task ConcurrentImageDecodersShareTheMemoryBudgetAndCancelWaiters()
    {
        using var deadline = new CancellationTokenSource(Deadline);
        using var stopWaiting = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var budget = new AttachmentImageReader.DecodeBudget(() => 100);
        Task<IDisposable?> waiting;
        using (var second = await budget.ReserveAsync(45, deadline.Token))
        {
            Assert.NotNull(second);
            using (var first = await budget.ReserveAsync(35, deadline.Token))
            {
                Assert.NotNull(first);
                waiting = budget.ReserveAsync(50, deadline.Token).AsTask();
                var cancelled = budget.ReserveAsync(30, stopWaiting.Token).AsTask();
                Assert.False(waiting.IsCompleted);
                Assert.False(cancelled.IsCompleted);
                stopWaiting.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
                Assert.False(waiting.IsCompleted);
            }
            using var admitted = await waiting.WaitAsync(deadline.Token);
            Assert.NotNull(admitted);
        }
        Assert.Null(await budget.ReserveAsync(101, deadline.Token));
    }

    [Fact]
    public async Task FixedArchiveComparisonMeasuresReadinessWaitAndCoverageAtTheSamePlannerEntry()
    {
        var groups = Enumerable.Range(1, 4).Select(index => "group-" + index).ToArray();
        var archive = groups.SelectMany(group => Enumerable.Range(1, 4).Select(index =>
        {
            var time = Start.AddMinutes(index);
            var text = new MessageElement(0, MessageElementKind.Text,
                $"synthetic original {group}/{index}\n{new string('a', 13_000)}");
            var reply = new MessageElement(1, MessageElementKind.ReplyReference, "[回复]", new Dictionary<string, string>
            {
                ["message_id"] = MessageIdentity.CreateStableNative(group, "1").MessageId
            });
            return new CanonicalMessage(MessageIdentity.CreateStableNative(group, index.ToString(CultureInfo.InvariantCulture)),
                group, group, "sender", "synthetic sender", time, time, time,
                index == 1 ? [text] : [text, reply]);
        })).ToArray();
        var entries = archive.Select(message => Message(message.GroupId, message.MessageId,
            (int)(message.ServerTimestampUtc - Start).TotalMinutes)).ToArray();
        var imageCatalog = entries.Select(message => Image(message, 2)).ToArray();
        var fileCatalog = entries.Select(message => File(message, 3)).ToArray();
        var imageOrder = imageCatalog.Select((item, index) => (item.Id, index)).ToDictionary(item => item.Id, item => item.index);
        var fileOrder = fileCatalog.Select((item, index) => (item.Id, index)).ToDictionary(item => item.Id, item => item.index);

        // Warm both code paths without fixture delays before comparing steady-state readiness.
        await RunAsync(prefetch: false, simulateDelay: false);
        await RunAsync(prefetch: true, simulateDelay: false);
        var serial = await RunAsync(prefetch: false);
        var parallel = await RunAsync(prefetch: true);
        Assert.True(serial.ReadySegments.Count > 1);
        Assert.Equal(serial.ReadySegments.Count, parallel.ReadySegments.Count);
        Assert.Equal(serial.CutReasons, parallel.CutReasons);
        Assert.Equal(FullReadCutReason.TextWireBytes, serial.CutReasons[0]);
        Assert.Equal(FullReadCutReason.EndOfMaterials, serial.CutReasons[^1]);
        output.WriteLine(serial.Describe("serial"));
        output.WriteLine(parallel.Describe("prefetch"));
        Assert.Equal(entries.Length * 3, serial.OrderedEvidence.Length);
        Assert.Equal(serial.OrderedEvidence, parallel.OrderedEvidence);
        Assert.Equal(serial.Progress, parallel.Progress);
        Assert.Equal(imageCatalog.Length, parallel.Progress.ReadyImages);
        Assert.Equal(fileCatalog.Length, parallel.Progress.ReadyFiles);
        Assert.Equal(1, serial.PeakPreparing);
        Assert.InRange(parallel.PeakPreparing, 2, 3);
        Assert.Equal(1, serial.PeakLeases);
        Assert.InRange(parallel.PeakLeases, 1, 3);

        async Task<Timing> RunAsync(bool prefetch, bool simulateDelay = true)
        {
            var manager = new ActiveQueryScopeManager();
            var proposed = manager.Propose(new QueryScope(groups, Start, Start.AddDays(1)));
            var active = manager.Apply(proposed, manager.Confirm(proposed));
            // Force multiple requests through the wire budget, independent of group boundaries.
            var planner = new FullReadPlanner(manager, new ArchiveStore(archive), inputByteBudget: 40_000);
            using var cancel = new CancellationTokenSource(Deadline);
            var probe = new ResourceProbe();
            var images = new HarnessImageMaterialSource(active.Generation, imageCatalog, true, async (item, token) =>
            {
                using var loading = probe.BeginPreparation();
                if (simulateDelay) await Task.Delay(30 + imageOrder[item.Id] * 13 % 31, token).ConfigureAwait(false);
                return Visual(item.Id);
            });
            var files = Files(active.Generation, fileCatalog, async (item, token) =>
            {
                using var loading = probe.BeginPreparation();
                var index = fileOrder[item.Id];
                if (simulateDelay) await Task.Delay(48 + index * 17 % 37, token).ConfigureAwait(false);
                return TextLease(item, $"synthetic file {index}", probe.OpenLease());
            });
            using var media = CodexCliScopedMedia.CreateStreaming(active.Generation, images, files, [], [], cancel.Token);
            var ready = new List<double>();
            var stopwatch = Stopwatch.StartNew();
            var plan = await planner.BuildStreamingAsync(active.Generation, "summarize this synthetic archive",
                media.PrepareForMessageAsync, (_, batch, _) =>
                {
                    if (batch.Index == 1)
                        Assert.InRange(media.StreamProgress.Snapshot.ReadyFiles, 1, fileCatalog.Length - 1);
                    ready.Add(stopwatch.Elapsed.TotalMilliseconds);
                    return ValueTask.CompletedTask;
                }, cancel.Token, prepareIndependentAttachments: media.PrepareTrailingAsync,
                beginMediaPrefetch: prefetch ? media.BeginPrefetch : null);
            stopwatch.Stop();
            Assert.Equal(0, probe.Preparing);
            Assert.Equal(0, probe.OpenLeases);
            var allEvidence = plan.Batches.SelectMany(batch => batch.Evidence)
                .Where(item => !item.IsReadOnlyOverlapContext).ToArray();
            Assert.Equal(archive.Select(message => message.MessageId), allEvidence
                .Where(item => item.FullReadAnchorMessageId is null).Select(item => item.MessageId));
            Assert.Equal(12, allEvidence.Count(item => item.ReplyToMessageIds.Count == 1));
            var evidence = allEvidence
                .Select(item =>
                    $"{item.Metadata?.GroupId}/{item.FullReadAnchorMessageId}/{item.MessageId}/{item.Text}/" +
                    $"{media.FindImage(item.MessageId)?.Sha256}/{string.Join(",", item.ReplyToMessageIds)}")
                .ToArray();
            return new(ready, plan.Batches.Select(batch => batch.CutReason).ToArray(),
                stopwatch.Elapsed.TotalMilliseconds, probe.PeakPreparing, probe.PeakLeases,
                media.StreamProgress.Snapshot, evidence);
        }
    }

    private sealed record Timing(IReadOnlyList<double> ReadySegments, FullReadCutReason[] CutReasons,
        double PlannerMilliseconds, int PeakPreparing,
        int PeakLeases, CodexScopedMediaProgressSnapshot Progress, string[] OrderedEvidence)
    {
        internal string Describe(string mode)
        {
            // Adjacent readiness gaps beyond a 70 ms synthetic read are a diagnostic
            // for arrival cadence. The test assertions use the emitted batches and resource counts.
            const double readerMilliseconds = 70;
            var idleGaps = ReadySegments.Zip(ReadySegments.Skip(1),
                (previous, next) => Math.Max(0, next - previous - readerMilliseconds)).ToArray();
            var timestamps = string.Join(",", ReadySegments.Select(time => time.ToString("F1", CultureInfo.InvariantCulture)));
            return string.Join(", ",
                FormattableString.Invariant($"{mode}: first_ready_ms={ReadySegments.First():F1}, planner_ms={PlannerMilliseconds:F1}"),
                FormattableString.Invariant($"readiness_wait_ms={idleGaps.Sum():F1}, largest_wait_ms={idleGaps.DefaultIfEmpty(0).Max():F1}"),
                $"peak_preparing={PeakPreparing}, peak_file_leases={PeakLeases}, peak_file_payload_bytes={PeakLeases * ResourceProbe.LeaseBytes}",
                $"segments={ReadySegments.Count}, segment_ready_ms=[{timestamps}], evidence={OrderedEvidence.Length}",
                $"images={Progress.ReadyImages}, files={Progress.ReadyFiles}");
        }
    }

    private sealed class ResourceProbe
    {
        internal const int LeaseBytes = 256 * 1024;
        private readonly Lock _gate = new();
        internal int Preparing { get; private set; }
        internal int PeakPreparing { get; private set; }
        internal int OpenLeases { get; private set; }
        internal int PeakLeases { get; private set; }

        internal IDisposable BeginPreparation()
        {
            lock (_gate) PeakPreparing = Math.Max(PeakPreparing, ++Preparing);
            return new DisposeAction(() => { lock (_gate) Preparing--; });
        }

        internal IDisposable OpenLease()
        {
            var allocated = new byte[LeaseBytes];
            lock (_gate) PeakLeases = Math.Max(PeakLeases, ++OpenLeases);
            return new DisposeAction(() =>
            {
                Array.Clear(allocated);
                lock (_gate) OpenLeases--;
            });
        }
    }

    private sealed class ArchiveStore(IReadOnlyList<CanonicalMessage> archive) : IMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException("Expected a scoped archive read.");
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => archive;
    }

    private static AiEvidence Message(string groupId, string id, int minute) =>
        new(id, "synthetic original " + id, Metadata: new AiSourceMetadata(groupId, "sender", Start.AddMinutes(minute), [])
        { GroupId = groupId });

    private static HarnessImageMaterialDescriptor Image(AiEvidence message, int position) =>
        new(Id($"image-{message.Metadata!.GroupId}-{message.MessageId}-{position}"), message.MessageId, "synthetic picture",
            message.Metadata.ServerTimestampUtc, position) { GroupId = message.Metadata.GroupId };

    private static HarnessFileMaterialDescriptor File(AiEvidence message, int position, string name = "sample.txt") =>
        new(Id($"file-{message.Metadata!.GroupId}-{message.MessageId}-{position}"), message.MessageId, name, "synthetic file",
            message.Metadata.ServerTimestampUtc, position) { GroupId = message.Metadata.GroupId };

    private static HarnessImageAsset Visual(string id) =>
        new(id, "attachment_" + id + "_1", "image/png", Png, 100) { PixelWidth = 1, PixelHeight = 1 };

    private static HarnessFileMaterialSource Files(Guid generation, HarnessFileMaterialDescriptor[] files,
        Func<HarnessFileMaterialDescriptor, CancellationToken, Task<HarnessFileReadLease>> open, bool pageImages = false) =>
        new(generation, files, true, (_, _, _, _, _) => throw new InvalidOperationException("The fixture uses native file leases."),
            pageImages ? (_, _, _) => throw new InvalidOperationException("The fixture uses native PDF page leases.") : null)
        { OpenFullReadFile = (item, _, token) => open(item, token) };

    private static HarnessFileReadLease TextLease(HarnessFileMaterialDescriptor file, string text, IDisposable? owner = null) =>
        new((unit, _, _, token) =>
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new HarnessFileMaterialPage(file.Id, file.SourceMessageId, unit, "text", text,
                null, null, 1, false, ""));
        }, (_, _) => throw new InvalidOperationException("The synthetic file is plain text."), owner);

    private static void AssertImage(CodexCliScopedMedia media, AiEvidence evidence, AiEvidence parent,
        HarnessImageMaterialDescriptor image)
    {
        var payload = Assert.IsType<HarnessImageAsset>(media.FindImage(evidence.MessageId));
        Assert.Equal(image.Id, payload.Id);
        Assert.Equal(Png, payload.EncodedBytes.ToArray());
        AssertOrigin(evidence, parent, image.ElementPosition);
    }

    private static void AssertOrigin(AiEvidence evidence, AiEvidence parent, int position)
    {
        Assert.Equal(parent.MessageId, evidence.FullReadAnchorMessageId);
        var metadata = Assert.IsType<AiSourceMetadata>(evidence.Metadata);
        Assert.Equal(parent.Metadata!.GroupId, metadata.GroupId);
        Assert.Equal(parent.Metadata.SenderDisplayName, metadata.SenderDisplayName);
        Assert.Equal(position, Assert.Single(metadata.Resources).ElementPosition);
    }

    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static string Id(string seed) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed)));

    private sealed class DisposeAction(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
