using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;
using QqAiAssistant.Sources.Import.Fixtures;

namespace QqAiAssistant.Search.Tests.Query;

public sealed class ScopedMessageQueryServiceTests
{
    [Fact]
    public async Task Search_ReturnsOnlyTheAuthorizedGroupAndTimeWindowWithCitations()
    {
        var catalog = new InMemoryMessageCatalog();
        var first = await catalog.IngestAsync(
            ValidatedMessageSource.Create(CreateSource("batch-a")));
        var second = await catalog.IngestAsync(
            ValidatedMessageSource.Create(CreateSource("batch-b")));
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(
            ["group-cs-2026"],
            DateTimeOffset.Parse("2026-08-18T00:00:00Z"),
            DateTimeOffset.Parse("2026-08-19T00:00:00Z")));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var service = new ScopedMessageQueryService(manager, catalog);

        var campusCard = service.Search(active.Generation, "校园卡");
        var english = service.Search(active.Generation, "大学英语");
        var acrossElements = service.Search(active.Generation, "提交。https://");

        Assert.Equal(12, first.NewMessages);
        Assert.Equal(12, first.NewObservations);
        Assert.Equal(12, second.ExistingMessages);
        Assert.Equal(12, second.NewObservations);
        Assert.Equal((12, 24), catalog.Count());
        Assert.Equal(2, campusCard.Count);
        Assert.All(campusCard, hit =>
        {
            Assert.Equal("group-cs-2026", hit.GroupId);
            Assert.Contains(hit.MessageId, hit.Citation);
            Assert.Contains("QQ", hit.Citation);
        });
        Assert.Empty(english);
        var adjacentHit = Assert.Single(acrossElements);
        Assert.Contains(
            "提交。https://",
            adjacentHit.OriginalText,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Search_FailsIfScopeIsRevokedDuringTheStoreRead()
    {
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(
            ["group-a"],
            DateTimeOffset.Parse("2026-08-01T00:00:00Z"),
            DateTimeOffset.Parse("2026-09-01T00:00:00Z")));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var service = new ScopedMessageQueryService(
            manager,
            new CallbackStore(() => manager.Revoke()));

        Assert.Throws<NoActiveScopeException>(() =>
            service.Search(active.Generation, "anything"));
    }

    [Fact]
    public void Search_ChecksTheGenerationBeforeAndAfterTheOptimizedRead()
    {
        var start = DateTimeOffset.Parse("2026-08-01T00:00:00Z");
        var end = start.AddDays(1);
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(["group-a"], start, end));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var replacement = manager.Propose(new QueryScope(["group-b"], start, end));
        var calls = 0;
        var service = new ScopedMessageQueryService(manager, new OptimizedCallbackStore((scope, query, maximumResults) =>
        {
            calls++;
            Assert.Same(active.Scope, scope);
            Assert.Equal("校园卡", query);
            Assert.Equal(2, maximumResults);
            manager.Apply(replacement, manager.Confirm(replacement));
        }));

        Assert.Throws<StaleScopeException>(() => service.Search(Guid.Empty, "校园卡", 2));
        Assert.Equal(0, calls);

        Assert.Throws<StaleScopeException>(() => service.Search(active.Generation, "校园卡", 2));
        Assert.Equal(1, calls);
    }

    private static FixtureMessageSource CreateSource(string batchId) =>
        new(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "academic-group.ndjson"),
            batchId,
            DateTimeOffset.Parse("2026-08-20T14:00:00Z"));

    private sealed class CallbackStore(Action callback) : IMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages()
        {
            callback();
            return [];
        }
    }

    private sealed class OptimizedCallbackStore(Action<QueryScope, string, int> callback) : IOptimizedMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() =>
            throw new InvalidOperationException("Optimized search must use the candidate lookup.");

        public IReadOnlyList<CanonicalMessage> SearchCandidates(QueryScope scope, string query, int maximumResults)
        {
            callback(scope, query, maximumResults);
            return [];
        }
    }
}
