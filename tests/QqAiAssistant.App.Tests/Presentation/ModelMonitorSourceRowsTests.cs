using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class ModelMonitorSourceRowsTests
{
    [Fact]
    public void Concurrent_batches_keep_distinct_group_ids_and_archive_message_ids_after_completion()
    {
        var hub = new ModelActivityHub();
        var academic = new AiRequest("test", "学业整理",
        [
            new("m1", "第一条原消息") { QqMessageSources = [new("group-a", "同名群", "original-1")] },
            new("m2", "同条原消息的另一段") { QqMessageSources = [new("group-a", "同名群", "original-1")] },
            new("m3", "另一条原消息") { QqMessageSources = [new("group-a", "同名群", "original-2")] },
            new("m4", "另一群的消息") { QqMessageSources = [new("group-b", "同名群", "original-1")] },
            new("m5", "混合材料内的文本", "并非真实来源 · 发件人")
        ]) { IsAcademicExtraction = true };
        var chat = new AiRequest("test", "主对话",
        [
            new("archive-id", "归档原文", Metadata: Metadata("group-c", "独立批次"))
        ]);

        using var first = Begin(hub, academic);
        using var second = Begin(hub, chat);
        var active = hub.GetSnapshot().ActiveCalls;
        var firstMaterial = SourceMaterial(active.Single(call => call.CallId == first.CallId));
        Assert.Equal(3, firstMaterial.Count);
        Assert.Collection(firstMaterial.QqMessageGroups,
            group =>
            {
                Assert.Equal("group-a", group.GroupId);
                Assert.Equal("同名群", group.GroupName);
                Assert.Equal(["original-1", "original-2"], group.MessageIds);
            },
            group =>
            {
                Assert.Equal("group-b", group.GroupId);
                Assert.Equal("同名群", group.GroupName);
                Assert.Equal(["original-1"], group.MessageIds);
            });
        Assert.DoesNotContain("并非真实来源", firstMaterial.EffectivePlainSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("第一条原消息", firstMaterial.EffectivePlainSummary, StringComparison.Ordinal);

        var secondGroup = Assert.Single(SourceMaterial(active.Single(call => call.CallId == second.CallId)).QqMessageGroups);
        Assert.Equal("group-c", secondGroup.GroupId);
        Assert.Equal(["archive-id"], secondGroup.MessageIds);

        first.CompleteSucceeded(new AiCompletion("完成", AiCompletionStatus.Completed, "stop"));
        var completed = hub.GetSnapshot();
        Assert.Equal(second.CallId, Assert.Single(completed.ActiveCalls).CallId);
        Assert.Same(firstMaterial, SourceMaterial(Assert.Single(completed.RecentCalls)));
    }

    [Fact]
    public void Unregistered_and_derived_material_are_not_attributed_to_Qq_archive()
    {
        var hub = new ModelActivityHub();
        var summary = new AiRequest("test", "整合",
        [
            new("alias", "一份派生摘要", "可能是群名 · 某人", Metadata("group-a", "真实群名")),
            new("other-alias", "示例内容", "{\"group_id\":\"group-b\",\"message_id\":\"invented\"}")
        ], AiEvidenceKind.DerivedSummary) { AcademicGroupName = "仅凭名字无法定位的群" };
        using var call = Begin(hub, summary);

        Assert.DoesNotContain(Assert.Single(hub.GetSnapshot().ActiveCalls).Materials,
            material => material.Kind == ModelMaterialKind.QqMessages);
    }

    [Fact]
    public void Memory_feedback_can_refer_to_multiple_originals_without_counting_saved_paragraphs()
    {
        var hub = new ModelActivityHub();
        var request = new AiRequest("test", "记忆学习",
        [
            new("r1", "引用的两条 QQ 原消息")
            {
                QqMessageSources = [new("group-a", "甲群", "old-1"), new("group-b", "乙群", "new-1")]
            },
            new("r2", "旧群记忆正文", "{\"record_scope\":\"previous_memory\"}"),
            new("r3", "刚才记录里已经出现的原消息") { QqMessageSources = [new("group-b", "乙群", "new-1")] }
        ]) { IsAcademicMemoryLearning = true };
        using var call = Begin(hub, request);

        var material = SourceMaterial(Assert.Single(hub.GetSnapshot().ActiveCalls));
        Assert.Equal(2, material.Count);
        Assert.Equal(["old-1", "new-1"], material.QqMessageGroups.SelectMany(group => group.MessageIds));
        Assert.DoesNotContain("旧群记忆正文", material.EffectivePlainSummary, StringComparison.Ordinal);
    }

    [Fact]
    public void Merged_active_material_preserves_navigation_for_every_group_and_deduplicates_across_calls()
    {
        var groups = ModelActivityHub.MergeQqMessageGroups(
        [
            new("group-a", "甲群", ["1", "2"]),
            new("group-b", "乙群", ["1"]),
            new("group-a", "甲群", ["2", "3"])
        ]);

        Assert.Equal(["group-a", "group-b"], groups.Select(group => group.GroupId));
        Assert.Equal(["1", "2", "3"], groups[0].MessageIds);
        Assert.Equal(["1"], groups[1].MessageIds);
    }

    internal static void AssertQqGroupRowIsReadable(FrameworkElement row)
    {
        var group = Assert.IsType<ModelActivityQqMessageGroup>(row.Tag);
        var labels = Labels(Assert.IsType<Button>(row)).ToArray();
        var name = Assert.Single(labels, label => label.Text == group.GroupName);
        var count = Assert.Single(labels, label => label.Text == $"{group.MessageCount:N0} 条");
        Assert.True(name.IsVisible);
        Assert.True(name.ActualWidth > 0);
        var ink = Assert.IsType<SolidColorBrush>(name.Foreground).Color;
        Assert.True(ink.A == 255 && ink.R < 160 && ink.G < 140 && ink.B < 140);
        Assert.True(count.IsVisible);
    }

    internal static void ActivateAtLabel(Window window, Button row, string label)
    {
        var text = Assert.Single(Labels(row), element => element.Text == label);
        var point = text.TranslatePoint(new Point(4, text.ActualHeight / 2), window);
        var hit = window.InputHitTest(point) as DependencyObject;
        while (hit is not null && hit is not Button)
            hit = hit is FrameworkContentElement content ? content.Parent : VisualTreeHelper.GetParent(hit);
        var target = Assert.IsType<Button>(hit);
        Assert.Same(row, target);
        ((IInvokeProvider)new ButtonAutomationPeer(target)).Invoke();
    }

    private static IEnumerable<TextBlock> Labels(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBlock label) yield return label;
            else foreach (var nested in Labels(child)) yield return nested;
        }
    }

    private static AiSourceMetadata Metadata(string groupId, string groupName) =>
        new(groupName, "发件人", DateTimeOffset.UnixEpoch, []) { GroupId = groupId };

    private static ModelActivityLease Begin(ModelActivityHub hub, AiRequest request) =>
        hub.BeginCall(TokenAuditProvider.CodexCli, request, request.ModelId, null,
            800, 400, 200, null, false, false, CancellationToken.None, out _);

    private static ModelActivityMaterial SourceMaterial(ModelActivityCallSnapshot call) =>
        Assert.Single(call.Materials, material => material.Kind == ModelMaterialKind.QqMessages);
}
