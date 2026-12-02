using System.Reflection;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Pure synthetic equivalence and operation-count checks; no timing claims or runtime I/O.</summary>
public sealed class FullReadPlannerEfficiencyTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-21T00:00:00Z");

    [Fact]
    public void TenThousandShortMessagesPreserveAllSourcesWithLinearMembershipWorkAndLessSizing()
    {
        var messages = Enumerable.Range(0, 10_000).Select(index => Message(index.ToString(), "短消息" + index,
            at: Start.AddSeconds(index % 100))).Reverse().ToArray();
        var unavailable = messages.Where((_, index) => index % 97 == 0).Select(item => item.MessageId).ToHashSet(StringComparer.Ordinal);
        var metrics = Compare(messages, unavailable, 512_000);
        Assert.True(metrics.BaselineComparisons > metrics.MembershipProbes * 10);
        Assert.True(metrics.SizingOperations < metrics.BaselineSizing);
    }

    [Fact]
    public void LongUnicodeDuplicatesAndQualityLabelsPreserveEveryCharacterAndByteBoundary()
    {
        var older = Message("same", "旧观察不得替代新观察", observed: Start.AddHours(1));
        var newer = Message("same", "更新观察 \"\\🌸\r\n", observed: Start.AddHours(2));
        var longText = string.Concat(Enumerable.Repeat("课🌸\"\\\r\n", 2600));
        var messages = new[]
        {
            newer, Message("long", longText), older, newer,
            Message("spaces", " \r\n\t "), Message("excluded", "范围外", group: "other"),
            Message("before", "开始前", at: Start.AddTicks(-1)),
            Message("end", "结束不含", at: Start.AddDays(1)),
            Message("resource", "[文件 合成.pdf]", kind: MessageElementKind.File)
        };
        Compare(messages, new HashSet<string>([newer.MessageId], StringComparer.Ordinal), 30_000);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancellationOrRevocationBeforeFinalPlanReturnStillFailsClosed(bool revoke)
    {
        var manager = new ActiveQueryScopeManager();
        var active = Authorize(manager);
        using var cancellation = new CancellationTokenSource();
        var planner = new FullReadPlanner(manager, new Store([Message("one", "合成内容")], new HashSet<string>()));
        SetObserver(planner, (_, _) => { if (revoke) manager.Revoke(); else cancellation.Cancel(); });
        if (revoke) Assert.Throws<NoActiveScopeException>(() => planner.Build(active.Generation, "总结", cancellation.Token));
        else Assert.Throws<OperationCanceledException>(() => planner.Build(active.Generation, "总结", cancellation.Token));
    }

    private static Metrics Compare(IReadOnlyList<CanonicalMessage> messages, IReadOnlySet<string> unavailable, int budget)
    {
        const string question = "总结全部，不能抽样";
        var manager = new ActiveQueryScopeManager();
        var active = Authorize(manager);
        var planner = new FullReadPlanner(manager, new Store(messages, unavailable), budget);
        long probes = 0, sizing = 0;
        SetObserver(planner, (first, second) => { probes = first; sizing = second; });
        var plan = planner.Build(active.Generation, question);
        var baseline = OldPlan(messages, active.Scope, unavailable, budget, question);
        Assert.Equal(baseline.Sources.Count, plan.MessageCount);
        // Compact shared dictionaries intentionally change batch boundaries.
        // Compare source fidelity/order independently, not legacy packaging.
        Assert.Equal(baseline.Sources.Keys.Order(StringComparer.Ordinal), plan.Sources.Keys.Order(StringComparer.Ordinal));
        foreach (var source in baseline.Sources)
            Assert.Equal(JsonSerializer.Serialize(source.Value), JsonSerializer.Serialize(plan.Sources[source.Key]));
        Assert.Equal(baseline.Batches.SelectMany(batch => batch.Evidence).Select(item => item.MessageId).Distinct(),
            plan.Batches.SelectMany(batch => batch.Evidence).Select(item => item.MessageId).Distinct());
        foreach (var batch in plan.Batches)
        {
            var actualSize = LocalAiRequestSizer.GetInputUtf8ByteUpperBound(new(LocalAiDefaults.PreferredModelId, question, batch.Evidence));
            Assert.True(actualSize <= budget - FullReadPlanner.InstructionReserveBytes);
            Assert.Equal(batch.Evidence.Count, batch.Evidence.Select(item => item.MessageId).Distinct(StringComparer.Ordinal).Count());
            Assert.All(batch.Evidence, item =>
            {
                Assert.False(char.IsLowSurrogate(item.Text[0]));
                Assert.False(char.IsHighSurrogate(item.Text[^1]));
            });
        }
        var reconstructed = plan.Batches.SelectMany(batch => batch.Evidence).Where(item => !item.IsReadOnlyOverlapContext)
            .GroupBy(item => item.MessageId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => string.Concat(group.Select(item => item.Text)), StringComparer.Ordinal);
        foreach (var source in plan.Sources) Assert.Equal(source.Value.Text, reconstructed[source.Key]);
        if (unavailable.Any(plan.Sources.ContainsKey)) Assert.Contains("较早历史留存", plan.Notice, StringComparison.Ordinal);
        return new(probes, sizing, baseline.Comparisons, baseline.SizingOperations);
    }

    private static Baseline OldPlan(IReadOnlyList<CanonicalMessage> candidates, QueryScope scope,
        IReadOnlySet<string> unavailable, int budget, string question)
    {
        var unique = new Dictionary<string, CanonicalMessage>(StringComparer.Ordinal);
        foreach (var message in candidates)
            if (scope.Contains(message.GroupId, message.ServerTimestampUtc) &&
                (!unique.TryGetValue(message.MessageId, out var previous) || message.LastObservedAtUtc > previous.LastObservedAtUtc))
                unique[message.MessageId] = message;
        var sources = new Dictionary<string, AiEvidence>(StringComparer.Ordinal);
        var batches = new List<FullReadBatch>();
        var current = new List<AiEvidence>();
        long comparisons = 0, sizing = 0;
        var empty = LocalAiRequestSizer.GetInputUtf8ByteUpperBound(new(LocalAiDefaults.PreferredModelId, question, []));
        var currentSize = empty;
        foreach (var message in unique.Values.OrderBy(item => item.ServerTimestampUtc).ThenBy(item => item.MessageId, StringComparer.Ordinal))
        {
            var text = message.VisibleText;
            var citation = new MessageSearchHit(message.MessageId, message.GroupId, message.GroupDisplayName,
                message.SenderDisplayName, message.ServerTimestampUtc, text).Citation;
            if (unavailable.Contains(message.MessageId)) citation = citation[..^(message.MessageId.Length + 1)] +
                "【历史留存；曾遇来源内容缺失或冲突，当前内容不确定】 | " + message.MessageId + "]";
            var original = new AiEvidence(message.MessageId, text, citation, AiSourceMetadataFactory.Create(message));
            sources.Add(message.MessageId, original);
            var offset = 0;
            while (offset < text.Length)
            {
                if (current.Any(item => { comparisons++; return item.MessageId == message.MessageId; })) Flush();
                var remaining = original with { Text = text[offset..] };
                if (Fits(remaining))
                {
                    currentSize += Size(remaining) + (current.Count == 0 ? 0 : 1);
                    current.Add(remaining); offset = text.Length; continue;
                }
                if (current.Count != 0) { Flush(); continue; }
                var low = 0; var high = remaining.Text.Length;
                while (low < high)
                {
                    var candidate = low + (high - low + 1) / 2;
                    var length = candidate;
                    if (length < remaining.Text.Length && char.IsHighSurrogate(remaining.Text[length - 1]) && char.IsLowSurrogate(remaining.Text[length])) length--;
                    if (Fits(remaining with { Text = remaining.Text[..length] })) low = candidate; else high = candidate - 1;
                }
                if (low < remaining.Text.Length && low > 0 && char.IsHighSurrogate(remaining.Text[low - 1]) && char.IsLowSurrogate(remaining.Text[low])) low--;
                Assert.True(low > 0);
                current.Add(remaining with { Text = remaining.Text[..low] }); offset += low; Flush();
            }
        }
        Flush();
        return new(batches, sources, comparisons, sizing);
        int Size(AiEvidence item) { sizing++; return LocalAiRequestSizer.GetInputUtf8ByteUpperBound(new(LocalAiDefaults.PreferredModelId, question, [item with { Metadata = null }])) - empty; }
        bool Fits(AiEvidence item) => currentSize + Size(item) + (current.Count == 0 ? 0 : 1) <= budget - FullReadPlanner.InstructionReserveBytes;
        void Flush() { if (current.Count == 0) return; batches.Add(new(batches.Count + 1, current.AsReadOnly(), current.Count)); current = []; currentSize = empty; }
    }

    private static void SetObserver(FullReadPlanner planner, Action<long, long> observer) => typeof(FullReadPlanner)
        .GetProperty("ObserveWorkForTests", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(planner, observer);
    private static ActiveQueryScope Authorize(ActiveQueryScopeManager manager)
    { var proposal = manager.Propose(new QueryScope(["group"], Start, Start.AddDays(1))); return manager.Apply(proposal, manager.Confirm(proposal)); }
    private static CanonicalMessage Message(string id, string text, DateTimeOffset? observed = null,
        DateTimeOffset? at = null, string group = "group", MessageElementKind kind = MessageElementKind.Text)
    { var time = at ?? Start.AddMinutes(1); return new(MessageIdentity.CreateStableNative(group, id), group, "合成群", "sender", "合成人", time, observed ?? time, observed ?? time, [new(0, kind, text)]); }
    private sealed record Metrics(long MembershipProbes, long SizingOperations, long BaselineComparisons, long BaselineSizing);
    private sealed record Baseline(IReadOnlyList<FullReadBatch> Batches, IReadOnlyDictionary<string, AiEvidence> Sources, long Comparisons, long SizingOperations);
    private sealed class Store(IReadOnlyList<CanonicalMessage> messages, IReadOnlySet<string> unavailable) : IMessageQueryStore, IMessageContentAvailabilityStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException("Unscoped test read forbidden.");
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => messages;
        public IReadOnlySet<string> GetMessagesWithUnavailableSourceContent(QueryScope scope, CancellationToken token = default) => unavailable;
    }
}
