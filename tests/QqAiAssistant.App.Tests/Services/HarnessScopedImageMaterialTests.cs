using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;

namespace QqAiAssistant.App.Tests.Services;

public sealed class HarnessScopedImageMaterialTests
{
    private static readonly Guid Scope = Guid.Parse("a3c0c869-949e-4680-ab68-16573d360c85");
    private static readonly DateTimeOffset At = new(2026, 8, 20, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CatalogIsImmutableNewestFirstAndNeverDownloadsWhileListing()
    {
        var reads = 0; var items = new[] { Item(1), Item(2) with { SentAtUtc = At.AddHours(1) } };
        var source = new HarnessImageMaterialSource(Scope, items, false, (_, _) => { reads++; return Task.FromResult(Image(1)); });
        items[0] = Item(3);
        Assert.Equal(new[] { Id(2), Id(1) }, source.Items.Select(item => item.Id));
        Assert.False(source.ListingIsComplete);
        Assert.Equal(0, reads);
        Assert.Throws<NotSupportedException>(() => ((IList<HarnessImageMaterialDescriptor>)source.Items)[0] = Item(9));
    }

    [Fact]
    public async Task UnknownImageAndUnsupportedModelCannotReachTheLoader()
    {
        var reads = 0;
        var source = Source(1, (_, _) => { reads++; return Task.FromResult(Image(1)); });
        using var state = new HarnessQuestionImageMaterials(source, false, 0, () => true);
        var unknown = await Assert.ThrowsAsync<HarnessMaterialReadException>(() => state.ReadAsync(Id(2), default));
        Assert.Equal("image_not_in_selected_scope", unknown.Code);
        var unsupported = await Assert.ThrowsAsync<HarnessMaterialReadException>(() => state.ReadAsync(Id(1), default));
        Assert.Equal("image_model_not_supported", unsupported.Code);
        Assert.Equal(0, reads);
        Assert.Equal(0, state.Status.DeliveredImages);
    }

    [Fact]
    public async Task RepeatedReadsUseOneBoundedCopyButEachNativeBatchMustRequestIt()
    {
        var reads = 0; var source = Source(1, (_, _) => { reads++; return Task.FromResult(Image(1)); });
        using var state = new HarnessQuestionImageMaterials(source, true, 0, () => true);
        var first = new HarnessImageMaterialView(state, _ => "q123456789abc_1");
        Assert.Empty(first.Capture());
        await first.ReadAsync(Id(1), default); await first.ReadAsync(Id(1), default);
        Assert.Single(first.Capture());
        var next = new HarnessImageMaterialView(state, _ => "qabcdef012345_1");
        Assert.Empty(next.Capture());
        await next.ReadAsync(Id(1), default);
        Assert.Equal("qabcdef012345_1", Assert.Single(next.Capture()).SourceEvidenceId);
        Assert.Equal(1, reads);
        Assert.Equal(1, state.Status.PreparedImages);
        Assert.Equal(0, state.Status.DeliveredImages);
        next.MarkDelivered([Id(1)]);
        Assert.Equal(1, state.Status.DeliveredImages);
        Assert.Contains("source_1", state.Status.DeliveredSourceIds);
    }

    [Fact]
    public async Task AllowsMoreThanFourSmallImagesWithinSharedByteBudgetAndRejectsOnceFiveMiBExceeded()
    {
        var reads = 0;
        var source = Source(6, (item, _) =>
        {
            reads++;
            var idx = int.Parse(item.SourceMessageId[7..]);
            return Task.FromResult(Image(idx, 1024 * 1024));
        });
        using var state = new HarnessQuestionImageMaterials(source, true, 0, () => true);
        for (var index = 1; index <= 5; index++) await state.ReadAsync(Id(index), default);
        Assert.Equal(5, reads);
        Assert.Equal(5, state.Status.PreparedImages);
        Assert.False(state.Status.LimitReached);
        var denied = await Assert.ThrowsAsync<HarnessMaterialReadException>(() => state.ReadAsync(Id(6), default));
        Assert.Equal("image_question_limit", denied.Code);
        Assert.True(state.Status.LimitReached);
        Assert.Equal(0, state.Status.DeliveredImages);
        Assert.Contains("未发送", state.Status.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SharedFiveMiBIncludesManuallySelectedImagesAndDisposesRejectedBytes()
    {
        HarnessImageAsset? rejected = null;
        var source = Source(1, (_, _) => Task.FromResult(rejected = Image(1, 2 * 1024 * 1024)));
        using var state = new HarnessQuestionImageMaterials(source, true, 4 * 1024 * 1024, () => true);
        await Assert.ThrowsAsync<HarnessMaterialReadException>(() => state.ReadAsync(Id(1), default));
        Assert.NotNull(rejected);
        Assert.All(rejected.EncodedBytes.ToArray(), value => Assert.Equal(0, value));
        Assert.Equal(0, state.Status.PreparedImages);
        Assert.True(state.Status.LimitReached);
    }

    [Theory]
    [InlineData("source_changed", "image_source_changed")]
    [InlineData("qq_source_timeout", "image_source_timeout")]
    [InlineData("qq_not_connected", "image_qq_not_connected")]
    [InlineData("qq_source_rejected", "image_source_rejected")]
    [InlineData("qq_download_address_rejected", "image_download_address_rejected")]
    [InlineData("image_size", "image_size_limit")]
    [InlineData("unknown_private_message", "image_read_failed")]
    public async Task TypedFailuresNeverBecomeVisualEvidenceOrLeakProviderText(string code, string safe)
    {
        var source = Source(1, (_, _) => throw new AttachmentReadException(code, "SYNTHETIC_PRIVATE_URL_AND_BODY"));
        using var state = new HarnessQuestionImageMaterials(source, true, 0, () => true);
        var error = await Assert.ThrowsAsync<HarnessMaterialReadException>(() => state.ReadAsync(Id(1), default));
        Assert.Equal(safe, error.Code);
        Assert.DoesNotContain("SYNTHETIC_PRIVATE", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, state.Status.FailedImages);
        Assert.Equal(0, state.Status.PreparedImages);
        Assert.Equal(0, state.Status.DeliveredImages);
    }

    [Fact]
    public async Task ScopeRevocationAfterDownloadDisposesTheReturnedImageWithoutAdmittingIt()
    {
        var active = true; var image = Image(1);
        var source = Source(1, (_, _) => { active = false; return Task.FromResult(image); });
        using var state = new HarnessQuestionImageMaterials(source, true, 0, () => active);
        var error = await Assert.ThrowsAsync<HarnessMaterialReadException>(() => state.ReadAsync(Id(1), default));
        Assert.Equal("material_scope_revoked", error.Code);
        Assert.All(image.EncodedBytes.ToArray(), value => Assert.Equal(0, value));
        Assert.Equal(0, state.Status.PreparedImages);
    }

    [Fact]
    public async Task FailedImageIsCachedForThisQuestionAndCannotTriggerRepeatedDownloads()
    {
        var reads = 0;
        using var state = new HarnessQuestionImageMaterials(Source(1, (_, _) =>
            { reads++; throw new AttachmentReadException("qq_source_timeout", "synthetic private detail"); }), true, 0, () => true);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var error = await Assert.ThrowsAsync<HarnessMaterialReadException>(() => state.ReadAsync(Id(1), default));
            Assert.Equal("image_source_timeout", error.Code);
        }
        Assert.Equal(1, reads);
        Assert.Equal(1, state.Status.FailedImages);
        Assert.Equal(0, state.Status.DeliveredImages);
    }

    [Fact]
    public async Task CancellationBeforeAndAfterLoadingDoesNotAdmitOrDeliverAnImage()
    {
        using var before = new CancellationTokenSource(); before.Cancel(); var reads = 0;
        using var after = new CancellationTokenSource(); var image = Image(1);
        var source = Source(1, (_, _) => { reads++; after.Cancel(); return Task.FromResult(image); });
        using var state = new HarnessQuestionImageMaterials(source, true, 0, () => true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => state.ReadAsync(Id(1), before.Token));
        Assert.Equal(0, reads);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => state.ReadAsync(Id(1), after.Token));
        Assert.All(image.EncodedBytes.ToArray(), value => Assert.Equal(0, value));
        Assert.Equal(0, state.Status.PreparedImages);
        Assert.Equal(0, state.Status.DeliveredImages);
    }

    [Theory]
    [InlineData(HarnessProviderRequestKind.ChatCompletions)]
    [InlineData(HarnessProviderRequestKind.Responses)]
    public async Task ParentInjectionUsesActualSelectedBytesAndReservesTheirVisualTokens(HarnessProviderRequestKind kind)
    {
        using var state = new HarnessQuestionImageMaterials(Source(1, (_, _) => Task.FromResult(Image(1))), true, 0, () => true);
        var view = new HarnessImageMaterialView(state, _ => "q123456789abc_1"); await view.ReadAsync(Id(1), default);
        var binding = Binding();
        var captured = HarnessScopedImageRequest.Capture(binding, kind, Body(kind), view.Capture());
        using var json = JsonDocument.Parse(captured.Json);
        var user = json.RootElement.GetProperty(kind == HarnessProviderRequestKind.ChatCompletions ? "messages" : "input").EnumerateArray().Last();
        var part = user.GetProperty("content")[1];
        var uri = kind == HarnessProviderRequestKind.ChatCompletions ? part.GetProperty("image_url").GetProperty("url").GetString()! : part.GetProperty("image_url").GetString()!;
        var encoded = Convert.FromBase64String(uri[(uri.IndexOf(',') + 1)..]);
        Assert.Equal(view.Capture()[0].Asset.EncodedBytes.ToArray(), encoded);
        Assert.Equal(512, captured.VisualInputReservationTokens);
        Assert.True(captured.InlineImagePayloadUtf8Bytes > 0);
        Assert.Single(captured.InjectedImageIds);
        Assert.Empty(binding.AuthorizedImageTokenBounds);
        var budget = new HarnessQuestionBudget(_ => true); var lease = budget.BeginQuestion(binding, true);
        using var call = await budget.BeginCallWithImagesAsync(lease, "synthetic_call", kind, Body(kind), view.Capture(), default);
        Assert.True(call.Reservation >= HarnessProviderRequestPolicy.InputFramingReserve + 512 + 128);
        Assert.Equal(0, state.Status.DeliveredImages);
    }

    [Fact]
    public void EngineCannotSmuggleAnUnregisteredImageOrDuplicateFieldEvenWithAnImageToolName()
    {
        var forged = Encoding.UTF8.GetBytes("""{"model":"qwen3.8-flash","messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"data:image/png;base64,AAAA"}}]}]}""");
        Assert.Throws<HarnessProviderRequestException>(() => HarnessScopedImageRequest.Capture(Binding(), HarnessProviderRequestKind.ChatCompletions, forged, []));
        var duplicates = Encoding.UTF8.GetBytes("""{"model":"first","model":"second","messages":[{"role":"user","content":"synthetic"}]}""");
        using var image = Image(1);
        Assert.Throws<HarnessProviderRequestException>(() => HarnessScopedImageRequest.Capture(Binding(), HarnessProviderRequestKind.ChatCompletions,
            duplicates, [new(Id(1), "source_1", 0, image)]));
    }

    [Fact]
    public async Task DisposeZeroesEveryQuestionOwnedVisualCopy()
    {
        var image = Image(1); var state = new HarnessQuestionImageMaterials(Source(1, (_, _) => Task.FromResult(image)), true, 0, () => true);
        await state.ReadAsync(Id(1), default); state.Dispose();
        Assert.All(image.EncodedBytes.ToArray(), value => Assert.Equal(0, value));
        await Assert.ThrowsAsync<HarnessMaterialReadException>(() => state.ReadAsync(Id(1), default));
    }

    private static HarnessQuestionBinding Binding() => new("synthetic_session", "synthetic_message", Scope, "qwen", "qwen3.8-flash", "none",
        [HarnessLocalAiClient.ListTool, HarnessLocalAiClient.ReadTool, HarnessLocalAiClient.ImageListTool, HarnessLocalAiClient.ImageReadTool], maximumOutputTokens: 128);
    private static byte[] Body(HarnessProviderRequestKind kind) => Encoding.UTF8.GetBytes(kind == HarnessProviderRequestKind.ChatCompletions
        ? """{"model":"ignored","messages":[{"role":"user","content":"synthetic request"}]}"""
        : """{"model":"ignored","input":[{"role":"user","content":[{"type":"input_text","text":"synthetic request"}]}]}""");
    private static HarnessImageMaterialSource Source(int count, Func<HarnessImageMaterialDescriptor, CancellationToken, Task<HarnessImageAsset>> read) =>
        new(Scope, Enumerable.Range(1, count).Select(Item).ToArray(), true, read);
    private static HarnessImageMaterialDescriptor Item(int index) => new(Id(index), "source_" + index, "synthetic image metadata", At, index);
    private static string Id(int index) => index.ToString("X64");
    private static HarnessImageAsset Image(int index, int length = 32)
    {
        var bytes = Enumerable.Repeat((byte)(index + 1), length).ToArray(); var id = Convert.ToHexString(SHA256.HashData(bytes));
        return new(id, "attachment_" + id + "_1", "image/png", bytes, 512);
    }
}
