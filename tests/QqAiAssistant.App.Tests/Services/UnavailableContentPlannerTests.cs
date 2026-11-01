using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

public sealed class UnavailableContentPlannerTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 21, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void HistoricalContentIsUnchangedButItsUnavailabilityIsExplicitInMetadataAndNotice()
    {
        var manager = new ActiveQueryScopeManager();
        var active = Authorize(manager);
        var message = Message("one", "原来保存的通知，不得改写。");
        var store = new Store([message], [message.MessageId]);
        var plan = new FullReadPlanner(manager, store).Build(active.Generation, "总结");
        var evidence = Assert.Single(plan.Batches).Evidence.Single();
        Assert.Equal(message.VisibleText, evidence.Text);
        Assert.Equal(message.VisibleText, plan.Sources[message.MessageId].Text);
        Assert.Contains("历史留存；曾遇来源内容缺失或冲突，当前内容不确定", evidence.SourceLabel);
        Assert.EndsWith(" | " + message.MessageId + "]", evidence.SourceLabel, StringComparison.Ordinal);
        Assert.Contains("其中1条使用较早历史留存", plan.Notice);
        Assert.Contains("不能据此认定未撤回或仍有效", plan.Notice);
        Assert.Same(active.Scope, store.QualityScope);
        Assert.Equal(1, store.FullReads);
        Assert.Equal(1, store.QualityReads);
    }

    [Fact]
    public void QualityMetadataCannotAddUnselectedMessagesToThePlan()
    {
        var manager = new ActiveQueryScopeManager();
        var active = Authorize(manager);
        var message = Message("one", "当前文字");
        var other = MessageIdentity.CreateStableNative("other-group", "outside").MessageId;
        var plan = new FullReadPlanner(manager, new Store([message], [other]))
            .Build(active.Generation, "总结");
        Assert.Equal(1, plan.MessageCount);
        Assert.Single(plan.Sources);
        Assert.DoesNotContain("历史留存", plan.Notice);
        Assert.DoesNotContain(other, plan.Notice);
        Assert.DoesNotContain("历史留存", plan.Sources[message.MessageId].SourceLabel);
    }

    [Fact]
    public void AWholeBatchUsesOneScopedQualityLookupWithoutPerMessageReads()
    {
        var manager = new ActiveQueryScopeManager();
        var active = Authorize(manager);
        var messages = Enumerable.Range(0, 1000).Select(i => Message("m" + i, "短文字")).ToArray();
        var store = new Store(messages, messages.Take(13).Select(m => m.MessageId));
        var plan = new FullReadPlanner(manager, store).Build(active.Generation, "总结");
        Assert.Equal(1000, plan.MessageCount);
        Assert.Contains("其中13条使用较早历史留存", plan.Notice);
        Assert.Equal(1, store.QualityReads);
        Assert.All(plan.Batches, batch => Assert.True(LocalAiRequestSizer.GetInputUtf8ByteUpperBound(
            new AiRequest(LocalAiDefaults.PreferredModelId, plan.Question, batch.Evidence)) <=
            760_000 - FullReadPlanner.InstructionReserveBytes));
    }

    [Fact]
    public void ScopeRevocationDuringQualityReadCannotProduceAPlan()
    {
        var manager = new ActiveQueryScopeManager();
        var active = Authorize(manager);
        var store = new Store([Message("one", "文字")], [], manager.Revoke);
        Assert.Throws<NoActiveScopeException>(() => new FullReadPlanner(manager, store)
            .Build(active.Generation, "总结"));
    }

    [Fact]
    public void CancellationDuringQualityReadCannotProduceAPlan()
    {
        var manager = new ActiveQueryScopeManager();
        var active = Authorize(manager);
        using var lifetime = new CancellationTokenSource();
        var store = new Store([Message("one", "文字")], [], lifetime.Cancel);
        Assert.ThrowsAny<OperationCanceledException>(() => new FullReadPlanner(manager, store)
            .Build(active.Generation, "总结", lifetime.Token));
    }

    private static ActiveQueryScope Authorize(ActiveQueryScopeManager manager)
    {
        var proposal = manager.Propose(new QueryScope(["group-a"], Start, Start.AddDays(1)));
        return manager.Apply(proposal, manager.Confirm(proposal));
    }

    private static CanonicalMessage Message(string native, string text) => new(
        MessageIdentity.CreateStableNative("group-a", native), "group-a", "合成群", "sender", "合成人",
        Start.AddMinutes(1), Start.AddMinutes(1), Start.AddMinutes(1), [new(0, MessageElementKind.Text, text)]);

    private sealed class Store(IReadOnlyList<CanonicalMessage> messages, IEnumerable<string> unavailable,
        Action? onQualityRead = null) : IFullScopeMessageQueryStore, IMessageContentAvailabilityStore
    {
        public int FullReads { get; private set; }
        public int QualityReads { get; private set; }
        public QueryScope? QualityScope { get; private set; }
        public IReadOnlyList<CanonicalMessage> ReadFullScope(QueryScope scope, CancellationToken cancellationToken = default)
        { FullReads++; return messages; }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException("Unscoped read forbidden");
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => throw new InvalidOperationException("Use scoped full read");
        public IReadOnlySet<string> GetMessagesWithUnavailableSourceContent(QueryScope scope, CancellationToken token = default)
        {
            QualityReads++;
            QualityScope = scope;
            onQualityRead?.Invoke();
            return unavailable.ToHashSet(StringComparer.Ordinal);
        }
    }
}
