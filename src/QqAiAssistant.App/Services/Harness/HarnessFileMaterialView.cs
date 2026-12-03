namespace QqAiAssistant.App.Services.Harness;

internal sealed class HarnessFileMaterialView(HarnessFileMaterialSource source, Func<string, string> alias,
    HarnessImageMaterialView? visuals = null, IReadOnlySet<string>? excludedSourceIds = null, IReadOnlySet<string>? allowedGroupIds = null)
{
    internal IReadOnlyList<HarnessFileMaterialDescriptor> Items { get; } = allowedGroupIds is null && excludedSourceIds is not { Count: > 0 }
        ? source.Items : source.Items.Where(item => IsInGroup(item, allowedGroupIds) &&
            excludedSourceIds?.Contains(item.SourceMessageId) != true).ToArray();
    internal static bool IsInGroup(HarnessFileMaterialDescriptor item, IReadOnlySet<string>? allowedGroupIds) =>
        allowedGroupIds is null || item.IsExplicitAttachment || item.GroupId is { } group && allowedGroupIds.Contains(group);
    internal HarnessFileReadStatus Status => source.ReadStatus;
    internal string SourceAlias(string id) => alias(id);
    internal bool SupportsPageImages => source.SupportsPageImages && visuals is not null;
    internal HarnessImageReadStatus ImageStatus => visuals?.Status ?? HarnessImageReadStatus.Empty;
    internal Task<HarnessImageAsset> ReadPageImageAsync(string id, int page, CancellationToken token)
    {
        EnsureVisible(id);
        return visuals is not null ? visuals.ReadFilePageAsync(source, id, page, token) :
            throw new HarnessMaterialReadException("file_page_image_unsupported");
    }
    internal Task<HarnessFileMaterialPage> ReadAsync(string id, int unit, int offset, int maxBytes, CancellationToken token)
    {
        EnsureVisible(id);
        return source.ReadAsync(id, unit, offset, maxBytes, token);
    }
    internal void MarkReturned(string id) => source.MarkPageReturned(id);
    /// <summary>For a Codex CLI turn: the page pictures already went back in tool results.</summary>
    internal void MarkPageImagesDelivered() => visuals?.MarkRequestedDelivered();
    private void EnsureVisible(string id)
    {
        if ((allowedGroupIds is not null || excludedSourceIds is { Count: > 0 }) && !Items.Any(item => item.Id == id))
            throw new HarnessMaterialReadException("file_not_in_selected_scope");
    }
}
