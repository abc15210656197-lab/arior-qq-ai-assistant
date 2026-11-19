using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal readonly record struct AcademicWeekTime(int StartMinute, int EndMinute, bool HasApproximateStart = false,
    bool HasApproximateEnd = false, bool IsPoint = false)
{
    internal bool IsCutoff => IsPoint && HasApproximateStart && !HasApproximateEnd;
}

internal readonly record struct AcademicWeekPlacement<T>(T Item, AcademicWeekTime Time, int Column, int ColumnCount, int ColumnSpan,
    bool IsOffset = false)
{
    public double LeftFraction => (double)Column / ColumnCount;
    public double WidthFraction => (double)ColumnSpan / ColumnCount;
}

internal static class AcademicWeekLayout
{
    internal const int MinutesPerDay = 24 * 60;
    private const int PointDisplayMinutes = 30;
    private const int OpenDisplayMinutes = 2 * 60;

    internal static bool IsAllDay(AcademicCandidate candidate) => candidate.Date is not null &&
        candidate.Time is null && candidate.EndTime is null &&
        candidate.DateRole is not (AcademicDateRole.Deadline or AcademicDateRole.ExamStartCutoff) &&
        candidate.ScheduleWording?.Trim() is "全天" or "整天" or "全日";

    internal static AcademicWeekTime? Project(AcademicCandidate candidate)
    {
        if (candidate.Date is null || candidate.DateOptions is not null || candidate.UnrepresentableRange is not null ||
            candidate.DateRole == AcademicDateRole.PublishedDeadlinePending)
            return null;

        if (candidate.Time is { } startTime)
        {
            var start = Minutes(startTime);
            if (candidate.EndTime is { } endTime)
            {
                var end = Minutes(endTime);
                return end > start ? new(start, end) : null;
            }

            if (candidate.DateRole is AcademicDateRole.Deadline or AcademicDateRole.ExamStartCutoff ||
                candidate.DateRole is null && candidate.Kind == AcademicItemKind.Task)
                return start > 0 ? new(Math.Max(0, start - OpenDisplayMinutes), start,
                    HasApproximateStart: true, IsPoint: true) : null;

            // Reserve room after a known start without assigning the item an end time.
            var openEnd = candidate.DateRole == AcademicDateRole.Start ||
                (candidate.Kind == AcademicItemKind.Event && candidate.DateRole is null or AcademicDateRole.Unspecified);
            var displayMinutes = openEnd ? OpenDisplayMinutes : PointDisplayMinutes;
            return new(start, Math.Min(start + displayMinutes, MinutesPerDay), HasApproximateEnd: openEnd, IsPoint: true);
        }

        // These are display ranges only. Keep ScheduleWording for the actual time label.
        if (candidate.ScheduleWording is not { } wording) return null;
        if (wording.Contains("凌晨", StringComparison.Ordinal)) return Approximate(0, 6);
        if (wording.Contains("清晨", StringComparison.Ordinal)) return Approximate(5, 8);
        if (wording.Contains("早上", StringComparison.Ordinal)) return Approximate(6, 9);
        if (wording.Contains("上午", StringComparison.Ordinal)) return Approximate(8, 12);
        if (wording.Contains("中午", StringComparison.Ordinal)) return Approximate(11, 14);
        if (wording.Contains("下午", StringComparison.Ordinal)) return Approximate(12, 18);
        if (wording.Contains("傍晚", StringComparison.Ordinal)) return Approximate(16, 20);
        if (wording.Contains("晚上", StringComparison.Ordinal) || wording.StartsWith("今晚", StringComparison.Ordinal) ||
            wording.StartsWith("明晚", StringComparison.Ordinal)) return Approximate(18, 24);
        return null;
    }

    internal static AcademicWeekPlacement<T>[] PlaceDay<T>(IReadOnlyList<(T Item, AcademicWeekTime Time)> entries,
        Func<T, bool> isConfirmed, int maxLanes, int minimumMinutes)
    {
        var exact = entries.Where(entry => !entry.Time.HasApproximateStart && !entry.Time.HasApproximateEnd).ToArray();
        var confirmedStarts = exact.Where(entry => !entry.Time.IsPoint && isConfirmed(entry.Item))
            .Select(entry => entry.Time.StartMinute).Distinct().Order().ToArray();
        var timed = Place(exact, entry => ForReadability(entry.Time), maxLanes, minimumMinutes)
            .Select(entry => (Item: (entry.Item.Item, entry.IsOffset), entry.Time)).ToList();
        foreach (var (item, time) in entries.Where(entry => !entry.Time.HasApproximateStart && entry.Time.HasApproximateEnd)
                     .OrderBy(entry => entry.Time.StartMinute))
        {
            var nextIndex = Array.BinarySearch(confirmedStarts, time.StartMinute + 1);
            if (nextIndex < 0) nextIndex = ~nextIndex;
            var cutoff = nextIndex < confirmedStarts.Length ? Math.Min(time.EndMinute, confirmedStarts[nextIndex]) : time.EndMinute;
            var preferred = ForReadability(time with { EndMinute = cutoff });
            var blocked = cutoff < time.EndMinute && cutoff < preferred.EndMinute;
            var span = AvailableLaneSpans(timed.Select(entry => entry.Time), blocked ? time : preferred, maxLanes).FirstOrDefault();
            if (span.Start == time.StartMinute && span.End - span.Start >= minimumMinutes)
            {
                timed.Add(((item, false), time with { EndMinute = span.End }));
                continue;
            }

            // A very close start may leave too little height for both lines of text.
            // Keep the confirmed card on its time and use the next free slot for this notice.
            var slot = FindFreeSlot(timed.Select(entry => entry.Time), time.StartMinute,
                Math.Max(MinutesPerDay, timed.Select(entry => entry.Time.EndMinute).DefaultIfEmpty().Max()) + OpenDisplayMinutes,
                preferred.EndMinute - preferred.StartMinute, minimumMinutes);
            if (slot is { } shifted)
                timed.Add(((item, shifted.Start != time.StartMinute), time with { StartMinute = shifted.Start, EndMinute = shifted.End }));
        }

        // Keep deadlines attached to their known end. Reclaim the longest suffix that
        // still fits if the full two-hour card would crowd the available columns.
        foreach (var (item, time) in entries.Where(entry => entry.Time.IsCutoff).OrderBy(entry => entry.Time.EndMinute))
        {
            var span = AvailableLaneSpans(timed.Select(entry => entry.Time), time, maxLanes).LastOrDefault();
            if (span.End == time.EndMinute && span.End - span.Start >= minimumMinutes)
                timed.Add(((item, false), time with { StartMinute = span.Start }));
        }

        // A day part keeps its full display range whenever another column can hold it.
        // On narrower days, the longest available segment keeps more of the period visible.
        foreach (var (item, time) in entries.Where(entry => entry.Time.HasApproximateStart && !entry.Time.IsCutoff)
                     .OrderBy(entry => entry.Time.StartMinute).ThenBy(entry => entry.Time.EndMinute))
        {
            var span = AvailableLaneSpans(timed.Select(entry => entry.Time), time, maxLanes)
                .DefaultIfEmpty().MaxBy(span => span.End - span.Start);
            if (span.End - span.Start >= minimumMinutes)
                timed.Add(((item, false), time with { StartMinute = span.Start, EndMinute = span.End }));
        }

        return PlaceIntervals(timed).Select(entry => new AcademicWeekPlacement<T>(entry.Item.Item, entry.Time,
            entry.Column, entry.ColumnCount, entry.ColumnSpan, entry.Item.IsOffset)).ToArray();

        AcademicWeekTime ForReadability(AcademicWeekTime time) =>
            time with { EndMinute = Math.Max(time.EndMinute, time.StartMinute + minimumMinutes) };
    }

    private static IEnumerable<(int Start, int End)> AvailableLaneSpans(IEnumerable<AcademicWeekTime> occupied,
        AcademicWeekTime window, int maxLanes)
    {
        var edges = occupied.Where(time => time.EndMinute > window.StartMinute && time.StartMinute < window.EndMinute)
            .SelectMany(time => new[] { (At: Math.Max(window.StartMinute, time.StartMinute), Change: 1),
                (At: Math.Min(window.EndMinute, time.EndMinute), Change: -1) })
            .GroupBy(edge => edge.At).OrderBy(edge => edge.Key);
        var inUse = 0;
        var availableFrom = window.StartMinute;
        foreach (var edge in edges)
        {
            var wasAvailable = inUse < maxLanes;
            inUse += edge.Sum(item => item.Change);
            if (wasAvailable && inUse >= maxLanes && edge.Key > availableFrom)
                yield return (availableFrom, edge.Key);
            if (!wasAvailable && inUse < maxLanes)
                availableFrom = edge.Key;
        }
        if (inUse < maxLanes && availableFrom < window.EndMinute)
            yield return (availableFrom, window.EndMinute);
    }

    private static (int Start, int End)? FindFreeSlot(IEnumerable<AcademicWeekTime> occupied, int start, int end,
        int preferredMinutes, int minimumMinutes)
    {
        var available = start;
        foreach (var block in occupied.Where(time => time.EndMinute > start && time.StartMinute < end)
                     .OrderBy(time => time.StartMinute))
        {
            if (block.StartMinute - available >= minimumMinutes)
                return (available, Math.Min(block.StartMinute, available + preferredMinutes));
            available = Math.Max(available, block.EndMinute);
        }
        return end - available >= minimumMinutes ? (available, Math.Min(end, available + preferredMinutes)) : null;
    }

    internal static AcademicWeekPlacement<T>[] Place<T>(IEnumerable<T> items, Func<T, AcademicWeekTime> time,
        int maxLanes = int.MaxValue, int compactMinutes = PointDisplayMinutes)
    {
        var entries = items.Select(item => (Item: item, Time: time(item))).ToArray();
        var natural = PlaceIntervals(entries);
        if (!natural.Any(entry => entry.ColumnCount > maxLanes)) return natural;

        // Keep each card accessible when the day cannot fit all of its overlapping lanes.
        // Compact just the crowded clusters, preserving the actual times in the card's item.
        var compact = natural.Select(entry => (entry.Item, Time: entry.ColumnCount > maxLanes
            ? entry.Time with { EndMinute = entry.Time.StartMinute + compactMinutes }
            : entry.Time));
        var laneEnds = new PriorityQueue<int, int>();
        var shifted = new List<((T Item, bool IsOffset) Entry, AcademicWeekTime Time)>(natural.Length);
        foreach (var (item, interval) in compact)
        {
            while (laneEnds.TryPeek(out _, out var end) && end <= interval.StartMinute) laneEnds.Dequeue();
            var start = laneEnds.Count == maxLanes ? laneEnds.Dequeue() : interval.StartMinute;
            var placed = interval with { StartMinute = start, EndMinute = start + interval.EndMinute - interval.StartMinute };
            laneEnds.Enqueue(placed.EndMinute, placed.EndMinute);
            shifted.Add(((item, start != interval.StartMinute), placed));
        }
        return PlaceIntervals(shifted).Select(entry => new AcademicWeekPlacement<T>(entry.Item.Item,
            entry.Time, entry.Column, entry.ColumnCount, entry.ColumnSpan, entry.Item.IsOffset)).ToArray();
    }

    private static AcademicWeekPlacement<T>[] PlaceIntervals<T>(IEnumerable<(T Item, AcademicWeekTime Time)> items)
    {
        var ordered = items.OrderBy(entry => entry.Time.StartMinute).ThenByDescending(entry => entry.Time.EndMinute).ToArray();
        var result = new AcademicWeekPlacement<T>[ordered.Length];
        var first = 0;
        while (first < ordered.Length)
        {
            var last = first + 1;
            var latestEnd = ordered[first].Time.EndMinute;
            while (last < ordered.Length && ordered[last].Time.StartMinute < latestEnd)
                latestEnd = Math.Max(latestEnd, ordered[last++].Time.EndMinute);

            PlaceCluster(ordered.AsSpan(first, last - first), result.AsSpan(first, last - first));
            first = last;
        }
        return result;
    }

    private static void PlaceCluster<T>(ReadOnlySpan<(T Item, AcademicWeekTime Time)> entries, Span<AcademicWeekPlacement<T>> result)
    {
        var active = new PriorityQueue<int, int>();
        var free = new PriorityQueue<int, int>();
        var columns = new List<List<AcademicWeekTime>>();
        var entryColumns = new int[entries.Length];
        for (var index = 0; index < entries.Length; index++)
        {
            var entry = entries[index].Time;
            while (active.TryPeek(out var endedColumn, out var end) && end <= entry.StartMinute)
            {
                active.Dequeue();
                free.Enqueue(endedColumn, endedColumn);
            }

            // Allocate a column only when every existing column overlaps this start.
            // This reaches the minimum number of columns (the peak simultaneous count).
            if (!free.TryDequeue(out var column, out _))
            {
                column = columns.Count;
                columns.Add([]);
            }
            entryColumns[index] = column;
            columns[column].Add(entry);
            active.Enqueue(column, entry.EndMinute);
        }

        for (var index = 0; index < entries.Length; index++)
        {
            var (item, time) = entries[index];
            var column = entryColumns[index];
            var right = column + 1;
            // A quiet part of the same cluster can still use the space of empty columns.
            while (right < columns.Count && !Overlaps(columns[right], time)) right++;
            result[index] = new(item, time, column, columns.Count, right - column);
        }
    }

    private static bool Overlaps(List<AcademicWeekTime> column, AcademicWeekTime time)
    {
        // Entries in a column never overlap, so end times are sorted too.
        var first = 0;
        var last = column.Count;
        while (first < last)
        {
            var middle = first + (last - first) / 2;
            if (column[middle].EndMinute <= time.StartMinute) first = middle + 1;
            else last = middle;
        }
        return first < column.Count && column[first].StartMinute < time.EndMinute;
    }

    private static int Minutes(TimeOnly time) => time == AcademicClockTime.EndOfDay ? MinutesPerDay : 60 * time.Hour + time.Minute;

    private static AcademicWeekTime Approximate(int startHour, int endHour) =>
        new(60 * startHour, 60 * endHour, HasApproximateStart: true, HasApproximateEnd: true);
}
