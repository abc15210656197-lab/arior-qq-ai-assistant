using System.IO;
using System.IO.Compression;
using System.Text;
using QqAiAssistant.App.Services.Attachments;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Only synthetic memory documents; no cloud, filesystem attachment, or real OCR dependency.</summary>
public sealed class AttachmentParserTests
{
    private const string W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private const string A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string PackageR = "http://schemas.openxmlformats.org/package/2006/relationships";

    [Theory]
    [InlineData("utf8")]
    [InlineData("utf8-bom")]
    [InlineData("utf16-le")]
    [InlineData("utf16-be")]
    public async Task TextAcceptsStrictUtf8AndBomMarkedUtf16WithoutChangingContent(string encoding)
    {
        const string text = "合成资料😀\r\n第二行\t尾部 ";
        var bytes = encoding switch
        {
            "utf8" => Encoding.UTF8.GetBytes(text),
            "utf8-bom" => Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(text)).ToArray(),
            "utf16-le" => Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(text)).ToArray(),
            _ => Encoding.BigEndianUnicode.GetPreamble().Concat(Encoding.BigEndianUnicode.GetBytes(text)).ToArray()
        };
        var parsed = await Parse(bytes, "资料.txt");
        Assert.Equal(text, string.Concat(parsed.Units.Select(unit => unit.Text)));
        Assert.False(parsed.HasUnreadVisuals);
    }

    [Theory]
    [InlineData(new byte[] { 0xC3, 0x28 })]
    [InlineData(new byte[] { 0xFF, 0xFE, 0x00, 0xD8 })]
    [InlineData(new byte[] { 0xFF, 0xFE, 0x00, 0x00, 0x41, 0x00, 0x00, 0x00 })]
    public async Task InvalidTextEncodingFailsInsteadOfReplacingCharacters(byte[] bytes)
    {
        var error = await Assert.ThrowsAsync<AttachmentReadException>(() => Parse(bytes, "broken.txt"));
        Assert.Equal("attachment_encoding", error.Code);
    }

    [Fact]
    public async Task LongUnbrokenLinePreservesEveryCharacterAndSurrogatePair()
    {
        var text = new string('甲', 31_999) + "😀" + new string('乙', 40_000);
        var parsed = await Parse(Encoding.UTF8.GetBytes(text), "long.md");
        Assert.True(parsed.Units.Count > 1);
        Assert.Equal(text, string.Concat(parsed.Units.Select(unit => unit.Text)));
        var strict = new UTF8Encoding(false, true);
        Assert.All(parsed.Units, unit => Assert.NotEmpty(strict.GetBytes(unit.Text)));
    }

    [Fact]
    public async Task WordPreservesParagraphAndTableOrderAndReadsHeader()
    {
        var bytes = Zip(
            ("word/document.xml", $"<w:document xmlns:w='{W}'><w:body><w:p><w:r><w:t>开头</w:t><w:tab/><w:t>说明</w:t></w:r></w:p><w:tbl><w:tr><w:tc><w:p><w:r><w:t>甲格</w:t></w:r></w:p></w:tc><w:tc><w:p><w:r><w:t>乙格</w:t></w:r></w:p></w:tc></w:tr></w:tbl><w:p><w:r><w:t>结尾</w:t></w:r></w:p></w:body></w:document>"),
            ("word/_rels/document.xml.rels", $"<Relationships xmlns='{PackageR}'><Relationship Id='header' Type='{R}/header' Target='header1.xml'/></Relationships>"),
            ("word/header1.xml", $"<w:hdr xmlns:w='{W}'><w:p><w:r><w:t>合成页眉</w:t></w:r></w:p></w:hdr>"));
        var parsed = await Parse(bytes, "合成.docx");
        Assert.Equal(4, parsed.Units.Count);
        Assert.Equal("开头\t说明", parsed.Units[0].Text);
        Assert.Contains("表 1 第 1 行", parsed.Units[1].Locator);
        Assert.Equal("列 1：甲格\t列 2：乙格", parsed.Units[1].Text);
        Assert.Equal("结尾", parsed.Units[2].Text);
        Assert.Contains("页眉", parsed.Units[3].Locator);
        Assert.Equal("合成页眉", parsed.Units[3].Text);
    }

    [Fact]
    public async Task WordContentControlsDoNotSilentlyDropTheirVisibleParagraphs()
    {
        var bytes = Zip(("word/document.xml", $"<w:document xmlns:w='{W}'><w:body><w:p><w:r><w:t>前</w:t></w:r></w:p><w:sdt><w:sdtContent><w:p><w:r><w:t>控件正文</w:t></w:r></w:p></w:sdtContent></w:sdt><w:customXml><w:p><w:r><w:t>包装正文</w:t></w:r></w:p></w:customXml><w:p><w:r><w:t>后</w:t></w:r></w:p></w:body></w:document>"));
        var parsed = await Parse(bytes, "控件.docx");
        Assert.Equal(new[] { "前", "控件正文", "包装正文", "后" }, parsed.Units.Select(unit => unit.Text));
        Assert.Equal(parsed.Units.Count, parsed.Units.Select(unit => unit.Locator).Distinct().Count());
    }

    [Fact]
    public async Task UnknownWordBlockRetainsExplicitUnreviewedStatus()
    {
        var bytes = Zip(("word/document.xml", $"<w:document xmlns:w='{W}'><w:body><w:unknownContainer><w:p><w:r><w:t>未支持结构内的文字</w:t></w:r></w:p></w:unknownContainer></w:body></w:document>"));
        var parsed = await Parse(bytes, "unknown.docx");
        Assert.True(parsed.HasUnreadVisuals);
        Assert.True(Assert.Single(parsed.Units).HasUnreadVisuals);
        Assert.Contains(parsed.Notices, notice => notice.Contains("尚未支持的正文结构", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PresentationUsesManifestOrderRatherThanFileNameAndIncludesNotes()
    {
        var bytes = Zip(
            ("ppt/presentation.xml", $"<p:presentation xmlns:p='{P}' xmlns:r='{R}'><p:sldIdLst><p:sldId id='1' r:id='second'/><p:sldId id='2' r:id='first'/></p:sldIdLst></p:presentation>"),
            ("ppt/_rels/presentation.xml.rels", $"<Relationships xmlns='{PackageR}'><Relationship Id='first' Type='{R}/slide' Target='slides/slide1.xml'/><Relationship Id='second' Type='{R}/slide' Target='slides/slide2.xml'/></Relationships>"),
            ("ppt/slides/slide1.xml", Drawing("文件名第一页")),
            ("ppt/slides/slide2.xml", Drawing("实际第一页")),
            ("ppt/slides/_rels/slide2.xml.rels", $"<Relationships xmlns='{PackageR}'><Relationship Id='note' Type='{R}/notesSlide' Target='../notesSlides/notesSlide2.xml'/></Relationships>"),
            ("ppt/notesSlides/notesSlide2.xml", Drawing("第一页备注")));
        var parsed = await Parse(bytes, "顺序.pptx");
        Assert.Equal(new[] { "实际第一页", "第一页备注", "文件名第一页" }, parsed.Units.Select(unit => unit.Text));
        Assert.Equal(new[] { "幻灯片 1", "幻灯片 1 备注", "幻灯片 2" }, parsed.Units.Select(unit => unit.Locator));
    }

    [Fact]
    public async Task SpreadsheetResolvesSharedStringsAndPreservesFormulaAndCachedValueAtAddress()
    {
        var bytes = Zip(
            ("xl/workbook.xml", $"<workbook xmlns='{S}' xmlns:r='{R}'><sheets><sheet name='分数' sheetId='1' r:id='sheet'/></sheets></workbook>"),
            ("xl/_rels/workbook.xml.rels", $"<Relationships xmlns='{PackageR}'><Relationship Id='sheet' Type='{R}/worksheet' Target='worksheets/sheet1.xml'/><Relationship Id='strings' Type='{R}/sharedStrings' Target='sharedStrings.xml'/></Relationships>"),
            ("xl/sharedStrings.xml", $"<sst xmlns='{S}'><si><r><t>张</t></r><r><t>同学</t></r></si></sst>"),
            ("xl/worksheets/sheet1.xml", $"<worksheet xmlns='{S}'><sheetData><row r='7'><c r='B7' t='s'><v>0</v></c><c r='D7'><f>SUM(A1:A2)</f><v>42</v></c></row></sheetData></worksheet>"));
        var parsed = await Parse(bytes, "成绩.xlsx");
        var unit = Assert.Single(parsed.Units);
        Assert.Contains("工作表「分数」第 7 行", unit.Locator);
        Assert.Contains("B7：张同学", unit.Text);
        Assert.Contains("D7：公式：SUM(A1:A2)\n缓存值：42", unit.Text);
        Assert.Contains(parsed.Notices, notice => notice.Contains("未执行或重算", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SpreadsheetMissingReferenceContinuesAfterThePrecedingExplicitColumn()
    {
        var bytes = Zip(
            ("xl/workbook.xml", $"<workbook xmlns='{S}' xmlns:r='{R}'><sheets><sheet name='位置' sheetId='1' r:id='sheet'/></sheets></workbook>"),
            ("xl/_rels/workbook.xml.rels", $"<Relationships xmlns='{PackageR}'><Relationship Id='sheet' Type='{R}/worksheet' Target='worksheets/sheet1.xml'/></Relationships>"),
            ("xl/worksheets/sheet1.xml", $"<worksheet xmlns='{S}'><sheetData><row r='7'><c r='B7' t='inlineStr'><is><t>前格</t></is></c><c t='inlineStr'><is><t>后格</t></is></c></row></sheetData></worksheet>"));
        var parsed = await Parse(bytes, "位置.xlsx");
        Assert.Equal("B7：前格\tC7：后格", Assert.Single(parsed.Units).Text);
    }

    [Fact]
    public async Task SpreadsheetCellInTheWrongRowFailsInsteadOfInventingALocation()
    {
        var bytes = Zip(
            ("xl/workbook.xml", $"<workbook xmlns='{S}' xmlns:r='{R}'><sheets><sheet name='位置' sheetId='1' r:id='sheet'/></sheets></workbook>"),
            ("xl/_rels/workbook.xml.rels", $"<Relationships xmlns='{PackageR}'><Relationship Id='sheet' Type='{R}/worksheet' Target='worksheets/sheet1.xml'/></Relationships>"),
            ("xl/worksheets/sheet1.xml", $"<worksheet xmlns='{S}'><sheetData><row r='7'><c r='B8'><v>42</v></c></row></sheetData></worksheet>"));
        var error = await Assert.ThrowsAsync<AttachmentReadException>(() => Parse(bytes, "wrong-row.xlsx"));
        Assert.Equal("attachment_invalid_format", error.Code);
    }

    [Fact]
    public async Task PdfExtractsRealTextByPageWithoutCallingOcrForTextPages()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        builder.AddPage(PageSize.A4).AddText("Synthetic first page", 12, new PdfPoint(30, 700), font);
        builder.AddPage(PageSize.A4).AddText("Synthetic second page", 12, new PdfPoint(30, 700), font);
        var ocr = new FakeOcr();
        var parsed = await Parse(builder.Build(), "pages.pdf", ocr);
        Assert.Equal(2, parsed.Units.Count);
        Assert.Equal(new[] { "第 1 页", "第 2 页" }, parsed.Units.Select(unit => unit.Locator));
        Assert.Contains("Synthetic first page", parsed.Units[0].Text);
        Assert.Contains("Synthetic second page", parsed.Units[1].Text);
        Assert.Equal(0, ocr.PdfCalls);
    }

    [Fact]
    public async Task BlankPdfRequestsOcrAndKeepsUnreadVisualStatus()
    {
        var builder = new PdfDocumentBuilder();
        builder.AddPage(PageSize.A4);
        var ocr = new FakeOcr { PdfText = "扫描页识别结果" };
        var parsed = await Parse(builder.Build(), "scan.pdf", ocr);
        var unit = Assert.Single(parsed.Units);
        Assert.Equal(new[] { 1 }, ocr.RequestedPages);
        Assert.Equal("扫描页识别结果", unit.Text);
        Assert.True(unit.IsOcr);
        Assert.True(unit.HasUnreadVisuals);
        Assert.True(parsed.HasUnreadVisuals);
    }

    [Fact]
    public async Task ImageRecognitionPreservesTextButDoesNotClaimVisualUnderstanding()
    {
        var ocr = new FakeOcr { ImageText = "通知：明天交表" };
        var parsed = await Parse([1, 2, 3], "image.png", ocr);
        var unit = Assert.Single(parsed.Units);
        Assert.Equal("通知：明天交表", unit.Text);
        Assert.True(unit.IsOcr && unit.HasUnreadVisuals && parsed.HasUnreadVisuals);
        Assert.Contains(parsed.Notices, notice => notice.Contains("仅提取文字", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnavailableOcrRetainsAnExplicitUnreadUnitInsteadOfAnEmptySuccess()
    {
        var parsed = await Parse([1], "image.png", new FakeOcr());
        var unit = Assert.Single(parsed.Units);
        Assert.Empty(unit.Text);
        Assert.True(parsed.HasUnreadVisuals);
        Assert.Contains(parsed.Notices, notice => notice.Contains("不可用或未识别到文字", StringComparison.Ordinal));
    }

    [Fact]
    public async Task XmlDtdIsRejectedBeforeAnyEntityExpansion()
    {
        var bytes = Zip(("word/document.xml", $"<!DOCTYPE x [<!ENTITY private SYSTEM 'file:///definitely-not-readable-synthetic-secret'>]><w:document xmlns:w='{W}'><w:body><w:p><w:r><w:t>&private;</w:t></w:r></w:p></w:body></w:document>"));
        var error = await Assert.ThrowsAsync<AttachmentReadException>(() => Parse(bytes, "dtd.docx"));
        Assert.Equal("attachment_invalid_format", error.Code);
    }

    [Fact]
    public async Task ExternalWordRelationshipsAreDisclosedAndNotResolved()
    {
        var bytes = Zip(
            ("word/document.xml", $"<w:document xmlns:w='{W}'><w:body><w:p><w:r><w:t>本机文字</w:t></w:r></w:p></w:body></w:document>"),
            ("word/_rels/document.xml.rels", $"<Relationships xmlns='{PackageR}'><Relationship Id='external' Type='{R}/header' Target='https://127.0.0.1:1/never-read' TargetMode='External'/></Relationships>"));
        var parsed = await Parse(bytes, "external.docx");
        Assert.Equal("本机文字", Assert.Single(parsed.Units).Text);
        Assert.Contains(parsed.Notices, notice => notice.Contains("未访问外部链接或外部文件", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("../outside.xml")]
    [InlineData("word\\document.xml")]
    [InlineData("/word/document.xml")]
    public async Task UnsafeZipPathsAreRejectedWithoutExtraction(string name)
    {
        var error = await Assert.ThrowsAsync<AttachmentReadException>(() => Parse(Zip((name, "x")), "bad.docx"));
        Assert.Equal("attachment_invalid_format", error.Code);
    }

    [Fact]
    public async Task OversizedExpandedZipEntryIsRejectedBeforeXmlParsing()
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = zip.CreateEntry("word/document.xml", CompressionLevel.Fastest).Open())
        {
            var block = new byte[65536];
            for (var size = 0; size <= LocalAttachmentParser.MaximumZipEntryBytes; size += block.Length)
                entry.Write(block);
        }
        var error = await Assert.ThrowsAsync<AttachmentReadException>(() => Parse(memory.ToArray(), "zip-bomb.docx"));
        Assert.Equal("attachment_resource_limit", error.Code);
    }

    [Fact]
    public async Task CancellationIsNotConvertedIntoAFormatError()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        using var source = new MemoryStream(Encoding.UTF8.GetBytes("合成正文"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new LocalAttachmentParser(new FakeOcr())
            .ParseAsync(source, "cancel.txt", cancel.Token));
    }

    private static async Task<AttachmentParseResult> Parse(byte[] bytes, string name, FakeOcr? ocr = null)
    {
        using var input = new MemoryStream(bytes, writable: false);
        return await new LocalAttachmentParser(ocr ?? new FakeOcr()).ParseAsync(input, name);
    }

    private static string Drawing(string text) => $"<p:sld xmlns:p='{P}' xmlns:a='{A}'><p:cSld><p:spTree><a:p><a:r><a:t>{text}</a:t></a:r></a:p></p:spTree></p:cSld></p:sld>";

    private static byte[] Zip(params (string Name, string Text)[] parts)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, text) in parts)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                writer.Write(text);
            }
        return memory.ToArray();
    }

    private sealed class FakeOcr : IAttachmentOcr
    {
        public string? ImageText { get; init; }
        public string? PdfText { get; init; }
        public int PdfCalls { get; private set; }
        public IReadOnlyList<int> RequestedPages { get; private set; } = [];
        public Task<string?> ReadImageTextAsync(byte[] image, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(ImageText);
        }
        public Task<IReadOnlyList<AttachmentOcrPage>> ReadPdfTextAsync(byte[] pdf, IReadOnlyList<int> pages,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PdfCalls++;
            RequestedPages = pages.ToArray();
            return Task.FromResult<IReadOnlyList<AttachmentOcrPage>>(pages.Select(page => new AttachmentOcrPage(page, PdfText)).ToArray());
        }
    }
}
