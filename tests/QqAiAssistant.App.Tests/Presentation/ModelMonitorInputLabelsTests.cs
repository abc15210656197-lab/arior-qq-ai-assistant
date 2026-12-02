using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class ModelMonitorInputLabelsTests
{
    private const string Schedule = "user_academic_schedule 是本机学业日程\n{\"kind\":\"timetable_course\",\"course\":\"微积分\"}\n";

    [Theory]
    [InlineData((int)FullReadResponseKind.Findings, false, "阅读要求", "群消息阅读与回答要求")]
    [InlineData((int)FullReadResponseKind.EvidenceReview, false, "阅读要求", "群消息阅读与回答要求")]
    [InlineData((int)FullReadResponseKind.Arrangement, false, "阅读要求", "群消息阅读与回答要求")]
    [InlineData((int)FullReadResponseKind.None, true, "阅读要求", "群消息阅读与回答要求")]
    [InlineData((int)FullReadResponseKind.None, false, "回答要求", "本轮回答要求")]
    public void Chat_materials_are_named_for_the_current_request(
        int responseKind, bool quoteRepair, string shortRulesName, string fullRulesName)
    {
        var hub = new ModelActivityHub();
        var request = new AiRequest("test", "根据选中的消息回答这个问题", [])
        {
            FullReadResponse = (FullReadResponseKind)responseKind,
            QuoteRepairTargets = quoteRepair ? [new("key", "m1", "整理所得", "引用片段")] : [],
            DynamicContextMemory = Schedule
        };

        using var call = Begin(hub, request);
        var materials = Assert.Single(hub.GetSnapshot().ActiveCalls).Materials;
        var rules = Assert.Single(materials, item => item.Kind == ModelMaterialKind.Rules);
        Assert.Equal(shortRulesName, rules.ShortName);
        Assert.Equal(fullRulesName, rules.FullName);
        var schedule = Assert.Single(materials, item => item.Kind == ModelMaterialKind.Dedup);
        Assert.Equal("课表日程", schedule.ShortName);
        Assert.Equal("课表与日程", schedule.FullName);
        Assert.DoesNotContain("查重", schedule.EffectivePlainSummary, StringComparison.Ordinal);
        Assert.Contains("课表与日程", schedule.PreviewText, StringComparison.Ordinal);
    }

    internal static void AssertSharedMaterialDetailUsesTheSelectedCallsMaterialName()
    {
        var hub = new ModelActivityHub();
        using var chat = Begin(hub, new AiRequest("test", "整理已选消息", [])
        {
            FullReadResponse = FullReadResponseKind.Findings,
            DynamicContextMemory = Schedule
        });
        using var academic = Begin(hub, new AiRequest("test", "整理学业事项", [])
        {
            IsAcademicExtraction = true,
            AcademicExistingItems = [new("m1", "item-1", "m0", "已有作业", "Task", "微积分", null, null)]
        });
        var monitor = new ModelMonitorView();
        var window = new Window
        {
            Content = monitor, Width = 900, Height = 600, WindowStyle = WindowStyle.None,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000,
            ShowInTaskbar = false, ShowActivated = false
        };
        try
        {
            monitor.Configure(hub, null, null);
            window.Show();
            Assert.True(monitor.IsVisible);
            var detail = monitor.OpenDetail(new MonitorSelection(MonitorSelectionKind.Material, Material: ModelMaterialKind.Dedup));
            var title = Assert.IsType<TextBlock>(detail.FindName("FocusTitleText"));
            var picker = Assert.IsType<WrapPanel>(detail.FindName("MaterialAttributionPicker"));
            var dedupList = Assert.IsType<StackPanel>(detail.FindName("MaterialDedupItemsHost"));

            Assert.Equal("课表与日程", title.Text);
            Assert.Equal(Visibility.Collapsed, dedupList.Visibility);
            FindChoice("查重清单").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal("已建事项查重清单", title.Text);
            Assert.Equal(Visibility.Visible, dedupList.Visibility);
            FindChoice("课表日程").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal("课表与日程", title.Text);
            Assert.Equal(Visibility.Collapsed, dedupList.Visibility);

            Button FindChoice(string label) => Assert.Single(picker.Children.OfType<Button>(),
                button => Assert.IsType<string>(button.Content).Contains(label, StringComparison.Ordinal));
        }
        finally
        {
            monitor.Detach();
            window.Close();
        }
    }

    private static ModelActivityLease Begin(ModelActivityHub hub, AiRequest request) =>
        hub.BeginCall(TokenAuditProvider.CodexCli, request, request.ModelId, null,
            1_000, 450, 200, null, false, true, CancellationToken.None, out _);
}
