using System.IO.Compression;
using System.Text;
using System.Windows.Media.Imaging;
using QqAiAssistant.App.Services.Attachments;

namespace QqAiAssistant.App.Tests.Services;

public sealed class FileLibrarySpreadsheetPreviewTests
{
    private const string S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string P = "http://schemas.openxmlformats.org/package/2006/relationships";

    [Fact]
    public void FirstVisibleWorksheetFollowsWorkbookRelationshipsAndReadsOnlyStoredValuesInA1ThroughF5()
    {
        using var source = Workbook(
            "<row r='1'><c r='A1' t='s'><v>0</v></c><c r='B1' t='inlineStr'><is><t>合成标题</t></is></c>" +
            "<c r='C1' t='b'><v>1</v></c><c r='D1'><f>WEBSERVICE(&quot;https://invalid.example&quot;)</f><v>42</v></c>" +
            "<c r='E1'><f>HYPERLINK(&quot;file:///private&quot;)</f></c><c r='F1'><v>12.5</v></c>" +
            "<c r='G1' t='s'><v>99999</v></c></row>" +
            "<row r='2'><c r='B2' t='inlineStr'><is><t>第二行</t></is></c><c t='b'><v>0</v></c></row>" +
            "<row r='5'><c r='F5'><v>最后一格</v></c></row><row r='6'><c r='A6' t='s'><v>99999</v></c></row>",
            precedingSheets: "<sheet name='隐藏' state='hidden' r:id='hidden'/><sheet name='很隐藏' state='veryHidden' r:id='veryHidden'/>" +
                "<sheet name='图表页' r:id='chart'/>",
            extraRelations: "<Relationship Id='chart' Type='" + R + "/chartsheet' Target='chartsheets/never-read.xml'/>",
            sharedStrings: "<si><r><t>共享</t></r><rPh><t>不读拼音</t></rPh><r><t>文字</t></r></si>");

        var preview = Assert.IsType<LocalAttachmentParser.SpreadsheetPreviewData>(LocalAttachmentParser.ReadSpreadsheetPreview(source, default));

        Assert.Equal("实际第一页", preview.Name);
        Assert.Equal(5, preview.Cells.GetLength(0));
        Assert.Equal(6, preview.Cells.GetLength(1));
        Assert.Equal(new[] { "共享文字", "合成标题", "TRUE", "42", "", "12.5" },
            Enumerable.Range(0, 6).Select(column => preview.Cells[0, column]));
        Assert.Equal("", preview.Cells[1, 0]);
        Assert.Equal("第二行", preview.Cells[1, 1]);
        Assert.Equal("FALSE", preview.Cells[1, 2]);
        Assert.Equal("最后一格", preview.Cells[4, 5]);
        Assert.True(source.CanRead);
    }

    [Fact]
    public async Task RealCellTextRendersOnTheBackgroundMtaThreadAndTheFrozenResultSurvivesSourceDisposal()
    {
        var populated = await Task.Run(() => Render("<row r='1'><c r='A1' t='inlineStr'><is><t>Preview 123</t></is></c></row>"));
        var empty = await Task.Run(() => Render(""));

        Assert.True(populated.IsFrozen);
        Assert.Equal(FileLibrarySpreadsheetPreview.PixelWidth, populated.PixelWidth);
        Assert.Equal(FileLibrarySpreadsheetPreview.PixelHeight, populated.PixelHeight);
        var actual = Pixels(populated);
        Assert.False(actual.SequenceEqual(Pixels(empty)), "Actual worksheet cells must change the rendered preview.");

        static BitmapSource Render(string rows)
        {
            Assert.Equal(ApartmentState.MTA, Thread.CurrentThread.GetApartmentState());
            using var source = Workbook(rows);
            var image = Assert.IsAssignableFrom<BitmapSource>(FileLibrarySpreadsheetPreview.Read(source, default));
            Assert.True(source.CanRead);
            return image;
        }
    }

    [Fact]
    public void NoVisibleWorksheetProducesNoInventedThumbnail()
    {
        using var source = Package(
            ("xl/workbook.xml", $"<workbook xmlns='{S}' xmlns:r='{R}'><sheets><sheet name='隐藏' state='hidden' r:id='unavailable'/></sheets></workbook>"));
        Assert.Null(FileLibrarySpreadsheetPreview.Read(source, default));
        Assert.True(source.CanRead);
    }

    [Theory]
    [InlineData("https://invalid.example/sheet.xml", "External")]
    [InlineData("file:///private/sheet.xml", "External")]
    [InlineData("../../outside.xml", "")]
    [InlineData("https://invalid.example/sheet.xml", "")]
    public void ExternalOrMissingWorksheetTargetsCannotProducePreview(string target, string mode)
    {
        using var source = Package(
            ("xl/workbook.xml", $"<workbook xmlns='{S}' xmlns:r='{R}'><sheets><sheet name='外部' r:id='sheet'/></sheets></workbook>"),
            ("xl/_rels/workbook.xml.rels", $"<Relationships xmlns='{P}'><Relationship Id='sheet' Type='{R}/worksheet' Target='{target}' TargetMode='{mode}'/></Relationships>"));
        Assert.Null(FileLibrarySpreadsheetPreview.Read(source, default));
        Assert.True(source.CanRead);
    }

    [Fact]
    public void DtdIsRejectedAndCancellationIsPropagatedInsteadOfReportedAsAnEmptySheet()
    {
        using var malicious = Package(("xl/workbook.xml", $"<!DOCTYPE workbook [<!ENTITY x SYSTEM 'file:///private'>]><workbook xmlns='{S}'>&x;</workbook>"));
        Assert.Null(FileLibrarySpreadsheetPreview.Read(malicious, default));
        using var valid = Workbook("");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => FileLibrarySpreadsheetPreview.Read(valid, cancelled.Token));
        Assert.Equal(0, valid.Position);
        Assert.True(valid.CanRead);
    }

    [Fact]
    public void TheExistingZipEntryLimitAlsoAppliesToWorksheetPreviews()
    {
        using var source = Workbook(new string(' ', LocalAttachmentParser.MaximumZipEntryBytes));
        var error = Assert.Throws<AttachmentReadException>(() => LocalAttachmentParser.ReadSpreadsheetPreview(source, default));
        Assert.Equal("attachment_resource_limit", error.Code);
        Assert.True(source.CanRead);
    }

    private static byte[] Pixels(BitmapSource image)
    {
        var stride = checked(image.PixelWidth * 4);
        var pixels = new byte[checked(stride * image.PixelHeight)];
        image.CopyPixels(pixels, stride, 0);
        return pixels;
    }

    private static MemoryStream Workbook(string rows, string precedingSheets = "", string extraRelations = "", string sharedStrings = "") => Package(
        ("xl/workbook.xml", $"<workbook xmlns='{S}' xmlns:r='{R}'><sheets>{precedingSheets}<sheet name='实际第一页' r:id='first'/><sheet name='之后的表' r:id='later'/></sheets></workbook>"),
        ("xl/_rels/workbook.xml.rels", $"<Relationships xmlns='{P}'><Relationship Id='first' Type='{R}/worksheet' Target='worksheets/custom-first.xml'/><Relationship Id='later' Type='{R}/worksheet' Target='worksheets/later.xml'/><Relationship Id='shared' Type='{R}/sharedStrings' Target='sharedStrings.xml'/>{extraRelations}</Relationships>"),
        ("xl/worksheets/custom-first.xml", $"<worksheet xmlns='{S}'><sheetData>{rows}</sheetData></worksheet>"),
        ("xl/worksheets/later.xml", "not XML; later sheets must not be read for this preview"),
        ("xl/sharedStrings.xml", $"<sst xmlns='{S}'>{sharedStrings}</sst>"));

    private static MemoryStream Package(params (string Name, string Text)[] entries)
    {
        var source = new MemoryStream();
        using (var zip = new ZipArchive(source, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var entry in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(entry.Name, CompressionLevel.Fastest).Open(), new UTF8Encoding(false));
                writer.Write(entry.Text);
            }
        source.Position = 0;
        return source;
    }
}
