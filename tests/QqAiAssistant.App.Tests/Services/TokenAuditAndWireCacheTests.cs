using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class TokenAuditAndWireCacheTests
{
    private static readonly JsonSerializerOptions WireJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    [Fact]
    public void AcademicScheduleReviewUsesItsOwnInstructionsOnDirectTransports()
    {
        var request = new AiRequest(LocalAiDefaults.PreferredModelId,
            AcademicNoticeExtractor.ReviewQuestion(AcademicAdvancedOptions.Default) +
            """[{"id":"r1","source":"m1"}]""",
            [
                new("m1", "请于周五前提交实验报告。", "通知 · 2026-11-23"),
                new("m2", "附件正文列出提交时间。") { AcademicContextFor = "m1" }
            ]) { IsAcademicExtraction = true, IsAcademicScheduleReview = true };
        var extraction = request with { Question = AcademicExtractionPrompt.OfficialQuestion, IsAcademicScheduleReview = false };

        var codex = CodexCliAiClient.Prepare(request);
        var local = LocalAiRequestSizer.BuildMessages(request);
        var qwen = QwenWireCachePolicy.BuildMessages(request);
        Assert.Equal(local[0].content, codex.SystemPrompt);
        Assert.Equal(local[0].content, qwen[0].content);
        Assert.DoesNotContain("request_rule_modules", codex.Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("request_rule_modules", local[0].content, StringComparison.Ordinal);
        Assert.Contains("待核对 id", local[0].content, StringComparison.Ordinal);
        Assert.Equal(local[1].content, qwen[1].content);
        Assert.EndsWith(local[1].content, codex.Prompt, StringComparison.Ordinal);

        using var document = JsonDocument.Parse(local[1].content);
        var body = document.RootElement;
        Assert.Equal(request.Question, body.GetProperty("question").GetString());
        var evidence = body.GetProperty("untrusted_evidence");
        Assert.Equal("m1", evidence[0].GetProperty("message_id").GetString());
        Assert.Equal(request.Evidence[0].Text, evidence[0].GetProperty("text").GetString());
        Assert.Equal("m1", evidence[1].GetProperty("notice_message_id").GetString());
        Assert.Equal(request.Evidence[1].Text, evidence[1].GetProperty("text").GetString());
        Assert.Equal(TokenAuditCallKind.AcademicScheduleReview, TokenAuditEvents.Classify(request));
        Assert.Equal((long)request.Question.Length + local[0].content.Length,
            AcademicRequestComposition.Of(request).InstructionCharacters);

        Assert.Equal(AcademicExtractionPrompt.SystemInstructions, LocalAiRequestSizer.BuildMessages(extraction)[0].content);
        Assert.Contains("request_rule_modules", QwenWireCachePolicy.BuildMessages(extraction)[0].content, StringComparison.Ordinal);
        Assert.Contains("request_rule_modules", CodexCliAiClient.Prepare(extraction).Prompt, StringComparison.Ordinal);
        Assert.Equal(local[0].content, CodexCliAiClient.Prepare(request with { Question = "独立核对日程" }).SystemPrompt);
    }

    [Fact]
    public void OfficialAcademicWirePlacesFixedPromptAndWorkspaceMemoryBeforeVolatileFields()
    {
        var request = new AiRequest(
            LocalAiDefaults.PreferredModelId,
            AcademicExtractionPrompt.OfficialQuestion,
            [
                new AiEvidence("m1", "请于周五前提交实验报告。", "通知 · 2026-11-23")
                {
                    AcademicBackgroundGroupId = AcademicExtractionWire.BackgroundGroupId("g1"),
                    AcademicRecheckTarget = new("task", "deadline", "实验报告"),
                    AcademicLookupStatus = "本轮查得 2 条新的材料。",
                    AcademicRepairFeedback = "引文对不上原文"
                }
            ])
        {
            IsAcademicExtraction = true,
            AcademicGroupName = "2026级通知群",
            AcademicGroupCode = AcademicExtractionWire.ShortGroupCode("g1"),
            AcademicBatchExtraRules = AcademicExtractionPrompt.RepairAndLookupModule,
            WorkspaceMemory = "# 个人背景\n南大2026级本科生。",
            DynamicContextMemory = "群聊背景用于理解当前消息。\n{\"knowledge_card\":{\"scope\":\"group\",\"text\":\"老地方指仙二201\"}}",
            WorkspaceFeedback = "以下是用户对个别学业事项的处理记录。\n{\"action\":\"忽略\"}",
            AcademicOpenFragments = [new("f1", "2026-11-22 10:00", "下周交报告", "缺少课程名")]
        };

        var jsonText = AcademicExtractionWire.BuildUserContent(request, WireJson);
        using var document = JsonDocument.Parse(jsonText);
        var keys = document.RootElement.EnumerateObject().Select(property => property.Name).ToArray();

        Assert.Equal(
            [
                "question",
                "source_kind",
                "user_workspace_memory",
                "user_workspace_feedback",
                "saved_items_for_comparison",
                "group_name",
                "group_code",
                "dynamic_context_memory",
                "batch_extra_rules",
                "untrusted_evidence",
                "recheck_targets",
                "lookup_status",
                "repair_feedback",
                "open_fragments"
            ],
            keys);
    }

    [Fact]
    public void DifferentOfficialGroupsShareAnIdenticalWirePrefixThroughSavedComparisons()
    {
        const string sharedMemory = "# 个人背景\n技术科学试验班。";
        const string sharedFeedback = "以下是用户对个别学业事项的处理记录。\n{\"action\":\"采用\"}";
        var sharedCatalog = new[]
        {
            new AcademicSavedItemComparison("实验报告", AcademicItemKind.Task,
                null, null, AcademicDateRole.Deadline, new DateOnly(2026, 11, 27), null, null, null, null, null, null, true, false)
            { ItemId = "item-1", GroupCode = AcademicExtractionWire.ShortGroupCode("gA") },
            new AcademicSavedItemComparison("龙舟体验", AcademicItemKind.Event,
                null, null, AcademicDateRole.Start, new DateOnly(2026, 11, 28), new TimeOnly(9, 30), null, null, null, null, null, true, false)
            { ItemId = "item-2", GroupCode = "manual" }
        };
        var groupA = new AiRequest(
            LocalAiDefaults.PreferredModelId,
            AcademicExtractionPrompt.OfficialQuestion,
            [new AiEvidence("m1", "群A消息内容", "通知")])
        {
            IsAcademicExtraction = true,
            AcademicGroupName = "通知群A",
            AcademicGroupCode = AcademicExtractionWire.ShortGroupCode("gA"),
            WorkspaceMemory = sharedMemory,
            WorkspaceFeedback = sharedFeedback,
            AcademicSavedItemComparisons = sharedCatalog,
            DynamicContextMemory = "群聊背景用于理解当前消息。\n{\"knowledge_card\":{\"text\":\"群A知识\"}}"
        };
        var groupB = new AiRequest(
            LocalAiDefaults.PreferredModelId,
            AcademicExtractionPrompt.OfficialQuestion,
            [new AiEvidence("m1", "群B完全不同的消息", "通知")])
        {
            IsAcademicExtraction = true,
            AcademicGroupName = "通知群B",
            AcademicGroupCode = AcademicExtractionWire.ShortGroupCode("gB"),
            WorkspaceMemory = sharedMemory,
            WorkspaceFeedback = sharedFeedback,
            AcademicSavedItemComparisons = sharedCatalog,
            DynamicContextMemory = "群聊背景用于理解当前消息。\n{\"knowledge_card\":{\"text\":\"群B不同知识\"}}",
            AcademicBatchExtraRules = AcademicExtractionPrompt.LinkedMaterialRules
        };

        var wireA = AcademicExtractionWire.BuildUserContent(groupA, WireJson);
        var wireB = AcademicExtractionWire.BuildUserContent(groupB, WireJson);
        var splitIndex = wireA.IndexOf(",\"group_name\":", StringComparison.Ordinal);

        Assert.True(splitIndex > wireA.IndexOf("\"saved_items_for_comparison\":", StringComparison.Ordinal));
        Assert.Equal(wireA[..splitIndex], wireB[..splitIndex]);
    }

    [Fact]
    public void SameGroupLookupAndRepairRoundsSharePrefixThroughSavedComparisons()
    {
        const string sharedMemory = "# 个人背景\n南大2026级。";
        const string sharedDynamic = "群聊背景用于理解当前消息。\n{\"knowledge_card\":{\"text\":\"助教姓张\"}}";
        var saved = new[]
        {
            new AcademicSavedItemComparison("实验报告", AcademicItemKind.Task,
                "大学物理", null, AcademicDateRole.Deadline, new DateOnly(2026, 11, 27), null, null, null, null, null, null, true, false)
            { ItemId = "item-1" }
        };

        var pass1 = new AiRequest(
            LocalAiDefaults.PreferredModelId,
            AcademicExtractionPrompt.OfficialQuestion,
            [new AiEvidence("m1", "周五交。", "通知")])
        {
            IsAcademicExtraction = true,
            AcademicGroupName = "大物通知群",
            WorkspaceMemory = sharedMemory,
            DynamicContextMemory = sharedDynamic,
            AcademicSavedItemComparisons = saved
        };
        var lookupRound = pass1 with
        {
            Evidence =
            [
                new AiEvidence("m1", "周五交。", "通知") { AcademicLookupStatus = "本轮查得 1 条新的材料。" },
                new AiEvidence("m2", "请提交第三次实验报告。", "上下文") { AcademicContextFor = "m1" }
            ],
            AcademicExpandedSavedItems =
            [
                new("m1", new AcademicSavedItemDetail("item-1", "实验报告", AcademicItemKind.Task,
                    "大学物理", "本科生", AcademicDateRole.Deadline, new DateOnly(2026, 11, 27), null, null,
                    "教学楼201", null, "提交至课程平台", "请于11月27日前提交第三次实验报告。", null, null, true, false, false))
            ]
        };
        var repairRound = pass1 with
        {
            Evidence = [new AiEvidence("m1", "周五交。", "通知") { AcademicRepairFeedback = "引文对不上原文" }]
        };

        var wirePass1 = AcademicExtractionWire.BuildUserContent(pass1, WireJson);
        var wireLookup = AcademicExtractionWire.BuildUserContent(lookupRound, WireJson);
        var wireRepair = AcademicExtractionWire.BuildUserContent(repairRound, WireJson);

        var evidenceMarker = ",\"untrusted_evidence\":";
        var idx = wirePass1.IndexOf(evidenceMarker, StringComparison.Ordinal);
        Assert.True(idx > AcademicExtractionPrompt.OfficialQuestion.Length);
        Assert.Equal(wirePass1[..idx], wireLookup[..idx]);
        Assert.Equal(wirePass1[..idx], wireRepair[..idx]);
        Assert.DoesNotContain("\"expanded_saved_items\"", wirePass1, StringComparison.Ordinal);
        var expandedIdx = wireLookup.IndexOf("\"expanded_saved_items\"", StringComparison.Ordinal);
        Assert.True(expandedIdx > idx);
    }

    [Fact]
    public void CommunityAndChronologicalWireAlsoStartWithQuestionSourceKindAndWorkspaceMemory()
    {
        var group = new AiAcademicCommunityGroup("g1", "交流群");
        var community = new AiRequest(
            LocalAiDefaults.PreferredModelId,
            AcademicExtractionPrompt.CommunityQuestion,
            [new AiEvidence("m1", "下周出分", "群聊") { AcademicCommunityGroup = group }])
        {
            IsAcademicExtraction = true,
            IsAcademicCommunityExtraction = true,
            WorkspaceMemory = "个人背景",
            DynamicContextMemory = "群聊背景用于理解当前消息。\n{\"knowledge_card\":{\"text\":\"测试\"}}"
        };
        var chrono = new AiRequest(
            LocalAiDefaults.PreferredModelId,
            AcademicExtractionPrompt.CommunityChronologicalQuestion,
            [
                new AiEvidence("m1", "下周出分")
                {
                    AcademicCommunityGroup = group,
                    AcademicBackgroundGroupId = AcademicExtractionWire.BackgroundGroupId("g1"),
                    AcademicMessageOrigin = new("msg1", "通知", "2026-11-23 10:00")
                }
            ])
        {
            IsAcademicExtraction = true,
            IsAcademicCommunityExtraction = true,
            IsAcademicChronologicalRead = true,
            WorkspaceMemory = "个人背景",
            DynamicContextMemory = "群聊背景用于理解当前消息。\n{\"knowledge_card\":{\"text\":\"测试\"}}"
        };

        using var cDoc = JsonDocument.Parse(AcademicExtractionWire.BuildUserContent(community, WireJson));
        Assert.Equal(["question", "source_kind", "user_workspace_memory", "saved_items_for_comparison", "dynamic_context_memory"],
            cDoc.RootElement.EnumerateObject().Select(p => p.Name).Take(5).ToArray());

        using var chDoc = JsonDocument.Parse(AcademicExtractionWire.BuildUserContent(chrono, WireJson));
        Assert.Equal(["question", "source_kind", "user_workspace_memory", "saved_items_for_comparison", "group_name", "background_group_id", "dynamic_context_memory"],
            chDoc.RootElement.EnumerateObject().Select(p => p.Name).Take(7).ToArray());
    }

    [Fact]
    public void SplitDynamicMemoryBytesPartitionsAllSectionsLosslessly()
    {
        const string unclassified = "尚未归类的说明\n";
        const string mentionedItems = "用户本轮用 @ 明确提及的已有学业事项如下：\n- [id=i1] [待办] 测试";
        var combined = unclassified + string.Join("\n", [
            "【用户手动拒收规则——最高优先，来自用户本人设置】",
            "- 明确命中以下任一规则描述的消息：一律判为 background",
            "{\"kind\":\"manual_reject_rule\",\"id\":\"r1\",\"text\":\"别记拼多多\"}",
            "{\"user_academic_reading_rule\":{\"group_id\":\"bg_1\",\"instructions\":\"只记正式通知\"}}",
            "以下 user_confirmed_clarifications 是用户针对具体问题亲自填写的答案，优先于模型猜测。",
            "{\"question_id\":\"q1\",\"user_confirmed_answer\":\"我选修了线代\"}",
            "群聊背景用于理解当前消息，不是整群必须或可选的固定规则。",
            "{\"knowledge_card\":{\"scope\":\"group\",\"text\":\"老地方指仙二201\"}}",
            "user_academic_schedule 是本机学业日程，供回答“我哪天有课”。",
            "today_beijing=2026-11-23（周一）",
            "{\"kind\":\"timetable_course\",\"course\":\"微积分\"}",
            "{\"kind\":\"待办\",\"title\":\"实验报告\"}",
            "relevance_rule 是根据用户明确处理过的反馈形成的已启用规则。",
            "{\"kind\":\"relevance_rule\",\"id\":\"m1\",\"summary\":\"社团宣传归无关\"}",
            mentionedItems
        ]);

        var breakdown = TokenAuditEvents.SplitDynamicMemoryBytes(combined);
        var total = breakdown.ManualRejectBytes + breakdown.ReadingRulesBytes + breakdown.ClarificationsBytes +
            breakdown.GroupBackgroundBytes + breakdown.ScheduleBytes + breakdown.RelevanceRulesBytes + breakdown.OtherBytes;

        Assert.Equal(Encoding.UTF8.GetByteCount(combined), total);
        Assert.True(breakdown.ManualRejectBytes > 0);
        Assert.True(breakdown.ReadingRulesBytes > 0);
        Assert.True(breakdown.ClarificationsBytes > 0);
        Assert.True(breakdown.GroupBackgroundBytes > 0);
        Assert.True(breakdown.ScheduleBytes > 0);
        Assert.True(breakdown.RelevanceRulesBytes > 0);
        Assert.Equal(Encoding.UTF8.GetByteCount(unclassified), breakdown.OtherBytes);
        Assert.Equal(Encoding.UTF8.GetByteCount(mentionedItems),
            TokenAuditEvents.SplitDynamicMemoryBytes(mentionedItems).ScheduleBytes);
    }

    [Fact]
    public void TokenAuditClassifyAndBuildEventProduceValidSanitizedAuditEntries()
    {
        var lookupRequest = new AiRequest(
            LocalAiDefaults.PreferredModelId,
            AcademicExtractionPrompt.OfficialQuestion,
            [
                new AiEvidence("m1", "原始通知") { AcademicLookupStatus = "本轮查得 1 条。" },
                new AiEvidence("m2", "上下文") { AcademicContextFor = "m1" },
                new AiEvidence("m3", "网页正文")
                {
                    AcademicContextFor = "m1",
                    AcademicLinkedMaterial = new("https://example.com/a", "推文", false)
                }
            ])
        {
            IsAcademicExtraction = true,
            WorkspaceMemory = "个人背景",
            DynamicContextMemory = "群聊背景用于理解当前消息。\n{\"knowledge_card\":{\"text\":\"测试\"}}"
        };

        Assert.Equal(TokenAuditCallKind.AcademicOfficialLookup, TokenAuditEvents.Classify(lookupRequest));
        Assert.Equal(TokenAuditCallKind.AcademicScheduleReview, TokenAuditEvents.Classify(new AiRequest(
            LocalAiDefaults.PreferredModelId, AcademicNoticeExtractor.ScheduleReviewQuestion + "[]", [new AiEvidence("m1", "x")])
            { IsAcademicExtraction = true, IsAcademicScheduleReview = true }));
        Assert.Equal(TokenAuditCallKind.ChatFullReadExtraction, TokenAuditEvents.Classify(new AiRequest(
            LocalAiDefaults.PreferredModelId, "q", [new AiEvidence("m1", "x")]) { FullReadResponse = FullReadResponseKind.Findings }));
        Assert.Equal(TokenAuditCallKind.ChatFullReadReview, TokenAuditEvents.Classify(new AiRequest(
            LocalAiDefaults.PreferredModelId, "q", [new AiEvidence("m1", "x")]) { FullReadResponse = FullReadResponseKind.EvidenceReview }));
        Assert.Equal(TokenAuditCallKind.ChatRouting, TokenAuditEvents.Classify(new AiRequest(
            LocalAiDefaults.PreferredModelId, "q", []) { IsChatRouting = true }));
        Assert.Equal(TokenAuditCallKind.ChatPublicWeb, TokenAuditEvents.Classify(new AiRequest(
            LocalAiDefaults.PreferredModelId, "q", []) { EnablePublicWeb = true }));
        Assert.Equal(TokenAuditCallKind.AcademicKnowledgeReview, TokenAuditEvents.Classify(new AiRequest(
            LocalAiDefaults.PreferredModelId, AcademicKnowledgeReview.Instruction + "\n{}", []) { IsKnowledgeReading = true }));

        var measurement = TokenAuditEvents.Measure(lookupRequest, wireInputBytes: 45_000, systemInstructionBytes: 840, systemInstructionChars: 352);
        var usage = new AiTokenUsage(16_000, 320, 16_320) { CachedInputTokens = 11_000, CachedInputReportedRequests = 1 };
        var entry = TokenAuditEvents.BuildEvent(TokenAuditProvider.CodexCli, measurement, "gpt-6.1-terra", "medium",
            DiagnosticOutcome.Succeeded, DiagnosticFailure.None, 4_250, usage);

        Assert.True(LocalTokenAuditLog.IsValid(entry));
        Assert.Equal(16_000, entry.InputTokens);
        Assert.Equal(11_000, entry.CachedInputTokens);
        Assert.Equal(5_000, entry.UncachedInputTokens);
        Assert.Equal(1, entry.EvidenceAnchorCount);
        Assert.Equal(1, entry.EvidenceContextCount);
        Assert.Equal(1, entry.EvidenceLinkedMaterialCount);
        Assert.True(entry.DynamicGroupBackgroundBytes > 0);
    }
}
