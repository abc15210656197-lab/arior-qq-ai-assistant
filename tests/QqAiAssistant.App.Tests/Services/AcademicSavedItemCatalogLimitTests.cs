using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Size limits around the saved-item catalog: expanded items are sent whole, and a reached catalog limit is reported.</summary>
public sealed class AcademicSavedItemCatalogLimitTests
{
    private static readonly AcademicSource Source = new("m1", "g1", "课程群", DateTimeOffset.UnixEpoch);
    private static readonly HashSet<string> Groups = ["g1"];

    [Fact]
    public void An_expanded_item_carries_its_whole_quote_and_details()
    {
        // A long notice: the room for group three is near the end of the quote.
        var evidence = string.Concat(Enumerable.Repeat("第一组至第二组按原安排在仙Ⅱ-201进行实验，请提前十分钟到场签到。", 70)) +
            "第三组改在仙Ⅱ-305。";
        var details = string.Concat(Enumerable.Repeat("携带实验记录本与计算器。", 100));
        Assert.True(evidence.Length > 2_000 && evidence.Length <= 2_400);
        Assert.True(details.Length > 800 && details.Length <= 1_600);
        var item = new AcademicItem("item", new AcademicCandidate("物理实验", AcademicItemKind.Event, evidence, Details: details),
            AcademicItemStatus.Active, [Source]);

        var detail = AcademicWorkflowStore.BuildSavedItemDetail(item, new AcademicNotice(Source, "三组改到下午"), Groups, null);

        Assert.Equal(evidence, detail!.Evidence);
        Assert.Equal(details, detail.Details);
    }

    [Fact]
    public void A_run_whose_catalog_reached_its_limit_says_so_in_the_ledger()
    {
        var notice = new AcademicNotice(Source, "请完成实验报告。") { OmittedCatalogItems = 3 };
        var extracted = new AcademicExtractionResult { ["m1"] = [new AcademicCandidate("实验报告", AcademicItemKind.Task, "请完成实验报告。")] };

        var run = AcademicProcessingLedgerBuilder.BuildSucceeded(AcademicProcessingRunMode.Official, DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow, "g1", "课程群", "model", [notice], extracted);

        var reason = Assert.Single(run.Entries).DecisionReason;
        Assert.StartsWith($"已存事项超过 {AcademicExtractionWire.MaximumSavedItemComparisons} 项，日期最早的 3 项这次未交给模型比对。", reason);

        var quiet = AcademicProcessingLedgerBuilder.BuildSucceeded(AcademicProcessingRunMode.Official, DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow, "g1", "课程群", "model", [notice with { OmittedCatalogItems = 0 }], extracted);
        Assert.DoesNotContain("未交给模型比对", Assert.Single(quiet.Entries).DecisionReason ?? "");
    }
}
