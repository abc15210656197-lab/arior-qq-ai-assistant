using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;

namespace QqAiAssistant.App.Tests.Services;

public sealed class HarnessMediaMcpTests
{
    private const string Token = "synthetic-media-material-token";
    private static readonly Guid Scope = Guid.Parse("88991010-0a94-4a32-89e6-77737451b889");
    private static readonly DateTimeOffset At = new(2026, 8, 20, 0, 0, 0, TimeSpan.Zero);
    private static readonly string ImageId = new('A', 64), FileId = new('B', 64);

    [Fact]
    public async Task ImageListingHasOnlyBoundMetadataAndDoesNotDownloadAnyPixels()
    {
        var reads = 0;
        var source = new HarnessImageMaterialSource(Scope, [new(ImageId, "original_photo", "synthetic label", At, 1)], false,
            (_, _) => { reads++; return Task.FromResult(Asset()); });
        using var images = new HarnessQuestionImageMaterials(source, true, 0, () => true);
        await using var server = new HarnessMaterialMcpServer(_ => true, Token); await server.StartAsync();
        var set = server.RegisterMaterialSet(Scope, [], new(images, _ => "q123456789abc_1")); using var client = Client();
        using var listed = await Rpc(client, set, HarnessMaterialMcpServer.ImageListToolName, new { });
        using var payload = Payload(listed);
        Assert.Equal("q123456789abc_1", payload.RootElement.GetProperty("images")[0].GetProperty("source_message_id").GetString());
        Assert.False(payload.RootElement.GetProperty("listing_complete").GetBoolean());
        Assert.Equal(0, payload.RootElement.GetProperty("delivered_images").GetInt32());
        Assert.Equal(0, reads);
        Assert.DoesNotContain("data:image", listed.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImageReadPreparesOneImageButReturnsNoBase64OrFalseDeliveredClaim()
    {
        var reads = 0; var source = new HarnessImageMaterialSource(Scope, [new(ImageId, "original_photo", "synthetic", At, 0)], true,
            (_, _) => { reads++; return Task.FromResult(Asset()); });
        using var images = new HarnessQuestionImageMaterials(source, true, 0, () => true);
        var view = new HarnessImageMaterialView(images, _ => "q123456789abc_1");
        await using var server = new HarnessMaterialMcpServer(_ => true, Token); await server.StartAsync();
        var set = server.RegisterMaterialSet(Scope, [], view); using var client = Client();
        using var result = await Rpc(client, set, HarnessMaterialMcpServer.ImageReadToolName, new { image_id = ImageId });
        using var payload = Payload(result);
        Assert.True(payload.RootElement.GetProperty("image_prepared").GetBoolean());
        Assert.Equal(0, payload.RootElement.GetProperty("delivered_images").GetInt32());
        Assert.Single(view.Capture());
        Assert.Equal(1, reads);
        Assert.DoesNotContain("data:image", result.RootElement.GetRawText(), StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(result.RootElement.GetRawText()) <= 8192);
    }

    [Fact]
    public async Task ACodexCliSetReturnsTheReadPictureInTheToolResultAndCountsItDelivered()
    {
        var reads = 0; var source = new HarnessImageMaterialSource(Scope, [new(ImageId, "original_photo", "synthetic", At, 0)], true,
            (_, _) => { reads++; return Task.FromResult(Asset()); });
        using var images = new HarnessQuestionImageMaterials(source, true, 0, () => true);
        var view = new HarnessImageMaterialView(images, id => id);
        await using var server = new HarnessMaterialMcpServer(_ => true, Token); await server.StartAsync();
        var set = server.RegisterInlineImageSet(Scope, view, null); using var client = Client();

        using var result = await Rpc(client, set, HarnessMaterialMcpServer.ImageReadToolName, new { image_id = ImageId });
        var content = result.RootElement.GetProperty("result").GetProperty("content");
        Assert.Equal(2, content.GetArrayLength());
        Assert.Equal("image", content[1].GetProperty("type").GetString());
        Assert.Equal(Asset().MimeType, content[1].GetProperty("mimeType").GetString());
        Assert.Equal(Convert.ToBase64String(Asset().EncodedBytes.Span), content[1].GetProperty("data").GetString());
        using var payload = Payload(result);
        Assert.True(payload.RootElement.GetProperty("image_in_this_result").GetBoolean());
        Assert.Equal(1, images.Status.DeliveredImages);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task ACodexCliSetOffersOnlyReadOnlyMediaToolsAndNoMessageTextTools()
    {
        var source = new HarnessImageMaterialSource(Scope, [new(ImageId, "original_photo", "synthetic", At, 0)], true,
            (_, _) => Task.FromResult(Asset()));
        using var images = new HarnessQuestionImageMaterials(source, true, 0, () => true);
        await using var server = new HarnessMaterialMcpServer(_ => true, Token); await server.StartAsync();
        var set = server.RegisterInlineImageSet(Scope, new HarnessImageMaterialView(images, id => id), null); using var client = Client();
        using var response = await client.PostAsync(set.Url, new StringContent(
            """{"jsonrpc":"2.0","id":7,"method":"tools/list","params":{}}""", Encoding.UTF8, "application/json"));
        using var listed = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var tools = listed.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
        Assert.Contains(tools, tool => tool.GetProperty("name").GetString() == HarnessMaterialMcpServer.ImageReadToolName);
        Assert.DoesNotContain(tools, tool => tool.GetProperty("name").GetString() is HarnessMaterialMcpServer.ListToolName or HarnessMaterialMcpServer.ReadToolName);
        Assert.All(tools, tool => Assert.True(tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean()));
        Assert.Contains(tools, tool => tool.GetProperty("description").GetString()!.Contains("画面在本工具结果中返回", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnknownOrAdditionalImageArgumentsCannotBroadenScope()
    {
        var reads = 0; var source = new HarnessImageMaterialSource(Scope, [new(ImageId, "source", "synthetic", At, 0)], true,
            (_, _) => { reads++; return Task.FromResult(Asset()); });
        using var images = new HarnessQuestionImageMaterials(source, true, 0, () => true);
        await using var server = new HarnessMaterialMcpServer(_ => true, Token); await server.StartAsync();
        var set = server.RegisterMaterialSet(Scope, [], new(images, _ => "q123456789abc_1")); using var client = Client();
        using var unknown = await Rpc(client, set, HarnessMaterialMcpServer.ImageReadToolName, new { image_id = new string('F', 64) });
        using var extra = await Rpc(client, set, HarnessMaterialMcpServer.ImageReadToolName, new { image_id = ImageId, url = "https://private.invalid/secret" });
        Assert.True(unknown.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.True(extra.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal(0, reads);
        Assert.DoesNotContain("private.invalid", extra.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RevokedSetCannotLoadAnImageEvenWithAFormerlyValidReference()
    {
        var reads = 0; var active = true;
        var source = new HarnessImageMaterialSource(Scope, [new(ImageId, "source", "synthetic", At, 0)], true,
            (_, _) => { reads++; return Task.FromResult(Asset()); });
        using var images = new HarnessQuestionImageMaterials(source, true, 0, () => active);
        await using var server = new HarnessMaterialMcpServer(_ => active, Token); await server.StartAsync();
        var set = server.RegisterMaterialSet(Scope, [], new(images, _ => "q123456789abc_1")); using var client = Client(); active = false;
        using var result = await Rpc(client, set, HarnessMaterialMcpServer.ImageReadToolName, new { image_id = ImageId });
        Assert.True(result.RootElement.TryGetProperty("error", out _));
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task FileListingDoesNotTreatFilenameAsBodyOrPrepareAnyFile()
    {
        var reads = 0; var file = Files((_, _, _, _, _) => { reads++; throw new InvalidOperationException(); });
        await using var server = new HarnessMaterialMcpServer(_ => true, Token); await server.StartAsync();
        var set = server.RegisterMaterialSet(Scope, [], null, new(file, _ => "q123456789abc_2")); using var client = Client();
        using var result = await Rpc(client, set, HarnessMaterialMcpServer.FileListToolName, new { }); using var payload = Payload(result);
        Assert.Equal("synthetic.pdf", payload.RootElement.GetProperty("files")[0].GetProperty("name").GetString());
        Assert.Equal(0, payload.RootElement.GetProperty("prepared_files").GetInt32());
        Assert.Equal(0, file.ReadStatus.ReturnedPages);
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task FilePagesFitEntireEightKiBEnvelopeAndReconstructEveryEscapedUnicodeCharacter()
    {
        var original = string.Concat(Enumerable.Repeat("\"\\\n😀汉", 1700));
        var descriptor = File(); var info = new AttachmentDocumentInfo(new string('C', 64), "synthetic.pdf", "pdf", 1, original.Length, true, new string('提', 1000), descriptor.SourceMessageId);
        var file = Files((item, unit, offset, maximum, _) => Task.FromResult(HarnessFileMaterialPageBuilder.Build(item, info,
            new(unit, "synthetic page 1", original), offset, maximum)));
        await using var server = new HarnessMaterialMcpServer(_ => true, Token); await server.StartAsync();
        var set = server.RegisterMaterialSet(Scope, [], null, new(file, _ => "q123456789abc_2")); using var client = Client();
        var offset = 0; var pages = 0; var rebuilt = new StringBuilder();
        while (true)
        {
            using var result = await Rpc(client, set, HarnessMaterialMcpServer.FileReadToolName, new { file_id = FileId, unit = 1, offset });
            Assert.InRange(Encoding.UTF8.GetByteCount(result.RootElement.GetRawText()), 1, 8192);
            Assert.False(result.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
            using var payload = Payload(result); var text = payload.RootElement.GetProperty("text").GetString()!;
            Assert.False(char.IsLowSurrogate(text[0])); Assert.False(char.IsHighSurrogate(text[^1]));
            Assert.True(payload.RootElement.GetProperty("has_unread_visuals").GetBoolean());
            Assert.True(payload.RootElement.GetProperty("notice_shortened").GetBoolean());
            rebuilt.Append(text); pages++;
            if (payload.RootElement.GetProperty("next_offset").ValueKind == JsonValueKind.Null) break;
            var next = payload.RootElement.GetProperty("next_offset").GetInt32(); Assert.Equal(offset + text.Length, next); offset = next;
            Assert.True(pages < 100);
        }
        Assert.Equal(original, rebuilt.ToString());
        for (var attempt = 0; attempt < 100 && file.ReadStatus.ReturnedPages < pages; attempt++) await Task.Delay(10);
        Assert.Equal(pages, file.ReadStatus.ReturnedPages);
        Assert.Equal(1, file.ReadStatus.PreparedFiles);
        Assert.Contains(descriptor.SourceMessageId, file.ReturnedSourceMessageIds);
    }

    [Fact]
    public async Task UnknownFileOrExtraPathArgumentCannotReadOutsideTheCatalog()
    {
        var reads = 0; var file = Files((_, _, _, _, _) => { reads++; throw new InvalidOperationException(); });
        await using var server = new HarnessMaterialMcpServer(_ => true, Token); await server.StartAsync();
        var set = server.RegisterMaterialSet(Scope, [], null, new(file, _ => "alias")); using var client = Client();
        using var unknown = await Rpc(client, set, HarnessMaterialMcpServer.FileReadToolName, new { file_id = new string('F', 64) });
        using var extra = await Rpc(client, set, HarnessMaterialMcpServer.FileReadToolName, new { file_id = FileId, path = "D:/private-synthetic/file.pdf" });
        Assert.True(unknown.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.True(extra.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal(0, reads);
        Assert.DoesNotContain("private-synthetic", extra.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PdfPageToolReturnsOnlyABoundedReceiptAndThePagePixelsWaitForGatewayDelivery()
    {
        var reads = 0; var files = new HarnessFileMaterialSource(Scope, [File()], true,
            (_, _, _, _, _) => throw new InvalidOperationException(),
            (_, page, _) => { reads++; Assert.Equal(2, page); return Task.FromResult(Asset()); });
        using var images = new HarnessQuestionImageMaterials(new(Scope, [], true, (_, _) => throw new InvalidOperationException()), true, 0, () => true);
        var visualView = new HarnessImageMaterialView(images, _ => "q123456789abc_2");
        await using var server = new HarnessMaterialMcpServer(_ => true, Token); await server.StartAsync();
        var set = server.RegisterMaterialSet(Scope, [], visualView, new(files, _ => "q123456789abc_2", visualView)); using var client = Client();
        using var listed = await Rpc(client, set, HarnessMaterialMcpServer.FileListToolName, new { });
        using var listPayload = Payload(listed);
        Assert.True(listPayload.RootElement.GetProperty("files")[0].GetProperty("page_image_supported").GetBoolean());
        Assert.Equal(0, reads);
        using var result = await Rpc(client, set, HarnessMaterialMcpServer.FilePageImageToolName, new { file_id = FileId, page = 2 });
        using var payload = Payload(result);
        Assert.True(payload.RootElement.GetProperty("image_prepared").GetBoolean());
        Assert.True(payload.RootElement.GetProperty("image_pixels_in_next_model_request").GetBoolean());
        Assert.Equal("q123456789abc_2", payload.RootElement.GetProperty("source_message_id").GetString());
        Assert.Equal(0, payload.RootElement.GetProperty("delivered_pdf_pages").GetInt32());
        Assert.Equal(1, payload.RootElement.GetProperty("prepared_pdf_pages").GetInt32());
        Assert.Single(visualView.Capture()); Assert.Equal(1, reads);
        Assert.DoesNotContain("data:image", result.RootElement.GetRawText(), StringComparison.Ordinal);
        Assert.InRange(Encoding.UTF8.GetByteCount(result.RootElement.GetRawText()), 1, 8192);
    }

    [Fact]
    public async Task PdfPageToolRejectsExtraPathMissingPageAndNonPdfBeforeAnyVisualRead()
    {
        var reads = 0; var files = new HarnessFileMaterialSource(Scope, [File() with { DisplayName = "synthetic.docx" }], true,
            (_, _, _, _, _) => throw new InvalidOperationException(), (_, _, _) => { reads++; return Task.FromResult(Asset()); });
        using var images = new HarnessQuestionImageMaterials(new(Scope, [], true, (_, _) => throw new InvalidOperationException()), true, 0, () => true);
        var view = new HarnessImageMaterialView(images, _ => "alias");
        await using var server = new HarnessMaterialMcpServer(_ => true, Token); await server.StartAsync();
        var set = server.RegisterMaterialSet(Scope, [], view, new(files, _ => "alias", view)); using var client = Client();
        using var extra = await Rpc(client, set, HarnessMaterialMcpServer.FilePageImageToolName, new { file_id = FileId, page = 1, path = "D:/private.pdf" });
        using var missing = await Rpc(client, set, HarnessMaterialMcpServer.FilePageImageToolName, new { file_id = FileId });
        using var office = await Rpc(client, set, HarnessMaterialMcpServer.FilePageImageToolName, new { file_id = FileId, page = 1 });
        Assert.True(extra.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.True(missing.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        using var officePayload = Payload(office);
        Assert.Equal("file_page_image_unsupported", officePayload.RootElement.GetProperty("error").GetString());
        Assert.Equal(0, reads); Assert.Empty(view.Capture());
    }

    [Fact]
    public async Task EmptyStatusOnlyTextNeverClaimsTheWholeFileTextWasReturned()
    {
        var files = Files((item, unit, _, _, _) => Task.FromResult(new HarnessFileMaterialPage(item.Id, item.SourceMessageId, unit,
            "page status", "", null, null, 1, true, "未提取到文字，视觉内容待读取")));
        await using var server = new HarnessMaterialMcpServer(_ => true, Token); await server.StartAsync();
        var set = server.RegisterMaterialSet(Scope, [], null, new(files, _ => "alias")); using var client = Client();
        using var result = await Rpc(client, set, HarnessMaterialMcpServer.FileReadToolName, new { file_id = FileId });
        using var payload = Payload(result);
        Assert.Equal("", payload.RootElement.GetProperty("text").GetString());
        Assert.True(payload.RootElement.GetProperty("has_unread_visuals").GetBoolean());
        Assert.False(payload.RootElement.GetProperty("all_extracted_text_returned").GetBoolean());
    }

    private static HarnessFileMaterialSource Files(Func<HarnessFileMaterialDescriptor, int, int, int, CancellationToken, Task<HarnessFileMaterialPage>> read) =>
        new(Scope, [File()], true, read);
    private static HarnessFileMaterialDescriptor File() => new(FileId, "original_file", "synthetic.pdf", "synthetic source label", At, 1, 1234);
    private static HarnessImageAsset Asset()
    { var bytes = new byte[] { 137, 80, 78, 71, 1, 2, 3 }; var hash = Convert.ToHexString(SHA256.HashData(bytes)); return new(hash, "attachment_" + hash + "_1", "image/png", bytes, 512); }
    private static HttpClient Client()
    {
        var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token); return client;
    }
    private static async Task<JsonDocument> Rpc(HttpClient client, HarnessMaterialSetHandle set, string name, object args)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, set.Url)
        { Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments = args } }), Encoding.UTF8, "application/json") };
        using var response = await client.SendAsync(request); return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
    }
    private static JsonDocument Payload(JsonDocument rpc) => JsonDocument.Parse(rpc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!);
}
