using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Search.Tests.Authorization;

public sealed class ActiveQueryScopeManagerTests
{
    [Fact]
    public void FirstAuthorizationRequiresExplicitConsent()
    {
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(Scope(["group-a"], 1, 10));

        Assert.True(proposal.RequiresExplicitConsent);
        Assert.Throws<ScopeConsentRequiredException>(() =>
            manager.Apply(proposal, confirmation: null));

        var active = manager.Apply(proposal, manager.Confirm(proposal));
        Assert.NotEqual(Guid.Empty, active.Generation);
    }

    [Fact]
    public void PureSubsetMayShrinkWithoutASecondConsent()
    {
        var manager = AuthorizedManager(
            Scope(["group-a", "group-b"], 1, 20),
            out _);

        var proposal = manager.Propose(Scope(["group-a"], 5, 10));

        Assert.False(proposal.RequiresExplicitConsent);
        manager.Apply(proposal, confirmation: null);
    }

    [Fact]
    public void SameSizeGroupReplacementAndTimeShiftRequireConsent()
    {
        var groupManager = AuthorizedManager(Scope(["group-a"], 1, 10), out _);
        var groupProposal = groupManager.Propose(Scope(["group-b"], 1, 10));
        Assert.True(groupProposal.RequiresExplicitConsent);
        Assert.Throws<ScopeConsentRequiredException>(() =>
            groupManager.Apply(groupProposal, confirmation: null));
        groupManager.Apply(groupProposal, groupManager.Confirm(groupProposal));

        var timeManager = AuthorizedManager(Scope(["group-a"], 1, 10), out _);
        var timeProposal = timeManager.Propose(Scope(["group-a"], 11, 20));
        Assert.True(timeProposal.RequiresExplicitConsent);
        Assert.Throws<ScopeConsentRequiredException>(() =>
            timeManager.Apply(timeProposal, confirmation: null));
        timeManager.Apply(timeProposal, timeManager.Confirm(timeProposal));
    }

    [Fact]
    public void ConfirmationCannotBeAppliedToAnotherPendingProposal()
    {
        var manager = AuthorizedManager(Scope(["group-a"], 1, 10), out _);
        var first = manager.Propose(Scope(["group-b"], 1, 10));
        var second = manager.Propose(Scope(["group-c"], 1, 10));
        var firstConfirmation = manager.Confirm(first);

        Assert.Throws<ScopeConfirmationMismatchException>(() =>
            manager.Apply(second, firstConfirmation));

        var active = manager.Apply(first, firstConfirmation);
        Assert.Contains("group-b", active.Scope.GroupIds);
    }

    [Fact]
    public void ConfirmationAndProposalAreConsumedAfterSuccessfulApply()
    {
        var manager = AuthorizedManager(Scope(["group-a"], 1, 10), out _);
        var proposal = manager.Propose(Scope(["group-b"], 1, 10));
        var confirmation = manager.Confirm(proposal);

        Assert.Throws<ScopeProposalAlreadyConfirmedException>(() =>
            manager.Confirm(proposal));
        manager.Apply(proposal, confirmation);
        Assert.Throws<StaleScopeException>(() =>
            manager.Apply(proposal, confirmation));

        var next = manager.Propose(Scope(["group-c"], 1, 10));
        Assert.Throws<ScopeConfirmationMismatchException>(() =>
            manager.Apply(next, confirmation));
    }

    [Fact]
    public void RevokeThenReauthorizeRequiresFreshConsentAndRejectsOldGeneration()
    {
        var scope = Scope(["group-a"], 1, 10);
        var manager = AuthorizedManager(scope, out var first);

        manager.Revoke();

        Assert.Throws<NoActiveScopeException>(() =>
            manager.GetActive(first.Generation));
        var proposal = manager.Propose(scope);
        Assert.True(proposal.RequiresExplicitConsent);
        var second = manager.Apply(proposal, manager.Confirm(proposal));
        Assert.NotEqual(first.Generation, second.Generation);
    }

    [Fact]
    public void ProposalBecomesStaleAfterAnotherScopeChange()
    {
        var manager = AuthorizedManager(Scope(["group-a"], 1, 20), out _);
        var stale = manager.Propose(Scope(["group-a"], 2, 19));
        var winner = manager.Propose(Scope(["group-a"], 3, 18));
        manager.Apply(winner, confirmation: null);

        Assert.Throws<StaleScopeException>(() =>
            manager.Apply(stale, confirmation: null));
    }

    [Fact]
    public void QueryScopeSupportsMoreThanThreeConversationsButRetainsResourceGuard()
    {
        var scope = Scope(["group-a", "group-b", "group-c", "group-d", "qqdm:123:456"], 1, 10);
        Assert.Equal(5, scope.ConversationIds.Count);
        Assert.Contains("qqdm:123:456", scope.ConversationIds);
        Assert.Throws<ArgumentException>(() =>
            Scope(Enumerable.Range(0, 10001).Select(index => $"group-{index}"), 1, 10));
    }

    private static ActiveQueryScopeManager AuthorizedManager(
        QueryScope scope,
        out ActiveQueryScope active)
    {
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(scope);
        active = manager.Apply(proposal, manager.Confirm(proposal));
        return manager;
    }

    private static QueryScope Scope(
        IEnumerable<string> groups,
        int startDay,
        int endDay) =>
        new(
            groups,
            new DateTimeOffset(2026, 8, startDay, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 8, endDay, 0, 0, 0, TimeSpan.Zero));
}
