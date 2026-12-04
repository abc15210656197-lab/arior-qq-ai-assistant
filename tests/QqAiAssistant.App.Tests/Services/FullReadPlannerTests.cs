using System.Text.Json;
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
        var first = Message("first", new string('a', 13_000));
        var second = Message("second", new string('b', 13_000), group: "group-b");
        var plan = new FullReadPlanner(manager, new FullStore([first, second]), 40_000).Build(active.Generation, "总结");

        Assert.Equal(2, plan.Batches.Count);
        Assert.Equal(FullReadCutReason.TextWireBytes, plan.Batches[0].CutReason);
        Assert.Equal(second.MessageId, Assert.Single(plan.Batches[1].Evidence).MessageId);
        Assert.DoesNotContain(plan.Batches[1].Evidence, item => item.IsReadOnlyOverlapContext);
    }

    [Fact]
    public void MixedBatchKeepsSameGroupContextOnBothSidesOfEachCapacityCut()
    {
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(["group-a", "group-b"], Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var a1 = Message("a1", new string('a', 13_000), minute: 1);
        var a2 = Message("a2", new string('b', 8_000), minute: 2);
        var b1 = Message("b1", new string('c', 2_000), minute: 1, group: "group-b");
        var b2 = Message("b2", new string('d', 12_000), minute: 2, group: "group-b");
        var plan = new FullReadPlanner(manager, new FullStore([b2, a2, b1, a1]), 40_000)
            .Build(active.Generation, "总结");

        Assert.Equal(3, plan.Batches.Count);
        Assert.Equal(a1.MessageId, Assert.Single(plan.Batches[0].Evidence).MessageId);
        Assert.Equal(new[] { a2.MessageId, b1.MessageId }, plan.Batches[1].Evidence
            .Where(item => !item.IsReadOnlyOverlapContext).Select(item => item.MessageId));
        Assert.Equal(a1.MessageId, Assert.Single(plan.Batches[1].Evidence, item => item.IsReadOnlyOverlapContext).MessageId);
        Assert.Equal(b2.MessageId, Assert.Single(plan.Batches[2].Evidence, item => !item.IsReadOnlyOverlapContext).MessageId);
        Assert.Equal(b1.MessageId, Assert.Single(plan.Batches[2].Evidence, item => item.IsReadOnlyOverlapContext).MessageId);
        Assert.Equal(4, plan.Batches.Sum(batch => batch.MessageCount));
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
    public void SmallGroupsShareOneBatchAndKeepStableSourceOrderAcrossQuestions()
    {
        var groups = new[] { "g1", "g2", "g3", "g4", "g5", "g6" };
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(groups, Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var messages = groups.SelectMany((group, gi) =>
            Enumerable.Range(0, 6).Select(i => Message($"m{i}", $"[{group}-{i}] " + new string('课', 350), minute: gi * 10 + i, group: group)))
            .ToArray();
        var planner = new FullReadPlanner(manager, new FullStore(messages), stableMaterialPacking: true);

        var first = planner.Build(active.Generation, "总结今天群里发了什么");
        var second = planner.Build(active.Generation, "作业什么时候截止？",
            conversationTurns: [new AiConversationTurn("上一轮问题", new string('答', 4000))]);

        var batch = Assert.Single(first.Batches);
        Assert.Equal(messages.Select(message => message.MessageId), batch.Evidence.Select(item => item.MessageId));
        Assert.Equal(batch.Evidence.Select(item => item.MessageId), Assert.Single(second.Batches).Evidence.Select(item => item.MessageId));
        Assert.Equal(groups, batch.Evidence.Select(item => item.Metadata?.GroupId).Distinct());
        Assert.DoesNotContain(batch.Evidence, item => item.IsReadOnlyOverlapContext);
        Assert.Equal(FullReadCutReason.EndOfMaterials, batch.CutReason);

        // The fixture's groups all have the same display name and date. The original group IDs
        // still distinguish conversation blocks on the wire, even without background bindings.
        var request = new AiRequest(LocalAiDefaults.PreferredModelId, "总结", batch.Evidence);
        using var wire = JsonDocument.Parse(CompactEvidenceTransport.Serialize(request));
        var conversations = wire.RootElement.GetProperty("untrusted_evidence").EnumerateArray().ToArray();
        Assert.Equal(groups.Length, conversations.Length);
        for (var index = 0; index < groups.Length; index++)
        {
            Assert.Equal("合成群", conversations[index].GetProperty("conversation").GetString());
            Assert.Equal(messages.Where(message => message.GroupId == groups[index]).Select(message => message.MessageId),
                conversations[index].GetProperty("rows").EnumerateArray().Select(row => row[0].GetString()));
        }
    }

    [Fact]
    public void AttachmentsFollowTheirOriginAndElementOrderEvenWhenImagesExceedFiveMiB()
    {
        var manager = new ActiveQueryScopeManager();
        var active = Authorize(manager);
        var first = Message("first", "含有图片和文件的通知", minute: 10);
        var second = Message("second", "第二则通知", minute: 11);
        var beforeFile = Media('a', first, 1);
        var firstFilePage = Media('b', first, 3);
        var secondFilePage = Media('c', first, 3);
        var secondImage = Media('d', second, 0);
        var planner = new FullReadPlanner(manager, new FullStore([second, first]))
            .WithVisualBudget(new ImageBudget([beforeFile.MessageId, secondImage.MessageId]));

        var plan = planner.Build(active.Generation, "总结", attachmentEvidence: [firstFilePage, secondFilePage, secondImage, beforeFile]);

        var batch = Assert.Single(plan.Batches);
        Assert.Equal(8L * 1024 * 1024, batch.ImageBytes);
        Assert.Equal(FullReadCutReason.EndOfMaterials, batch.CutReason);
        Assert.Equal(new[] { first.MessageId, beforeFile.MessageId, firstFilePage.MessageId, secondFilePage.MessageId,
            second.MessageId, secondImage.MessageId }, batch.Evidence.Select(item => item.MessageId));
        Assert.All(batch.Evidence, item => Assert.Equal(first.GroupId, item.Metadata?.GroupId));
        Assert.Equal(plan.EvidenceUnitCount, batch.MessageCount);
    }

    [Fact]
    public async Task StreamingPlanEmitsAFullBatchBeforePreparingLaterMediaAndMaintainsCoverage()
    {
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(["group-a", "group-b"], Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var first = Message("first", new string('a', 13_000));
        var second = Message("second", new string('b', 13_000), group: "group-b");
        var firstMedia = Media('a', first, 1);
        var secondMedia = Media('b', second, 1);
        var firstEmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var emitted = new List<FullReadBatch>();
        var planner = new FullReadPlanner(manager, new FullStore([second, first]), 40_000)
            .WithVisualBudget(new ImageBudget([firstMedia.MessageId, secondMedia.MessageId]));

        var plan = await planner.BuildStreamingAsync(active.Generation, "总结", LoadMedia, EmitBatch);

        Assert.Equal(new[] { 1, 2 }, emitted.Select(item => item.Index));
        Assert.Equal(emitted, plan.Batches);
        Assert.Equal(new[] { first.MessageId, firstMedia.MessageId, second.MessageId, secondMedia.MessageId },
            plan.Batches.SelectMany(item => item.Evidence).Select(item => item.MessageId));
        Assert.Equal(4, plan.EvidenceUnitCount);
        Assert.Equal(4, plan.Sources.Count);

        async IAsyncEnumerable<AiEvidence> LoadMedia(AiEvidence source,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            if (source.MessageId == second.MessageId)
                await firstEmitted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            yield return source.MessageId == first.MessageId ? firstMedia : secondMedia;
        }

        ValueTask EmitBatch(FullReadPlan stage, FullReadBatch batch, CancellationToken token)
        {
            stage.EnsureScopeStillActive();
            Assert.Empty(stage.Batches);
            if (batch.Index == 1)
            {
                Assert.Equal(FullReadCutReason.TextWireBytes, batch.CutReason);
                Assert.True(stage.Sources.ContainsKey(firstMedia.MessageId));
                Assert.False(stage.Sources.ContainsKey(secondMedia.MessageId));
                firstEmitted.SetResult();
            }
            emitted.Add(batch);
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task TrailingQqSourcesShareTheFinalBatchAndKeepTheirOwnGroups()
    {
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(["group-a", "group-b", "group-c"], Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var archived = Message("last", "最后一个归档群的原文", group: "group-b");
        var earlierAttachment = WithGroup(Media('a', Message("orphan-a", "未保留原消息"), 1), "group-a");
        var laterAttachment = WithGroup(Media('b', Message("orphan-c", "未保留原消息", group: "group-c"), 1), "group-c");
        var planner = new FullReadPlanner(manager, new FullStore([archived]));

        var plan = await planner.BuildStreamingAsync(active.Generation, "总结", (_, token) => Read([], token),
            (_, _, _) => ValueTask.CompletedTask,
            prepareIndependentAttachments: token => Read([earlierAttachment, laterAttachment], token));
        var withoutTail = await planner.BuildStreamingAsync(active.Generation, "总结", (_, token) => Read([], token),
            (_, _, _) => ValueTask.CompletedTask, prepareIndependentAttachments: token => Read([], token));

        Assert.Equal(new[] { "group-b", "group-a", "group-c" },
            Assert.Single(plan.Batches).Evidence.Select(item => item.Metadata?.GroupId));
        Assert.DoesNotContain(plan.Batches.SelectMany(batch => batch.Evidence), item => item.IsReadOnlyOverlapContext);
        Assert.Equal(FullReadCutReason.EndOfMaterials, Assert.Single(withoutTail.Batches).CutReason);

        static AiEvidence WithGroup(AiEvidence item, string groupId) => item with { Metadata = item.Metadata! with { GroupId = groupId } };

        static async IAsyncEnumerable<AiEvidence> Read(IReadOnlyList<AiEvidence> items,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            foreach (var item in items)
            {
                await Task.Yield();
                token.ThrowIfCancellationRequested();
                yield return item;
            }
        }
    }

    private static AiEvidence Media(char id, CanonicalMessage source, int position) =>
        new($"attachment_{new string(id, 64)}_1", "合成附件内容", "合成附件",
            new("合成群", "附件", source.ServerTimestampUtc, [new("合成附件", null, "image", position)]))
        {
            FullReadAnchorMessageId = source.MessageId
        };

    private sealed class ImageBudget(IEnumerable<string> ids) : ILocalAiVisualBudget
    {
        private readonly HashSet<string> _ids = new(ids, StringComparer.Ordinal);
        public long MaximumRequestImageBytes => 5L * 1024 * 1024;

        public bool TryGetVisualWeight(string evidenceId, out long encodedBytes, out long inputTokenUpperBound, string? modelId = null)
        {
            var found = _ids.Contains(evidenceId);
            encodedBytes = found ? 4L * 1024 * 1024 : 0;
            inputTokenUpperBound = found ? 1500 : 0;
            return found;
        }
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
