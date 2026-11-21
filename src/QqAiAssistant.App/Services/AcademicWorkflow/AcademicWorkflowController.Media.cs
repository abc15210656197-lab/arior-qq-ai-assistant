using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    /// <summary>
    /// Reads, on this PC, the QQ images and files of each notice and its bound neighbors that the notice's rule group
    /// allows, and binds their text to the notice as linked material. Updates <paramref name="notices"/> in place.
    /// </summary>
    private async Task AttachMediaAsync(string account, DateTimeOffset authorizedStartUtc, List<AcademicNotice> notices,
        CancellationToken token)
    {
        if (!notices.Any(notice => notice.MediaReferences.Count > 0 ||
                notice.Context?.Any(item => item.MediaReferences.Count > 0) == true)) return;
        var counters = new AcademicLookupCounters();
        var reader = new AcademicNoticeMediaReader((media, maximum, cancellation) =>
            // Media is read only for an authorized message inside the authorized reading period.
            media.Source.SentAtUtc < authorizedStartUtc
                ? Task.FromResult(AcademicMediaText.Failed("这份资料早于授权读取范围，未读取。"))
                : _session.ReadAcademicMediaTextAsync(account, media, maximum, cancellation));
        var attached = await reader.AttachAsync(notices, notice => ReadingOptionsFor(notice.Source), token, counters)
            .ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        for (var index = 0; index < notices.Count; index++) notices[index] = attached[index];
        // Closed counts only: images read (count) and files read (pages); a failure flag when some stayed unread.
        if (counters.ImagesRead + counters.FilesRead + counters.MediaUnread > 0)
            DiagnosticEvents.Record(DiagnosticOperation.AcademicExtraction, DiagnosticOutcome.Changed,
                counters.MediaUnread > 0 ? DiagnosticFailure.SourceUnavailable : DiagnosticFailure.None,
                count: counters.ImagesRead, pages: counters.FilesRead);
    }
}
