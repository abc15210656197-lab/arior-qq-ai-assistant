using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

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
        Assert.False(entry.IsOtherGroup);

        var details = store.ResolveSavedItemDetails(attachedNotice, [manual.Id], authorized, out var rejectedCount);
        Assert.Equal(0, rejectedCount);
        var detail = Assert.Single(details);
        Assert.Equal(manual.Id, detail.ItemId);
        Assert.True(detail.IsOfficial);
        Assert.Equal("图书馆三楼", detail.Location);

        // Model matches the manual item and reports a conflicting time + venue:
        // must attach the source and create conflict proposals WITHOUT silently overwriting the manual schedule.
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
        Assert.NotNull(merged.Value.ScheduleProposals);
        Assert.Contains(merged.Value.ScheduleProposals.Value, p => p.Time == new TimeOnly(16, 0));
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
        var mentionBlock = AcademicChatImportService.BuildMentionContextBlock([mentionItem]);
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
