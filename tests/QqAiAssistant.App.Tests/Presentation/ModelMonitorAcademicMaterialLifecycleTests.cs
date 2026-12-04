using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class ModelMonitorAcademicMaterialLifecycleTests
{
    [Fact]
    public void Orbit_retains_current_batch_categories_without_attributing_them_to_text_only_review()
    {
        var start = DateTimeOffset.UnixEpoch;
        var orbit = new ModelMonitorView.AcademicMaterialOrbit();
        var preparing = Batch(start, mediaCount: 1);
        var image = new ModelActivityMaterial(ModelMaterialKind.Images, "图片附件", "图片与文件附件", 512, 1, 20,
            "图片数据", "图片随本次请求发送。")
        {
            ImageSourceGroups = [new("group", "测试群", ["message"])]
        };
        var extraction = Call(start.AddSeconds(1), image);
        var review = Call(start.AddSeconds(2), new ModelActivityMaterial(ModelMaterialKind.Rules, "整理说明", "整理说明与规则",
            100, 1, 100, "复核指令", "当前请求用途")) with { CallKind = TokenAuditCallKind.AcademicScheduleReview };

        var initial = orbit.Update(preparing, []);
        Assert.False(Images(initial).IsRetainedForWorkflow);
        orbit.Update(preparing, [extraction]);
        Assert.Same(image, Images(orbit.ForCall(extraction)));

        // A later progress snapshot may expose a different, capped preview.
        var reviewStage = Batch(start, mediaCount: 0);
        Assert.True(Images(orbit.Update(reviewStage, [])).IsRetainedForWorkflow);
        orbit.Update(reviewStage, [review]);
        var visual = orbit.ForCall(review);
        Assert.Equal(initial.Select(material => material.Kind).Order(), visual.Select(material => material.Kind).Order());
        var retained = Images(visual);
        Assert.True(retained.IsRetainedForWorkflow);
        Assert.Equal(0, retained.Bytes);
        Assert.Equal(0, retained.SharePercent);
        Assert.Empty(retained.ImageSourceGroups);
        Assert.DoesNotContain(review.Materials, material => material.Kind == ModelMaterialKind.Images);

        // A new batch may replace a live snapshot without the monitor ever rendering an idle frame.
        var next = Batch(start.AddSeconds(3), mediaCount: 0);
        var unrelated = Call(start.AddSeconds(4), image) with { CallKind = TokenAuditCallKind.ChatAcademicImport };
        Assert.DoesNotContain(orbit.Update(next, [extraction, unrelated]), material => material.Kind == ModelMaterialKind.Images);
        Assert.Empty(orbit.Update(null, []));
    }

    [Fact]
    public void Orbit_keeps_categories_first_observed_in_an_actual_request()
    {
        var start = DateTimeOffset.UnixEpoch;
        var orbit = new ModelMonitorView.AcademicMaterialOrbit();
        var live = Batch(start, mediaCount: 0);
        var image = new ModelActivityMaterial(ModelMaterialKind.Images, "图片附件", "图片与文件附件", 512, 1, 20, "", "");

        Assert.DoesNotContain(orbit.Update(live, []), material => material.Kind == ModelMaterialKind.Images);
        // The activity hub may publish the first image-bearing call after it has already completed.
        var extraction = Call(start, image) with { Outcome = ModelCallOutcome.Succeeded, FinishedAtUtc = start };
        Assert.True(Images(orbit.Update(live, [extraction])).IsRetainedForWorkflow);
        Assert.True(Images(orbit.Update(live, [])).IsRetainedForWorkflow);
    }

    private static AcademicProcessingLiveState Batch(DateTimeOffset start, int mediaCount) =>
        new(true, "测试群", "准备", start, 0, [])
        {
            ActiveMessages = [new("message", "group", "测试群", start, null, "消息", mediaCount)]
        };

    private static ModelActivityCallSnapshot Call(DateTimeOffset start, params ModelActivityMaterial[] materials) =>
        new(Guid.NewGuid().ToString(), ModelPlanetKind.Academic, TokenAuditProvider.CodexCli, TokenAuditCallKind.AcademicOfficial,
            "学业整理", "", "模型", null, start, null, ModelCallOutcome.Running, "模型处理", 1,
            materials.Sum(material => material.Bytes), materials, "", "", null, null, null, null);

    private static ModelActivityMaterial Images(IReadOnlyList<ModelActivityMaterial> materials) =>
        Assert.Single(materials, material => material.Kind == ModelMaterialKind.Images);
}
