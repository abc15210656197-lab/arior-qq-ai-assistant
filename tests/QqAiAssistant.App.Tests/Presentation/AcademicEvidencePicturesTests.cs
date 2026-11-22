using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

/// <summary>Synthetic items and a synthetic picture only; no archive, download or real message.</summary>
public sealed class AcademicEvidencePicturesTests
{
    private static readonly AcademicSource Slide = new("slide", "group", "合成课程群", new DateTimeOffset(2026, 11, 21, 2, 0, 0, TimeSpan.Zero));

    [Fact]
    public void A_picture_only_message_shows_its_picture_and_folds_the_recognized_text_and_the_repeated_time_quote() => InSta(() =>
    {
        var item = new AcademicItem("item", new("Homework 3", AcademicItemKind.Task, "H 引〕 ework 3", Date: new DateOnly(2026, 11, 26),
            ScheduleEvidence: new AcademicScheduleEvidence(Slide, "H 引〕 ework 3")), AcademicItemStatus.Active, [Slide]);
        var row = new AcademicDrawer.AcademicDrawerRow(item, null);
        var pictures = Assert.IsType<AcademicEvidencePictures>(row.Pictures);
        Assert.True(pictures.ShowsText);
        Assert.True(row.ScheduleTextVisible);
        var changed = new List<string?>();
        row.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        pictures.Apply(new AcademicEvidenceImages([Jpeg()], ImageOnly: true, null));

        Assert.Single(pictures.Images);
        Assert.True(pictures.HidesText);
        Assert.False(row.ScheduleTextVisible);
        Assert.True(row.ScheduleShownByPicture);
        Assert.Contains(nameof(row.ScheduleTextVisible), changed);
    });

    [Fact]
    public void A_message_with_its_own_text_keeps_the_text_beside_its_pictures_and_an_unreadable_picture_leaves_a_notice() => InSta(() =>
    {
        var pictures = new AcademicEvidencePictures(Slide);

        pictures.Apply(new AcademicEvidenceImages([Jpeg(), [1, 2, 3]], ImageOnly: false, "原图暂时无法读取，可打开 QQ 原消息查看。"));

        Assert.Single(pictures.Images);
        Assert.True(pictures.ShowsText);
        Assert.True(pictures.HasNotice);
    });

    private static byte[] Jpeg()
    {
        var card = new Border { Width = 40, Height = 20, Background = Brushes.White };
        card.Measure(new Size(40, 20));
        card.Arrange(new Rect(0, 0, 40, 20));
        var bitmap = new RenderTargetBitmap(40, 20, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(card);
        var encoder = new JpegBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static void InSta(Action action)
    {
        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() => { try { action(); } catch (Exception failure) { error = ExceptionDispatchInfo.Capture(failure); } })
            { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        error?.Throw();
    }
}
