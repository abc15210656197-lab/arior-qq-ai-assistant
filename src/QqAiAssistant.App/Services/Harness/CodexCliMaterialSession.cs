using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.Harness;

/// <summary>
/// The 按需读取 images and files of one Codex CLI question, served by the loopback material service. Reads
/// return the picture in the tool result and share the per-question image limit; disposing revokes the set.
/// </summary>
public sealed class CodexCliMaterialSession : IDisposable
{
    private readonly HarnessMaterialMcpServer _server;
    private readonly HarnessMaterialSetHandle _handle;
    private readonly HarnessQuestionImageMaterials _images;
    private readonly HarnessFileMaterialSource? _files;
    private readonly HashSet<string> _imageGroups;
    private readonly HashSet<string> _fileGroups;
    private readonly bool _hasExplicitFiles;
    private readonly Lock _scopeGate = new();
    private readonly HashSet<HarnessMaterialSetHandle> _activeScopes = [];
    private bool _disposed;

    private CodexCliMaterialSession(HarnessMaterialMcpServer server, HarnessMaterialSetHandle handle,
        HarnessQuestionImageMaterials images, HarnessFileMaterialSource? files, HarnessMediaOffer mediaOffer, string token)
    {
        _server = server;
        _handle = handle;
        _images = images;
        _files = files;
        _imageGroups = images.Items.Select(item => item.GroupId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        _fileGroups = files?.Items.Select(item => item.GroupId).OfType<string>().ToHashSet(StringComparer.Ordinal) ?? [];
        _hasExplicitFiles = files?.Items.Any(item => item.IsExplicitAttachment) == true;
        Tools = new CodexCliMaterialTools(handle.Url, token, mediaOffer,
            () => _images.Status.DeliveredSourceIds,
            files is null ? null : () => files.ReturnedSourceMessageIds)
        {
            DescribeScope = ScopedOffer,
            OpenScope = OpenScoped
        };
    }

    public CodexCliMaterialTools Tools { get; }
    public HarnessFileReadStatus FileStatus => _files?.ReadStatus ?? HarnessFileReadStatus.Empty;
    public HarnessImageReadStatus ImageStatus => _images.Status;

    private HarnessMediaOffer ScopedOffer(IReadOnlySet<string> groupIds)
    {
        var files = _hasExplicitFiles || groupIds.Overlaps(_fileGroups);
        return new(groupIds.Overlaps(_imageGroups), files, files && _files?.SupportsPageImages == true);
    }

    private ScopedCodexCliMaterialTools? OpenScoped(IReadOnlySet<string> groupIds)
    {
        lock (_scopeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var offer = ScopedOffer(groupIds);
            if (!offer.Any) return null;
            var imageView = offer.Images || offer.PageImages
                ? new HarnessImageMaterialView(_images, id => id, allowedGroupIds: groupIds)
                : null;
            var fileView = offer.Files && _files is { } files
                ? new HarnessFileMaterialView(files, id => id, offer.PageImages ? imageView : null, allowedGroupIds: groupIds)
                : null;
            var handle = _server.RegisterInlineImageSet(_handle.ScopeGeneration, offer.Images ? imageView : null, fileView);
            _activeScopes.Add(handle);
            return new ScopedCodexCliMaterialTools(new CodexCliMaterialTools(handle.Url, Tools.BearerToken, offer),
                () => CloseScope(handle));
        }
    }

    internal static async Task<CodexCliMaterialSession> OpenAsync(HarnessMaterialMcpServer server, string token, Guid generation,
        HarnessImageMaterialSource? images, HarnessFileMaterialSource? files, Func<bool> isActive, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(server);
        await server.StartAsync(cancellation).ConfigureAwait(false);
        var source = images ?? new HarnessImageMaterialSource(generation, [], true,
            (_, _) => throw new HarnessMaterialReadException("image_not_in_selected_scope"));
        var owner = new HarnessQuestionImageMaterials(source, visionSupported: true, manualBytes: 0, isActive);
        try
        {
            // Message IDs are shown as they are: a Codex turn aliases citations per request, not per question.
            var imageView = new HarnessImageMaterialView(owner, id => id);
            var fileView = files is null ? null : new HarnessFileMaterialView(files, id => id, files.SupportsPageImages ? imageView : null);
            var handle = server.RegisterInlineImageSet(generation, images is null ? null : imageView, fileView);
            var offer = new HarnessMediaOffer(
                Images: images is { Items.Count: > 0 },
                Files: files is { Items.Count: > 0 },
                PageImages: files is { Items.Count: > 0, SupportsPageImages: true });
            return new CodexCliMaterialSession(server, handle, owner, files, offer, token);
        }
        catch
        {
            owner.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        HarnessMaterialSetHandle[] active;
        lock (_scopeGate)
        {
            if (_disposed) return;
            _disposed = true;
            active = _activeScopes.ToArray();
            _activeScopes.Clear();
        }
        foreach (var handle in active) Revoke(handle);
        Revoke(_handle);
        _images.Dispose();
    }

    private void CloseScope(HarnessMaterialSetHandle handle)
    {
        lock (_scopeGate)
            if (!_activeScopes.Remove(handle)) return;
        Revoke(handle);
    }

    private void Revoke(HarnessMaterialSetHandle handle)
    {
        try { _server.Revoke(handle); }
        catch (Exception error) when (error is ObjectDisposedException or ArgumentException or HarnessMaterialReadException) { }
    }
}
