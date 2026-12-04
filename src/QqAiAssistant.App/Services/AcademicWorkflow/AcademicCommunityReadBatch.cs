using System.Text.Encodings.Web;
using System.Text.Json;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>One group's chronological raw reading and the subset whose results may be saved.</summary>
internal sealed class AcademicCommunityReadBatch
{
    internal const int MaximumCombinedCharacters = 220_000;
    private const int EstimatedWireBudget = 630_000;
    private const int MessageFramingBytes = 400;
    private readonly GroupWindow _window;
    private readonly int[] _anchorIndexes;
    private readonly int _overlapLimit;
    private readonly int _wireBudget;
    private readonly int _transcriptWireBytes;

    private AcademicCommunityReadBatch(GroupWindow window, int[] anchorIndexes, int overlapLimit,
        int wireBudget = EstimatedWireBudget)
    {
        _window = window;
        _anchorIndexes = anchorIndexes;
        _overlapLimit = overlapLimit < 0 ? 0 : overlapLimit;
        _wireBudget = wireBudget;
        Anchors = anchorIndexes.Select(index => window.Rows[index].Notice).ToArray();
        Transcript = SelectTranscript(out _transcriptWireBytes);
    }

    internal IReadOnlyList<AcademicNotice> Anchors { get; }
    internal IReadOnlyList<AcademicNotice> Transcript { get; }

    internal static IEnumerable<AcademicCommunityReadBatch> Plan(IReadOnlyList<AcademicNotice> messages,
        DateTimeOffset pendingFromUtc, IReadOnlySet<string> alreadyProcessed, Func<string, int>? overlapLimitForGroup = null)
    {
        foreach (var group in messages.GroupBy(message => message.Source.GroupId, StringComparer.Ordinal))
        {
            if (!group.Any(IsPending)) continue;
            var overlapLimit = overlapLimitForGroup?.Invoke(group.Key) ?? AcademicReadingOptions.Unlimited;
            var window = new GroupWindow(group.OrderBy(message => message.Source.SentAtUtc)
                .ThenBy(message => message.Source.MessageId, StringComparer.Ordinal)
                .DistinctBy(message => message.Source.MessageId, StringComparer.Ordinal).Select(Measure).ToArray());
            var indexes = new List<int>();
            var characters = 0;
            var bytes = 0;
            for (var index = 0; index < window.Rows.Length; index++)
            {
                var row = window.Rows[index];
                var notice = row.Notice;
                if (!IsPending(notice)) continue;
                if (indexes.Count > 0 && (characters + notice.Text.Length > AcademicNoticeExtractor.MaximumCommunityBatchCharacters ||
                    bytes + row.EstimatedWireBytes > EstimatedWireBudget))
                {
                    yield return new(window, indexes.ToArray(), overlapLimit);
                    indexes.Clear();
                    characters = bytes = 0;
                }
                indexes.Add(index);
                characters += notice.Text.Length;
                bytes += row.EstimatedWireBytes;
            }
            if (indexes.Count > 0) yield return new(window, indexes.ToArray(), overlapLimit);
        }

        bool IsPending(AcademicNotice notice) => notice.Source.SentAtUtc >= pendingFromUtc &&
            !alreadyProcessed.Contains(notice.Source.MessageId) &&
            notice.Text.Length <= AcademicNoticeExtractor.MaximumCommunityBatchCharacters;
    }

    internal (AcademicCommunityReadBatch First, AcademicCommunityReadBatch Second)? Split(
        IReadOnlyList<AcademicNotice>? attemptedAnchors = null, bool reduceTranscript = false)
    {
        if ((attemptedAnchors?.Count ?? _anchorIndexes.Length) < 2) return null;
        var indexes = attemptedAnchors is null ? _anchorIndexes :
            attemptedAnchors.Select(notice => _window.Indexes[notice.Source.MessageId]).ToArray();
        var middle = indexes.Length / 2;
        // Moving anchors to read-only transcript alone can resend exactly the same input when overlap is unlimited.
        var budget = reduceTranscript ? Math.Min(_wireBudget,
            (indexes.Sum(index => _window.Rows[index].EstimatedWireBytes) + _transcriptWireBytes) / 2) : _wireBudget;
        return (new(_window, indexes[..middle], _overlapLimit, budget), new(_window, indexes[middle..], _overlapLimit, budget));
    }

    internal AcademicCommunityReadBatch? UnpreparedSuffix(IReadOnlyList<AcademicNotice> anchors, int preparedCount)
    {
        if (preparedCount <= 0)
            throw new System.IO.InvalidDataException("本批未能准备任何原消息。");
        if (preparedCount == anchors.Count) return null;
        var indexes = anchors.Skip(preparedCount).Select(notice => _window.Indexes[notice.Source.MessageId]).ToArray();
        return new(_window, indexes, _overlapLimit, _wireBudget);
    }

    private IReadOnlyList<AcademicNotice> SelectTranscript(out int transcriptWireBytes)
    {
        transcriptWireBytes = 0;
        if (_overlapLimit <= 0) return [];
        var included = _anchorIndexes.ToHashSet();
        var transcript = new List<int>();
        var charactersLeft = MaximumCombinedCharacters - Anchors.Sum(notice => notice.Text.Length);
        var availableBytes = _wireBudget - _anchorIndexes.Sum(index => _window.Rows[index].EstimatedWireBytes);
        var bytesLeft = availableBytes;
        // Verified QQ replies can span several hours. Retain their original questions before filling with nearby raw text.
        foreach (var target in Anchors.SelectMany(notice => notice.ArchiveReplyIds))
            if (_window.Indexes.TryGetValue(target, out var index)) TryAdd(index);

        for (var index = _anchorIndexes[0]; index <= _anchorIndexes[^1]; index++) TryAdd(index);

        // When the whole group window fits, these passes include every row up to overlapLimit. For dense groups, extend on both
        // sides of the batch in chronological distance, with no filtering by the words used in a message.
        var left = _anchorIndexes[0] - 1;
        var right = _anchorIndexes[^1] + 1;
        var earliestAnchor = _window.Rows[_anchorIndexes[0]].Notice.Source.SentAtUtc;
        var latestAnchor = _window.Rows[_anchorIndexes[^1]].Notice.Source.SentAtUtc;
        while ((left >= 0 || right < _window.Rows.Length) && transcript.Count < _overlapLimit && bytesLeft > MessageFramingBytes && charactersLeft > 0)
        {
            if (right == _window.Rows.Length || left >= 0 &&
                earliestAnchor - _window.Rows[left].Notice.Source.SentAtUtc <=
                _window.Rows[right].Notice.Source.SentAtUtc - latestAnchor)
                TryAdd(left--);
            else
                TryAdd(right++);
        }

        transcript.Sort();
        transcriptWireBytes = availableBytes - bytesLeft;
        return transcript.Select(index => _window.Rows[index].Notice).ToArray();

        void TryAdd(int index)
        {
            if (transcript.Count >= _overlapLimit) return;
            var row = _window.Rows[index];
            if (row.Notice.Text.Length > charactersLeft || row.EstimatedWireBytes > bytesLeft || !included.Add(index)) return;
            charactersLeft -= row.Notice.Text.Length;
            bytesLeft -= row.EstimatedWireBytes;
            transcript.Add(index);
        }
    }

    private static SizedNotice Measure(AcademicNotice notice) =>
        new(notice, MessageFramingBytes + notice.ArchiveReplyIds.Count * 12 +
            JsonEncodedText.Encode(notice.Text, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).EncodedUtf8Bytes.Length);

    private sealed record SizedNotice(AcademicNotice Notice, int EstimatedWireBytes);

    private sealed class GroupWindow(SizedNotice[] rows)
    {
        internal SizedNotice[] Rows { get; } = rows;
        internal IReadOnlyDictionary<string, int> Indexes { get; } = rows.Select((row, index) => (row.Notice.Source.MessageId, index))
            .ToDictionary(entry => entry.MessageId, entry => entry.index, StringComparer.Ordinal);
    }
}
