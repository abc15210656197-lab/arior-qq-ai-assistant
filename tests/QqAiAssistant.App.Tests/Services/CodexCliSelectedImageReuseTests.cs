using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class CodexCliSelectedImageReuseTests
{
    private static readonly DateTimeOffset SentAt = new(2026, 11, 1, 3, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Picture = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
    private static readonly byte[] Replacement = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullReadReusesOnlyIdenticalPicturesFromTheSameSelectedMessageSlot(bool changed)
    {
        var generation = Guid.NewGuid();
        var parent = Message("group-a");
        var otherParent = Message("group-b");
        using var selected = Visual(new string('A', 64), Picture);
        var marker = Selection(parent, selected);
        var catalog = Descriptor(parent, 'B', 1);
        var adjacent = Descriptor(parent, 'C', 2);
        var otherGroup = Descriptor(otherParent, 'D', 1);
        var verified = 0;
        var source = new HarnessImageMaterialSource(generation, [otherGroup, adjacent, catalog], true, (item, _) =>
        {
            var asset = Visual(item.Id, item == catalog && changed ? Replacement : Picture);
            asset.VerifySource = _ => Interlocked.Increment(ref verified);
            return Task.FromResult(asset);
        });

        using var media = CodexCliScopedMedia.CreateStreaming(generation, source, null, [selected], [marker], default);
        var parents = new[] { parent, otherParent };
        await using var prefetch = media.BeginPrefetch(parents, default);
        var rows = new List<AiEvidence>();
        foreach (var original in parents)
        {
            await foreach (var row in media.PrepareForMessageAsync(original, default))
            {
                Assert.Equal(original.Metadata!.GroupId, row.Metadata!.GroupId);
                Assert.Equal(original.MessageId, row.FullReadAnchorMessageId);
                rows.Add(row);
            }
        }

        Assert.Same(marker, rows[0]);
        Assert.Equal(3, verified);
        var client = new CodexCliAiClient().WithFullReadImageLookup(media.FindImage);
        var sent = client.ImagesFor(new AiRequest(CodexCliAiClient.ModelId, "看图", rows)
            { FullReadResponse = FullReadResponseKind.Findings });
        string[] expected = changed ? [selected.Id, catalog.Id, adjacent.Id, otherGroup.Id] :
            [selected.Id, adjacent.Id, otherGroup.Id];
        Assert.Equal(expected, sent.Select(image => image.Id));
        Assert.Equal(expected.Length, rows.Count);
        Assert.Equal(expected.Length, media.PreparedImageCount);
        Assert.Equal(3, media.DeliveredImages(sent.Select(image => image.SourceEvidenceId).ToHashSet(StringComparer.Ordinal)));
        Assert.Equal(3, media.StreamProgress.Snapshot.ReadyImages);
        Assert.Equal(2, media.StreamProgress.Snapshot.ParsedAttachments);
    }

    [Fact]
    public async Task AnIdenticalSelectionDoesNotBypassCatalogAuthorization()
    {
        var generation = Guid.NewGuid();
        var parent = Message("group-a");
        using var selected = Visual(new string('A', 64), Picture);
        var source = new HarnessImageMaterialSource(generation, [Descriptor(parent, 'B', 1)], true, (item, _) =>
        {
            var asset = Visual(item.Id, Picture);
            asset.VerifySource = _ => throw new AttachmentReadException("outside_scope", "synthetic scope change");
            return Task.FromResult(asset);
        });
        using var media = CodexCliScopedMedia.CreateStreaming(generation, source, null, [selected], [Selection(parent, selected)], default);
        await using var prefetch = media.BeginPrefetch([parent], default);
        await using var reader = media.PrepareForMessageAsync(parent, default).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        var error = await Assert.ThrowsAsync<AttachmentReadException>(() => reader.MoveNextAsync().AsTask());
        Assert.Equal("outside_scope", error.Code);
        Assert.Equal(0, media.StreamProgress.Snapshot.Processed);
        Assert.Equal(0, media.DeliveredImages(new HashSet<string> { selected.SourceEvidenceId }));
    }

    private static AiEvidence Message(string group) =>
        new("qq-message", "原消息", Metadata: new AiSourceMetadata(group, "作者", SentAt, []) { GroupId = group });

    private static AiEvidence Selection(AiEvidence parent, HarnessImageAsset image) =>
        new(image.SourceEvidenceId, "手选图片", Metadata: parent.Metadata! with { Resources = [new("手选.png", null, "图片", 1)] })
        {
            LocalAttachment = new(image.Id, "手选.png", IsImage: true),
            FullReadAnchorMessageId = parent.MessageId
        };

    private static HarnessImageMaterialDescriptor Descriptor(AiEvidence parent, char id, int position) =>
        new(new string(id, 64), parent.MessageId, "QQ 图片", SentAt, position) { GroupId = parent.Metadata!.GroupId };

    private static HarnessImageAsset Visual(string id, byte[] bytes) =>
        new(id, "attachment_" + id + "_1", "image/png", bytes, 100) { PixelWidth = 1, PixelHeight = 1 };
}
