using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Services;

internal static class HistoryPageWriter
{
    internal static HistoryPageStoreResult Store(IReadOnlyList<SourceMessageEnvelope> messages,
        Func<IReadOnlyList<SourceMessageEnvelope>, EncryptedMessageArchive.HistoryPageMergeContext?, IngestionReport> ingest,
        Action<SourceMessageEnvelope> recordConflict, Action<IngestionReport> committed, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (messages.Count == 0) return new(0, 0);
        try
        {
            // IngestHistory is transactional. A conflict rolls this attempt back
            // before the existing per-message preservation path is used.
            var report = ingest(messages, null);
            committed(report);
            return new(messages.Count, 0);
        }
        catch (MessageIdentityConflictException) { }
        token.ThrowIfCancellationRequested();
        var retryContext = new EncryptedMessageArchive.HistoryPageMergeContext(messages);
        var stored = 0;
        var conflicts = 0;
        foreach (var envelope in messages)
        {
            token.ThrowIfCancellationRequested();
            try { var report = ingest([envelope], retryContext); committed(report); stored++; }
            catch (MessageIdentityConflictException) { recordConflict(envelope); conflicts++; }
        }
        return new(stored, conflicts);
    }
}
