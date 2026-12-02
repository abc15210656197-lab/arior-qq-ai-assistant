using System.Windows;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Presentation;

internal partial class ModelMonitorDetails
{
    internal static bool OffersAcademicRuleSettings(ModelActivityMaterial? material) =>
        material is not null && material.Purpose != ModelMaterialPurpose.TaskInstructions;

    internal static string ScheduleOrCatalogActionLabel(ModelActivityMaterial? material) =>
        material?.Purpose == ModelMaterialPurpose.ScheduleBackground ? "查看课表与已有安排" : "打开学业事项总览";

    private void ConfigureRulesMaterialAction(ModelActivityMaterial? material)
    {
        if (!OffersAcademicRuleSettings(material))
        {
            MaterialJumpActionButton.Visibility = Visibility.Collapsed;
            MaterialJumpActionButton.Tag = null;
            return;
        }
        ConfigureMaterialJumpAction("打开学业整理规则与设置", null, _owner.CanOpenAcademicSettings,
            "跳转到设置 · 学业整理页面", _owner.OpenAcademicSettingsFromMaterial);
    }
}
