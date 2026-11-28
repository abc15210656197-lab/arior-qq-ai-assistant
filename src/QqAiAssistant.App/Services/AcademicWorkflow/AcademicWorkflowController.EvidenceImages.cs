namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    /// <summary>
    /// Preview pictures of an evidence message shown in the drawer. Only a message of a group the drawer currently
    /// shows and the workflow is authorized to read; anything else returns no pictures.
    /// </summary>
    public Task<AcademicEvidenceImages> ReadEvidenceImagesAsync(AcademicSource source) =>
        ReadAuthorizedEvidenceImagesAsync(source, null, CancellationToken.None);

    public Task<AcademicEvidenceImages> ReadEvidenceImageAsync(AcademicSource source, int position, CancellationToken cancellationToken) =>
        ReadAuthorizedEvidenceImagesAsync(source, position, cancellationToken);

    private async Task<AcademicEvidenceImages> ReadAuthorizedEvidenceImagesAsync(
        AcademicSource source, int? position, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string account;
        AcademicWorkflowStore store;
        lock (_gate)
        {
            if (_disposed || _account is null || _store is null) return AcademicEvidenceImages.None;
            if (!_groups.Concat(_communityGroups).Any(group => group.Id == source.GroupId)) return AcademicEvidenceImages.None;
            (account, store) = (_account, _store);
        }
        if (!store.IsEvidenceSourceAuthorized(source)) return AcademicEvidenceImages.None;
        return await _session.ReadAcademicEvidenceImagesAsync(account, source, cancellationToken, position).ConfigureAwait(false);
    }

    /// <summary>
    /// Lightweight local archive attachment metadata (QQ files and images) for collapsed card display.
    /// </summary>
    public Task<IReadOnlyList<AcademicEvidenceMediaItem>> ReadEvidenceAttachmentsAsync(AcademicSource source)
    {
        string account;
        AcademicWorkflowStore store;
        lock (_gate)
        {
            if (_disposed || _account is null || _store is null)
                return Task.FromResult<IReadOnlyList<AcademicEvidenceMediaItem>>([]);
            if (!_groups.Concat(_communityGroups).Any(group => group.Id == source.GroupId))
                return Task.FromResult<IReadOnlyList<AcademicEvidenceMediaItem>>([]);
            (account, store) = (_account, _store);
        }
        if (!store.IsEvidenceSourceAuthorized(source))
            return Task.FromResult<IReadOnlyList<AcademicEvidenceMediaItem>>([]);
        return Task.FromResult(_session.ReadAcademicEvidenceAttachments(account, source));
    }
}
