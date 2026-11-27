using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>
/// Regression tests for the 5-group limit overhaul (Track A) and per-role model settings / gpt-6.1-terra none reasoning (Track B).
/// </summary>
public sealed class LimitOverhaulAndRoleModelTests : IDisposable
{
    private const string Account = "200099";
    private const string GroupA = "40091";
    private static readonly DateTimeOffset BaseTime = new(2026, 11, 26, 2, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = new(2026, 11, 26);

    private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"limit-overhaul-{Guid.NewGuid():N}.db");
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private EncryptedMessageArchive? _archive;

    private AcademicWorkflowStore OpenStore()
    {
        _archive?.Dispose();
        _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
        _archive.BindAccount(Account);
        return new AcademicWorkflowStore(_archive, Account);
    }

    public void Dispose()
    {
        _archive?.Dispose();
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            if (File.Exists(_path + suffix)) File.Delete(_path + suffix);
    }

    [Fact]
    public void ManualItem_IsIncludedInComparisonCatalogAndProtectedFromSilentOverwriteOnSourceMerge()
    {
        var store = OpenStore();
        store.Enable([GroupA], BaseTime.AddDays(-10));

        store.SaveManual(null, new AcademicCandidate(
            "线性代数期中复习研讨",
            AcademicItemKind.Event,
            "手动录入：周六下午讨论",
            Course: "线性代数",
            Date: Today.AddDays(2),
            Time: new TimeOnly(14, 0),
            Location: "图书馆三楼",
            DateRole: AcademicDateRole.Start));
        var manual = Assert.Single(store.Snapshot().Items, item => item.Value.Title == "线性代数期中复习研讨");
        Assert.True(manual.IsManual);
        Assert.Empty(manual.Sources);

        var authorized = new HashSet<string>(StringComparer.Ordinal) { GroupA };
        var notices = new List<AcademicNotice>
        {
            new(new AcademicSource("msg-followup-1", GroupA, "教务通知群", BaseTime),
                "线性代数期中复习研讨改到16:00，在教学楼B201进行。")
        };
        store.AttachSavedItemComparisons(notices, authorized, BaseTime);
        var attachedNotice = notices[0];

        var entry = Assert.Single(attachedNotice.SavedItemsForComparison, item => item.ItemId == manual.Id);
        Assert.True(entry.IsOfficial);
        Assert.Equal("manual", entry.GroupCode);

        var details = store.ResolveSavedItemDetails(attachedNotice, [manual.Id], authorized, out var rejectedCount);
        Assert.Equal(0, rejectedCount);
        var detail = Assert.Single(details);
        Assert.Equal(manual.Id, detail.ItemId);
        Assert.True(detail.IsOfficial);
        Assert.Equal("图书馆三楼", detail.Location);

        // The matching notice gives the user a new time to compare with their current calendar entry.
        var followUpSource = new AcademicSource("msg-followup-1", GroupA, "教务通知群", BaseTime);
        var incoming = new AcademicCandidate(
            "线性代数期中复习研讨",
            AcademicItemKind.Event,
            "改到16:00，在教学楼B201进行。",
            Course: "线性代数",
            Date: Today.AddDays(2),
            Time: new TimeOnly(16, 0),
            Location: "教学楼B201",
            DateRole: AcademicDateRole.Start)
        {
            SameSavedItemId = manual.Id,
            ConfirmedScheduleChange = true,
            ScheduleEvidence = new AcademicScheduleEvidence(followUpSource, "线性代数期中复习研讨改到16:00"),
            LocationEvidence = new AcademicScheduleEvidence(followUpSource, "在教学楼B201进行")
        };

        Assert.True(store.Enqueue(followUpSource));
        var job = store.GetDueJobs(BaseTime, 64).Single(j => j.Source.MessageId == followUpSource.MessageId);
        store.Apply(job, [incoming], BaseTime);

        var merged = Assert.Single(store.Snapshot().Items, item => item.Id == manual.Id);
        Assert.Equal(new TimeOnly(14, 0), merged.Value.Time);
        Assert.Equal("图书馆三楼", merged.Value.Location);
        Assert.Single(merged.Sources, s => s.MessageId == "msg-followup-1");
        var update = Assert.Single(merged.UserScheduleUpdates ?? []);
        Assert.True(update.CanAdopt);
        Assert.Equal(new TimeOnly(14, 0), update.Previous.Time);
        Assert.Equal(new TimeOnly(16, 0), update.Current.Time);
        Assert.Equal(followUpSource, update.CurrentEvidence.Source);

        store.AdoptUserScheduleUpdate(manual.Id, update.Key);
        var adopted = Assert.Single(store.Snapshot().Items, item => item.Id == manual.Id);
        Assert.Equal(new TimeOnly(16, 0), adopted.Value.Time);
        Assert.Equal("图书馆三楼", adopted.Value.Location);
        Assert.False(Assert.Single(adopted.UserScheduleUpdates ?? []).CanAdopt);
    }

    [Fact]
    public void SplitByImageBudget_SplitsMultiNoticeVisualBatchesWithoutDroppingImages()
    {
        using var img1 = CreateAsset('1', 2 * 1024 * 1024);
        using var img2 = CreateAsset('2', 2 * 1024 * 1024);
        using var img3 = CreateAsset('3', 2 * 1024 * 1024);

        var n1 = new AcademicNotice(new AcademicSource("m1", GroupA, "通知群", BaseTime), "图1") { VisualImages = [img1] };
        var n2 = new AcademicNotice(new AcademicSource("m2", GroupA, "通知群", BaseTime.AddMinutes(1)), "图2") { VisualImages = [img2] };
        var n3 = new AcademicNotice(new AcademicSource("m3", GroupA, "通知群", BaseTime.AddMinutes(2)), "图3") { VisualImages = [img3] };

        var batches = AcademicNoticeMediaReader.SplitByImageBudget([n1, n2, n3], maxBatchImageBytes: 5 * 1024 * 1024);

        Assert.Equal(2, batches.Count);
        Assert.Equal(2, batches[0].Count);
        Assert.Single(batches[1]);
        Assert.Equal(3, batches.SelectMany(b => b).Sum(n => n.VisualImages.Count));
        Assert.All(batches, b => Assert.True(b.Sum(AcademicNoticeMediaReader.VisualImageBytes) <= 5 * 1024 * 1024));
    }

    [Fact]
    public void ChatImport_AcceptsMoreThanTwelveProposalsReportsOverflowAndPreservesLongDetailsAndMentionEvidence()
    {
        var longDetails = new string('详', 900);
        var proposalJsonItems = Enumerable.Range(1, 70).Select(i => new
        {
            action = "create",
            target_item_id = (string?)null,
            kind = "task",
            title = $"批量导入事项{i}",
            course = "大学物理",
            date = "2026-11-28",
            time = "18:00",
            end_time = (string?)null,
            location = "物理楼101",
            details = i == 1 ? longDetails : $"详情{i}",
            evidence = $"原文证据{i}",
            change_summary = (string?)null
        });
        var rawReply = JsonSerializer.Serialize(new { reply = "已整理全部事项。", proposals = proposalJsonItems });

        var parsed = AcademicChatImportService.ParseModelReply(rawReply, "帮我导入这些事项", [], Today);

        Assert.Equal(AcademicChatImportService.MaximumProposalsPerReply, parsed.Proposals.Count);
        Assert.Equal(64, parsed.Proposals.Count);
        Assert.Equal(longDetails, parsed.Proposals[0].Details);
        Assert.Contains("共识别出 70 条建议", parsed.Reply);
        Assert.Contains("其余 6 条", parsed.Reply);

        var longEvidence = new string('证', 450);
        var mentionItem = new AcademicItem(
            "item-mention-1",
            new AcademicCandidate("测试事项", AcademicItemKind.Task, longEvidence, Date: Today.AddDays(1)),
            AcademicItemStatus.Active,
            [new AcademicSource("s1", GroupA, "通知群", BaseTime)],
            IsManual: false);
        var mentionBlock = AcademicChatImportService.BuildMentionContextBlock([mentionItem],
            sourceScope: new QueryScope([GroupA], BaseTime, BaseTime.AddHours(1)));
        Assert.Contains(longEvidence, mentionBlock, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoticeExtractor_AcceptsLongTitlesSummariesAndChineseDateQuotes()
    {
        var longTitle = "关于开展2026-2027学年第一学期南京大学本科生创新训练计划中期检查暨优秀项目答辩评审及材料补充提交工作的专项补充通知（全院适用）";
        var longDisplayTitle = "2026秋本科生创新训练计划中期检查与优秀项目现场答辩材料补交暨系统填报通知（面向全院全体已立项团队）";
        var longSummary = new string('要', 520);
        var dateQuote = "2026年11月28日（本周六）全天开放提交";
        var timeQuote = "当天晚上二十三点五十九分整（23:59）截止提交";
        Assert.True(longTitle.Length > 50);
        Assert.True(longDisplayTitle.Length > 45);
        Assert.True(dateQuote.Length > 18);
        Assert.True(timeQuote.Length > 18);

        var noticeText = $"{longTitle}\n时间：{dateQuote}，{timeQuote}。\n{longSummary}";
        var notice = new AcademicNotice(new AcademicSource("long-1", GroupA, "教务通知群", BaseTime), noticeText);
        var modelJson = JsonSerializer.Serialize(new[]
        {
            new
            {
                source = "m1",
                disposition = "actionable",
                decision_reason = "明确的学院提交截止通知",
                items = new[]
                {
                    new
                    {
                        kind = "task",
                        change = "create",
                        title = longTitle,
                        display_title = longDisplayTitle,
                        details = longSummary,
                        course = "本科生创新训练计划",
                        date = "2026-11-28",
                        date_quote = dateQuote,
                        date_role = "deadline",
                        time = "23:59",
                        time_quote = timeQuote,
                        evidence = noticeText
                    }
                }
            }
        });

        var result = await new AcademicNoticeExtractor(new StubClient(modelJson)).ExtractAsync([notice]);
        var candidate = Assert.Single(result["long-1"]);
        Assert.Equal(longTitle, candidate.Title);
        Assert.Equal(longDisplayTitle, candidate.DisplayTitle);
        Assert.Equal(longSummary, candidate.Details);
    }

    [Fact]
    public void MemoryDocuments_AcceptThirtyTwoKiBAndUpToFortyEightKiBUtf8()
    {
        var body32K = new string('记', 11_000); // 33,000 bytes (> 16 KiB, < 48 KiB)
        Assert.True(Encoding.UTF8.GetByteCount(body32K) > 16 * 1024);
        Assert.True(Encoding.UTF8.GetByteCount(body32K) < AriorMemoryDocument.MaximumUtf8Bytes);
        Assert.Equal(body32K, AriorMemoryDocument.Decode(AriorMemoryDocument.Encode(body32K)));

        var store = OpenStore();
        var visible = new HashSet<string>(StringComparer.Ordinal) { GroupA };
        var saved = store.SaveGroupMemoryRevision(GroupA, body32K, null, visible, BaseTime);
        Assert.Equal(body32K, saved.Text);
    }

    [Fact]
    public void ReasoningEffortPolicy_AllowsNoneThinkingForGpt61Terra()
    {
        var options = ReasoningEffortPolicy.GetOptions(isQwen: false, LocalAiDefaults.PreferredModelId);
        Assert.Contains(options, o => o.Value == "none" && o.Label == "关闭思考");
        Assert.Equal("none", ReasoningEffortPolicy.Resolve(isQwen: false, LocalAiDefaults.PreferredModelId, "none"));
        Assert.Equal("none", ReasoningEffortPolicy.ChatRoutingEffort(isQwen: false, LocalAiDefaults.PreferredModelId, "none"));
    }

    [Fact]
    public void ClientPreferences_ParseChatRoleModel_RoundtripsCustomApiAndDefaultsLegacyFilesToTerraNone()
    {
        var legacyJson = Encoding.UTF8.GetBytes("""{"schema":"qq-ai-client-preferences/v1","autoReceive":true}""");
        var legacyRouting = ClientPreferences.ParseChatRoleModel(legacyJson, "chatRoutingModel");
        var legacyImport = ClientPreferences.ParseChatRoleModel(legacyJson, "chatAcademicImportModel");
        Assert.Equal(AiRoleModelSetting.DefaultFastRole, legacyRouting);
        Assert.Equal(AiRoleModelSetting.FollowProvider, legacyRouting.Provider);
        Assert.Equal(LocalAiDefaults.PreferredModelId, legacyRouting.ModelId);
        Assert.Equal("none", legacyRouting.ReasoningEffort);
        Assert.Equal(AiRoleModelSetting.DefaultFastRole, legacyImport);

        var customJson = Encoding.UTF8.GetBytes("""
            {
              "schema": "qq-ai-client-preferences/v1",
              "autoReceive": true,
              "chatRoutingModel": { "provider": "api", "modelId": "deepseek-chat", "reasoningEffort": "none" },
              "chatAcademicImportModel": { "provider": "codex", "modelId": "gpt-6.1-terra", "reasoningEffort": "low" }
            }
            """);
        var routing = ClientPreferences.ParseChatRoleModel(customJson, "chatRoutingModel");
        var import = ClientPreferences.ParseChatRoleModel(customJson, "chatAcademicImportModel");
        Assert.Equal(new AiRoleModelSetting("api", "deepseek-chat", "none"), routing);
        Assert.Equal(new AiRoleModelSetting("codex", "gpt-6.1-terra", "low"), import);
    }

    [Fact]
    public void MentionContextBlock_IncludesSourceGroupSenderOriginalTextSessionsConflictsHistoryAndManualOrigin()
    {
        var source = new AcademicSource("msg-youth-1", "90088", "2026级技术科学试验班通知群", BaseTime, IsCommunity: false);
        var conflictSource = new AcademicSource("msg-youth-2", "90099", "书院交流群", BaseTime.AddHours(2), IsCommunity: true);
        var session = new AcademicRegistrationSession(Today.AddDays(3), new TimeOnly(19, 0), new TimeOnly(21, 0), "仙二301", null,
            new AcademicScheduleEvidence(source, "11月29日19:00-21:00在仙二301"))
        { Title = "跨文化沙龙第一场" };
        var conflictProposal = new AcademicScheduleProposal(false, "YouthTalk跨文化交流活动报名", Today.AddDays(4),
            new TimeOnly(14, 0), null, "大礼堂", new AcademicScheduleEvidence(conflictSource, "听说改到周日下午2点大礼堂了"),
            "不同群聊时间冲突");
        var previous = new AcademicRevision(
            new AcademicCandidate("YouthTalk旧标题", AcademicItemKind.Task, "旧引文", Date: Today.AddDays(1), Time: new TimeOnly(18, 0)),
            source,
            BaseTime.AddHours(-3));

        var groupItem = new AcademicItem(
            "item-youth-1",
            new AcademicCandidate(
                "YouthTalk跨文化交流活动报名",
                AcademicItemKind.Task,
                "摘要引文",
                Course: "国际交流",
                Date: Today.AddDays(2),
                Time: new TimeOnly(22, 0),
                Location: "仙二301",
                NeedsReview: true,
                Details: "需提前填表报名",
                Audience: "全体本科生",
                DateRole: AcademicDateRole.Deadline)
            {
                ReviewReason = "不同群聊存在时间冲突",
                Registration = new AcademicRegistration("YouthTalk跨文化交流活动") { Sessions = [session] },
                ScheduleProposals = [conflictProposal]
            },
            AcademicItemStatus.Review,
            [source],
            PreviousValues: [previous]);

        var manualItem = new AcademicItem(
            "item-manual-1",
            new AcademicCandidate("去健身房", AcademicItemKind.Event, "明天中午12点去健身房", Date: Today.AddDays(1), Time: new TimeOnly(12, 0)),
            AcademicItemStatus.Active,
            [],
            IsManual: true);

        var details = new Dictionary<string, MentionedSourceDetail>(StringComparer.Ordinal)
        {
            ["msg-youth-1"] = new(
                "msg-youth-1",
                "90088",
                "2026级技术科学试验班通知群",
                "辅导员张老师",
                BaseTime,
                "请大家报名YouthTalk跨文化交流活动，报名链接 https://example.edu/youthtalk",
                [new AiSourceResource("报名表单", "https://example.edu/youthtalk", "链接", 1)])
        };

        var block = AcademicChatImportService.BuildMentionContextBlock([groupItem, manualItem], details,
            new QueryScope([source.GroupId, conflictSource.GroupId], BaseTime.AddDays(-1), BaseTime.AddDays(1)));

        Assert.Contains("2026级技术科学试验班通知群", block);
        Assert.Contains("官方通知群", block);
        Assert.Contains("辅导员张老师", block);
        Assert.Contains("https://example.edu/youthtalk", block);
        Assert.Contains("全体本科生", block);
        Assert.Contains("跨文化沙龙第一场", block);
        Assert.Contains("不同群聊存在时间冲突", block);
        Assert.Contains("书院交流群", block);
        Assert.Contains("YouthTalk旧标题", block);
        Assert.Contains("非 QQ 群聊消息，无对应 QQ 群聊", block);

        // Verify AnswerPresentationBuilder resolves [message_id:mentioned-items] and original message citations cleanly with zero "未核实引用".
        var evidence = new[]
        {
            new AiEvidence("mentioned-items", block, "用户 @ 提及的已有学业事项"),
            new AiEvidence("msg-youth-1", details["msg-youth-1"].FullText, "2026级技术科学试验班通知群 · 辅导员张老师",
                new AiSourceMetadata("2026级技术科学试验班通知群", "辅导员张老师", BaseTime, details["msg-youth-1"].Resources) { GroupId = "90088" })
        };
        var doc = QqAiAssistant.App.Presentation.AnswerPresentationBuilder.Build(
            "该活动来自「2026级技术科学试验班通知群」[message_id:mentioned-items]，由辅导员张老师发布[message_id:msg-youth-1]。",
            evidence);
        var rendered = string.Concat(doc.Sections.SelectMany(s => s.Blocks).SelectMany(b => b.Inlines).Select(i => i.Text));
        Assert.DoesNotContain("未核实引用", rendered);
        Assert.Contains("[1]", rendered);
        Assert.Contains("[2]", rendered);
    }

    [Fact]
    public void CodexCliModelCatalog_ParsesModelsCacheAndAppServerListWithNewGpt62AndFutureModels()
    {
        var cacheJson = Encoding.UTF8.GetBytes("""
            {
              "fetched_at": "2026-11-26T16:26:15Z",
              "models": [
                {
                  "slug": "gpt-6.2-sol",
                  "display_name": "GPT-6.2-Sol",
                  "visibility": "list",
                  "priority": 1,
                  "default_reasoning_level": "low",
                  "context_window": 272000,
                  "max_context_window": 872000,
                  "supported_reasoning_levels": [
                    { "effort": "low" }, { "effort": "medium" }, { "effort": "high" },
                    { "effort": "xhigh" }, { "effort": "max" }, { "effort": "ultra" }
                  ]
                },
                {
                  "slug": "gpt-6.2-astra",
                  "display_name": "GPT-6.2-Astra",
                  "visibility": "list",
                  "priority": 2,
                  "default_reasoning_level": "low",
                  "context_window": 272000,
                  "max_context_window": 872000,
                  "supported_reasoning_levels": [
                    { "effort": "low" }, { "effort": "medium" }, { "effort": "high" }
                  ]
                },
                {
                  "slug": "codex-auto-review",
                  "display_name": "Codex Auto Review",
                  "visibility": "hide",
                  "priority": 3
                }
              ]
            }
            """);

        var parsed = CodexCliModelCatalog.ParseModelsCacheJson(cacheJson, out var fetchedAt);
        Assert.NotNull(fetchedAt);
        Assert.Equal(["gpt-6.2-sol", "gpt-6.2-astra"], parsed.Select(m => m.Id));
        Assert.Equal("GPT-6.2-Sol", parsed[0].DisplayName);
        Assert.Equal(1_000_000, parsed[0].ContextWindow);
        Assert.Equal(["low", "medium", "high", "xhigh", "max"], parsed[0].SupportedReasoningEfforts);

        Assert.True(CodexCliAiClient.IsSupportedModelId("gpt-6.2-sol"));
        Assert.True(CodexCliAiClient.IsSupportedModelId("gpt-6.2-astra"));
        Assert.Equal(1_000_000, HarnessModelContextPolicy.Window("codex", "gpt-6.2-sol"));
        Assert.Equal(["low", "medium", "high", "xhigh", "max"],
            ReasoningEffortPolicy.GetOptions(false, "gpt-6.2-sol").Select(o => o.Value));
        Assert.False(ApiConnection.IsApiModel("gpt-6.2-sol"));

        using var rpcDoc = JsonDocument.Parse("""
            {
              "data": [
                {
                  "id": "gpt-6.3-nova",
                  "model": "gpt-6.3-nova",
                  "displayName": "GPT-6.3 Nova",
                  "hidden": false,
                  "defaultReasoningEffort": "low",
                  "supportedReasoningEfforts": [
                    { "reasoningEffort": "none" }, { "reasoningEffort": "low" }, { "reasoningEffort": "high" }
                  ]
                },
                { "id": "internal-hidden", "model": "internal-hidden", "hidden": true }
              ]
            }
            """);
        var rpcModels = CodexCliModelCatalog.ParseAppServerModelListResult(rpcDoc.RootElement);
        var nova = Assert.Single(rpcModels);
        Assert.Equal("gpt-6.3-nova", nova.Id);
        Assert.Equal("GPT-6.3 Nova", nova.DisplayName);
        Assert.Equal(["none", "low", "high"], nova.SupportedReasoningEfforts);
    }

    [Fact]
    public void ClampDynamicMemoryForRequest_StripsNullBytesAndClampsOversizedUtf8Safely()
    {
        var huge = "正常\0内容" + string.Concat(Enumerable.Repeat("南大🔥背景记忆", 40_000));
        Assert.True(Encoding.UTF8.GetByteCount(huge) > WorkspaceMemoryPrompt.MaximumDynamicUtf8Bytes);

        var clamped = QqAiAssistant.App.ViewModels.MainWindowViewModel.ClampDynamicMemoryForRequest(huge);
        Assert.NotNull(clamped);
        Assert.DoesNotContain('\0', clamped!);
        Assert.True(Encoding.UTF8.GetByteCount(clamped) <= WorkspaceMemoryPrompt.MaximumDynamicUtf8Bytes);
        Assert.EndsWith("（背景内容过长已截断）", clamped, StringComparison.Ordinal);

        // Must pass WorkspaceMemoryPrompt.CaptureDynamic without throwing input_too_large or invalid_input.
        var captured = WorkspaceMemoryPrompt.CaptureDynamic(clamped, code => new LocalAiException(code, code));
        Assert.Equal(clamped, captured);
    }

    [Fact]
    public void BuildRecentPublicUrlsNote_PreservesOrderMovesReusedLinkToLatestTurnAndKeepsFirstAndLastWhenOver24()
    {
        var lines = Enumerable.Range(1, 30)
            .Select(i => $"第 {i} 个网站 https://site{i}.example.com/page")
            .ToArray();
        var turn1 = new QqAiAssistant.App.ViewModels.ChatTurnViewModel(
            "总结", string.Join("\n", lines), string.Empty, string.Empty, "test");
        var turn2 = new QqAiAssistant.App.ViewModels.ChatTurnViewModel(
            "回看第一个", "补充说明 https://site1.example.com/page", string.Empty, string.Empty, "test");

        var note = QqAiAssistant.App.ViewModels.MainWindowViewModel.BuildRecentPublicUrlsNote([turn1, turn2], accountId: null);
        Assert.NotNull(note);
        Assert.Contains("https://site2.example.com/page", note!, StringComparison.Ordinal);
        Assert.Contains("中间省略 6 个链接", note!, StringComparison.Ordinal);
        Assert.Contains("https://site30.example.com/page", note!, StringComparison.Ordinal);
        // site1 reappeared in turn2 so it must now be at the very end ("最后那个网页").
        var index30 = note!.IndexOf("https://site30.example.com/page", StringComparison.Ordinal);
        var index1 = note!.IndexOf("https://site1.example.com/page", StringComparison.Ordinal);
        Assert.True(index1 > index30);
    }

    [Fact]
    public void AiRequestPolicy_AllowsMentionedOnlyRequestWithoutAcademicImagesAndRejectsMisplacedAcademicImages()
    {
        using var image = CreateAsset('a', 1024);
        var badRequest = new AiRequest(LocalAiDefaults.PreferredModelId, "看看这张图和 @事项", [new AiEvidence("mentioned-items", "事项详情", "提及事项")])
        {
            IsAcademicExtraction = false,
            AcademicImages = [image]
        };
        var ex = Assert.Throws<LocalAiException>(() =>
            AiRequestPolicy.ValidateAndCapture(badRequest, _ => true, code => new LocalAiException(code, code)));
        Assert.Equal("invalid_input", ex.Code);

        var goodRequest = new AiRequest(LocalAiDefaults.PreferredModelId, "看看这张图和 @事项", [new AiEvidence("mentioned-items", "事项详情", "提及事项")])
        {
            IsAcademicExtraction = false
        };
        AiRequestPolicy.ValidateAndCapture(goodRequest, _ => true, code => new LocalAiException(code, code));
    }

    [Fact]
    public void ClientPreferences_ParsePreferredCodexModelLastTimeRangeAndPublicWeb_HandlesLegacyAndAllModes()
    {
        var legacyJson = Encoding.UTF8.GetBytes("""{"schema":"qq-ai-client-preferences/v1","autoReceive":true}""");
        Assert.Null(ClientPreferences.ParsePreferredCodexModel(legacyJson));
        Assert.Null(ClientPreferences.ParseLastTimeRange(legacyJson));
        Assert.True(ClientPreferences.ParsePublicWebEnabled(legacyJson));

        var relativeJson = Encoding.UTF8.GetBytes("""
            {
              "schema": "qq-ai-client-preferences/v1",
              "autoReceive": true,
              "preferredCodexModel": "gpt-6-luna",
              "publicWebEnabled": false,
              "lastTimeRange": { "mode": "relative", "lookbackMinutes": 1440, "followNow": true }
            }
            """);
        Assert.Equal("gpt-6-luna", ClientPreferences.ParsePreferredCodexModel(relativeJson));
        Assert.False(ClientPreferences.ParsePublicWebEnabled(relativeJson));
        Assert.Equal(new TimeRangePreference("relative", LookbackMinutes: 1440, FollowNow: true),
            ClientPreferences.ParseLastTimeRange(relativeJson));

        var fixedJson = Encoding.UTF8.GetBytes("""
            {
              "schema": "qq-ai-client-preferences/v1",
              "autoReceive": true,
              "lastTimeRange": {
                "mode": "fixed",
                "startUtc": "2026-11-20T00:00:00Z",
                "endUtc": "2026-11-22T10:30:00Z",
                "followNow": false
              }
            }
            """);
        Assert.Equal(new TimeRangePreference("fixed",
                StartUtc: DateTimeOffset.Parse("2026-11-20T00:00:00Z"),
                EndUtc: DateTimeOffset.Parse("2026-11-22T10:30:00Z"),
                FollowNow: false),
            ClientPreferences.ParseLastTimeRange(fixedJson));

        var presetJson = Encoding.UTF8.GetBytes("""
            {
              "schema": "qq-ai-client-preferences/v1",
              "autoReceive": true,
              "lastTimeRange": { "mode": "preset", "preset": "今天", "followNow": true }
            }
            """);
        Assert.Equal(new TimeRangePreference("preset", Preset: "今天", FollowNow: true),
            ClientPreferences.ParseLastTimeRange(presetJson));

        var invalidJson = Encoding.UTF8.GetBytes("""
            {
              "schema": "qq-ai-client-preferences/v1",
              "autoReceive": true,
              "preferredCodexModel": "bad model with spaces",
              "lastTimeRange": { "mode": "fixed", "startUtc": "2026-11-22T10:00:00Z", "endUtc": "2026-11-20T00:00:00Z", "followNow": false }
            }
            """);
        Assert.Null(ClientPreferences.ParsePreferredCodexModel(invalidJson));
        Assert.Null(ClientPreferences.ParseLastTimeRange(invalidJson));
    }

    [Fact]
    public void TimeRangeViewModel_CaptureAndApplyPreference_PreservesRelativeSliderFixedRangeAndPreset()
    {
        var day1 = new FixedTimeProvider(DateTimeOffset.Parse("2026-11-27T01:15:00Z"));
        var range1 = new QqAiAssistant.App.ViewModels.TimeRangeViewModel(
            day1.GetUtcNow().AddYears(-10), day1.GetUtcNow().AddYears(1),
            day1.GetUtcNow().AddDays(-7), day1.GetUtcNow().AddMinutes(1),
            TimeZoneInfo.Utc, day1, allowSampleFallback: false);
        range1.LastSevenDaysCommand.Execute(null);
        range1.FollowNow = true;

        // 1. User drags left handle to 1 day ago (1440 min) while right handle stays on "现在".
        range1.StartLocalInclusive = day1.GetUtcNow().AddDays(-1);
        Assert.True(range1.FollowNow);
        var relativePref = range1.CapturePreference();
        Assert.Equal(new TimeRangePreference("relative", LookbackMinutes: 1440, FollowNow: true), relativePref);

        // Reopen 3 days later: slider restores at exact 1-day lookback ending at the new "now".
        var day4 = new FixedTimeProvider(DateTimeOffset.Parse("2026-11-30T06:40:00Z"));
        var rangeRestored = new QqAiAssistant.App.ViewModels.TimeRangeViewModel(
            day4.GetUtcNow().AddYears(-10), day4.GetUtcNow().AddYears(1),
            day4.GetUtcNow().AddDays(-7), day4.GetUtcNow().AddMinutes(1),
            TimeZoneInfo.Utc, day4, allowSampleFallback: false);
        rangeRestored.ApplyPreference(relativePref);
        Assert.True(rangeRestored.FollowNow);
        Assert.Equal(day4.GetUtcNow(), rangeRestored.EndUtcExclusive);
        Assert.Equal(1440, Math.Round((rangeRestored.EndUtcExclusive - rangeRestored.StartUtcInclusive).TotalMinutes));

        // 2. User drags right handle away from "现在" to a fixed historical window.
        var fixedStart = DateTimeOffset.Parse("2026-11-20T08:00:00Z");
        var fixedEnd = DateTimeOffset.Parse("2026-11-22T18:30:00Z");
        rangeRestored.SetRange(fixedStart, fixedEnd);
        var fixedPref = rangeRestored.CapturePreference();
        Assert.Equal(new TimeRangePreference("fixed", StartUtc: fixedStart, EndUtc: fixedEnd, FollowNow: false), fixedPref);

        var rangeFixedRestored = new QqAiAssistant.App.ViewModels.TimeRangeViewModel(
            day4.GetUtcNow().AddYears(-10), day4.GetUtcNow().AddYears(1),
            day4.GetUtcNow().AddDays(-7), day4.GetUtcNow().AddMinutes(1),
            TimeZoneInfo.Utc, day4, allowSampleFallback: false);
        rangeFixedRestored.ApplyPreference(fixedPref);
        Assert.False(rangeFixedRestored.FollowNow);
        Assert.Equal(fixedStart, rangeFixedRestored.StartUtcInclusive);
        Assert.Equal(fixedEnd, rangeFixedRestored.EndUtcExclusive);

        // 3. Calendar preset "今天" with FollowNow restores on a new day as today's calendar range.
        rangeFixedRestored.FollowNow = true;
        rangeFixedRestored.TodayCommand.Execute(null);
        var presetPref = rangeFixedRestored.CapturePreference();
        Assert.Equal(new TimeRangePreference("preset", Preset: "今天", FollowNow: true), presetPref);

        var rangePresetRestored = new QqAiAssistant.App.ViewModels.TimeRangeViewModel(
            day4.GetUtcNow().AddYears(-10), day4.GetUtcNow().AddYears(1),
            day4.GetUtcNow().AddDays(-7), day4.GetUtcNow().AddMinutes(1),
            TimeZoneInfo.Utc, day4, allowSampleFallback: false);
        rangePresetRestored.ApplyPreference(presetPref);
        Assert.True(rangePresetRestored.FollowNow);
        Assert.Equal("今天", rangePresetRestored.SelectedPreset);
        Assert.Equal(DateTimeOffset.Parse("2026-11-30T00:00:00Z"), rangePresetRestored.StartUtcInclusive);
        Assert.Equal(day4.GetUtcNow(), rangePresetRestored.EndUtcExclusive);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private static HarnessImageAsset CreateAsset(char hexChar, int bytes)
    {
        var id = new string(hexChar, 64);
        return new HarnessImageAsset(id, "attachment_" + id + "_1", "image/png", new byte[bytes], 512);
    }

    private sealed class StubClient(string answer) : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new AiModel(LocalAiDefaults.PreferredModelId)]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiCompletion(answer, AiCompletionStatus.Completed, "stop"));
    }
}
