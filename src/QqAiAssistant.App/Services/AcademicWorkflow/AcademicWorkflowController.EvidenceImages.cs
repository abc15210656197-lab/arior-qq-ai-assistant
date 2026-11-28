using System.ComponentModel;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    /// <summary>
    /// Preview pictures of an evidence message shown in the drawer. Only a message of a group the drawer currently
    /// shows and the workflow is authorized to read; anything else returns no pictures.
    /// </summary>
    public Task<AcademicEvidenceImages> ReadEvidenceImagesAsync(AcademicSource source) =>
        GetEvidenceScope(source) is { } scope
            ? _session.ReadAcademicEvidenceImagesAsync(scope.Account, source, CancellationToken.None)
            : Task.FromResult(AcademicEvidenceImages.None);

    public async Task<string?> OpenEvidenceImageAsync(AcademicSource source, int position, CancellationToken cancellationToken)
    {
        if (GetEvidenceScope(source) is not { } scope) return AcademicOriginalImage.Unavailable;
        try
        {
            await _session.OpenAcademicEvidenceImageAsync(scope.Account, source, position, VerifyAuthorization, cancellationToken)
                .ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return null; }
        catch (Win32Exception error) when (error.NativeErrorCode is 31 or 1155)
        {
            return "Windows 未设置此格式的默认图片查看器，可打开 QQ 原消息查看。";
        }
        catch (Exception) { return AcademicOriginalImage.Unavailable; }

        void VerifyAuthorization()
        {
            if (GetEvidenceScope(source) != scope)
                throw QqAttachmentFailures.Create("outside_scope");
        }
    }

    /// <summary>
    /// Lightweight local archive attachment metadata (QQ files and images) for collapsed card display.
    /// </summary>
    public Task<IReadOnlyList<AcademicEvidenceMediaItem>> ReadEvidenceAttachmentsAsync(AcademicSource source) =>
        Task.FromResult(GetEvidenceScope(source) is { } scope
            ? _session.ReadAcademicEvidenceAttachments(scope.Account, source)
            : []);

    private (string Account, AcademicWorkflowStore Store)? GetEvidenceScope(AcademicSource source)
    {
        string account;
        AcademicWorkflowStore store;
        lock (_gate)
        {
            if (_disposed || _account is null || _store is null ||
                !_groups.Concat(_communityGroups).Any(group => group.Id == source.GroupId))
                return null;
            (account, store) = (_account, _store);
        }
        return store.IsEvidenceSourceAuthorized(source) ? (account, store) : null;
    }
}
