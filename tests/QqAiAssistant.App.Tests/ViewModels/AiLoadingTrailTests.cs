using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class AiLoadingTrailTests
{
    [Fact]
    public void PlaceholderIsReplacedCleanlyAndCompletedStepsFadeProgressivelyWithConnectorLines()
    {
        var nowMs = 0L;
        var trail = new AiLoadingTrail(() => nowMs, (start, end) => TimeSpan.FromMilliseconds(end - start));

        trail.Reset("正在准备本次请求");
        var placeholder = Assert.Single(trail.Steps);
        Assert.True(placeholder.IsActive);
        Assert.False(placeholder.ShowTopLine);
        Assert.False(placeholder.ShowBottomLine);
        Assert.True(placeholder.ShowActiveTail);

        // First real step replaces the transient placeholder rather than leaving it behind.
        nowMs = 50;
        trail.EnterStep("memory", AiLoadingStepKind.Memory, "正在载入个人背景…", "已载入个人资料与群聊知识背景");
        trail.CompleteStep("memory", elapsedOverride: TimeSpan.Zero);

        nowMs = 100;
        trail.EnterStep("sync", AiLoadingStepKind.Sync, "正在发送前补查…", "已完成发送前补查");
        nowMs = 1_600;
        trail.EnterStep("media", AiLoadingStepKind.Media, "正在准备图片和文件…", "已准备 4 张图片");
        nowMs = 3_400;
        trail.EnterStep("read", AiLoadingStepKind.Read, "正在并发阅读 3 个分段…", "已完成 3 个分段阅读", "已处理 0/120");
        // Repeated streaming updates on the same step key update in place without adding rows.
        trail.EnterStep("read", AiLoadingStepKind.Read, "正在并发阅读 3 个分段…", "已完成 3 个分段阅读", "已处理 60/120 · 已收 900 字符");

        Assert.Equal(4, trail.Steps.Count);
        Assert.DoesNotContain(trail.Steps, step => step.Key == "placeholder");

        // Verify progressive fading from oldest completed -> active.
        Assert.Equal(0.45, trail.Steps[0].StepOpacity);
        Assert.Equal(0.58, trail.Steps[1].StepOpacity);
        Assert.Equal(0.74, trail.Steps[2].StepOpacity);
        Assert.Equal(1.0, trail.Steps[3].StepOpacity);

        // Verify rail connectors & fading active tail.
        Assert.False(trail.Steps[0].ShowTopLine);
        Assert.True(trail.Steps[0].ShowBottomLine);
        Assert.False(trail.Steps[0].ShowActiveTail);

        Assert.True(trail.Steps[1].ShowTopLine);
        Assert.True(trail.Steps[1].ShowBottomLine);
        Assert.Equal("1.5s", trail.Steps[1].ElapsedText);
        Assert.Equal("  ·  1.5s", trail.Steps[1].ElapsedBadge);

        Assert.True(trail.Steps[2].ShowTopLine);
        Assert.True(trail.Steps[2].ShowBottomLine);
        Assert.Equal("1.8s", trail.Steps[2].ElapsedText);

        Assert.True(trail.Steps[3].IsActive);
        Assert.True(trail.Steps[3].ShowTopLine);
        Assert.False(trail.Steps[3].ShowBottomLine);
        Assert.True(trail.Steps[3].ShowActiveTail);
        Assert.Equal("已处理 60/120 · 已收 900 字符", trail.Steps[3].Detail);
        Assert.Empty(trail.Steps[3].ElapsedBadge);
    }

    [Fact]
    public void MediaStepStaysActiveWhileReadStepsAdvanceAndCanFinishIndependently()
    {
        var trail = new AiLoadingTrail();
        var media = trail.EnterStep("media", AiLoadingStepKind.Media, "正在扫描", "准备未完成", keepActive: true);
        media.MediaProgressText = "已处理 1/2";
        trail.EnterStep("plan", AiLoadingStepKind.Plan, "正在准备首段", "首段就绪");
        trail.CompleteStep("plan");
        var reading = trail.EnterStep("read", AiLoadingStepKind.Read, "已派发首段", "已结束");

        Assert.True(media.IsActive);
        Assert.Equal("已处理 1/2", media.MediaProgressText);
        Assert.True(reading.IsActive);

        trail.CompleteStep("media", "准备结束", "已就绪 2 张图片");

        Assert.True(reading.IsActive);
        Assert.True(media.IsCompleted);
        Assert.Empty(media.MediaProgressText);
        Assert.Equal("已就绪 2 张图片", media.Detail);
    }

    [Fact]
    public void EveryStepKindHasAFrozenVectorIconGeometry()
    {
        var trail = new AiLoadingTrail();
        foreach (var kind in Enum.GetValues<AiLoadingStepKind>())
        {
            trail.Reset();
            trail.EnterStep("k-" + kind, kind, "进行中", "已完成");
            var geometry = Assert.Single(trail.Steps).IconGeometry;
            Assert.NotNull(geometry);
            Assert.True(geometry.IsFrozen);
        }
    }

    [Fact]
    public void SubHundredMillisecondElapsedIsOmittedAndMinuteDurationsFormatInChinese()
    {
        Assert.Equal(string.Empty, AiLoadingTrail.FormatElapsed(TimeSpan.FromMilliseconds(40)));
        Assert.Equal("0.2s", AiLoadingTrail.FormatElapsed(TimeSpan.FromMilliseconds(200)));
        Assert.Equal("1分08秒", AiLoadingTrail.FormatElapsed(TimeSpan.FromSeconds(68)));
    }
}
