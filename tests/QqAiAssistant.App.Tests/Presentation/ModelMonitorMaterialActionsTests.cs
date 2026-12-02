using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class ModelMonitorMaterialActionsTests
{
    [Fact]
    public void MainChatTaskInstructionsDoNotOfferUnrelatedAcademicSettings()
    {
        var material = new ModelActivityMaterial(ModelMaterialKind.Rules, "任务说明", "任务说明", 100, 1, 1, "合成任务")
            { Purpose = ModelMaterialPurpose.TaskInstructions };
        Assert.False(ModelMonitorDetails.OffersAcademicRuleSettings(material));
        Assert.True(ModelMonitorDetails.OffersAcademicRuleSettings(material with { Purpose = ModelMaterialPurpose.Standard }));
    }

    [Fact]
    public void ScheduleBackgroundDoesNotPretendToBeACatalogNavigation()
    {
        var material = new ModelActivityMaterial(ModelMaterialKind.Dedup, "日程背景", "日程背景", 100, 0, 1, "合成背景")
            { Purpose = ModelMaterialPurpose.ScheduleBackground };
        Assert.Equal("查看课表与已有安排", ModelMonitorDetails.ScheduleOrCatalogActionLabel(material));
        Assert.Equal("打开学业事项总览", ModelMonitorDetails.ScheduleOrCatalogActionLabel(material with { Purpose = ModelMaterialPurpose.Standard }));
    }
}
