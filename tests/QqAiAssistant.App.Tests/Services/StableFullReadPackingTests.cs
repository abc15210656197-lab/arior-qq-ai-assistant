using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

public sealed class StableFullReadPackingTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-25T00:00:00Z");

    [Fact]
    public void Different_questions_and_optional_dialogue_keep_the_same_complete_material_batches()
    {
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(["group"], Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var originals = Enumerable.Range(0, 40).Select(index => Message(index)).ToArray();
        var planner = new FullReadPlanner(manager, new Store(originals), 96_000, "阿里云千问", stableMaterialPacking: true);
        var first = planner.Build(active.Generation, "总结");
        var second = planner.Build(active.Generation, new string('问', 1200), conversationTurns:
            [new AiConversationTurn("上一个问题", new string('答', 6000))]);

        Assert.True(first.Batches.Count > 1);
        Assert.Equal(first.Batches.Count, second.Batches.Count);
        for (var index = 0; index < first.Batches.Count; index++)
            Assert.Equal(first.Batches[index].Evidence.Select(item => (item.MessageId, item.Text)),
                second.Batches[index].Evidence.Select(item => (item.MessageId, item.Text)));
        Assert.Equal(originals.Select(item => item.VisibleText),
            second.Batches.SelectMany(item => item.Evidence).Where(item => !item.IsReadOnlyOverlapContext).Select(item => item.Text));
    }

    [Fact]
    public void Appending_messages_preserves_full_prefix_batches_and_includes_every_new_message()
    {
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(["group"], Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var originals = Enumerable.Range(0, 40).Select(index => Message(index)).ToList();
        var planner = new FullReadPlanner(manager, new Store(originals), 96_000, "阿里云千问", stableMaterialPacking: true);
        var first = planner.Build(active.Generation, "总结");
        originals.Add(Message(40));
        var second = planner.Build(active.Generation, "再总结一下");

        for (var index = 0; index < first.Batches.Count - 1; index++)
            Assert.Equal(first.Batches[index].Evidence.Select(item => (item.MessageId, item.Text)),
                second.Batches[index].Evidence.Select(item => (item.MessageId, item.Text)));
        Assert.Equal(41, second.MessageCount);
        Assert.Equal(originals.Select(item => item.VisibleText),
            second.Batches.SelectMany(item => item.Evidence).Where(item => !item.IsReadOnlyOverlapContext).Select(item => item.Text));
    }

    private static CanonicalMessage Message(int index)
    {
        var at = Start.AddSeconds(index);
        return new(MessageIdentity.CreateStableNative("group", index.ToString()), "group", "合成群", "sender", "合成同学",
            at, at, at, [new MessageElement(0, MessageElementKind.Text, index + new string('a', 3000))]);
    }

    private sealed class Store(IReadOnlyList<CanonicalMessage> messages) : IFullScopeMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> ReadFullScope(QueryScope scope, CancellationToken cancellationToken = default) => messages;
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException();
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => throw new InvalidOperationException();
    }
}
