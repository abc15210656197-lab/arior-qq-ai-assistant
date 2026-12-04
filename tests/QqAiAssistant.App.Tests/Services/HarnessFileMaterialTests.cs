using System.Text;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;

namespace QqAiAssistant.App.Tests.Services;

public sealed class HarnessFileMaterialTests
{
    private static readonly HarnessFileMaterialDescriptor File = new(new string('A', 64), "synthetic_file_source", "synthetic.pdf", "合成文件来源", DateTimeOffset.Parse("2026-10-29T00:00:00Z"), 0, 123);

    [Fact]
    public void CatalogCapturesMetadataWithoutLoadingAndDoesNotShareCallerArray()
    {
        var calls = 0; var items = new[] { File };
        var source = new HarnessFileMaterialSource(Guid.NewGuid(), items, true, (_, _, _, _, _) =>
        { calls++; throw new InvalidOperationException("Listing must never download."); });
        items[0] = File with { Id = new string('B', 64) };
        Assert.Equal(File.Id, Assert.Single(source.Items).Id); Assert.Equal(0, calls);
        Assert.Equal(0, source.ReadStatus.PreparedFiles); Assert.Empty(source.ReturnedSourceMessageIds);
        Assert.Empty(source.ReadStatus.PreparedAttachmentItems);
    }

    [Fact]
    public async Task ForeignIdentityInvalidPageAndCancellationNeverInvokeReader()
    {
        var calls = 0;
        var source = new HarnessFileMaterialSource(Guid.NewGuid(), [File], true, (_, _, _, _, _) =>
        { calls++; throw new InvalidOperationException(); });
        await Assert.ThrowsAsync<HarnessMaterialReadException>(() => source.ReadAsync(new string('B', 64), 1, 0, 500, default));
        await Assert.ThrowsAsync<HarnessMaterialReadException>(() => source.ReadAsync(File.Id, 0, 0, 500, default));
        await Assert.ThrowsAsync<HarnessMaterialReadException>(() => source.ReadAsync(File.Id, 1, -1, 500, default));
        await Assert.ThrowsAsync<HarnessMaterialReadException>(() => source.ReadAsync(File.Id, 1, 0, 7001, default));
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.ReadAsync(File.Id, 1, 0, 500, cancelled.Token));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task OnlyCommittedPagesGrantSourceCitationAndIncreaseReturnedCount()
    {
        var source = new HarnessFileMaterialSource(Guid.NewGuid(), [File], true, (_, _, _, _, _) => Task.FromResult(Page("synthetic")));
        await source.ReadAsync(File.Id, 1, 0, 7000, default);
        Assert.Equal(1, source.ReadStatus.PreparedFiles); Assert.Equal(0, source.ReadStatus.ReturnedPages);
        Assert.Equal(File, Assert.Single(source.ReadStatus.PreparedAttachmentItems));
        Assert.Empty(source.ReturnedSourceMessageIds);
        source.MarkPageReturned(File.Id);
        Assert.Equal(1, source.ReadStatus.ReturnedPages); Assert.Contains(File.SourceMessageId, source.ReturnedSourceMessageIds);
        Assert.Throws<HarnessMaterialReadException>(() => source.MarkPageReturned(new string('B', 64)));
    }

    [Fact]
    public async Task TokenLimitKeepsAnOriginalPrefixAcrossLaterUnitAndOffsetRequests()
    {
        var body = new string('中', 128);
        var info = new AttachmentDocumentInfo(File.Id, File.DisplayName, "pdf", 3, 3 * body.Length,
            false, "", File.SourceMessageId);
        var source = new HarnessFileMaterialSource(Guid.NewGuid(), [File], true, (item, unit, offset, max, _) =>
            Task.FromResult(HarnessFileMaterialPageBuilder.Build(item, info, new(unit, $"第 {unit} 页", body), offset, max)))
        { FileTokenLimit = checked((int)AttachmentReadBudget.EstimateText(body) + 16) };

        var late = await Assert.ThrowsAsync<HarnessMaterialReadException>(() => source.ReadAsync(File.Id, 3, 0, 7000, default));
        Assert.Equal("file_token_limit", late.Code);
        var first = await source.ReadAsync(File.Id, 1, 0, 7000, default);
        var boundary = await source.ReadAsync(File.Id, 2, 0, 7000, default);
        var repeated = await source.ReadAsync(File.Id, 2, 1, 7000, default);
        Assert.Equal(body, first.Text);
        Assert.Equal(2, first.NextUnitNumber);
        Assert.True(boundary.TokenLimited);
        Assert.InRange(boundary.Text.Length, 2, body.Length - 1);
        Assert.Equal("第 2 页", boundary.Locator);
        Assert.Null(boundary.NextUnitNumber);
        Assert.Null(boundary.NextOffset);
        Assert.Equal(boundary.Text[1..], repeated.Text);
        Assert.Equal(1, source.ReadStatus.TokenLimitedFiles);
        Assert.Equal(0, source.ReadStatus.FailedFiles);
    }

    [Fact]
    public async Task EmptyPagesAndRepeatedFragmentsDoNotInflateTheAttachmentCount()
    {
        var source = new HarnessFileMaterialSource(Guid.NewGuid(), [File], true, (_, unit, _, _, _) =>
            Task.FromResult(Page(unit == 1 ? "" : "合成正文") with { UnitNumber = unit, TotalUnits = 2 }));
        await source.ReadAsync(File.Id, 1, 0, 7000, default);
        Assert.Empty(source.ReadStatus.PreparedAttachmentItems);
        await source.ReadAsync(File.Id, 2, 0, 7000, default);
        await source.ReadAsync(File.Id, 2, 0, 7000, default);
        Assert.Equal(File, Assert.Single(source.ReadStatus.PreparedAttachmentItems));
    }

    [Fact]
    public async Task CorruptPageIdentityOrByteLimitIsRejectedWithoutClaimingPreparedOrReturned()
    {
        foreach (var page in new[] { Page("synthetic") with { SourceMessageId = "foreign_source" }, Page(new string('中', 10)) })
        {
            var source = new HarnessFileMaterialSource(Guid.NewGuid(), [File], true, (_, _, _, _, _) => Task.FromResult(page));
            await Assert.ThrowsAsync<HarnessMaterialReadException>(() => source.ReadAsync(File.Id, 1, 0, 15, default));
            Assert.Equal(1, source.ReadStatus.FailedFiles); Assert.Equal(0, source.ReadStatus.PreparedFiles);
            Assert.Equal(0, source.ReadStatus.ReturnedPages); Assert.Empty(source.ReturnedSourceMessageIds);
        }
    }

    [Fact]
    public async Task RevocationOrCancellationDuringReaderDoesNotCountLateResults()
    {
        using var cancellation = new CancellationTokenSource();
        var source = new HarnessFileMaterialSource(Guid.NewGuid(), [File], true, (_, _, _, _, _) =>
        { cancellation.Cancel(); return Task.FromResult(Page("synthetic")); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.ReadAsync(File.Id, 1, 0, 7000, cancellation.Token));
        Assert.Equal(0, source.ReadStatus.PreparedFiles); Assert.Equal(0, source.ReadStatus.ReturnedPages);
    }

    [Theory]
    [InlineData("qq_source_rejected", "file_source_rejected")]
    [InlineData("attachment_invalid_format", "file_parse_failed")]
    [InlineData("source_changed", "file_source_changed")]
    [InlineData("unknown_sensitive_code", "file_read_failed")]
    public async Task FailedFileIsAcquiredOnlyOncePerQuestionAndRetainsOnlyClosedFailure(string upstreamCode, string expectedCode)
    {
        var calls = 0;
        var source = new HarnessFileMaterialSource(Guid.NewGuid(), [File], true, (_, _, _, _, _) =>
        { calls++; throw new AttachmentReadException(upstreamCode, "SECRET upstream URL or path"); });
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var error = await Assert.ThrowsAsync<HarnessMaterialReadException>(() => source.ReadAsync(File.Id, 1, 0, 7000, default));
            Assert.Equal(expectedCode, error.Code); Assert.DoesNotContain("SECRET", error.ToString(), StringComparison.Ordinal);
            Assert.Null(error.InnerException);
        }
        Assert.Equal(1, calls); Assert.Equal(1, source.ReadStatus.FailedFiles);
        Assert.Equal(0, source.ReadStatus.PreparedFiles); Assert.Equal(0, source.ReadStatus.ReturnedPages);
        Assert.Empty(source.ReturnedSourceMessageIds);
    }

    [Fact]
    public async Task ConcurrentReadsOfFailedFileCannotRepeatAcquisition()
    {
        var calls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new HarnessFileMaterialSource(Guid.NewGuid(), [File], true, async (_, _, _, _, _) =>
        {
            Interlocked.Increment(ref calls); started.SetResult(); await release.Task;
            throw new AttachmentReadException("qq_source_timeout", "SECRET");
        });
        var first = source.ReadAsync(File.Id, 1, 0, 7000, default);
        await started.Task;
        var second = source.ReadAsync(File.Id, 1, 0, 7000, default);
        release.SetResult();
        var errors = await Task.WhenAll(
            Assert.ThrowsAsync<HarnessMaterialReadException>(() => first),
            Assert.ThrowsAsync<HarnessMaterialReadException>(() => second));
        Assert.All(errors, error => Assert.Equal("file_source_timeout", error.Code));
        Assert.Equal(1, calls); Assert.Equal(1, source.ReadStatus.FailedFiles);
    }

    [Theory]
    [InlineData("invalid_file_page")]
    [InlineData("file_page_limit")]
    public async Task InvalidPageDoesNotPreventCorrectedPageRead(string code)
    {
        var calls = 0;
        var source = new HarnessFileMaterialSource(Guid.NewGuid(), [File], true, (_, _, _, _, _) =>
        {
            if (++calls == 1) throw new HarnessMaterialReadException(code);
            return Task.FromResult(Page("synthetic"));
        });
        var error = await Assert.ThrowsAsync<HarnessMaterialReadException>(() => source.ReadAsync(File.Id, 1, 0, 3, default));
        Assert.Equal(code, error.Code); Assert.Equal(0, source.ReadStatus.FailedFiles);
        Assert.Equal("synthetic", (await source.ReadAsync(File.Id, 1, 0, 7000, default)).Text);
        Assert.Equal(2, calls); Assert.Equal(1, source.ReadStatus.PreparedFiles); Assert.Equal(0, source.ReadStatus.FailedFiles);
    }

    [Fact]
    public async Task CancelledAcquisitionCanBeRetriedWithFreshToken()
    {
        var calls = 0;
        using var cancellation = new CancellationTokenSource();
        var source = new HarnessFileMaterialSource(Guid.NewGuid(), [File], true, (_, _, _, _, token) =>
        {
            if (++calls == 1) { cancellation.Cancel(); token.ThrowIfCancellationRequested(); }
            return Task.FromResult(Page("synthetic"));
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.ReadAsync(File.Id, 1, 0, 7000, cancellation.Token));
        Assert.Equal(0, source.ReadStatus.FailedFiles);
        Assert.Equal("synthetic", (await source.ReadAsync(File.Id, 1, 0, 7000, default)).Text);
        Assert.Equal(2, calls); Assert.Equal(1, source.ReadStatus.PreparedFiles);
    }

    [Fact]
    public void UnicodePagesRespectUtf8LimitAndCanReassembleEveryCharacterWithoutSplittingSurrogates()
    {
        var text = string.Concat(Enumerable.Repeat("中文😀\"\\\n", 300));
        var info = new AttachmentDocumentInfo(new string('C', 64), File.DisplayName, "pdf", 2, text.Length, true, "图表未完整审阅", File.SourceMessageId);
        var unit = new AttachmentTextUnit(1, "第 1 页", text);
        var restored = new StringBuilder(); var offset = 0;
        while (true)
        {
            var page = HarnessFileMaterialPageBuilder.Build(File, info, unit, offset, 13);
            Assert.InRange(Encoding.UTF8.GetByteCount(page.Text), 1, 13); Assert.True(page.HasUnreadVisuals);
            restored.Append(page.Text);
            if (page.NextOffset is not { } next) { Assert.Equal(2, page.NextUnitNumber); break; }
            Assert.True(next > offset); Assert.False(char.IsLowSurrogate(text[next])); offset = next;
        }
        Assert.Equal(text, restored.ToString());
    }

    [Fact]
    public void InvalidUnicodeOffsetAndTooSmallBudgetFailInsteadOfReturningEmptyProgress()
    {
        var info = new AttachmentDocumentInfo(new string('C', 64), File.DisplayName, "pdf", 1, 2, false, "", File.SourceMessageId);
        var unit = new AttachmentTextUnit(1, "第 1 页", "😀");
        Assert.Throws<HarnessMaterialReadException>(() => HarnessFileMaterialPageBuilder.Build(File, info, unit, 1, 100));
        Assert.Throws<HarnessMaterialReadException>(() => HarnessFileMaterialPageBuilder.Build(File, info, unit, 0, 3));
    }

    [Fact]
    public void IncompleteEmptyCatalogDoesNotClaimThatNoFilesExist()
    {
        var source = new HarnessFileMaterialSource(Guid.NewGuid(), [], false, (_, _, _, _, _) => throw new InvalidOperationException());
        Assert.False(source.ListingIsComplete); Assert.Contains("目录未完整列出", source.ReadStatus.Summary, StringComparison.Ordinal);
    }
    private static HarnessFileMaterialPage Page(string text) => new(File.Id, File.SourceMessageId, 1, "第 1 页", text, null, null, 1, false, "");
}
