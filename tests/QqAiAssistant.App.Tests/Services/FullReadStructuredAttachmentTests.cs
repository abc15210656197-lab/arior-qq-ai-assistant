using System.IO;
using System.IO.Compression;
using System.Text;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace QqAiAssistant.App.Tests.Services;

public sealed class FullReadStructuredAttachmentTests
{
    private const string Word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string Sheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string OfficeRelationship = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string PackageRelationship = "http://schemas.openxmlformats.org/package/2006/relationships";

    [Fact]
    public async Task WordStreamsBeyondTheInjectedLegacyTotalUnitAndTextLimits()
    {
        var paragraphs = new[] { "合成开头😀", "逐行原文", "顺序末尾" };
        var body = string.Concat(paragraphs.Select(value => $"<w:p><w:r><w:t>{value}</w:t></w:r></w:p>"));
        var bytes = Zip(("word/document.xml", $"<w:document xmlns:w='{Word}'><w:body>{body}</w:body></w:document>"));
        await AssertLegacyLimitAsync(bytes, "资料.docx", maximumTextBytes: 8, maximumUnits: int.MaxValue);
        await AssertLegacyLimitAsync(bytes, "资料.docx", maximumTextBytes: int.MaxValue, maximumUnits: 2);

        using var lease = Open(bytes, "资料.docx");
        var units = await ReadUnitsAsync(lease, maxBytes: 7);
        Assert.Equal(paragraphs, units.Select(unit => unit.Text));
        Assert.Equal(new[] { "正文 段落 1", "正文 段落 2", "正文 段落 3" }, units.Select(unit => unit.Locator));
        Assert.Equal(paragraphs.Length, units[^1].TotalUnits);
    }

    [Fact]
    public async Task SpreadsheetReportsFailureAfterAnyEarlierRowsAndPreservesTheirAddresses()
    {
        var bytes = Zip(
            ("xl/workbook.xml", $"<workbook xmlns='{Sheet}' xmlns:r='{OfficeRelationship}'><sheets><sheet name='归档' sheetId='1' r:id='sheet'/></sheets></workbook>"),
            ("xl/_rels/workbook.xml.rels", $"<Relationships xmlns='{PackageRelationship}'><Relationship Id='sheet' Type='{OfficeRelationship}/worksheet' Target='worksheets/sheet1.xml'/></Relationships>"),
            ("xl/worksheets/sheet1.xml", $"<worksheet xmlns='{Sheet}'><sheetData><row r='7'><c r='B7' t='inlineStr'><is><t>前格</t></is></c></row><row r='8'><c r='B9'><v>42</v></c></row></sheetData></worksheet>"));

        using var lease = Open(bytes, "资料.xlsx");
        var first = await lease.ReadAsync(1, 0, 50, CancellationToken.None);
        Assert.Equal("B7：前格", first.Text);
        Assert.Contains("第 7 行", first.Locator);
        Assert.Equal(2, first.NextUnitNumber);
        var error = await Assert.ThrowsAsync<AttachmentReadException>(() => lease.ReadAsync(2, 0, 50, CancellationToken.None));
        Assert.Equal("attachment_invalid_format", error.Code);
    }

    [Fact]
    public async Task OfficeStillRejectsDtdAndUnsafeArchivePaths()
    {
        var bytes = Zip(("word/document.xml", $"<!DOCTYPE w:document [<!ENTITY value 'test'>]><w:document xmlns:w='{Word}'><w:body>&value;</w:body></w:document>"));
        using var dtd = Open(bytes, "资料.docx");
        Assert.Equal("attachment_invalid_format", (await Assert.ThrowsAsync<AttachmentReadException>(
            () => dtd.ReadAsync(1, 0, 50, CancellationToken.None))).Code);

        var unsafePath = Zip(("word/../document.xml", "<not-read/>"));
        using var unsafeEntry = Open(unsafePath, "资料.docx");
        Assert.Equal("attachment_invalid_format", (await Assert.ThrowsAsync<AttachmentReadException>(
            () => unsafeEntry.ReadAsync(1, 0, 50, CancellationToken.None))).Code);
    }

    [Fact]
    public async Task PdfPageOrderAndTailAreIndependentOfTheLegacyCollectionLimits()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        for (var number = 1; number <= 3; number++)
            builder.AddPage(PageSize.A4).AddText($"Synthetic page {number}", 12, new PdfPoint(30, 700), font);
        var bytes = builder.Build();
        await AssertLegacyLimitAsync(bytes, "资料.pdf", maximumTextBytes: 10, maximumUnits: int.MaxValue);
        await AssertLegacyLimitAsync(bytes, "资料.pdf", maximumTextBytes: int.MaxValue, maximumUnits: 2);

        using var lease = Open(bytes, "资料.pdf");
        var units = await ReadUnitsAsync(lease, maxBytes: 7);
        Assert.Equal(3, lease.PdfPageCount);
        Assert.Equal(new[] { "Synthetic page 1", "Synthetic page 2", "Synthetic page 3" }, units.Select(unit => unit.Text.Trim()));
        Assert.Equal(new[] { "第 1 页", "第 2 页", "第 3 页" }, units.Select(unit => unit.Locator));
    }

    [Fact]
    public async Task MixedPdfOffersExactPhysicalScanImmediatelyAfterItsTextUnits()
    {
        var generation = Guid.NewGuid();
        const string fileId = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var file = new HarnessFileMaterialDescriptor(fileId, "source", "合成.pdf", "合成群", DateTimeOffset.UtcNow, 0);
        var rendered = new List<int>();
        var files = new HarnessFileMaterialSource(generation, [file], true,
            (_, _, _, _, _) => throw new InvalidOperationException("Full-read must use the forward lease."),
            (_, _, _) => throw new InvalidOperationException("Full-read must render through the forward lease."))
        {
            OpenFullReadFile = (_, preferPdfPageImages, _) =>
            {
                Assert.True(preferPdfPageImages);
                return Task.FromResult(new HarnessFileReadLease(
                (unit, _, _, _) => Task.FromResult(unit == 1
                    ? new HarnessFileMaterialPage(file.Id, file.SourceMessageId, 1, "文本", "第一部分正文", null, 2, 0, false, "")
                    : new HarnessFileMaterialPage(file.Id, file.SourceMessageId, 2, "扫描页", "", null, null, 2, true, "")
                        { VisualPageNumber = 3 }),
                (page, _) =>
                {
                    rendered.Add(page);
                    return Task.FromResult(new HarnessImageAsset(fileId, "attachment_" + fileId + "_1",
                        "image/png", new byte[] { 1 }, 100));
                }) { PdfPageCount = 3 });
            }
        };
        using var media = CodexCliScopedMedia.CreateStreaming(generation, null, files, [], [], CancellationToken.None);
        var sourceMessage = new AiEvidence(file.SourceMessageId, "群聊正文", "合成群");
        await using var units = media.PrepareForMessageAsync(sourceMessage, CancellationToken.None).GetAsyncEnumerator();
        Assert.True(await units.MoveNextAsync());
        Assert.Contains("第一部分正文", units.Current.Text, StringComparison.Ordinal);
        Assert.Empty(rendered);
        Assert.True(await units.MoveNextAsync());
        Assert.Contains("第 3 页", units.Current.Text, StringComparison.Ordinal);
        Assert.NotNull(media.FindImage(units.Current.MessageId));
        Assert.Equal(3, Assert.Single(rendered));
        Assert.False(await units.MoveNextAsync());
    }

    [Fact]
    public async Task SelectedScanFallsBackToRecognizedTextWhenTheVisualCannotBePrepared()
    {
        var generation = Guid.NewGuid();
        var file = new HarnessFileMaterialDescriptor(new string('A', 64), "selected-pdf", "scan.pdf", "selected", DateTimeOffset.UtcNow, 0)
            { IsExplicitAttachment = true };
        string? recognized = "Registration closes on Friday";
        var files = new HarnessFileMaterialSource(generation, [file], true,
            (_, _, _, _, _) => throw new InvalidOperationException(), (_, _, _) => throw new InvalidOperationException())
        {
            OpenFullReadFile = (_, useVisuals, _) => Task.FromResult(new HarnessFileReadLease(
                (_, _, _, _) => Task.FromResult(new HarnessFileMaterialPage(file.Id, file.SourceMessageId, 1,
                    "第 1 页", "", null, null, 1, true, "") { VisualPageNumber = 1 }),
                (_, _) => throw new AttachmentReadException("pdf_page_unavailable", "synthetic render failure"))
                {
                    PdfPageCount = 1,
                    ReadPdfPageTextFallback = useVisuals ? (_, _) => Task.FromResult<string?>(recognized) : null
                })
        };
        async Task<List<AiEvidence>> ReadAsync()
        {
            using var media = CodexCliScopedMedia.CreateStreaming(generation, null, files, [], [], CancellationToken.None);
            var result = new List<AiEvidence>();
            await foreach (var evidence in media.PrepareTrailingAsync(CancellationToken.None)) result.Add(evidence);
            return result;
        }

        var evidence = Assert.Single(await ReadAsync());
        Assert.Contains(recognized, evidence.Text, StringComparison.Ordinal);
        Assert.Contains("画面未提供", evidence.Text, StringComparison.Ordinal);
        recognized = null;
        var failure = await Assert.ThrowsAsync<LocalAiException>(() => ReadAsync());
        Assert.Equal("attachment_unavailable", failure.Code);
    }

    [Fact]
    public async Task PdfLeaseUsesTheSameNativeDocumentAndBitmapForScansAndChecksAuthorization()
    {
        var builder = new PdfDocumentBuilder();
        builder.AddPage(PageSize.A4);
        builder.AddPage(PageSize.A4);
        var file = new HarnessFileMaterialDescriptor(new string('A', 64), "source", "scan.pdf", "test", DateTimeOffset.UtcNow, 0);
        var info = new AttachmentDocumentInfo(file.Id, file.DisplayName, "pdf", 2, 0, true, "");
        var authorized = true;
        AttachmentPdfPageReader.RenderSession? renderer = null;
        using var lease = LocalAttachmentParser.OpenFullReadDocument(new MemoryStream(builder.Build(), writable: false), file,
            token =>
            {
                token.ThrowIfCancellationRequested();
                if (!authorized) throw new AttachmentReadException("outside_scope", "Authorization was revoked.");
            },
            async (session, page, token) =>
            {
                renderer ??= session;
                Assert.Same(renderer, session);
                return (await session.PrepareAsync(info, page, token, file.SourceMessageId)).Image;
            }, default);

        var first = await lease.ReadAsync(1, 0, 1000, default);
        Assert.Equal(1, first.VisualPageNumber);
        using var firstImage = await lease.ReadPageImageAsync(1, default);
        authorized = false;
        var denied = await Assert.ThrowsAsync<AttachmentReadException>(() => lease.ReadPageImageAsync(2, default));
        Assert.Equal("outside_scope", denied.Code);
        authorized = true;
        var second = await lease.ReadAsync(2, 0, 1000, default);
        Assert.Equal(2, second.VisualPageNumber);
        using var secondImage = await lease.ReadPageImageAsync(2, default);
        Assert.NotNull(renderer);
        Assert.Equal(1, renderer.DocumentOpenCount);
        Assert.Equal(2, renderer.PageRenderCount);
        Assert.NotEqual(firstImage.Id, secondImage.Id);
    }

    [Fact]
    public async Task ForwardReadsRecheckAuthorizationAtEveryPage()
    {
        var bytes = Zip(("word/document.xml", $"<w:document xmlns:w='{Word}'><w:body><w:p><w:r><w:t>第一段</w:t></w:r></w:p><w:p><w:r><w:t>第二段</w:t></w:r></w:p></w:body></w:document>"));
        var authorized = true;
        using var lease = Open(bytes, "资料.docx", _ =>
        {
            if (!authorized) throw new AttachmentReadException("outside_scope", "Authorization was revoked.");
        });
        Assert.Equal("第一段", (await lease.ReadAsync(1, 0, 200, CancellationToken.None)).Text);
        authorized = false;
        var error = await Assert.ThrowsAsync<AttachmentReadException>(() => lease.ReadAsync(2, 0, 200, CancellationToken.None));
        Assert.Equal("outside_scope", error.Code);
    }

    private static async Task<IReadOnlyList<HarnessFileMaterialPage>> ReadUnitsAsync(HarnessFileReadLease lease, int maxBytes)
    {
        var units = new List<HarnessFileMaterialPage>();
        for (int? number = 1; number is { } next;)
        {
            var part = await lease.ReadAsync(next, 0, maxBytes, CancellationToken.None);
            var text = new StringBuilder(part.Text);
            while (part.NextOffset is { } offset)
            {
                part = await lease.ReadAsync(next, offset, maxBytes, CancellationToken.None);
                text.Append(part.Text);
            }
            units.Add(part with { Text = text.ToString() });
            number = part.NextUnitNumber;
        }
        return units;
    }

    private static HarnessFileReadLease Open(byte[] bytes, string name, Action<CancellationToken>? verify = null) =>
        LocalAttachmentParser.OpenFullReadDocument(new MemoryStream(bytes, writable: false),
            new(new string('A', 64), "source", name, "test", DateTimeOffset.UtcNow, 0),
            verify ?? (static token => token.ThrowIfCancellationRequested()),
            (_, _, _) => throw new InvalidOperationException("The test never sends image requests."), CancellationToken.None);

    private static async Task AssertLegacyLimitAsync(byte[] bytes, string name, int maximumTextBytes, int maximumUnits)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        var parser = new LocalAttachmentParser(maximumTextBytes, maximumUnits);
        var error = await Assert.ThrowsAsync<AttachmentReadException>(() => parser.ParseAsync(stream, name));
        Assert.Equal("attachment_resource_limit", error.Code);
    }

    private static byte[] Zip(params (string Name, string Content)[] parts)
    {
        using var bytes = new MemoryStream();
        using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var part in parts)
            {
                using var writer = new StreamWriter(archive.CreateEntry(part.Name).Open(), new UTF8Encoding(false));
                writer.Write(part.Content);
            }
        }
        return bytes.ToArray();
    }
}
