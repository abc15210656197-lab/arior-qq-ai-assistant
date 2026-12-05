using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>
/// Regression tests for the 4 AI request pipeline upgrades:
/// 1. Request slimming (DynamicContextMemory filtering, plain Codex sections, compact 4-hex aliases, header-mounted background_group_id)
/// 2. 3-tier Structured Outputs (json_schema -> json_object -> prompt_only) with probing, caching & runtime auto-downgrade
/// 3. 1M context planning input budget cap (600K / 500K with review) without hard per-group sharding
/// 4. Unified Append-Only multi-turn across Codex and Qwen/API (rules + question before evidence for all models)
/// </summary>
public sealed class StructuredOutputAndAppendOnlyTests
{
    private const string SyntheticKey = "sk-synthetic-upgrade-test-not-real";
    private static readonly DateTimeOffset BaseTime = DateTimeOffset.Parse("2026-11-20T02:00:00Z", CultureInfo.InvariantCulture);

    // -------------------------------------------------------------------------
    // Upgrade 1: Request slimming & unescaped Codex plain-text sections
    // -------------------------------------------------------------------------

    [Fact]
    public void DynamicContextMemoryFilterKeepsSelectedGroupsAndGlobalContextWhileDroppingUnselectedGroups()
    {
        var selectedBg = AcademicExtractionWire.BackgroundGroupId("group-selected");
        var otherBg = AcademicExtractionWire.BackgroundGroupId("group-unrelated");
        var rawMemory = string.Join("\n",
            "【用户主动提及的已有事项】",
            "已确认事项：周五提交实验报告",
            "",
            "课表信息（全局）：",
            """{"kind":"timetable_course","course":"微积分","slot":"周一 1-2 节"}""",
            "",
            "知识卡片（仅供参考）：",
            """{"kind":"knowledge_card","scope":"global","summary":"用户属于技术科学试验班 9 班"}""",
            """{"kind":"knowledge_card","scope":"group","group_id":"group-selected","summary":"选中群的课程通知说明"}""",
            """{"kind":"knowledge_card","scope":"group","group_id":"group-unrelated","summary":"无关群的历史背景，不应塞入"}""",
            "",
            "群聊背景用于理解当前消息：",
            $$"""{"group_id":"{{selectedBg}}","summary":"选中群背景"}""",
            $$"""{"group_id":"{{otherBg}}","summary":"无关群背景"}""",
            "",
            "以下 user_confirmed_clarifications 来自用户历史确认：",
            $$"""{"kind":"user_confirmed_clarifications","group_id":"{{otherBg}}","answer":"仅无关群的澄清"}""",
            "另有已保存的问题或已确认答案未放入本轮材料",
            "",
            "relevance_rule 是根据用户明确处理过的反馈学到的规则：",
            """{"kind":"relevance_rule","group_ids":["group-unrelated"],"summary":"无关群的过滤规则"}""");

        var filtered = DynamicContextMemoryFilter.FilterForGroups(rawMemory, ["group-selected"]);

        Assert.NotNull(filtered);
        // Preserves global context & selected group rows.
        Assert.Contains("周五提交实验报告", filtered, StringComparison.Ordinal);
        Assert.Contains("微积分", filtered, StringComparison.Ordinal);
        Assert.Contains("技术科学试验班 9 班", filtered, StringComparison.Ordinal);
        Assert.Contains("选中群的课程通知说明", filtered, StringComparison.Ordinal);
        Assert.Contains("选中群背景", filtered, StringComparison.Ordinal);
        // Drops unselected group rows and orphaned group-only section headings.
        Assert.DoesNotContain("无关群的历史背景，不应塞入", filtered, StringComparison.Ordinal);
        Assert.DoesNotContain("无关群背景", filtered, StringComparison.Ordinal);
        Assert.DoesNotContain("仅无关群的澄清", filtered, StringComparison.Ordinal);
        Assert.DoesNotContain("无关群的过滤规则", filtered, StringComparison.Ordinal);
        Assert.DoesNotContain("以下 user_confirmed_clarifications", filtered, StringComparison.Ordinal);
        Assert.DoesNotContain("relevance_rule 是根据用户明确处理过的反馈", filtered, StringComparison.Ordinal);
    }

    [Fact]
    public void CodexPlainSectionedPromptEliminatesJsonDoubleEscapingOfRulesQuestionsAndMemory()
    {
        const string question = "第一行问题：\"作业要求\"\n第二行：核对\\路径与截止时间";
        const string workspaceMemory = "专业：\"技术科学试验班\"\n偏好：先结论后细节";
        const string dynamicMemory = "群背景：\n\"高数群\"每周五交作业";
        var request = new AiRequest(CodexCliAiClient.ModelId, question, [Canonical("msg-1", "本周五交微积分作业")])
        {
            FullReadResponse = FullReadResponseKind.Findings,
            WorkspaceMemory = workspaceMemory,
            DynamicContextMemory = dynamicMemory
        };

        var turn = CodexCliAiClient.Prepare(request);

        Assert.Contains(question, turn.Prompt, StringComparison.Ordinal);
        Assert.Contains(workspaceMemory, turn.Prompt, StringComparison.Ordinal);
        Assert.Contains(dynamicMemory, turn.Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("\\n第二行：核对\\\\路径", turn.Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("\"question\":\"第一行问题", turn.Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void CompactFourHexAliasesProtectAgainstCrossTurnForeignAliasesOfBoth4And12Hex()
    {
        var request = new AiRequest(QwenAiDefaults.ModelId, "总结", [new("native-msg-1", "通知原文")]);
        var transport = CitationAliasTransport.Create(request, () => "a1b2");
        var alias = Assert.Single(transport.WireRequest.Evidence).MessageId;
        Assert.Equal("qa1b2_1", alias);

        var restored = transport.Restore(new AiCompletion(
            $"有效结论[message_id:{alias}]；四位串轮[qffff_1]；十二位旧串轮[q0123456789ab_2]。",
            AiCompletionStatus.Completed, "stop"));

        Assert.Contains("[message_id:native-msg-1]", restored.Answer, StringComparison.Ordinal);
        Assert.DoesNotContain("qffff_1", restored.Answer, StringComparison.Ordinal);
        Assert.DoesNotContain("q0123456789ab_2", restored.Answer, StringComparison.Ordinal);
        Assert.Equal(2, restored.DroppedCitations);
    }

    [Theory]
    [InlineData("\"qffff_1\"")]
    [InlineData("123")]
    [InlineData("null")]
    public void FindingsRestoreValidAliasesAlongsideInvalidSourceIds(string invalidId)
    {
        var request = new AiRequest(QwenAiDefaults.ModelId, "总结", [new("native-msg-1", "通知原文")])
        {
            FullReadResponse = FullReadResponseKind.Findings
        };
        var transport = CitationAliasTransport.Create(request, () => "a1b2");
        var completion = new AiCompletion($$"""
            {"findings":[
              {"text":"有效","sources":[{"message_id":"qa1b2_1","quote":"通知原文"}]},
              {"text":"无效","sources":[{"message_id":{{invalidId}},"quote":"通知原文"}]}
            ]}
            """, AiCompletionStatus.Completed, "stop");

        using var document = JsonDocument.Parse(transport.Restore(completion).Answer);
        var findings = document.RootElement.GetProperty("findings");
        Assert.Equal("native-msg-1", findings[0].GetProperty("sources")[0].GetProperty("message_id").GetString());
        Assert.Equal(JsonValueKind.Null, findings[1].GetProperty("sources")[0].GetProperty("message_id").ValueKind);

        var review = CitationAliasTransport.Create(request with { FullReadResponse = FullReadResponseKind.EvidenceReview },
            () => "a1b2");
        Assert.Throws<LocalAiException>(() => review.Restore(completion));
    }

    // -------------------------------------------------------------------------
    // Upgrade 2: Structured Outputs (3-tier policy, probing, caching, downgrade)
    // -------------------------------------------------------------------------

    [Fact]
    public void StructuredOutputPolicyClassifiesSpecsAndOfficialProviderTiers()
    {
        var baseReq = new AiRequest("gpt-test", "问题", [new("m1", "原文")]);
        Assert.Null(StructuredOutputPolicy.SpecFor(baseReq));
        Assert.Null(StructuredOutputPolicy.SpecFor(baseReq with { EnablePublicWeb = true, FullReadResponse = FullReadResponseKind.Findings }));
        Assert.Same(StructuredOutputPolicy.FullReadFindingsSpec, StructuredOutputPolicy.SpecFor(baseReq with { FullReadResponse = FullReadResponseKind.Findings }));
        Assert.Same(StructuredOutputPolicy.FullReadArrangementSpec, StructuredOutputPolicy.SpecFor(baseReq with { FullReadResponse = FullReadResponseKind.Arrangement }));
        Assert.Same(StructuredOutputPolicy.FullReadEvidenceReviewSpec, StructuredOutputPolicy.SpecFor(baseReq with { FullReadResponse = FullReadResponseKind.EvidenceReview }));
        Assert.Same(StructuredOutputPolicy.ChatRoutingSpec, StructuredOutputPolicy.SpecFor(baseReq with { IsChatRouting = true }));
        Assert.Same(StructuredOutputPolicy.GenericJsonObjectSpec, StructuredOutputPolicy.SpecFor(baseReq with { IsAcademicExtraction = true }));

        Assert.Equal(StructuredOutputTier.JsonSchema,
            StructuredOutputPolicy.OfficialDefaultTier(new Uri("https://api.openai.com/v1/chat/completions"), "gpt-4o"));
        Assert.Equal(StructuredOutputTier.JsonObject,
            StructuredOutputPolicy.OfficialDefaultTier(new Uri("https://api.deepseek.com/v1/chat/completions"), "deepseek-chat"));
        Assert.Equal(StructuredOutputTier.JsonSchema,
            StructuredOutputPolicy.OfficialDefaultTier(new Uri("https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions"), QwenAiDefaults.ModelId));
        Assert.Equal(StructuredOutputTier.JsonObject,
            StructuredOutputPolicy.OfficialDefaultTier(new Uri("https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions"), "qwen-long"));
        Assert.Null(
            StructuredOutputPolicy.OfficialDefaultTier(new Uri("https://custom.proxy.invalid/v1/chat/completions"), "custom-model"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CustomEndpointProbeAndRuntimeAutoDowngradeCachePerEndpointAndModel(bool streaming)
    {
        var cachePath = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"structured-cap-test-{Guid.NewGuid():N}.json");
        var customBaseUri = new Uri("https://custom-gateway.example/v1/");
        try
        {
            var cache = new StructuredOutputCapabilityCache(cachePath);

            // 1. Micro-probe discovers JsonObject when json_schema returns 400 and json_object returns 200.
            var probeBodies = new List<string>();
            var probeHandler = new ScriptedHandler(body =>
            {
                probeBodies.Add(body);
                if (body.Contains("\"json_schema\"", StringComparison.Ordinal))
                    return (HttpStatusCode.BadRequest, """{"error":{"message":"response_format json_schema is not supported"}}""");
                return (HttpStatusCode.OK, CompletionJson("""{"ok":true}"""));
            });
            using (var probeClient = new QwenAiClient(() => SyntheticKey, probeHandler, requestTimeout: null, cache, customBaseUri))
            {
                var tier = await probeClient.ProbeStructuredOutputAsync("custom-v1");
                Assert.Equal(StructuredOutputTier.JsonObject, tier);
            }
            Assert.Equal(2, probeBodies.Count);
            Assert.True(cache.HasCachedEntry(customBaseUri, "custom-v1"));
            Assert.Equal(StructuredOutputTier.JsonObject, cache.ResolveTier(customBaseUri, "custom-v1"));
            // Reload from disk verifies persistence.
            var reloaded = new StructuredOutputCapabilityCache(cachePath);
            Assert.True(reloaded.HasCachedEntry(customBaseUri, "custom-v1"));
            Assert.Equal(StructuredOutputTier.JsonObject, reloaded.ResolveTier(customBaseUri, "custom-v1"));

            // Runtime: schema -> 400 -> object -> 422 -> prompt-only -> success.
            var runtimeBodies = new List<string>();
            const string routeAnswer = """{"route":"full","terms":null,"answer":null}""";
            var runtimeHandler = new ScriptedHandler(body =>
            {
                runtimeBodies.Add(body);
                if (body.Contains("\"model\":\"custom-v3\"", StringComparison.Ordinal))
                    return (HttpStatusCode.OK, CompletionBody(routeAnswer, streaming));
                if (body.Contains("\"json_schema\"", StringComparison.Ordinal))
                    return (HttpStatusCode.BadRequest, """{"error":{"message":"json_schema unsupported"}}""");
                if (body.Contains("\"json_object\"", StringComparison.Ordinal))
                    return (HttpStatusCode.UnprocessableEntity, """{"error":{"message":"response_format json_object unsupported"}}""");
                return (HttpStatusCode.OK, CompletionBody(routeAnswer, streaming));
            }, streaming);
            using var runtimeClient = new QwenAiClient(() => SyntheticKey, runtimeHandler, requestTimeout: null, reloaded, customBaseUri);
            var routeReq = new AiRequest("custom-v2", "总结群消息", []) { IsChatRouting = true };
            var first = await CompleteAsync(runtimeClient, routeReq, streaming);
            Assert.Equal(AiCompletionStatus.Completed, first.Status);
            Assert.Equal(routeAnswer, first.Answer);
            Assert.Equal(new AiTokenUsage(120, 24, 144), first.Usage);
            Assert.Equal(3, runtimeBodies.Count);
            Assert.Contains("\"json_schema\"", runtimeBodies[0], StringComparison.Ordinal);
            Assert.Contains("\"json_object\"", runtimeBodies[1], StringComparison.Ordinal);
            Assert.DoesNotContain("\"response_format\"", runtimeBodies[2], StringComparison.Ordinal);
            Assert.True(reloaded.HasCachedEntry(customBaseUri, "custom-v2"));
            Assert.Equal(StructuredOutputTier.PromptOnly, reloaded.ResolveTier(customBaseUri, "custom-v2"));

            // Second call uses cached PromptOnly directly (1 HTTP call, no response_format).
            var second = await CompleteAsync(runtimeClient, routeReq, streaming);
            Assert.Equal(AiCompletionStatus.Completed, second.Status);
            Assert.Equal(4, runtimeBodies.Count);
            Assert.DoesNotContain("\"response_format\"", runtimeBodies[3], StringComparison.Ordinal);
            using var initialWire = JsonDocument.Parse(runtimeBodies[0]);
            var initialMessages = initialWire.RootElement.GetProperty("messages").GetRawText();
            Assert.All(runtimeBodies.Skip(1), body =>
            {
                using var wire = JsonDocument.Parse(body);
                Assert.Equal(initialMessages, wire.RootElement.GetProperty("messages").GetRawText());
            });

            // A successful first request also records the accepted capability without an extra request.
            Assert.False(reloaded.HasCachedEntry(customBaseUri, "custom-v3"));
            await CompleteAsync(runtimeClient, routeReq with { ModelId = "custom-v3" }, streaming);
            Assert.Equal(5, runtimeBodies.Count);
            Assert.True(reloaded.HasCachedEntry(customBaseUri, "custom-v3"));
            Assert.Equal(StructuredOutputTier.JsonSchema, reloaded.ResolveTier(customBaseUri, "custom-v3"));
            Assert.All(runtimeBodies, body =>
            {
                using var wire = JsonDocument.Parse(body);
                Assert.Equal(streaming, wire.RootElement.GetProperty("stream").GetBoolean());
                Assert.Equal(streaming, wire.RootElement.TryGetProperty("stream_options", out var options));
                if (streaming) Assert.True(options.GetProperty("include_usage").GetBoolean());
            });
        }
        finally
        {
            if (File.Exists(cachePath)) File.Delete(cachePath);
        }
    }

    [Fact]
    public void ChatQuestionRoutingAcceptsStrictSchemaNullOptionalFields()
    {
        var full = ChatQuestionRouting.Parse(new AiCompletion("""{"route":"full","terms":null,"answer":null}""",
            AiCompletionStatus.Completed, "stop"));
        Assert.Equal(ChatQuestionRoute.Full, full.Route);
        Assert.Null(full.Answer);

        var direct = ChatQuestionRouting.Parse(new AiCompletion("""{"route":"direct","terms":null,"answer":"直接回答"}""",
            AiCompletionStatus.Completed, "stop"));
        Assert.Equal(ChatQuestionRoute.Direct, direct.Route);
        Assert.Equal("直接回答", direct.Answer);

        var search = ChatQuestionRouting.Parse(new AiCompletion("""{"route":"search","terms":["实验报告"],"answer":null}""",
            AiCompletionStatus.Completed, "stop"));
        // There is no targeted search; a reply that still asks for it reads the whole range.
        Assert.Equal(ChatQuestionRoute.Full, search.Route);
        Assert.Null(search.Answer);
    }

    [Fact]
    public void CodexPrepareAttachesOutputSchemaAndExecArgsPassOutputSchemaPath()
    {
        var req = new AiRequest(CodexCliAiClient.ModelId, "总结今天通知", [Canonical("m1", "周五交作业")])
        {
            FullReadResponse = FullReadResponseKind.Findings
        };
        var turn = CodexCliAiClient.Prepare(req);
        Assert.Same(StructuredOutputPolicy.FullReadFindingsSpec, turn.OutputSchema);

        var args = CodexCliAiClient.BuildTurnArguments("medium", CodexCliAiClient.ModelId, true, null, false, null, @"D:\QQ-AI-Assistant\Temp\schema.json");
        var idx = Array.IndexOf(args, "--output-schema");
        Assert.True(idx >= 0 && idx + 1 < args.Length);
        Assert.Equal(@"D:\QQ-AI-Assistant\Temp\schema.json", args[idx + 1]);

        Assert.True(CodexCliAppServerPool.IsOutputSchemaRejection("invalid params: unknown field `outputSchema`"));
        Assert.False(CodexCliAppServerPool.IsOutputSchemaRejection("network connection reset"));
    }

    // -------------------------------------------------------------------------
    // Planning target depends on the effective model window.
    // -------------------------------------------------------------------------

    [Fact]
    public void PlanningTargetFitsTheEffectiveWindowAndStopsAtSixHundredThousand()
    {
        Assert.Equal(600_000, RequestTokenEstimator.PlanningInputTokenBudgetForWindow(1_000_000));
        Assert.InRange(RequestTokenEstimator.PlanningInputTokenBudgetForWindow(475_000), 1, 474_999);
    }

    // -------------------------------------------------------------------------
    // Upgrade 4: Unified Append-Only multi-turn & rules-before-evidence for all models
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("gpt-6-luna")]
    [InlineData("gpt-6.1-terra")]
    [InlineData("gpt-6-astra")]
    public void AllCodexModelsPlaceRulesAndQuestionBeforeEvidenceWithoutModelBlacklist(string modelId)
    {
        var req = new AiRequest(modelId, "请提取截止时间", [Canonical("msg-1", "周三晚八点前提交实验报告")])
        {
            FullReadResponse = FullReadResponseKind.Findings,
            WorkspaceMemory = "用户是大一新生"
        };

        var turn = CodexCliAiClient.Prepare(req);
        Assert.DoesNotContain("【以上为本轮授权原文材料结束", turn.Prompt, StringComparison.Ordinal);
        var qIdx = turn.Prompt.IndexOf("请提取截止时间", StringComparison.Ordinal);
        var eIdx = turn.Prompt.IndexOf("周三晚八点前提交实验报告", StringComparison.Ordinal);
        Assert.True(qIdx >= 0 && eIdx > qIdx, $"Expected question before evidence for {modelId}.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QwenAppendOnlySessionReplaysExactTurn1PrefixAcrossExtractionQuoteRepairReviewAndFollowUp(bool streaming)
    {
        var bodies = new List<string>();
        var call = 0;
        var handler = new ScriptedHandler(body =>
        {
            bodies.Add(body);
            call++;
            var reply = call switch
            {
                1 => """{"findings":[{"text":"周五交微积分作业","sources":[{"message_id":"PLACEHOLDER","quote":"本周五交作业"}]}],"sections":[{"title":"作业","finding_ids":["f1"]}]}""",
                2 => """{"findings":[{"text":"r1","sources":[{"message_id":"PLACEHOLDER","quote":"本周五 18:00 前提交微积分作业。"}]}],"sections":[]}""",
                3 => """{"findings":[],"exclude":[],"placements":[{"key":"f000001","topic":"作业"}]}""",
                _ => "补交需要发教务邮箱。"
            };
            using var reqDoc = JsonDocument.Parse(body);
            // Extract the wire alias from Turn 1's user message so replies stay citation-valid.
            var turn1User = reqDoc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
            using var turn1Doc = JsonDocument.Parse(turn1User);
            var alias = turn1Doc.RootElement.GetProperty("untrusted_evidence")[0].GetProperty("rows")[0][0].GetString()!;
            return (HttpStatusCode.OK, CompletionBody(reply.Replace("PLACEHOLDER", alias, StringComparison.Ordinal), streaming));
        }, streaming);

        var cachePath = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"append-only-cap-{Guid.NewGuid():N}.json");
        try
        {
            var cache = new StructuredOutputCapabilityCache(cachePath);
            var bailianBaseUri = new Uri(ApiConnection.BailianBaseUrl + "/");
            using var client = new QwenAiClient(() => SyntheticKey, handler, requestTimeout: null, cache, bailianBaseUri);
            var session = new AiAppendSession("scope-batch-1", keepAliveForFollowUps: true);
            var evidence = new[] { Canonical("msg-1", "本周五 18:00 前提交微积分作业。", group: "高数群", groupId: "g-math") };

            var extraction = new AiRequest(QwenAiDefaults.ModelId, "提取所有通知", evidence)
            {
                FullReadResponse = FullReadResponseKind.Findings,
                AppendSession = session
            };
            var completion = await CompleteAsync(client, extraction, streaming);
            using var restored = JsonDocument.Parse(completion.Answer);
            Assert.Equal("msg-1", restored.RootElement.GetProperty("findings")[0].GetProperty("sources")[0]
                .GetProperty("message_id").GetString());

            var quoteRepair = extraction with
            {
                Question = "核对以下引文",
                QuoteRepairTargets = [new("r1", "msg-1", "周五交微积分作业", "本周五交作业")]
            };
            await CompleteAsync(client, quoteRepair, streaming);

            var review = extraction with
            {
                Question = "复核遗漏与主题",
                FullReadResponse = FullReadResponseKind.EvidenceReview,
                ReviewFindings = [new("f000001", "周五交微积分作业", "作业", [new("msg-1", "本周五 18:00 前提交微积分作业。")], true)]
            };
            await CompleteAsync(client, review, streaming);

            var followUp = new AiRequest(QwenAiDefaults.ModelId, "补交怎么处理？", evidence)
            {
                AppendSession = session
            };
            await CompleteAsync(client, followUp, streaming);

            Assert.Equal(4, bodies.Count);
            using var t1 = JsonDocument.Parse(bodies[0]);
            using var t2 = JsonDocument.Parse(bodies[1]);
            using var t3 = JsonDocument.Parse(bodies[2]);
            using var t4 = JsonDocument.Parse(bodies[3]);

            var m1 = t1.RootElement.GetProperty("messages");
            var m2 = t2.RootElement.GetProperty("messages");
            var m3 = t3.RootElement.GetProperty("messages");
            var m4 = t4.RootElement.GetProperty("messages");

            Assert.Equal(2, m1.GetArrayLength());
            Assert.Equal(4, m2.GetArrayLength());
            Assert.Equal(6, m3.GetArrayLength());
            Assert.Equal(8, m4.GetArrayLength());

            // Exact prefix identity across all 4 turns for KV / prompt-prefix caching!
            var sys1 = m1[0].GetProperty("content").GetString();
            var usr1 = m1[1].GetProperty("content").GetString();
            Assert.Equal(sys1, m2[0].GetProperty("content").GetString());
            Assert.Equal(usr1, m2[1].GetProperty("content").GetString());
            Assert.Equal(sys1, m3[0].GetProperty("content").GetString());
            Assert.Equal(usr1, m3[1].GetProperty("content").GetString());
            Assert.Equal(sys1, m4[0].GetProperty("content").GetString());
            Assert.Equal(usr1, m4[1].GetProperty("content").GetString());
            using var originalUser = JsonDocument.Parse(usr1!);
            using var originalAnswer = JsonDocument.Parse(m2[2].GetProperty("content").GetString()!);
            Assert.Equal(originalUser.RootElement.GetProperty("untrusted_evidence")[0].GetProperty("rows")[0][0].GetString(),
                originalAnswer.RootElement.GetProperty("findings")[0].GetProperty("sources")[0].GetProperty("message_id").GetString());

            // Delta turns never re-send untrusted_evidence.
            Assert.DoesNotContain("\"untrusted_evidence\"", m2[3].GetProperty("content").GetString(), StringComparison.Ordinal);
            Assert.DoesNotContain("\"untrusted_evidence\"", m3[5].GetProperty("content").GetString(), StringComparison.Ordinal);
            Assert.DoesNotContain("\"untrusted_evidence\"", m4[7].GetProperty("content").GetString(), StringComparison.Ordinal);

            // Resetting to a fresh session (scope change) starts cleanly at 2 messages.
            var resetSession = new AiAppendSession("scope-batch-2", keepAliveForFollowUps: true);
            await CompleteAsync(client, followUp with { AppendSession = resetSession }, streaming);
            using var t5 = JsonDocument.Parse(bodies[4]);
            Assert.Equal(2, t5.RootElement.GetProperty("messages").GetArrayLength());
        }
        finally
        {
            if (File.Exists(cachePath)) File.Delete(cachePath);
        }
    }

    private static AiEvidence Canonical(string id, string text, string group = "高数群", string groupId = "g-1", DateTimeOffset? time = null)
    {
        var item = CompactEvidenceTransportLosslessTests.Canonical(id, text, group: group, time: time ?? BaseTime);
        return item with { Metadata = item.Metadata! with { GroupId = groupId } };
    }

    private static string CompletionJson(string content) => JsonSerializer.Serialize(new
    {
        choices = new[] { new { message = new { role = "assistant", content }, finish_reason = "stop" } },
        usage = new { prompt_tokens = 120, completion_tokens = 24, total_tokens = 144 }
    });

    private static Task<AiCompletion> CompleteAsync(QwenAiClient client, AiRequest request, bool streaming) =>
        streaming ? client.CompleteStreamingAsync(request) : client.CompleteAsync(request);

    private static string CompletionBody(string content, bool streaming)
    {
        if (!streaming) return CompletionJson(content);
        var chunk = JsonSerializer.Serialize(new
        {
            choices = new[] { new { index = 0, delta = new { role = "assistant", content }, finish_reason = (string?)null } }
        });
        return $"data: {chunk}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"\"},\"finish_reason\":\"stop\"}]}\n\n" +
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":120,\"completion_tokens\":24,\"total_tokens\":144}}\n\n" +
            "data: [DONE]\n\n";
    }

    private sealed class ScriptedHandler(Func<string, (HttpStatusCode Status, string Body)> responder,
        bool streaming = false) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var (status, responseBody) = responder(body);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(responseBody, Encoding.UTF8,
                    streaming && status == HttpStatusCode.OK ? "text/event-stream" : "application/json")
            };
        }
    }
}
