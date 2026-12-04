using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    private readonly AcademicMediaReadAhead _batchMediaReadAhead = new();

    internal static AcademicNotice CreateArchivedNotice(AcademicSource source, CanonicalMessage? message,
        AcademicReadingOptions reading) => new(source, AcademicNoticeContextSelector.PlainText(message), message?.SenderDisplayName)
        {
            QqMentions = AcademicNoticeContextSelector.MentionsOf(message),
            LinkedUrls = AcademicNoticeMaterialReader.ArchivedUrls(message),
            ReadsWebLinks = reading.ReadWebLinks,
            MediaReferences = AcademicNoticeContextSelector.MediaOf(message, source)
        };

    internal static bool HasReadableSource(AcademicNotice notice, AcademicReadingOptions reading, bool allowStandaloneFile = false) =>
        !string.IsNullOrWhiteSpace(notice.Text) ||
        notice.MediaReferences.Any(media => media.Kind == AcademicMediaKind.Image ? reading.ReadImages : allowStandaloneFile && reading.ReadFiles);

    private static AcademicNotice AttachMediaCarriers(AcademicNotice notice, CanonicalMessage anchor,
        IReadOnlyList<CanonicalMessage> candidates, DateTimeOffset start, DateTimeOffset end, AcademicReadingOptions reading)
    {
        if (!reading.ReadImages && !reading.ReadFiles) return notice;
        var carriers = AcademicNoticeContextSelector.MediaCarriers(anchor, candidates, reading.Window)
            .Where(message => message.ServerTimestampUtc >= start && message.ServerTimestampUtc < end)
            .SelectMany(message => AcademicNoticeContextSelector.MediaOf(message, LiveDesktopSession.ToAcademicSource(
                new(message.MessageId, message.GroupId, message.ServerTimestampUtc, message.SenderId), notice.Source.GroupName) with
                    { IsCommunity = notice.Source.IsCommunity }));
        return notice with { MediaReferences = notice.MediaReferences.Concat(carriers).ToArray() };
    }

    /// <summary>
    /// Reads, on this PC, the QQ images and files of each notice and its bound neighbors that the notice's rule group
    /// allows, and binds their text to the notice as linked material. Updates <paramref name="notices"/> in place.
    /// </summary>
    private async Task AttachMediaAsync(string account, DateTimeOffset authorizedStartUtc, List<AcademicNotice> notices,
        CancellationToken token, AcademicMediaReadAhead? readAhead = null, bool promoteFileOnly = false)
    {
        if (!notices.Any(notice => notice.MediaReferences.Count > 0 ||
                notice.Context?.Any(item => item.MediaReferences.Count > 0) == true))
        {
            readAhead?.KeepOnly(null);
            return;
        }
        var counters = new AcademicLookupCounters();
        var reader = new AcademicNoticeMediaReader((media, maximum, cancellation) =>
            // Media is read only for an authorized message inside the authorized reading period.
            media.Source.SentAtUtc < authorizedStartUtc
                ? Task.FromResult(AcademicMediaText.Failed("这份资料早于授权读取范围，未读取。"))
                : readAhead is null
                    ? Read(media, maximum, cancellation)
                    : readAhead.ReadAsync(media, maximum, Read, cancellation));
        AcademicNotice? deferred = null;
        var attached = await reader.AttachAsync(notices, notice => ReadingOptionsFor(notice.Source), token, counters,
                readAhead is null ? null : notice => deferred = notice, promoteFileOnly)
            .ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        readAhead?.KeepOnly(deferred);
        notices.Clear();
        notices.AddRange(attached);
        // Closed counts only: images read (count) and files read (pages); a failure flag when some stayed unread.
        if (counters.ImagesRead + counters.FilesRead + counters.MediaUnread > 0)
            DiagnosticEvents.Record(DiagnosticOperation.AcademicExtraction, DiagnosticOutcome.Changed,
                counters.MediaUnread > 0 ? DiagnosticFailure.SourceUnavailable : DiagnosticFailure.None,
                count: counters.ImagesRead, pages: counters.FilesRead);

        Task<AcademicMediaText> Read(AcademicMediaReference media, int maximum, CancellationToken cancellation) =>
            _session.ReadAcademicMediaTextAsync(account, media, maximum, cancellation);
    }

    /// <summary>
    /// Automatically splits a multi-notice batch when its combined visual images exceed a single request's safe
    /// visual byte cap, so no notice's pictures are silently dropped.
    /// </summary>
    private static async Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> ExtractInImageBudgetBatchesAsync(
        List<AcademicNotice> notices,
        Func<List<AcademicNotice>, Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>>> extractBatch,
        CancellationToken token)
    {
        var splits = AcademicNoticeMediaReader.SplitByImageBudget(notices);
        if (splits.Count <= 1) return await extractBatch(notices).ConfigureAwait(false);
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>? merged = null;
        foreach (var subBatch in splits)
        {
            token.ThrowIfCancellationRequested();
            var part = await extractBatch(subBatch).ConfigureAwait(false);
            merged = merged is null ? part : AcademicExtractionResult.Merge(merged, part);
        }
        return merged ?? new AcademicExtractionResult();
    }
}

/// <summary>Temporary local preparation of the first notice deferred by an image-budget split.</summary>
internal sealed class AcademicMediaReadAhead(bool preserveEarlierDeferrals = false)
{
    private const long MaximumBytes = 2 * AcademicNoticeMediaReader.MaximumBatchImageBytes;
    private const int MaximumCharacters = 2 * AcademicNoticeMediaReader.MaximumBatchCharacters;
    private readonly Dictionary<AcademicMediaReference, AcademicMediaText> _prepared = [];
    private readonly HashSet<AcademicMediaReference> _batchReads = [];
    private long _bytes;
    private int _characters;
    private (long Context, long Authorization)? _scopeVersion;

    internal void SetScopeVersion(long context, long authorization = 0)
    {
        if (_scopeVersion == (context, authorization)) return;
        Clear();
        _scopeVersion = (context, authorization);
    }

    internal async Task<AcademicMediaText> ReadAsync(AcademicMediaReference media, int maximum,
        Func<AcademicMediaReference, int, CancellationToken, Task<AcademicMediaText>> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (preserveEarlierDeferrals) _batchReads.Add(media);
        if (!_prepared.TryGetValue(media, out var material))
        {
            // The local parser already reads the attachment before truncating text. Keep the bounded full
            // result so a deferred notice can use its fresh per-batch allowance without another decode.
            var fullLimit = media.Kind == AcademicMediaKind.Image
                ? AcademicNoticeMediaReader.MaximumImageCharacters : AcademicNoticeMediaReader.MaximumFileCharacters;
            material = await read(media, fullLimit, token).ConfigureAwait(false);
            if (material.Text is not { Length: > 0 } fullText) return material;
            var bytes = ImageBytes(material);
            if (_bytes + bytes > MaximumBytes || _characters + fullText.Length > MaximumCharacters)
                return Limit(material, maximum);
            _prepared.Add(media, material);
            _bytes += bytes;
            _characters += fullText.Length;
        }

        // The batch reader can dispose images above its visual budget. Keep ownership of the cached copies.
        return Limit(material with { Images = material.Images?.Select(image =>
            new HarnessImageAsset(image.Id, image.SourceEvidenceId, image.MimeType, image.EncodedBytes,
                image.InputTokenUpperBound, image.Notice)).ToArray() }, maximum);
    }

    internal void KeepOnly(AcademicNotice? notice)
    {
        var retained = notice is null ? null :
            notice.MediaReferences.Concat((notice.Context ?? []).SelectMany(item => item.MediaReferences)).ToHashSet();
        // A scheduled community pass can visit another group before returning to an unstarted deferral.
        foreach (var media in _prepared.Keys.Where(media => (!preserveEarlierDeferrals || _batchReads.Contains(media)) &&
            retained?.Contains(media) != true).ToArray()) Remove(media);
        _batchReads.Clear();
    }

    internal void Clear()
    {
        foreach (var media in _prepared.Keys.ToArray()) Remove(media);
        _batchReads.Clear();
    }

    private void Remove(AcademicMediaReference media)
    {
        var material = _prepared[media];
        _bytes -= ImageBytes(material);
        _characters -= material.Text!.Length;
        foreach (var image in material.Images ?? []) image.Dispose();
        _prepared.Remove(media);
    }

    private static long ImageBytes(AcademicMediaText material) =>
        material.Images?.Sum(image => (long)image.EncodedBytes.Length) ?? 0;

    private static AcademicMediaText Limit(AcademicMediaText material, int maximum)
    {
        if (material.Text is not { } text || text.Length <= maximum) return material;
        var cut = char.IsHighSurrogate(text[maximum - 1]) ? maximum - 1 : maximum;
        return material with { Text = text[..cut].TrimEnd() };
    }
}
