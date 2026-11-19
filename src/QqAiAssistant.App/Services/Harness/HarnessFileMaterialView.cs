namespace QqAiAssistant.App.Services.Harness;

internal sealed class HarnessFileMaterialView(HarnessFileMaterialSource source, Func<string, string> alias,
    HarnessImageMaterialView? visuals = null)
{
    internal IReadOnlyList<HarnessFileMaterialDescriptor> Items => source.Items;
    internal HarnessFileReadStatus Status => source.ReadStatus;
    internal string SourceAlias(string id) => alias(id);
    internal bool SupportsPageImages => source.SupportsPageImages && visuals is not null;
    internal HarnessImageReadStatus ImageStatus => visuals?.Status ?? HarnessImageReadStatus.Empty;
    internal Task<HarnessImageAsset> ReadPageImageAsync(string id, int page, CancellationToken token) =>
        visuals is not null ? visuals.ReadFilePageAsync(source, id, page, token) :
            throw new HarnessMaterialReadException("file_page_image_unsupported");
    internal Task<HarnessFileMaterialPage> ReadAsync(string id, int unit, int offset, int maxBytes, CancellationToken token) =>
        source.ReadAsync(id, unit, offset, maxBytes, token);
    internal void MarkReturned(string id) => source.MarkPageReturned(id);
    /// <summary>For a Codex CLI turn: the page pictures already went back in tool results.</summary>
    internal void MarkPageImagesDelivered() => visuals?.MarkRequestedDelivered();
}
