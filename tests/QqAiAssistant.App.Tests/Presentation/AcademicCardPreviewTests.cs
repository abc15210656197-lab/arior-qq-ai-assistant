using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed partial class GroupMemoryManagementRenderTests
{
    /// <summary>
    /// Opt-in visual check (QQAI_CARD_PREVIEW=1): renders a synthetic multi-update registration card, folded and
    /// with its sessions listed, to PNG files under D:\Temp\qqdiag\captures. No archive or user data is read.
    /// </summary>
    [Fact]
    public void MultiUpdateRegistrationCardPreview() => host.Run(() =>
    {
        if (Environment.GetEnvironmentVariable("QQAI_CARD_PREVIEW") != "1") return;
        var now = DateTimeOffset.UtcNow;
        var today = AcademicScheduleClock.BeijingNow(now).Today;
        var first = new AcademicSource("m-first", "workshop", "AI 技能提升工作坊【2026-2027学年】", now.AddDays(-6));
        var latest = first with { MessageId = "m-latest", SentAtUtc = now.AddHours(-2) };
        var evidence = new AcademicScheduleEvidence(first, "11:00–12:00");
        string[] rooms = ["新教-202", "新教-203", "新教-204", "新教-301", "新教-304", "新教-302"];
        string[] topics = ["怎么用AI做PPT？", "Agent到底是什么：以Deepseek Harness为例", "给收藏夹装上一个大脑：零安装把小红书收藏变成AI知识库",
            "AI加速发展的今天，我们如何学习？", "AI如何帮我们搭起空中楼阁：0基础进入全新领域", "Where Are They Now? 搭建自己的交互式校友圈网站"];
        var sessions = rooms.Select((room, index) => new AcademicRegistrationSession(today.AddDays(1), new(11, 0), new(12, 0), room, null, evidence)
            { Title = topics[index] })
            .Append(new AcademicRegistrationSession(today.AddDays(1), new(14, 0), new(15, 0), "新教-202", null, evidence)
                { Title = "Personal Info Processor：夺回你的注意力" }).ToArray();
        var value = new AcademicCandidate("第三期“AI技能提升工作坊”报名", AcademicItemKind.Task, "报名截止原文",
            Date: today.AddDays(-2), Time: new(17, 0), DateRole: AcademicDateRole.Deadline,
            Details: "自愿报名，采用报名加互选模式。报名者须先完成所选讲题的课前任务并提交材料；讲师团队筛选参与者，入选结果于11月27日公布。报名及查询：南大表格")
        {
            Registration = new("AI技能提升工作坊") { Sessions = [.. sessions] }
        };
        var revision = new AcademicRevision(value with { Details = "自愿报名，采用报名加互选模式。" }, first, now.AddHours(-2))
        {
            FollowUp = new AcademicSourceFollowUp(new(first, "报名原文"), new(latest, "下午场需在阿里云完成学生认证"),
                "在阿里云完成学生认证，并带电脑、准备项目产品。要求面向当天在新教202参加下午活动的同学。", null)
        };
        var item = new AcademicItem("workshop", value, AcademicItemStatus.Active, [first, latest], PreviousValues: [revision])
        {
            Disposition = AcademicItemDisposition.Pending
        };
        var snapshot = new AcademicWorkflowSnapshot(true, now, [first.GroupId], [item], 0, 0, true, true, null, 1);
        var drawer = new AcademicDrawer(new SyntheticSource(snapshot, []));
        try
        {
            AsInApplication(() =>
            {
                var agenda = Assert.IsType<ToggleButton>(drawer.FindName("AllAgendaTab"));
                agenda.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, agenda));
                Layout(drawer, 820, 900);
                Capture(drawer, "card-folded.png");
                var list = Assert.IsType<ListBox>(drawer.FindName("ItemList"));
                Assert.False(Assert.Single(list.Items.OfType<AcademicDrawer.AcademicDrawerRow>()).CardDetailsCanExpand);
                Layout(drawer, 560, 900);
                Capture(drawer, "card-narrow.png");
                Assert.True(Assert.Single(list.Items.OfType<AcademicDrawer.AcademicDrawerRow>()).CardDetailsCanExpand);
                Assert.Single(list.Items.OfType<AcademicDrawer.AcademicDrawerRow>()).IsSessionListExpanded = true;
                Layout(drawer, 820, 900);
                Capture(drawer, "card-sessions.png");
            });
        }
        finally { drawer.Detach(); }
    });

    private static void Capture(FrameworkElement frame, string name)
    {
        var folder = @"D:\Temp\qqdiag\captures";
        Directory.CreateDirectory(folder);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(frame.ActualWidth), (int)Math.Ceiling(frame.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(frame);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = new FileStream(Path.Combine(folder, name), FileMode.Create, FileAccess.Write);
        encoder.Save(output);
    }
}
