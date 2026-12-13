using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

// Reproduce dispatch boundaries with the real official queue. This layer sees timestamps and
// opaque group/step keys only. It does not infer user actions, call a provider or score cards.
internal static class LocalPromptReplayClock
{
    internal sealed record Arrival(string CaseId, int Number, string Group, string Channel, DateTimeOffset At)
    {
        public string Key => $"{CaseId}/{Number}";
    }
    internal sealed record Dispatch(DateTimeOffset At, string[] Steps);

    // For synthetic official messages only. Checkpoints stay attached to the last message of
    // their input chunk. If two checkpoints collapse, the author must resolve their semantics.
    internal static RegressionBatch[] Rebatch(RegressionBatch[] batches, IReadOnlyDictionary<string,string> groups)
    {
        var arrivals = new List<Arrival>();
        var source = new Dictionary<string, RegressionMessage>();
        var checkpoints = new Dictionary<string, RegressionBatch>();
        foreach (var batch in batches)
        {
            if (batch.Messages is not { Length: > 0 }) throw new InvalidDataException("Empty arrival chunk.");
            foreach (var message in batch.Messages)
            {
                if (message.GroupKind != "official" || message.Links is { Length: > 0 })
                    throw new InvalidDataException("Clock mode requires explicit official text messages without web pages.");
                var row = new Arrival("m", arrivals.Count + 1, groups[message.Group], "official", message.At);
                source.Add(row.Key, message);
                arrivals.Add(row);
            }
            if (batch.Expect is not null || batch.Actions is { Length: > 0 })
                checkpoints.Add(arrivals[^1].Key, batch);
        }
        var result = new List<RegressionBatch>();
        var available = new HashSet<string>(StringComparer.Ordinal);
        foreach (var packet in Schedule(arrivals))
        {
            var messages = packet.Steps.Select(key => source[key]).ToArray();
            foreach (var message in messages) available.Add(message.Id);
            var due = packet.Steps.Where(checkpoints.ContainsKey).Select(key => checkpoints[key]).ToArray();
            if (due.Length > 1 || due.Any(chunk => chunk.Messages.Any(m => !available.Contains(m.Id))))
                throw new InvalidDataException("Review checkpoint boundaries after official batching.");
            var checkpoint = due.SingleOrDefault();
            result.Add(new(packet.At, messages, checkpoint?.Expect, checkpoint?.Actions));
        }
        return result.ToArray();
    }

    internal static IReadOnlyList<Dispatch> Schedule(IReadOnlyList<Arrival> stream)
    {
        if (stream.Any(m => m.Channel != "official") ||
            stream.Select(m => m.Key).Distinct(StringComparer.Ordinal).Count() != stream.Count)
            throw new InvalidDataException("Only unique, explicitly classified official receipts may enter this queue.");
        if (stream.Count == 0) return [];
        var path = Path.Combine(@"D:\QQ-AI-Assistant\Build\test-results", $"replay-clock-{Guid.NewGuid():N}.db");
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(path, RandomNumberGenerator.GetBytes(32));
            archive.BindAccount("20269999");
            var store = new AcademicWorkflowStore(archive, "20269999");
            var groups = stream.Select(m => m.Group).ToHashSet(StringComparer.Ordinal);
            var pending = stream.OrderBy(m => m.At).GroupBy(m => m.At.ToUniversalTime()).ToArray();
            store.Enable(groups.ToArray(), pending[0].Key.AddDays(-1));
            var answer = new List<Dispatch>();
            var cursor = 0;
            var now = pending[0].Key;
            while (true)
            {
                if (cursor < pending.Length && pending[cursor].Key == now)
                {
                    var arrivals = pending[cursor++].Select(m => new AcademicSource(m.Key, m.Group, "Group", now)).ToArray();
                    if (store.EnqueueBatch(arrivals, receivedAtUtc: now) != arrivals.Length)
                        throw new InvalidDataException("Queue rejected an arrival.");
                }
                var queue = store.AdvanceOfficialQuietWindow(now, AcademicNoticeExtractor.MaximumBatchSize, groups, false);
                if (queue.DueJobs.Count > 0)
                {
                    var due = AcademicWorkflowController.SelectOfficialDispatch(queue.DueJobs, _ => true);
                    var jobs = store.BeginOfficialAttempts(due, now);
                    if (jobs.Length == 0 || answer.Count >= stream.Count)
                        throw new InvalidDataException("Replay did not advance.");
                    answer.Add(new(now, jobs.Select(j => j.Source.MessageId).ToArray()));
                    // Acknowledge in this private clock-only store so the next tick sees completed work.
                    // Empty answers are deliberately never materialized as model evaluation results.
                    var rows = jobs.Select(job => (job, (IReadOnlyList<AcademicCandidate>)Array.Empty<AcademicCandidate>())).ToArray();
                    store.ApplyBatch(rows, now);
                    continue;
                }
                DateTimeOffset? next = cursor < pending.Length ? pending[cursor].Key : null;
                if (queue.NextQuietWakeUtc is { } wake && (next is null || wake < next)) next = wake;
                if (next is null) break;
                if (next <= now) throw new InvalidDataException("Non-monotonic dispatch clock.");
                now = next.Value;
            }
            var actual = answer.SelectMany(batch => batch.Steps).Order(StringComparer.Ordinal);
            if (!actual.SequenceEqual(stream.Select(m => m.Key).Order(StringComparer.Ordinal)))
                throw new InvalidDataException("Dropped or duplicated an arrival.");
            return answer;
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix);
        }
    }
}

public sealed class ReplayInventoryFactAttribute : FactAttribute
{
    public ReplayInventoryFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("ARIOR_OFFLINE_INVENTORY") is null &&
            Environment.GetEnvironmentVariable("ARIOR_OFFLINE_SCHEDULE") is null)
            Skip = "The optional clock-only run needs a local inventory and a results path.";
    }
}

public sealed class LocalPromptReplayClockTests
{
    [Fact]
    public void Actual_official_dispatch_respects_a_late_second_group_and_a_followup_after_sealing()
    {
        var start = new DateTimeOffset(2031, 5, 8, 11, 0, 0, TimeSpan.Zero);
        var stream = new LocalPromptReplayClock.Arrival[]
        {
            new("a", 1, "10001", "official", start),
            new("b", 1, "10002", "official", start.AddMinutes(9).AddSeconds(30)),
            new("a", 2, "10001", "official", start.AddMinutes(12))
        };
        var batches = LocalPromptReplayClock.Schedule(stream);
        Assert.Equal(2, batches.Count);
        Assert.Equal(start.AddMinutes(10).AddSeconds(30), batches[0].At);
        Assert.Equal(["a/1", "b/1"], batches[0].Steps);
        Assert.Equal(start.AddMinutes(22), batches[1].At);
        Assert.Equal("a/2", Assert.Single(batches[1].Steps));
        Assert.Throws<InvalidDataException>(() => LocalPromptReplayClock.Schedule([stream[0], stream[0]]));
        Assert.Throws<InvalidDataException>(() => LocalPromptReplayClock.Schedule([stream[0] with { Channel = "unknown" }]));
    }

    [ReplayInventoryFact]
    public void Explicitly_supplied_metadata_can_be_partitioned_without_any_message_contents()
    {
        var input = Environment.GetEnvironmentVariable("ARIOR_OFFLINE_INVENTORY");
        var output = Environment.GetEnvironmentVariable("ARIOR_OFFLINE_SCHEDULE");
        if (input is null || output is null || !Path.IsPathFullyQualified(input) || !Path.IsPathFullyQualified(output) ||
            !Path.GetFullPath(input).StartsWith(@"D:\", StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFullPath(output).StartsWith(@"D:\", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Both metadata paths must be on D.");
        var rows = JsonSerializer.Deserialize<LocalPromptReplayClock.Arrival[]>(File.ReadAllText(input))!;
        var official = rows.Where(m => m.Channel == "official").ToArray();
        Assert.NotEmpty(official);
        var schedule = LocalPromptReplayClock.Schedule(official);
        Assert.Equal(official.Length, schedule.Sum(b => b.Steps.Length));
        var report = new
        {
            Mode = "metadata-only", ArrivalBasis = "published-time-proxy", Official = official.Length,
            Excluded = rows.Where(m => m.Channel != "official").Select(m => new { m.Key, m.Channel }),
            Batches = schedule
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(report);
        if (File.Exists(output))
        {
            Assert.Equal(bytes, File.ReadAllBytes(output));
            return;
        }
        using var file = File.Open(output, FileMode.CreateNew, FileAccess.Write);
        file.Write(bytes);
    }
}
