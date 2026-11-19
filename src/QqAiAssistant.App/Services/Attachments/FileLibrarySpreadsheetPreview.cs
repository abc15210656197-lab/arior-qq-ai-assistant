using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace QqAiAssistant.App.Services.Attachments;

/// <summary>A small real-cell preview. It never starts Excel, recalculates formulas or resolves external content.</summary>
internal static class FileLibrarySpreadsheetPreview
{
    internal const int PixelWidth = 600;
    internal const int PixelHeight = 240;

    internal static BitmapSource? Read(Stream source, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source);
        token.ThrowIfCancellationRequested();
        if (!source.CanRead || !source.CanSeek) return null;
        try
        {
            var preview = LocalAttachmentParser.ReadSpreadsheetPreview(source, token);
            return preview is null ? null : Render(preview, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    private static BitmapSource Render(LocalAttachmentParser.SpreadsheetPreviewData preview, CancellationToken token)
    {
        const double titleHeight = 28, columnHeaderHeight = 24, rowHeaderWidth = 30, rowHeight = 32;
        const double cellWidth = (PixelWidth - rowHeaderWidth) / 6;
        var header = Brush(0xEC, 0xF3, 0xEE);
        var grid = new Pen(Brush(0xD9, 0xE2, 0xDC), 1);
        var textBrush = Brush(0x2F, 0x3C, 0x34);
        var muted = Brush(0x65, 0x72, 0x69);
        var typeface = new Typeface("Microsoft YaHei UI");
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, PixelWidth, PixelHeight));
            drawing.DrawRectangle(header, null, new Rect(0, 0, PixelWidth, titleHeight + columnHeaderHeight));
            drawing.DrawRectangle(header, null, new Rect(0, titleHeight + columnHeaderHeight, rowHeaderWidth, rowHeight * 5));
            DrawText(preview.Name, new Rect(8, 2, PixelWidth - 16, titleHeight - 4), 14, textBrush);
            for (var column = 0; column < 6; column++)
            {
                DrawText(((char)('A' + column)).ToString(),
                    new Rect(rowHeaderWidth + column * cellWidth, titleHeight, cellWidth, columnHeaderHeight), 12, muted);
                for (var row = 0; row < 5; row++)
                {
                    token.ThrowIfCancellationRequested();
                    DrawText(preview.Cells[row, column], new Rect(rowHeaderWidth + column * cellWidth,
                        titleHeight + columnHeaderHeight + row * rowHeight, cellWidth, rowHeight), 12, textBrush);
                }
            }
            for (var row = 0; row < 5; row++)
                DrawText((row + 1).ToString(CultureInfo.InvariantCulture),
                    new Rect(0, titleHeight + columnHeaderHeight + row * rowHeight, rowHeaderWidth, rowHeight), 12, muted);
            for (var column = 0; column <= 6; column++)
            {
                var x = rowHeaderWidth + column * cellWidth;
                drawing.DrawLine(grid, new Point(x, titleHeight), new Point(x, titleHeight + columnHeaderHeight + rowHeight * 5));
            }
            drawing.DrawLine(grid, new Point(0, titleHeight), new Point(PixelWidth, titleHeight));
            for (var row = 0; row <= 5; row++)
            {
                var y = titleHeight + columnHeaderHeight + row * rowHeight;
                drawing.DrawLine(grid, new Point(0, y), new Point(PixelWidth, y));
            }
            DrawText("A1:F5 · 存储值预览", new Rect(8, 214, PixelWidth - 16, 24), 11, muted);

            void DrawText(string value, Rect bounds, double size, Brush brush)
            {
                // Limit shaping work as well as pixels; this truncation affects only the thumbnail.
                var length = Math.Min(value.Length, 192);
                if (length < value.Length && length > 0 && char.IsHighSurrogate(value[length - 1])) length--;
                var label = string.Concat(value.AsSpan(0, length).ToString().Select(character => char.IsControl(character) ? ' ' : character));
                if (label.Length == 0) return;
                var formatted = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    typeface, size, brush, 1)
                {
                    MaxTextWidth = Math.Max(1, bounds.Width - 10), MaxTextHeight = bounds.Height - 4,
                    MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis
                };
                drawing.PushClip(new RectangleGeometry(bounds));
                drawing.DrawText(formatted, new Point(bounds.Left + 5, bounds.Top + (bounds.Height - formatted.Height) / 2));
                drawing.Pop();
            }
        }
        token.ThrowIfCancellationRequested();
        var image = new RenderTargetBitmap(PixelWidth, PixelHeight, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        image.Freeze();
        token.ThrowIfCancellationRequested();
        return image;
    }

    private static SolidColorBrush Brush(byte red, byte green, byte blue)
    {
        var result = new SolidColorBrush(Color.FromRgb(red, green, blue));
        result.Freeze();
        return result;
    }
}
