using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QqAiAssistant.App.Services.Attachments;
using Xunit.Abstractions;

namespace QqAiAssistant.App.Tests.Services;

public sealed class WindowsAttachmentOcrTests(ITestOutputHelper output)
{
    [Fact]
    public async Task InstalledWindowsOcrReadsSyntheticImageOrExplicitlyReportsMissingEngine()
    {
        byte[]? png = null; Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                var visual = new DrawingVisual();
                using (var context = visual.RenderOpen())
                {
                    context.DrawRectangle(Brushes.White, null, new Rect(0,0,640,120));
                    context.DrawText(new FormattedText("SYNTHETIC FILE 12345", CultureInfo.GetCultureInfo("en-US"),
                        FlowDirection.LeftToRight, new Typeface("Arial"), 36, Brushes.Black, 1), new Point(20,32));
                }
                var bitmap = new RenderTargetBitmap(640,120,96,96,PixelFormats.Pbgra32); bitmap.Render(visual);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = new MemoryStream(); encoder.Save(stream); png = stream.ToArray();
            }
            catch (Exception exception) { error = exception; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        Assert.Null(error); Assert.NotNull(png);
        var available = global::Windows.Media.Ocr.OcrEngine.TryCreateFromUserProfileLanguages() is not null;
        var text = await new WindowsAttachmentOcr().ReadImageTextAsync(png);
        output.WriteLine(available ? "Synthetic Windows OCR engine available." : "Windows OCR engine missing; attachment UI must retain unread status.");
        if (available) Assert.Contains("12345", text ?? string.Empty);
        else Assert.Null(text);
    }
}
