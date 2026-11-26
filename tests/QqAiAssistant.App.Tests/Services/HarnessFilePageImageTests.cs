using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;

namespace QqAiAssistant.App.Tests.Services;

public sealed class HarnessFilePageImageTests
{
    private static readonly Guid Scope = Guid.Parse("121baacf-3de1-4cd8-8af0-ce3b70f8d764");
    private static readonly DateTimeOffset At = new(2026, 8, 20, 0, 0, 0, TimeSpan.Zero);
    private static readonly string FileId = new('F', 64), PhotoId = new('A', 64);

    [Fact]
    public async Task PdfPagesUseTheQuestionCacheAndCanonicalFileSourceWithoutInventingTextEvidence()
    {
        var loads = 0; var files = Files((_, _, _) => { loads++; return Task.FromResult(Asset()); });
        using var state = State(); var view = new HarnessImageMaterialView(state, id => id == "file_original" ? "q123456789abc_2" : "q123456789abc_1");
        await view.ReadFilePageAsync(files, FileId, 2, default); await view.ReadFilePageAsync(files, FileId, 2, default);
        var injection = Assert.Single(view.Capture());
        Assert.Equal("q123456789abc_2", injection.SourceEvidenceId);
        Assert.NotEqual(injection.Asset.SourceEvidenceId, injection.SourceEvidenceId);
        Assert.Equal(1, loads); Assert.Equal(1, state.Status.PreparedFilePages);
        Assert.Equal(0, state.Status.CandidateImages); Assert.Equal(0, state.Status.PreparedImages);
        Assert.Equal(0, state.Status.DeliveredFilePages);
        view.MarkDelivered([injection.ImageId]);
        Assert.Equal(1, state.Status.DeliveredFilePages);
        Assert.Contains("file_original", state.Status.DeliveredSourceIds);
        var nextBatch = new HarnessImageMaterialView(state, _ => "qabcdef012345_1");
        Assert.Empty(nextBatch.Capture());
        await nextBatch.ReadFilePageAsync(files, FileId, 2, default);
        Assert.Equal("qabcdef012345_1", Assert.Single(nextBatch.Capture()).SourceEvidenceId);
        Assert.Equal(1, loads);
    }

    [Fact]
    public async Task QqPhotosAndPdfPagesAllowMoreThanFourWithinBudgetAndShareFiveMiBLimit()
    {
        var loads = 0;
        var photos = new HarnessImageMaterialSource(Scope, [new(PhotoId, "photo_original", "synthetic", At, 0)], true,
            (_, _) => Task.FromResult(Asset(1024 * 1024)));
        var files = Files((_, _, _) => { loads++; return Task.FromResult(Asset(1024 * 1024)); });
        using var state = new HarnessQuestionImageMaterials(photos, true, 0, () => true);
        var view = new HarnessImageMaterialView(state, _ => "q123456789abc_1");
        await view.ReadAsync(PhotoId, default);
        for (var page = 1; page <= 4; page++) await view.ReadFilePageAsync(files, FileId, page, default);
        Assert.Equal(4, loads);
        Assert.Equal(5, view.Capture().Length);
        var denied = await Assert.ThrowsAsync<HarnessMaterialReadException>(() => view.ReadFilePageAsync(files, FileId, 5, default));
        Assert.Equal("image_question_limit", denied.Code);
        Assert.Equal(1, state.Status.PreparedImages);
        Assert.Equal(4, state.Status.PreparedFilePages);
        Assert.True(state.Status.LimitReached);
    }

    [Fact]
    public async Task PdfPagesAlsoShareFiveMiBWithManualImagesAndZeroRejectedPixels()
    {
        var rejected = Asset(2 * 1024 * 1024); var files = Files((_, _, _) => Task.FromResult(rejected));
        using var state = State(manualBytes: 4 * 1024 * 1024);
        var view = new HarnessImageMaterialView(state, _ => "alias");
        var denied = await Assert.ThrowsAsync<HarnessMaterialReadException>(() => view.ReadFilePageAsync(files, FileId, 1, default));
        Assert.Equal("image_question_limit", denied.Code); Assert.Empty(view.Capture());
        Assert.Equal(0, state.Status.PreparedFilePages);
        Assert.False(rejected.EncodedBytes.Span.ContainsAnyExcept((byte)0));
    }

    [Fact]
    public async Task AFailedPageIsCachedWithoutUpstreamDetailsOrRepeatedWork()
    {
        var loads = 0; var files = Files((_, _, _) => { loads++; throw new AttachmentReadException("pdf_page_unavailable", "synthetic private path"); });
        using var state = State(); var view = new HarnessImageMaterialView(state, _ => "alias");
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var failure = await Assert.ThrowsAsync<HarnessMaterialReadException>(() => view.ReadFilePageAsync(files, FileId, 1, default));
            Assert.Equal("pdf_page_unavailable", failure.Code);
            Assert.DoesNotContain("private", failure.Message, StringComparison.Ordinal);
        }
        Assert.Equal(1, loads); Assert.Equal(1, state.Status.FailedFilePages); Assert.Empty(view.Capture());
    }

    [Fact]
    public async Task ForeignUnknownNonPdfAndUnsupportedModelCannotReachThePageLoader()
    {
        var loads = 0; Task<HarnessImageAsset> Load(HarnessFileMaterialDescriptor _, int __, CancellationToken ___)
        { loads++; return Task.FromResult(Asset()); }
        using var state = State(); var view = new HarnessImageMaterialView(state, _ => "alias");
        await Assert.ThrowsAsync<HarnessMaterialReadException>(() => view.ReadFilePageAsync(Files(Load, scope: Guid.NewGuid()), FileId, 1, default));
        await Assert.ThrowsAsync<HarnessMaterialReadException>(() => view.ReadFilePageAsync(Files(Load), PhotoId, 1, default));
        await Assert.ThrowsAsync<HarnessMaterialReadException>(() => view.ReadFilePageAsync(Files(Load, name: "synthetic.docx"), FileId, 1, default));
        await Assert.ThrowsAsync<HarnessMaterialReadException>(() => view.ReadFilePageAsync(Files(Load), FileId, 0, default));
        using var noVision = State(vision: false);
        var denied = await Assert.ThrowsAsync<HarnessMaterialReadException>(() => new HarnessImageMaterialView(noVision, _ => "alias").ReadFilePageAsync(Files(Load), FileId, 1, default));
        Assert.Equal("image_model_not_supported", denied.Code); Assert.Equal(0, loads);
    }

    [Fact]
    public async Task InvalidPageCanBeCorrectedWithoutCachingAWholeFileFailure()
    {
        var loads = 0; var files = Files((_, page, _) =>
        { loads++; if (page == 9) throw new AttachmentReadException("invalid_file_page", "synthetic"); return Task.FromResult(Asset()); });
        using var state = State(); var view = new HarnessImageMaterialView(state, _ => "alias");
        var invalid = await Assert.ThrowsAsync<HarnessMaterialReadException>(() => view.ReadFilePageAsync(files, FileId, 9, default));
        Assert.Equal("invalid_file_page", invalid.Code);
        await view.ReadFilePageAsync(files, FileId, 1, default);
        Assert.Equal(2, loads); Assert.Equal(0, state.Status.FailedFilePages); Assert.Single(view.Capture());
    }

    [Fact]
    public async Task CancellationAndRevocationAfterRenderingDoNotRetainOrDeliverPixels()
    {
        using var cancellation = new CancellationTokenSource(); var cancelled = Asset();
        var files = Files((_, _, _) => { cancellation.Cancel(); return Task.FromResult(cancelled); });
        using var state = State(); var view = new HarnessImageMaterialView(state, _ => "alias");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => view.ReadFilePageAsync(files, FileId, 1, cancellation.Token));
        Assert.False(cancelled.EncodedBytes.Span.ContainsAnyExcept((byte)0)); Assert.Empty(view.Capture());
        var active = true; var revoked = Asset(); var revoking = Files((_, _, _) => { active = false; return Task.FromResult(revoked); });
        using var other = State(active: () => active);
        await Assert.ThrowsAsync<HarnessMaterialReadException>(() => new HarnessImageMaterialView(other, _ => "alias").ReadFilePageAsync(revoking, FileId, 1, default));
        Assert.False(revoked.EncodedBytes.Span.ContainsAnyExcept((byte)0)); Assert.Equal(0, other.Status.PreparedFilePages);
    }

    [Theory]
    [InlineData(HarnessProviderRequestKind.ChatCompletions)]
    [InlineData(HarnessProviderRequestKind.Responses)]
    public async Task PdfScopeAndPageNoticeReachTheSameRealVisualInjectionAndTokenReservation(HarnessProviderRequestKind kind)
    {
        using var state = State(); var view = new HarnessImageMaterialView(state, _ => "q123456789abc_2");
        await view.ReadFilePageAsync(Files((_, _, _) => Task.FromResult(Asset())), FileId, 2, default);
        var binding = new HarnessQuestionBinding("synthetic_session", "synthetic_message", Scope, "qwen", "qwen3.8-flash", "none",
            [HarnessLocalAiClient.ListTool, HarnessLocalAiClient.ReadTool, HarnessLocalAiClient.FilePageImageTool], maximumOutputTokens: 128);
        var body = Encoding.UTF8.GetBytes(kind == HarnessProviderRequestKind.ChatCompletions ?
            """{"model":"ignored","messages":[{"role":"user","content":"synthetic"}]}""" :
            """{"model":"ignored","input":[{"role":"user","content":[{"type":"input_text","text":"synthetic"}]}]}""");
        var captured = HarnessScopedImageRequest.Capture(binding, kind, body, view.Capture());
        using var json = JsonDocument.Parse(captured.Json);
        var last = json.RootElement.GetProperty(kind == HarnessProviderRequestKind.ChatCompletions ? "messages" : "input").EnumerateArray().Last();
        var text = last.GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.Contains("[message_id:q123456789abc_2]", text, StringComparison.Ordinal);
        Assert.Contains("PDF 第 2 / 4 页", text, StringComparison.Ordinal);
        Assert.DoesNotContain("attachment_", text, StringComparison.Ordinal);
        Assert.Equal(512, captured.VisualInputReservationTokens);
        Assert.Single(captured.InjectedImageIds); Assert.Empty(binding.AuthorizedImageTokenBounds);
    }

    private static HarnessQuestionImageMaterials State(bool vision = true, long manualBytes = 0, Func<bool>? active = null) =>
        new(new HarnessImageMaterialSource(Scope, [], true, (_, _) => throw new InvalidOperationException()), vision, manualBytes, active ?? (() => true));
    private static HarnessFileMaterialSource Files(Func<HarnessFileMaterialDescriptor, int, CancellationToken, Task<HarnessImageAsset>> read,
        string name = "synthetic.pdf", Guid? scope = null) => new(scope ?? Scope, [new(FileId, "file_original", name, "synthetic", At, 1)], true,
            (_, _, _, _, _) => throw new InvalidOperationException("No original text requested"), read);
    private static HarnessImageAsset Asset(int length = 32)
    {
        var bytes = Enumerable.Repeat((byte)7, length).ToArray(); var id = Convert.ToHexString(SHA256.HashData(bytes));
        return new(id, "attachment_" + id + "_1", "image/png", bytes, 512, "本次仅提供 PDF 第 2 / 4 页画面；不代表其他页面已读取。");
    }
}
