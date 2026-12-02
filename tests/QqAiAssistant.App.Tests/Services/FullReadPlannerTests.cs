using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

public sealed class FullReadPlannerTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");

    [Fact]
    public void CompleteRangeExceedsOldThousandCandidateAndFortyEvidenceLimitsWithoutKeywordFilter()
    {
        var manager = new ActiveQueryScopeManager();
        var active = Authorize(manager);
        var messages = Enumerable.Range(0, 1501).Select(index => Message(index.ToString(), $"完整原文{index}")).ToArray();
        var store = new FullStore(messages);
        var plan = new FullReadPlanner(manager, store).Build(active.Generation, "完全不在原文里的关键词");

        Assert.Equal(1501, plan.MessageCount);
        Assert.Equal(1501, plan.TextMessageCount);
        Assert.Equal(messages.Select(value => value.MessageId).Order(), plan.Sources.Keys.Order());
        Assert.Equal(1501, plan.Batches.Sum(value => value.MessageCount));
        Assert.Equal(1, store.FullReads);
        Assert.Same(active.Scope, store.LastScope);
        Assert.Contains("不按关键词筛选、不抽样、不截断", plan.Notice);
        Assert.All(plan.Batches, batch => Assert.True(LocalAiRequestSizer.GetInputUtf8ByteUpperBound(
            new AiRequest(LocalAiDefaults.PreferredModelId, plan.Question, batch.Evidence)) <=
            760_000 - FullReadPlanner.InstructionReserveBytes));
    }

    [Fact]
    public void ScopeFilteringBoundariesDeduplicationAndChronologyArePreserved()
    {
        var manager = new ActiveQueryScopeManager();
        var active = Authorize(manager);
        var first = Message("first", "开始", at: Start);
        var old = Message("latest", "旧观察", minute: 3);
        var latest = Message("latest", "最新观察", minute: 3, observed: Start.AddDays(2));
        var store = new ScopedStore([latest, first, old, first,
            Message("other", "其他群", group: "group-b"),
            Message("end", "结束边界", at: Start.AddDays(1)),
            Message("before", "之前", at: Start.AddTicks(-1))]);
        var plan = new FullReadPlanner(manager, store).Build(active.Generation, "总结");

        Assert.Equal(2, plan.MessageCount);
        Assert.Equal([first.MessageId, latest.MessageId], plan.Batches.SelectMany(value => value.Evidence).Select(value => value.MessageId).ToArray());
        Assert.Equal("最新观察", plan.Sources[latest.MessageId].Text);
        Assert.Contains(first.MessageId, plan.Sources[first.MessageId].SourceLabel);
        Assert.Equal(1, store.ScopedReads);
    }

    [Fact]
    public void SmallBudgetMakesManyBatchesWithoutDroppingAnyCharacterOrDuplicatingIdsWithinBatch()
    {
        var manager = new ActiveQueryScopeManager();
        var active = Authorize(manager);
        var messages = Enumerable.Range(0, 80).Select(index => Message(index.ToString(), new string('课', 900))).ToArray();
        var planner = new FullReadPlanner(manager, new FullStore(messages), 30_000);
        var plan = planner.Build(active.Generation, "总结全部");

        Assert.True(plan.Batches.Count > 10);
        Assert.Equal(messages.Length, plan.Batches.Sum(batch => batch.MessageCount));
        Assert.Contains(plan.Batches.Skip(1), batch => batch.Evidence.Any(item => item.IsReadOnlyOverlapContext));
        foreach (var batch in plan.Batches)
        {
            Assert.Equal(batch.Evidence.Count(item => !item.IsReadOnlyOverlapContext), batch.MessageCount);
            var context = batch.Evidence.TakeWhile(item => item.IsReadOnlyOverlapContext).ToArray();
            Assert.InRange(context.Length, 0, 12);
            Assert.InRange(context.Sum(item => item.Text.Length), 0, 3_000);
            Assert.Equal(batch.Evidence.Count, batch.Evidence.Select(value => value.MessageId).Distinct().Count());
            Assert.True(LocalAiRequestSizer.GetInputUtf8ByteUpperBound(
                new AiRequest(LocalAiDefaults.PreferredModelId, plan.Question, batch.Evidence)) <=
                planner.InputByteBudget - FullReadPlanner.InstructionReserveBytes);
        }
        foreach (var message in messages)
            Assert.Equal(message.VisibleText, string.Concat(plan.Batches.SelectMany(value => value.Evidence)
                .Where(value => value.MessageId == message.MessageId && !value.IsReadOnlyOverlapContext).Select(value => value.Text)));
    }

    [Fact]
    public void LongMessageSplitsBetweenUnicodeScalarsAndPreservesFullNativeSource()
    {
        var manager = new ActiveQueryScopeManager();
        var active = Authorize(manager);
        var text = string.Concat(Enumerable.Repeat("课🌸\"\\\r\n", 3000));
        var message = Message("long", text);
        var plan = new FullReadPlanner(manager, new FullStore([message]), 30_000).Build(active.Generation, "总结");
        var parts = plan.Batches.SelectMany(value => value.Evidence).ToArray();

        Assert.True(parts.Length > 3);
        Assert.Equal(text, string.Concat(parts.Select(value => value.Text)));
        Assert.Equal(text, plan.Sources[message.MessageId].Text);
        Assert.All(parts, part =>
        {
            Assert.Equal(message.MessageId, part.MessageId);
            Assert.False(char.IsLowSurrogate(part.Text[0]));
            Assert.False(char.IsHighSurrogate(part.Text[^1]));
        });
        Assert.All(plan.Batches, batch => Assert.Single(batch.Evidence));
        Assert.Null(parts[0].ReadOnlyOverlapPrefix);
        for (var index = 1; index < parts.Length; index++)
        {
            var prefix = Assert.IsType<string>(parts[index].ReadOnlyOverlapPrefix);
            Assert.EndsWith(prefix, parts[index - 1].Text, StringComparison.Ordinal);
            Assert.InRange(prefix.Length, 499, 500);
            Assert.False(char.IsLowSurrogate(prefix[0]));
        }
    }

    [Fact]
    public void PlanAddsAnExplicitEarlierReplyTargetBeyondThePreviousBatchTail()
    {
        var manager = new ActiveQueryScopeManager();
        var active = Authorize(manager);
        var target = Message("target", "旧通知的具体范围", minute: 1);
        var fillers = Enumerable.Range(2, 7).Select(index => Message("other-" + index, new string('a', 3_500), minute: index));
        var at = Start.AddMinutes(13);
        var reply = new CanonicalMessage(MessageIdentity.CreateStableNative("group-a", "reply"), "group-a",
            "合成群", "sender", "合成同学", at, at, at,
            [new MessageElement(0, MessageElementKind.ReplyReference, "[回复]", new Dictionary<string, string>
                { ["message_id"] = target.MessageId }),
             new MessageElement(1, MessageElementKind.Text, "更正为周五")]);
        var plan = new FullReadPlanner(manager, new FullStore([target, .. fillers, reply]), 30_000)
            .Build(active.Generation, "总结");

        var batch = Assert.Single(plan.Batches, item =>
            item.Evidence.Any(evidence => !evidence.IsReadOnlyOverlapContext && evidence.MessageId == reply.MessageId));
        Assert.True(batch.Index > 2);
        var context = Assert.Single(batch.Evidence, item => item.MessageId == target.MessageId);
        Assert.True(context.IsReadOnlyOverlapContext);
        Assert.Equal(target.VisibleText, context.Text);
        Assert.Equal(plan.MessageCount, plan.Batches.Sum(item => item.MessageCount));
    }

    [Fact]
    public void PlannerDoesNotCarryTailAcrossDifferentGroups()
    {
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(["group-a", "group-b"], Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var first = Message("first", new string('a', 6_000));
        var second = Message("second", new string('b', 6_000), group: "group-b");
        var plan = new FullReadPlanner(manager, new FullStore([first, second]), 30_000).Build(active.Generation, "总结");

        Assert.Equal(2, plan.Batches.Count);
        Assert.Equal(second.MessageId, Assert.Single(plan.Batches[1].Evidence).MessageId);
        Assert.DoesNotContain(plan.Batches[1].Evidence, item => item.IsReadOnlyOverlapContext);
    }

    [Fact]
    public void EmptyRangeHasNoBatchesAndPureNonTextPlaceholdersAreCountedAndDisclosed()
    {
        var manager = new ActiveQueryScopeManager();
        var active = Authorize(manager);
        var empty = new FullReadPlanner(manager, new FullStore([])).Build(active.Generation, "总结");
        Assert.Equal(0, empty.MessageCount);
        Assert.Empty(empty.Batches);
        Assert.Empty(empty.Sources);

        var image = new CanonicalMessage(MessageIdentity.CreateStableNative("group-a", "image"), "group-a",
            "合成群", "sender", "合成同学", Start, Start, Start,
            [new MessageElement(0, MessageElementKind.Image, "[图片]")]);
        var plan = new FullReadPlanner(manager, new FullStore([image])).Build(active.Generation, "总结");
        Assert.Equal(1, plan.MessageCount);
        Assert.Equal(0, plan.TextMessageCount);
        Assert.Equal("[图片]", Assert.Single(Assert.Single(plan.Batches).Evidence).Text);
        Assert.Contains("1条仅含图片、文件等非文本占位", plan.Notice);
    }

    [Fact]
    public void WhitespaceSourceIsNotSilentlyDroppedOrTrimmed()
    {
        var manager = new ActiveQueryScopeManager();
        var active = Authorize(manager);
        var whitespace = Message("spaces", " \r\n\t ");
        var plan = new FullReadPlanner(manager, new FullStore([whitespace])).Build(active.Generation, "总结");
        Assert.Equal(1, plan.MessageCount);
        Assert.Equal(" \r\n\t ", Assert.Single(Assert.Single(plan.Batches).Evidence).Text);
    }

    [Fact]
    public void CancellationBeforeReadAndInvalidQuestionsDoNotReadStore()
    {
        var manager = new ActiveQueryScopeManager();
        var active = Authorize(manager);
        var store = new FullStore([]);
        var planner = new FullReadPlanner(manager, store);
        Assert.Throws<OperationCanceledException>(() => planner.Build(active.Generation, "总结", new CancellationToken(true)));
        Assert.Throws<ArgumentException>(() => planner.Build(active.Generation, new string('问', LocalAiEvidenceBuilder.MaximumQuestionCharacters + 1)));
        Assert.Equal(0, store.FullReads);
        Assert.Throws<ArgumentOutOfRangeException>(() => new FullReadPlanner(manager, store, 16_000));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FullReadPlanner(manager, store, LocalAiRequestSizer.MaximumInputUtf8Bytes + 1));
    }

    [Fact]
    public void CancellationDuringStoreReadStopsBeforePlanCanBeReturned()
    {
        var manager = new ActiveQueryScopeManager();
        var active = Authorize(manager);
        using var cancellation = new CancellationTokenSource();
        var store = new FullStore([Message("one", "内容")], cancellation.Cancel);
        Assert.Throws<OperationCanceledException>(() => new FullReadPlanner(manager, store)
            .Build(active.Generation, "总结", cancellation.Token));
        Assert.Equal(1, store.FullReads);
    }

    [Fact]
    public void RevocationBetweenCandidateEnumerationStepsIsRecheckedBeforeReadingNextSource()
    {
        var manager = new ActiveQueryScopeManager();
        var active = Authorize(manager);
        var values = new MutatingList([Message("one", "第一条"), Message("two", "不可继续读取")], manager.Revoke);
        Assert.Throws<NoActiveScopeException>(() => new FullReadPlanner(manager,
            new ScopedStore(values)).Build(active.Generation, "总结"));
    }

    [Fact]
    public void RevocationDuringReadAndAfterPlanningCannotLeakAnActivePlan()
    {
        var manager = new ActiveQueryScopeManager();
        var active = Authorize(manager);
        Assert.Throws<NoActiveScopeException>(() => new FullReadPlanner(manager,
            new FullStore([Message("one", "内容")], manager.Revoke)).Build(active.Generation, "总结"));
        active = Authorize(manager);
        var plan = new FullReadPlanner(manager, new FullStore([Message("one", "内容")])).Build(active.Generation, "总结");
        var proposal = manager.Propose(new QueryScope(["group-a"], Start, Start.AddHours(12)));
        manager.Apply(proposal, null);
        Assert.Throws<StaleScopeException>(plan.EnsureScopeStillActive);
    }

    [Fact]
    public void TooSmallUsableBudgetFailsExplicitlyInsteadOfOmittingSource()
    {
        var manager = new ActiveQueryScopeManager();
        var active = Authorize(manager);
        var error = Assert.Throws<LocalAiException>(() => new FullReadPlanner(manager,
            new FullStore([Message("one", "内容")]), 16_001).Build(active.Generation, "总结"));
        Assert.Equal("full_read_budget_too_small", error.Code);
        Assert.Contains("没有抽样或上传部分消息", error.Message);
    }

    [Fact]
    public void FallbackSyntheticStoreOverResourceCountFailsRatherThanReturningFirstHundredThousand()
    {
        var manager = new ActiveQueryScopeManager();
        var active = Authorize(manager);
        var messages = Enumerable.Range(0, 100_001).Select(index => Message(index.ToString(), "x")).ToArray();
        var error = Assert.Throws<LocalAiException>(() => new FullReadPlanner(manager,
            new ScopedStore(messages)).Build(active.Generation, "总结"));
        Assert.Equal("full_read_resource_limit", error.Code);
        Assert.Contains("没有抽样或上传部分消息", error.Message);
    }

    [Fact]
    public void ArchiveResourceLimitIsTranslatedToFixedSafeLocalAiError()
    {
        var manager = new ActiveQueryScopeManager();
        var active = Authorize(manager);
        var error = Assert.Throws<LocalAiException>(() => new FullReadPlanner(manager,
            new FullStore([], () => throw new FullScopeReadLimitException())).Build(active.Generation, "总结"));
        Assert.Equal("full_read_resource_limit", error.Code);
        Assert.Contains("明确缩小时间范围", error.Message);
        Assert.Contains("没有抽样或上传部分消息", error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public void ParallelGroupShardingIsDeterministicAcrossQuestionsAndPreservesGroupIntegrity()
    {
        var groups = new[] { "g1", "g2", "g3", "g4", "g5", "g6" };
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(groups, Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var messages = groups.SelectMany((group, gi) =>
            Enumerable.Range(0, 6).Select(i => Message($"m{i}", $"[{group}-{i}] " + new string('课', 350), minute: gi * 10 + i, group: group)))
            .ToArray();
        var planner = new FullReadPlanner(manager, new FullStore(messages), stableMaterialPacking: true)
            .WithParallelSharding(3);

        var first = planner.Build(active.Generation, "总结今天群里发了什么");
        var second = planner.Build(active.Generation, "作业什么时候截止？",
            conversationTurns: [new AiConversationTurn("上一轮问题", new string('答', 4000))]);

        Assert.Equal(3, first.Batches.Count);
        Assert.Equal(3, second.Batches.Count);
        for (var i = 0; i < first.Batches.Count; i++)
            Assert.Equal(first.Batches[i].Evidence.Select(e => e.MessageId), second.Batches[i].Evidence.Select(e => e.MessageId));
        var groupById = messages.ToDictionary(m => m.MessageId, m => m.GroupId, StringComparer.Ordinal);
        foreach (var group in groups)
            Assert.Equal(1, first.Batches.Count(b => b.Evidence.Any(e => groupById[e.MessageId] == group)));
    }

    private static ActiveQueryScope Authorize(ActiveQueryScopeManager manager)
    {
        var proposal = manager.Propose(new QueryScope(["group-a"], Start, Start.AddDays(1)));
        return manager.Apply(proposal, manager.Confirm(proposal));
    }

    private static CanonicalMessage Message(string id, string text, int minute = 1, string group = "group-a",
        DateTimeOffset? at = null, DateTimeOffset? observed = null)
    {
        var time = at ?? Start.AddMinutes(minute);
        return new CanonicalMessage(MessageIdentity.CreateStableNative(group, id), group, "合成群", "sender", "合成同学",
            time, observed ?? time, observed ?? time, [new MessageElement(0, MessageElementKind.Text, text)]);
    }

    private sealed class FullStore(IReadOnlyList<CanonicalMessage> messages, Action? onRead = null) : IFullScopeMessageQueryStore
    {
        public int FullReads { get; private set; }
        public QueryScope? LastScope { get; private set; }
        public IReadOnlyList<CanonicalMessage> ReadFullScope(QueryScope scope, CancellationToken cancellationToken = default)
        {
            FullReads++;
            LastScope = scope;
            onRead?.Invoke();
            return messages;
        }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException("Unscoped read forbidden");
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => throw new InvalidOperationException("Use complete scoped read");
    }

    private sealed class ScopedStore(IReadOnlyList<CanonicalMessage> messages) : IMessageQueryStore
    {
        public int ScopedReads { get; private set; }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException("Unscoped read forbidden");
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) { ScopedReads++; return messages; }
    }

    private sealed class MutatingList(IReadOnlyList<CanonicalMessage> messages, Action mutate) : IReadOnlyList<CanonicalMessage>
    {
        public int Count => messages.Count;
        public CanonicalMessage this[int index] => messages[index];
        public IEnumerator<CanonicalMessage> GetEnumerator()
        {
            yield return messages[0];
            mutate();
            yield return messages[1];
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
