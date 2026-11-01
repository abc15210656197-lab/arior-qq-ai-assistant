using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Services;

internal static class HistoryPageWriter
{
    internal static HistoryPageStoreResult Store(IReadOnlyList<SourceMessageEnvelope> messages,
        Func<IReadOnlyList<SourceMessageEnvelope>, IngestionReport> ingest,
        Action<SourceMessageEnvelope> recordConflict, Action<IngestionReport> committed, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (messages.Count == 0) return new(0, 0);
        try
        {
            // IngestHistory is transactional. A conflict rolls this attempt back
            // before the existing per-message preservation path is used.
            var report = ingest(messages);
            committed(report);
            return new(messages.Count, 0);
        }
        catch (MessageIdentityConflictException) { }
        var stored = 0;
        var conflicts = 0;
        foreach (var envelope in messages)
        {
            token.ThrowIfCancellationRequested();
            try { var report = ingest([envelope]); committed(report); stored++; }
            catch (MessageIdentityConflictException) { recordConflict(envelope); conflicts++; }
        }
        return new(stored, conflicts);
    }
}
