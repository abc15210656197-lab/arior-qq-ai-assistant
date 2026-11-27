using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Regression tests covering the 9 multi-agent alignment fixes (synthetic data only).</summary>
public sealed class AcademicAlignmentFixesTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 11, 21, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Item1_Community_repost_with_confirmed_schedule_change_cannot_overwrite_official_item()
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        store.Enable(["g-official"], BaseTime.AddHours(-2));
        store.SetCommunityScope(["g-community"], BaseTime.AddHours(-2));

        var officialSource = new AcademicSource("m-off-1", "g-official", "官方通知群", BaseTime.AddMinutes(-30));
        store.Enqueue(officialSource);
        var job = Assert.Single(store.GetDueJobs(BaseTime, 4));
        var officialCandidate = new AcademicCandidate("低碳建筑分享", AcademicItemKind.Event, "低碳建筑分享于11月24日18:30开始。",
            Date: new DateOnly(2026, 11, 24), Time: new TimeOnly(18, 30),
            ScheduleEvidence: new AcademicScheduleEvidence(officialSource, "低碳建筑分享于11月24日18:30开始。"));
        store.Apply(job, [officialCandidate], BaseTime);
        var official = Assert.Single(store.Snapshot().Items);

        var communitySource = new AcademicSource("m-comm-1", "g-community", "校友闲聊群", BaseTime.AddMinutes(-5), IsCommunity: true);
        var communityQuote = "听说低碳建筑分享改成11月25日19:00开始了。";
        var communityNotice = new AcademicNotice(communitySource, communityQuote);
        var conflictingRepost = new AcademicCandidate("低碳建筑分享", AcademicItemKind.Event, communityQuote,
            Date: new DateOnly(2026, 11, 25), Time: new TimeOnly(19, 0),
            ScheduleEvidence: new AcademicScheduleEvidence(communitySource, communityQuote))
        {
            SameSavedItemId = official.Id,
            ConfirmedScheduleChange = true
        };

        var scope = store.Snapshot();
        Assert.True(store.TryApplyCommunityBatch(scope.CommunityAuthorizationVersion,
            scope.CommunityThroughUtc!.Value, BaseTime, [(communitySource, [conflictingRepost])], [communityNotice]));

        var after = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal(official.Id, after.Id);
        // Official timing must remain untouched; conflicting community claim stays a pending proposal.
        Assert.Equal(new DateOnly(2026, 11, 24), after.Value.Date);
        Assert.Equal(new TimeOnly(18, 30), after.Value.Time);
        Assert.Equal("g-official", after.Value.ScheduleEvidence?.Source.GroupId);
        var proposal = Assert.Single(after.PendingScheduleProposals);
        Assert.Equal(new DateOnly(2026, 11, 25), proposal.Date);
        Assert.Equal(new TimeOnly(19, 0), proposal.Time);
        Assert.Equal("g-community", proposal.Evidence.Source.GroupId);
    }

    [Fact]
    public async Task Item3_Rule_group_verification_switches_default_by_mode_round_trip_and_allow_unverified_community_extraction()
    {
        var defaults = AcademicReadingRule.Defaults();
        Assert.True(defaults[0].VerifiesExtractionWithProgram);
        Assert.True(defaults[0].VerifiesExtractionWithAi);
        Assert.False(defaults[1].VerifiesExtractionWithProgram);
        Assert.False(defaults[1].VerifiesExtractionWithAi);

        var officialOff = defaults[0] with
        {
            Reading = AcademicReadingOptions.OfficialDefaults with { VerifyWithProgram = false, VerifyWithAi = false }
        };
        var communityOn = defaults[1] with
        {
            Reading = AcademicReadingOptions.CommunityDefaults with { VerifyWithProgram = true, VerifyWithAi = true }
        };
        Assert.False(AcademicReadingRule.Same(defaults[0], officialOff));
        Assert.True(AcademicReadingRule.Same(defaults[0], defaults[0] with
        {
            Reading = AcademicReadingOptions.OfficialDefaults with { VerifyWithProgram = true, VerifyWithAi = true }
        }));

        using var fixture = new TestArchive();
        var store = fixture.Open();
        var normalized = AcademicWorkflowStore.NormalizeReadingRules([officialOff, communityOn]);
        store.SaveReadingRules(normalized, new HashSet<string> { "academic" }, new HashSet<string>(), BaseTime);
        var reopened = fixture.Reopen().ReadReadingRules();
        Assert.False(reopened[0].VerifiesExtractionWithProgram);
        Assert.False(reopened[0].VerifiesExtractionWithAi);
        Assert.True(reopened[1].VerifiesExtractionWithProgram);
        Assert.True(reopened[1].VerifiesExtractionWithAi);

        // Resetting back to mode defaults collapses Reading back to null.
        var reset = AcademicWorkflowStore.NormalizeReadingRules([
            defaults[0] with { Reading = AcademicReadingOptions.OfficialDefaults with { VerifyWithProgram = true, VerifyWithAi = true } },
            defaults[1] with { Reading = AcademicReadingOptions.CommunityDefaults with { VerifyWithProgram = false, VerifyWithAi = false } }
        ]);
        Assert.Null(reset[0].Reading);
        Assert.Null(reset[1].Reading);

        // With verifyWithProgram: false and verifyWithAi: false, paraphrased community output is accepted without
        // throwing or triggering a second AI review call.
        var commSource = new AcademicSource("c-unverified-1", "g-comm", "社团群", BaseTime, IsCommunity: true);
        var commNotice = new AcademicNotice(commSource, "这周五晚上七点半咱们一起去大活排练哈");
        var paraphrasedReply = """
            [{
              "source": "m1",
              "disposition": "actionable",
              "decision_reason": "周五晚排练安排",
              "items": [{
                "title": "大活排练",
                "kind": "event",
                "evidence": "周五晚上七点半在大活排练",
                "change": "create",
                "date": "2026-11-27",
                "time": "19:30",
                "location": "大活"
              }]
            }]
            """;
        var client = new ScriptedClient(paraphrasedReply);
        var extractor = new AcademicNoticeExtractor(client, null, reviewSchedules: true);
        var extracted = await extractor.ExtractCommunityChronologicalAsync([commNotice], [],
            CancellationToken.None, null, null, LocalAiDefaults.PreferredModelId, LocalAiDefaults.ReasoningEffort,
            (_, _) => { }, verifyWithProgram: false, verifyWithAi: false);

        Assert.Single(client.Requests);
        var candidate = Assert.Single(extracted["c-unverified-1"]);
        Assert.Equal("大活排练", candidate.Title);
        Assert.Equal(new DateOnly(2026, 11, 27), candidate.Date);
        Assert.Equal(new TimeOnly(19, 30), candidate.Time);
        Assert.Equal("大活", candidate.Location);

        // Store accepts the unverified candidate cleanly.
        store = fixture.Reopen();
        store.Enable(["g-official"], BaseTime.AddHours(-1));
        store.SetCommunityScope(["g-comm"], BaseTime.AddHours(-1));
        var snap = store.Snapshot();
        Assert.True(store.TryApplyCommunityBatch(snap.CommunityAuthorizationVersion,
            snap.CommunityThroughUtc!.Value, BaseTime.AddMinutes(1), [(commSource, [candidate])], [commNotice]));
        Assert.Single(fixture.Reopen().Snapshot().Items);
    }

    [Fact]
    public async Task Item5a_Context_expansion_reports_zero_lookup_rounds_when_no_lookup_occurs()
    {
        var source = new AcademicSource("m-no-lookup", "g-1", "通知群", BaseTime);
        var notice = new AcademicNotice(source, "请于11月25日前提交实验报告。");
        var reply = """[{"source":"m1","items":[{"title":"实验报告","kind":"task","evidence":"请于11月25日前提交实验报告。","change":"create","date_role":"deadline","date":"2026-11-25","date_quote":"11月25日"}]}]""";
        var extractor = new AcademicNoticeExtractor(new ScriptedClient(reply));

        var noLookup = await AcademicContextExpansion.RunAsync([notice],
            part => extractor.ExtractAsync(part),
            (n, _, _) => Task.FromResult<AcademicNotice?>(n),
            CancellationToken.None);

        Assert.Equal(0, AcademicExtractionResult.TotalLookupRounds(noLookup));

        var lookupRequest = """[{"source":"m1","items":[{"title":"实验报告","kind":"task","evidence":"请提交实验报告。","change":"create"}],"lookup":{"complete":false,"missing":["date"],"direction":"search","terms":["实验报告"]}}]""";
        var afterLookup = """[{"source":"m1","items":[{"title":"实验报告","kind":"task","evidence":"请提交实验报告。","change":"create","date_role":"deadline","date":"2026-11-25","date_quote":"11月25日","schedule_source":"m2","schedule_evidence":"实验报告11月25日截止。"}]}]""";
        var lookupExtractor = new AcademicNoticeExtractor(new ScriptedClient(lookupRequest, afterLookup));
        var historyNotice = new AcademicNotice(source with { MessageId = "m-hist", SentAtUtc = BaseTime.AddHours(-2) }, "实验报告11月25日截止。");

        var oneLookup = await AcademicContextExpansion.RunAsync([new AcademicNotice(source, "请提交实验报告。")],
            part => lookupExtractor.ExtractAsync(part),
            (n, _, _) => Task.FromResult<AcademicNotice?>(n with { Context = [historyNotice] }),
            CancellationToken.None);

        Assert.Equal(1, AcademicExtractionResult.TotalLookupRounds(oneLookup));
    }

    [Fact]
    public void Item5b_Community_retry_batch_reapplies_historical_messages_without_rewinding_community_cursor()
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        store.Enable(["g-official"], BaseTime);
        store.SetCommunityScope(["g-c1", "g-c2"], BaseTime);
        var initialSnap = store.Snapshot();

        // Advance community cursor forward to BaseTime + 2h across both groups.
        var advancedThrough = BaseTime.AddHours(2);
        Assert.True(store.TryApplyCommunityBatch(initialSnap.CommunityAuthorizationVersion,
            initialSnap.CommunityThroughUtc!.Value, advancedThrough, []));
        store = fixture.Reopen();
        Assert.Equal(advancedThrough, store.Snapshot().CommunityThroughUtc);

        // Retry an older message from BaseTime + 10m (earlier than CommunityThroughUtc, inside EnabledAtUtc - 7d).
        var oldSource = new AcademicSource("m-old-comm", "g-c1", "社团群1", BaseTime.AddMinutes(10), IsCommunity: true);
        var oldNotice = new AcademicNotice(oldSource, "社团排练于11月24日19:00举行。");
        var candidate = new AcademicCandidate("社团排练", AcademicItemKind.Event, oldNotice.Text,
            Date: new DateOnly(2026, 11, 24), Time: new TimeOnly(19, 0),
            ScheduleEvidence: new AcademicScheduleEvidence(oldSource, oldNotice.Text));

        var applied = store.TryApplyCommunityRetryBatch(initialSnap.CommunityAuthorizationVersion,
            "g-c1", advancedThrough, [(oldSource, [candidate])], [oldNotice]);

        Assert.True(applied);
        store = fixture.Reopen();
        var after = store.Snapshot();
        Assert.Equal(advancedThrough, after.CommunityThroughUtc);
        var saved = Assert.Single(after.Items);
        Assert.Equal("社团排练", saved.Value.Title);

        // Authorization fence still rejects messages older than EnabledAtUtc - 7 days.
        var tooOldSource = oldSource with { MessageId = "m-too-old", SentAtUtc = BaseTime.AddDays(-8) };
        Assert.Throws<ArgumentException>(() => store.TryApplyCommunityRetryBatch(
            initialSnap.CommunityAuthorizationVersion, "g-c1", advancedThrough, [(tooOldSource, [candidate])]));
    }

    [Fact]
    public async Task Item6_Community_prompts_omit_open_fragment_contract_and_official_fragments_tolerate_ocr_noise()
    {
        Assert.Contains("open_fragments", AcademicExtractionPrompt.OfficialQuestion, StringComparison.Ordinal);
        Assert.Contains("fragment:{", AcademicExtractionPrompt.OfficialQuestion, StringComparison.Ordinal);
        Assert.DoesNotContain("open_fragments", AcademicExtractionPrompt.CommunityQuestion, StringComparison.Ordinal);
        Assert.DoesNotContain("fragment:{", AcademicExtractionPrompt.CommunityQuestion, StringComparison.Ordinal);
        Assert.DoesNotContain("open_fragments", AcademicExtractionPrompt.CommunityChronologicalQuestion, StringComparison.Ordinal);
        Assert.DoesNotContain("fragment:{", AcademicExtractionPrompt.CommunityChronologicalQuestion, StringComparison.Ordinal);

        var source = new AcademicSource("m-ocr-frag", "g-official", "官方课程群", BaseTime);
        var ocrNotice = new AcademicNotice(source, "这 个 下 周 五 之 前 交 哈") { IsImageText = true };
        var reply = """[{"source":"m1","disposition":"background","decision_reason":"没说交什么","items":[],"fragment":{"quote":"下周五之前交","missing":"交什么"}}]""";
        var extracted = await new AcademicNoticeExtractor(new ScriptedClient(reply)).ExtractAsync([ocrNotice]);

        Assert.True(AcademicExtractionResult.LeftFragments(extracted).TryGetValue("m-ocr-frag", out var fragment));
        Assert.Equal("交什么", fragment.Missing);
    }

    [Theory]
    [InlineData("帮我记一个待办：周五 18:00 前交高数作业", false, false, true)]
    [InlineData("记一下，明天下午2点在仙二201开班会", false, false, true)]
    [InlineData("添加到日程：下周三 14:00 物理实验", false, false, true)]
    [InlineData("把这个记到待办里", false, false, true)]
    [InlineData("我明天中午要去健身房，12点，放在日历里", false, false, true)]
    [InlineData("把微信群里的通知记到待办：周五交作业", false, false, true)]
    [InlineData("把截止时间改成下周一 22:00", true, false, true)]
    [InlineData("把地点改成仙一 101", true, false, true)]
    [InlineData("@基础学术英语听说：预习Session 2.3并完成听力练习 帮我把这个改成session2.2并挂载到周日下午一点", true, false, true)]
    [InlineData("@基础学术英语听说：预习Session 2.3并完成听力练习 挂到周日下午一点", true, false, true)]
    [InlineData("@基础学术英语听说：预习Session 2.3并完成听力练习 直接挂起", true, false, true)]
    [InlineData("把刚才那个待办改期到下周三", false, false, true)]
    [InlineData("线性代数作业什么时候交？", false, false, false)]
    [InlineData("总结内容", false, false, false)]
    [InlineData("把群里今天的作业通知整理成待办", false, false, false)]
    [InlineData("把聊天记录里的日程记下来", false, false, false)]
    [InlineData("怎么添加待办？", false, false, false)]
    [InlineData("为什么改成 14:00 了？", true, false, false)]
    [InlineData("地点改了吗？", true, false, false)]
    [InlineData("老师有没有把时间改成周五？", true, false, false)]
    [InlineData("帮我把这段话改写得更正式一点", false, false, false)]
    [InlineData("这个作业有什么要求？", true, false, false)]
    public void Item8_Explicit_academic_import_intent_matches_imperative_commands_and_rejects_questions_and_archive_reads(
        string question, bool hasMentions, bool hasAttachments, bool expected)
    {
        Assert.Equal(expected, ChatQuestionRouting.IsExplicitAcademicImportIntent(question, hasMentions, hasAttachments));
    }

    [Fact]
    public void Item8_Router_parses_academic_import_route_strictly()
    {
        var parsed = ChatQuestionRouting.Parse(new("""{"route":"academic_import"}""", AiCompletionStatus.Completed, "stop"));
        Assert.Equal(ChatQuestionRoute.AcademicImport, parsed.Route);

        var extraField = ChatQuestionRouting.Parse(new("""{"route":"academic_import","extra":"1"}""", AiCompletionStatus.Completed, "stop"));
        Assert.Equal(ChatQuestionRoute.Full, extraField.Route);
    }

    [Fact]
    public async Task Item9_Unified_academic_chat_context_round_trips_and_flows_to_follow_ups_without_leaking_qq_turns()
    {
        var scope = ChatHistoryScope.Capture("10001", new QueryScope(["g-1"], BaseTime, BaseTime.AddDays(1)));
        var academicTurn = new ChatHistoryTurn(Guid.NewGuid().ToString("N"),
            "[整理为学业事项] 周五前交高数作业", "已生成 1 张待办预览卡片。", "", "对话随手录入", "gpt-6.1-terra",
            [], null, BaseTime, BaseTime.AddSeconds(2), TimeSpan.FromSeconds(2).Ticks,
            new AiTokenUsage(100, 30, 130), 1, 1, ChatHistoryTurnStatus.Completed)
        {
            IsAcademicChatContext = true,
            ContextScope = scope
        };

        // Codec round-trip and invariant checks.
        var roundTripped = ChatHistoryCodec.Decode(ChatHistoryCodec.Encode(academicTurn, "10001"), "10001");
        Assert.True(roundTripped.IsAcademicChatContext);
        Assert.True(roundTripped.ContextScope!.ToQueryScope().HasSameCoverage(scope.ToQueryScope()));
        Assert.Throws<InvalidDataException>(() => ChatHistoryCodec.Encode(
            academicTurn with { ContextScope = scope with { AccountId = "20002" } }, "10001"));
        Assert.Throws<InvalidDataException>(() => ChatHistoryCodec.Encode(
            academicTurn with { IsAcademicChatContext = false }, "10001"));
        var publicTurn = academicTurn with { IsAcademicChatContext = false, PublicWebSources = [] };
        var restoredWeb = ChatHistoryCodec.Decode(ChatHistoryCodec.Encode(publicTurn, "10001"), "10001");
        Assert.True(restoredWeb.ContextScope!.ToQueryScope().HasSameCoverage(scope.ToQueryScope()));
        Assert.Throws<InvalidDataException>(() => ChatHistoryCodec.Encode(academicTurn with { Scope = scope }, "10001"));
        Assert.Throws<InvalidDataException>(() => ChatHistoryCodec.Encode(academicTurn with { Sources = [new("m1", "qq")] }, "10001"));

        var inScopeQq = new ChatHistoryTurn(Guid.NewGuid().ToString("N"),
            "群里说了什么", "群里通知周五交作业。", "", "", "gpt-6.1-terra",
            [], scope, BaseTime.AddMinutes(1), BaseTime.AddMinutes(1).AddSeconds(2), TimeSpan.FromSeconds(2).Ticks,
            new AiTokenUsage(100, 30, 130), 1, 1, ChatHistoryTurnStatus.Completed);
        var outOfScopeQq = inScopeQq with
        {
            TurnId = Guid.NewGuid().ToString("N"),
            Question = "别的群说了什么",
            Scope = ChatHistoryScope.Capture("10001", new QueryScope(["g-other"], BaseTime, BaseTime.AddDays(1)))
        };
        var plainUnscoped = academicTurn with
        {
            TurnId = Guid.NewGuid().ToString("N"),
            Question = "本地材料记录",
            IsAcademicChatContext = false,
            ContextScope = null
        };
        var interruptedAcademic = academicTurn with
        {
            TurnId = Guid.NewGuid().ToString("N"),
            Question = "未完成的录入",
            Status = ChatHistoryTurnStatus.Interrupted
        };

        var legacy = academicTurn with { TurnId = Guid.NewGuid().ToString("N"), ContextScope = null };
        var legacyJson = ChatHistoryCodec.Encode(legacy, "10001");
        Assert.DoesNotContain("contextScope", legacyJson, StringComparison.Ordinal);
        var localOnly = ChatHistoryCodec.Decode(legacyJson, "10001");
        Assert.True(localOnly.IsAcademicChatContext);
        var store = new InMemoryHistoryStore([roundTripped, inScopeQq, outOfScopeQq, plainUnscoped, interruptedAcademic, localOnly]);
        var currentScope = new QueryScope(["g-1"], BaseTime, BaseTime.AddDays(2));
        var eligible = await HarnessConversationHistory.ReadEligibleAsync(store, "session-1", currentScope);

        Assert.Equal(
            [academicTurn.Question, inScopeQq.Question],
            eligible.Select(t => t.Question).ToArray());
    }

    private sealed class ScriptedClient(params string[] replies) : ILocalAiClient
    {
        public List<AiRequest> Requests { get; } = [];
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new("gpt-6.1-terra")]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new AiCompletion(replies[Requests.Count - 1], AiCompletionStatus.Completed, "stop"));
        }
    }

    private sealed class InMemoryHistoryStore(IReadOnlyList<ChatHistoryTurn> turns) : IChatHistoryStore
    {
        public string AccountId => "10001";
        public IReadOnlyList<ChatHistorySession> ListSessions(int offset = 0, int count = 50) => [];
        public ChatHistoryPage ReadTurns(string sessionId, long? beforeSequence = null, int count = 50) =>
            new(turns, null);
        public void SaveTurn(ChatHistorySession session, ChatHistoryTurn turn) => throw new NotSupportedException();
    }

    private sealed class TestArchive : IDisposable
    {
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"arior-align-{Guid.NewGuid():N}.db");
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private EncryptedMessageArchive? _archive;

        internal AcademicWorkflowStore Open()
        {
            _archive ??= EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount("10001");
            return new AcademicWorkflowStore(_archive, "10001");
        }

        internal AcademicWorkflowStore Reopen()
        {
            _archive?.Dispose();
            _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount("10001");
            return new AcademicWorkflowStore(_archive, "10001");
        }

        public void Dispose()
        {
            _archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
                if (File.Exists(_path + suffix)) File.Delete(_path + suffix);
        }
    }
}
