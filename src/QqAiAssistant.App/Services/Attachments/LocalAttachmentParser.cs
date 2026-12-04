using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using QqAiAssistant.App.Services.Harness;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace QqAiAssistant.App.Services.Attachments;

/// <summary>Bounded local text extraction. It never resolves links, executes Office content, or interprets visual content as read.</summary>
public sealed partial class LocalAttachmentParser : ILocalAttachmentParser, IDeferredVisualAttachmentParser
{
    private const int MaximumLegacyOcrAdapterBytes = 100 * 1024 * 1024;
    public const int MaximumExtractedTextBytes = 32 * 1024 * 1024;
    public const int MaximumUnits = 10_000;
    public const int MaximumZipExpandedBytes = 128 * 1024 * 1024;
    public const int MaximumZipEntryBytes = 32 * 1024 * 1024;
    private const int MaximumUnitCharacters = 32_000;
    private const string OcrOnlyNotice = "本机 OCR 仅提取文字，图片、版式和图表等视觉内容尚未完整读取。";
    private const string OcrUnavailableNotice = "本机 OCR 不可用或未识别到文字，相关图片或扫描页仍未完整读取。";
    private const string ExternalNotice = "文档包含外部关系；未访问外部链接或外部文件。";
    private const string OfficeVisualNotice = "文档中的图片、图表或嵌入对象尚未完整读取。";
    private static readonly XNamespace Word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace Presentation = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace Drawing = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace Sheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Relationship = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly IAttachmentOcr _ocr;
    private readonly int _maximumTextBytes = MaximumExtractedTextBytes;
    private readonly int _maximumUnits = MaximumUnits;

    public LocalAttachmentParser(IAttachmentOcr? ocr = null) => _ocr = ocr ?? new WindowsAttachmentOcr();

    internal LocalAttachmentParser(int maximumTextBytes, int maximumUnits) : this()
    {
        _maximumTextBytes = maximumTextBytes;
        _maximumUnits = maximumUnits;
    }

    public Task<AttachmentParseResult> ParseAsync(Stream content, string displayName,
        CancellationToken cancellationToken = default) =>
        ParseAsync(content, displayName, deferOcr: false, cancellationToken);

    bool IDeferredVisualAttachmentParser.CanDeferVisualOcr(string displayName) =>
        Path.GetExtension(displayName).ToLowerInvariant() is ".pdf" or ".png" or ".jpg" or ".jpeg" or ".bmp" or
            ".webp" or ".gif" or ".tif" or ".tiff";

    Task<AttachmentParseResult> IDeferredVisualAttachmentParser.ParseWithoutOcrAsync(Stream content, string displayName,
        CancellationToken cancellationToken) => ParseAsync(content, displayName, deferOcr: true, cancellationToken);

    private Task<AttachmentParseResult> ParseAsync(Stream content, string displayName, bool deferOcr,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        if (!content.CanRead) throw new ArgumentException("The attachment stream must be readable.", nameof(content));
        return Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[]? bytes = null;
            try
            {
                var extension = Path.GetExtension(displayName).ToLowerInvariant();
                var output = new Output(cancellationToken, maximumTextBytes: _maximumTextBytes, maximumUnits: _maximumUnits);
                switch (extension)
                {
                    case ".txt": case ".md": case ".csv": case ".json":
                        // This is the text extraction budget, not a raw file/attachment limit.
                        bytes = await ReadBoundedAsync(content, 2 * MaximumExtractedTextBytes + 4, cancellationToken).ConfigureAwait(false);
                        output.Add("正文", DecodeText(bytes));
                        break;
                    case ".docx": ParseWord(content, output, cancellationToken); break;
                    case ".pptx": ParsePresentation(content, output, cancellationToken); break;
                    case ".xlsx": ParseWorkbook(content, output, cancellationToken); break;
                    case ".pdf": await ParsePdfAsync(content, output, deferOcr, cancellationToken).ConfigureAwait(false); break;
                    case ".png": case ".jpg": case ".jpeg": case ".bmp": case ".webp": case ".gif": case ".tif": case ".tiff":
                        if (deferOcr)
                        {
                            await ValidateImageHeaderAsync(content, cancellationToken).ConfigureAwait(false);
                            output.Add("图片 1", string.Empty, unreadVisuals: true);
                            output.HasPendingOcr = true;
                        }
                        else await ParseImageAsync(content, output, cancellationToken).ConfigureAwait(false);
                        break;
                    default: throw new AttachmentReadException("attachment_unsupported", "暂不支持这种附件格式；未将文件名当作已读正文。");
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (output.Units.Count == 0) output.Notice("未提取到可用文字；不代表附件为空或已完整理解。");
                return output.Result(extension.TrimStart('.'));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (AttachmentReadException) { throw; }
            catch (DecoderFallbackException)
            { throw new AttachmentReadException("attachment_encoding", "附件文字编码不受支持；仅接受严格 UTF-8 或带 BOM 的 UTF-16，未替换或丢弃无法解码的文字。"); }
            catch (Exception)
            { throw new AttachmentReadException("attachment_invalid_format", "附件格式损坏、被加密或无法安全解析；未将其标为完整读取。"); }
            finally { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); }
        }, cancellationToken);
    }

    private static string DecodeText(byte[] bytes)
    {
        if (bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE, 0x00, 0x00 }) ||
            bytes.AsSpan().StartsWith(new byte[] { 0x00, 0x00, 0xFE, 0xFF })) throw new DecoderFallbackException();
        if (bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) return Utf8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE })) return new UnicodeEncoding(false, true, true).GetString(bytes, 2, bytes.Length - 2);
        if (bytes.AsSpan().StartsWith(new byte[] { 0xFE, 0xFF })) return new UnicodeEncoding(true, true, true).GetString(bytes, 2, bytes.Length - 2);
        return Utf8.GetString(bytes);
    }

    private async Task ParseImageAsync(Stream source, Output output, CancellationToken token)
    {
        string? text;
        try
        {
            if (_ocr is WindowsAttachmentOcr local) text = await local.ReadImageTextAsync(source, token).ConfigureAwait(false);
            else
            {
                var bytes = await ReadBoundedAsync(source, MaximumLegacyOcrAdapterBytes, token).ConfigureAwait(false);
                try { text = await _ocr.ReadImageTextAsync(bytes, token).ConfigureAwait(false); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { text = null; }
        output.Notice(OcrOnlyNotice);
        if (string.IsNullOrWhiteSpace(text)) output.Notice(OcrUnavailableNotice);
        output.Add("图片 1 · OCR", text ?? string.Empty, isOcr: true, unreadVisuals: true);
    }

    private static async Task ValidateImageHeaderAsync(Stream source, CancellationToken token)
    {
        var header = new byte[12];
        var length = await source.ReadAtLeastAsync(header, header.Length, false, token).ConfigureAwait(false);
        var signature = header.AsSpan(0, length);
        if (signature.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }) ||
            signature.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }) ||
            signature.StartsWith("BM"u8) || signature.StartsWith("GIF87a"u8) || signature.StartsWith("GIF89a"u8) ||
            signature.StartsWith("II\x2A\0"u8) || signature.StartsWith("MM\0\x2A"u8) ||
            signature.StartsWith("II\x2B\0"u8) || signature.StartsWith("MM\0\x2B"u8) ||
            signature.Length >= 12 && signature.StartsWith("RIFF"u8) && signature[8..].StartsWith("WEBP"u8))
            return;
        throw Invalid();
    }

    private async Task ParsePdfAsync(Stream source, Output output, bool deferOcr, CancellationToken token)
    {
        var start = source.Position;
        var pages = ReadPdfTextPages(source, token);
        output.PdfPageCount = pages.Count;
        if (deferOcr)
        {
            foreach (var page in pages)
            {
                output.HasPendingOcr |= string.IsNullOrWhiteSpace(page.Text);
                AddPdfPage(output, page, null, ocrAttempted: false);
            }
            return;
        }
        var scanned = pages.Where(page => string.IsNullOrWhiteSpace(page.Text)).Select(page => page.Number).ToArray();
        IReadOnlyList<AttachmentOcrPage> recognized = [];
        if (scanned.Length != 0)
        {
            try
            {
                source.Position = start;
                if (_ocr is WindowsAttachmentOcr local) recognized = await local.ReadPdfTextAsync(source, scanned, token).ConfigureAwait(false);
                else
                {
                    var bytes = await ReadBoundedAsync(source, MaximumLegacyOcrAdapterBytes, token).ConfigureAwait(false);
                    try { recognized = await _ocr.ReadPdfTextAsync(bytes, scanned, token).ConfigureAwait(false); }
                    finally { CryptographicOperations.ZeroMemory(bytes); }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch { /* Every unavailable scan remains explicitly unread below. */ }
        }
        token.ThrowIfCancellationRequested();
        var recognizedByPage = recognized.ToLookup(item => item.Page);
        foreach (var page in pages)
            AddPdfPage(output, page, recognizedByPage[page.Number].FirstOrDefault()?.Text);
    }

    internal Task<AttachmentParseResult> ParseAcademicPdfAsync(AttachmentPdfPageReader.RenderSession renderer, AttachmentDocumentInfo info,
        List<HarnessImageAsset> images, long maximumImageBytes, CancellationToken token,
        bool preferPreparedVisualToOcr = false, Func<int, bool, string?>? readAvailablePageOcr = null,
        Action<int, string?>? rememberPageOcr = null, Predicate<HarnessImageAsset>? acceptVisual = null) =>
        Task.Run(async () =>
        {
            var pages = ReadPdfTextPages(renderer.Original, token);
            var output = new Output(token, maximumTextBytes: _maximumTextBytes, maximumUnits: _maximumUnits)
            { PdfPageCount = pages.Count };
            var includeVisuals = maximumImageBytes > 0 && pages.Any(page => page.Visuals);
            long imageBytes = 0;
            foreach (var page in pages)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var visualPrepared = preferPreparedVisualToOcr && await TryPrepareVisualAsync(page.Number).ConfigureAwait(false);
                    string? recognized = null;
                    if (string.IsNullOrWhiteSpace(page.Text))
                    {
                        recognized = readAvailablePageOcr?.Invoke(page.Number, visualPrepared);
                        if (recognized is null && !visualPrepared)
                        {
                            recognized = await WindowsAttachmentOcr.ReadPdfPageTextAsync(renderer, page.Number, token).ConfigureAwait(false);
                            token.ThrowIfCancellationRequested();
                            rememberPageOcr?.Invoke(page.Number, recognized);
                        }
                    }
                    AddPdfPage(output, page, recognized, ocrAttempted: !visualPrepared || !string.IsNullOrWhiteSpace(recognized));
                    if (!preferPreparedVisualToOcr) await TryPrepareVisualAsync(page.Number).ConfigureAwait(false);
                }
                finally { renderer.ReleasePage(); }
            }
            token.ThrowIfCancellationRequested();
            return output.Result("pdf");

            async Task<bool> TryPrepareVisualAsync(int number)
            {
                if (!includeVisuals) return false;
                try
                {
                    var pageId = Convert.ToHexString(SHA256.HashData(Utf8.GetBytes($"{info.Id}:page:{number}")));
                    var visual = await renderer.PrepareAsync(info with { Id = pageId }, number, token, retainBitmap: true)
                        .ConfigureAwait(false);
                    if (visual.Image.EncodedByteCount > maximumImageBytes - imageBytes ||
                        acceptVisual?.Invoke(visual.Image) == false)
                    {
                        visual.Image.Dispose();
                        includeVisuals = false;
                        return false;
                    }
                    images.Add(visual.Image);
                    imageBytes += visual.Image.EncodedByteCount;
                    return true;
                }
                catch (AttachmentReadException)
                {
                    // Isolated render failures fall back to OCR on their own page.
                    return false;
                }
            }
        }, token);

    private List<PdfTextPage> ReadPdfTextPages(Stream source, CancellationToken token)
    {
        var pages = new List<PdfTextPage>();
        long pageTextBytes = 0;
        using var document = PdfDocument.Open(new AttachmentReadStream(source));
        if (document.NumberOfPages > _maximumUnits) throw Limit();
        for (var number = 1; number <= document.NumberOfPages; number++)
        {
            token.ThrowIfCancellationRequested();
            var (text, visuals) = ReadPdfPage(document, number);
            pages.Add(new(number, text, visuals));
            pageTextBytes = checked(pageTextBytes + Utf8.GetByteCount(text));
            if (pageTextBytes > _maximumTextBytes) throw Limit();
        }
        return pages;
    }

    private static void AddPdfPage(Output output, PdfTextPage page, string? recognized, bool ocrAttempted = true)
    {
        if (!string.IsNullOrWhiteSpace(page.Text))
        {
            output.Add($"第 {page.Number} 页", page.Text, unreadVisuals: page.Visuals);
            if (page.Visuals) output.Notice(OfficeVisualNotice);
            return;
        }
        if (!ocrAttempted)
        {
            output.Add($"第 {page.Number} 页", string.Empty, unreadVisuals: true);
            return;
        }
        output.Notice(OcrOnlyNotice);
        if (string.IsNullOrWhiteSpace(recognized)) output.Notice($"第 {page.Number} 页未提取到文字，不能视为空白页或已读完。");
        output.Add($"第 {page.Number} 页 · OCR", recognized ?? string.Empty, isOcr: true, unreadVisuals: true);
    }

    private sealed record PdfTextPage(int Number, string Text, bool Visuals);

    private static (string Text, bool Visuals) ReadPdfPage(PdfDocument document, int number)
    {
        var page = document.GetPage(number);
        var text = ContentOrderTextExtractor.GetText(page);
        return (text, page.NumberOfImages > 0 || page.Paths.Count > 0 || string.IsNullOrWhiteSpace(text));
    }

    private static void ParseWord(Stream source, Output output, CancellationToken token)
    {
        using var package = new Package(source, output, token);
        const string main = "word/document.xml";
        var bodyBlocks = package.IsStreaming ? package.ReadWordBodyBlocks(main) :
            (package.Xml(main).Root?.Element(Word + "body") ?? throw Invalid()).Elements();
        ReadWordBlocks(bodyBlocks, "正文", output, token);
        foreach (var relation in package.Relations("word/document.xml"))
        {
            if (relation.External || !(relation.Type.EndsWith("/header", StringComparison.Ordinal) ||
                relation.Type.EndsWith("/footer", StringComparison.Ordinal) || relation.Type.EndsWith("/footnotes", StringComparison.Ordinal) ||
                relation.Type.EndsWith("/endnotes", StringComparison.Ordinal) || relation.Type.EndsWith("/comments", StringComparison.Ordinal))) continue;
            var partPath = package.Resolve("word/document.xml", relation.Target);
            var part = package.Xml(partPath);
            var label = relation.Type[(relation.Type.LastIndexOf('/') + 1)..] switch
            { "header" => "页眉", "footer" => "页脚", "footnotes" => "脚注", "endnotes" => "尾注", _ => "批注" };
            var blocks = part.Root?.Descendants().Where(element => element.Name == Word + "p" && !element.Ancestors(Word + "p").Any()).ToArray() ?? [];
            ReadWordBlocks(blocks, label + "（" + Path.GetFileName(partPath) + "）", output, token);
        }
    }

    private static void ReadWordBlocks(IEnumerable<XElement> blocks, string label, Output output, CancellationToken token)
    {
        var paragraph = 0;
        var table = 0;
        var unknown = 0;
        ReadBlocks(blocks);
        if (output.HasUnreadVisuals) output.Notice(OfficeVisualNotice);

        // Keep shared counters while unwrapping block-level containers. Resetting them
        // on every content control would give several distinct paragraphs the same locator.
        void ReadBlocks(IEnumerable<XElement> nested)
        {
            foreach (var block in nested)
            {
                token.ThrowIfCancellationRequested();
                if (block.Name == Word + "p")
                    output.Add($"{label} 段落 {++paragraph}", WordText(block), unreadVisuals: HasVisuals(block));
                else if (block.Name == Word + "tbl")
                {
                    table++;
                    var rowNumber = 0;
                    foreach (var row in block.Elements(Word + "tr"))
                    {
                        token.ThrowIfCancellationRequested();
                        var cells = row.Elements(Word + "tc").Select((cell, index) =>
                            $"列 {index + 1}：" + string.Join("\n", cell.Descendants(Word + "p").Select(WordText)));
                        output.Add($"{label} 表 {table} 第 {++rowNumber} 行", string.Join("\t", cells), unreadVisuals: HasVisuals(row));
                    }
                }
                else if (block.Name == Word + "sdt")
                {
                    var content = block.Element(Word + "sdtContent");
                    if (content is not null) ReadBlocks(content.Elements());
                    else UnreadBlock();
                }
                else if (block.Name == Word + "sdtContent" || block.Name == Word + "customXml" ||
                    block.Name == Word + "ins" || block.Name == Word + "moveTo")
                    ReadBlocks(block.Elements().Where(element => element.Name != Word + "customXmlPr"));
                else if (block.Name == Word + "sectPr" || block.Name == Word + "bookmarkStart" ||
                    block.Name == Word + "bookmarkEnd" || block.Name == Word + "proofErr" ||
                    block.Name == Word + "permStart" || block.Name == Word + "permEnd")
                { /* Layout and range markers contain no visible body text. */ }
                else UnreadBlock();
            }
        }

        void UnreadBlock()
        {
            output.Notice("文档包含尚未支持的正文结构；相关内容尚未完整读取。");
            output.Add($"{label} 未读结构 {++unknown}", string.Empty, unreadVisuals: true);
        }
    }

    private static string WordText(XElement paragraph)
    {
        var result = new StringBuilder();
        foreach (var element in paragraph.Descendants())
        {
            if (element.Name == Word + "t") result.Append(element.Value);
            else if (element.Name == Word + "tab") result.Append('\t');
            else if (element.Name == Word + "br" || element.Name == Word + "cr") result.Append('\n');
        }
        return result.ToString();
    }

    private static void ParsePresentation(Stream source, Output output, CancellationToken token)
    {
        using var package = new Package(source, output, token);
        const string main = "ppt/presentation.xml";
        var presentation = package.Xml(main);
        var relations = package.Relations(main).ToDictionary(relation => relation.Id, StringComparer.Ordinal);
        var slides = presentation.Root?.Element(Presentation + "sldIdLst")?.Elements(Presentation + "sldId") ?? [];
        var number = 0;
        foreach (var reference in slides)
        {
            token.ThrowIfCancellationRequested();
            number = checked(number + 1);
            if (!output.IsStreaming && number > MaximumUnits) throw Limit();
            var id = (string?)reference.Attribute(Relationship + "id") ?? throw Invalid();
            if (!relations.TryGetValue(id, out var relation) || relation.External) throw Invalid();
            var path = package.Resolve(main, relation.Target);
            var slide = package.Xml(path);
            output.Add($"幻灯片 {number}", DrawingText(slide), unreadVisuals: HasVisuals(slide.Root));
            foreach (var notesRelation in package.Relations(path).Where(item => item.Type.EndsWith("/notesSlide", StringComparison.Ordinal)))
            {
                if (notesRelation.External) { output.HasUnreadVisuals = true; continue; }
                var notes = package.Xml(package.Resolve(path, notesRelation.Target));
                output.Add($"幻灯片 {number} 备注", DrawingText(notes), unreadVisuals: HasVisuals(notes.Root));
            }
        }
        if (output.HasUnreadVisuals) output.Notice(OfficeVisualNotice);
    }

    private static string DrawingText(XDocument document) => string.Join("\n", document.Descendants(Drawing + "p").Select(paragraph =>
    {
        var text = new StringBuilder();
        foreach (var element in paragraph.Descendants())
        {
            if (element.Name == Drawing + "t") text.Append(element.Value);
            else if (element.Name == Drawing + "br") text.Append('\n');
        }
        return text.ToString();
    }));

    private static void ParseWorkbook(Stream source, Output output, CancellationToken token)
    {
        using var package = new Package(source, output, token);
        var workbook = ReadWorkbookParts(package, token);
        foreach (var reference in workbook.Document.Root?.Element(Sheet + "sheets")?.Elements(Sheet + "sheet") ?? [])
        {
            token.ThrowIfCancellationRequested();
            var (name, path) = ResolveWorksheet(package, reference, workbook.Relations);
            var worksheet = output.IsStreaming ? null : package.Xml(path);
            var rows = worksheet is null ? package.ReadSheetRows(path) : worksheet.Root?.Element(Sheet + "sheetData")?.Elements(Sheet + "row") ?? [];
            foreach (var row in ReadWorksheetRows(rows, token))
            {
                var locator = $"工作表「{name}」第 {row.Number.ToString(CultureInfo.InvariantCulture)} 行";
                var cells = ReadRowText(row);
                if (output.IsStreaming) output.AddSequentialText(locator, cells);
                else output.Add(locator, string.Concat(cells));
            }
            if (worksheet is not null && worksheet.Descendants().Any(element => element.Name.LocalName is "drawing" or "legacyDrawing" or "oleObject"))
            { output.HasUnreadVisuals = true; output.Notice(OfficeVisualNotice); }
            _ = package.Relations(path);

            IEnumerable<string> ReadRowText(WorksheetRow row)
            {
                var previous = false;
                foreach (var cell in ReadWorksheetCells(row.Element, row.Number, workbook.Strings, token))
                {
                    var value = cell.Value;
                    if (cell.Formula is { } formula)
                    {
                        output.Notice("电子表格公式未执行或重算；数值按存储值和已有缓存结果读取。");
                        value = "公式：" + (formula.Value.Length != 0 ? formula.Value : "共享公式 " + (string?)formula.Attribute("si")) +
                            "\n缓存值：" + (value.Length != 0 ? value : "（没有缓存结果）");
                    }
                    if (value.Length == 0) continue;
                    if (previous) yield return "\t";
                    yield return cell.Address + "：";
                    yield return value;
                    previous = true;
                }
            }
        }
    }

    // The thumbnail and full-text reader share package validation, relationships and cell decoding.
    // A preview is deliberately only A1:F5, not a claim to have read the whole spreadsheet.
    internal static SpreadsheetPreviewData? ReadSpreadsheetPreview(Stream source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var package = new Package(source, new Output(token), token);
        var workbook = ReadWorkbookParts(package, token);
        foreach (var reference in workbook.Document.Root?.Element(Sheet + "sheets")?.Elements(Sheet + "sheet") ?? [])
        {
            token.ThrowIfCancellationRequested();
            var state = (string?)reference.Attribute("state");
            if (state is "hidden" or "veryHidden") continue;
            if (state is not null and not "visible") throw Invalid();
            var id = (string?)reference.Attribute(Relationship + "id") ?? throw Invalid();
            if (!workbook.Relations.TryGetValue(id, out var relation) || relation.External) throw Invalid();
            if (!relation.Type.EndsWith("/worksheet", StringComparison.Ordinal)) continue;
            var worksheet = ReadWorksheet(package, reference, workbook.Relations);
            if (worksheet.Document.Root?.Name != Sheet + "worksheet") throw Invalid();
            var cells = new string[5, 6];
            for (var row = 0; row < 5; row++)
                for (var column = 0; column < 6; column++) cells[row, column] = string.Empty;
            foreach (var row in ReadWorksheetRows(worksheet.Document, token, maximumRow: 5))
                foreach (var cell in ReadWorksheetCells(row.Element, row.Number, workbook.Strings, token, maximumColumn: 6))
                    cells[row.Number - 1, cell.Column - 1] = cell.Value;
            token.ThrowIfCancellationRequested();
            return new(worksheet.Name, cells);
        }
        return null;
    }

    internal sealed record SpreadsheetPreviewData(string Name, string[,] Cells);
    private sealed record WorkbookParts(XDocument Document, IReadOnlyDictionary<string, PartRelation> Relations, string[] Strings);
    private sealed record WorksheetPart(string Name, string Path, XDocument Document);
    private sealed record WorksheetRow(int Number, XElement Element);
    private sealed record WorksheetCell(string Address, int Column, string Value, XElement? Formula);

    private static WorkbookParts ReadWorkbookParts(Package package, CancellationToken token)
    {
        const string main = "xl/workbook.xml";
        var document = package.Xml(main);
        if (document.Root?.Name != Sheet + "workbook") throw Invalid();
        var relations = package.Relations(main).ToDictionary(item => item.Id, StringComparer.Ordinal);
        string[] strings = [];
        var sharedRelation = relations.Values.FirstOrDefault(item => item.Type.EndsWith("/sharedStrings", StringComparison.Ordinal) && !item.External);
        var sharedPath = sharedRelation is null ? "xl/sharedStrings.xml" : package.Resolve(main, sharedRelation.Target);
        if (package.Contains(sharedPath))
        {
            strings = package.Xml(sharedPath).Root?.Elements(Sheet + "si").Select(element =>
            {
                token.ThrowIfCancellationRequested();
                return SpreadsheetText(element);
            }).ToArray() ?? [];
            if (!package.IsStreaming && strings.Sum(text => (long)Utf8.GetByteCount(text)) > MaximumExtractedTextBytes) throw Limit();
        }
        return new(document, relations, strings);
    }

    private static WorksheetPart ReadWorksheet(Package package, XElement reference, IReadOnlyDictionary<string, PartRelation> relations)
    {
        var (name, path) = ResolveWorksheet(package, reference, relations);
        return new(name, path, package.Xml(path));
    }

    private static (string Name, string Path) ResolveWorksheet(Package package, XElement reference,
        IReadOnlyDictionary<string, PartRelation> relations)
    {
        var name = (string?)reference.Attribute("name") ?? "未命名工作表";
        if (name.Length > 256 || name.Any(char.IsControl)) throw Invalid();
        var id = (string?)reference.Attribute(Relationship + "id") ?? throw Invalid();
        if (!relations.TryGetValue(id, out var relation) || relation.External) throw Invalid();
        return (name, package.Resolve("xl/workbook.xml", relation.Target));
    }

    private static IEnumerable<WorksheetRow> ReadWorksheetRows(XDocument worksheet, CancellationToken token, int maximumRow = 1_048_576) =>
        ReadWorksheetRows(worksheet.Root?.Element(Sheet + "sheetData")?.Elements(Sheet + "row") ?? [], token, maximumRow);

    private static IEnumerable<WorksheetRow> ReadWorksheetRows(IEnumerable<XElement> rows, CancellationToken token, int maximumRow = 1_048_576)
    {
        var previousRow = 0;
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            var rowName = (string?)row.Attribute("r") ?? checked(previousRow + 1).ToString(CultureInfo.InvariantCulture);
            if (rowName.Length is < 1 or > 7 || rowName[0] == '0' || !rowName.All(char.IsAsciiDigit) ||
                !int.TryParse(rowName, NumberStyles.None, CultureInfo.InvariantCulture, out var rowNumber) ||
                rowNumber <= previousRow || rowNumber > 1_048_576) throw Invalid();
            if (rowNumber > maximumRow) yield break;
            previousRow = rowNumber;
            yield return new(rowNumber, row);
        }
    }

    private static IEnumerable<WorksheetCell> ReadWorksheetCells(XElement row, int rowNumber, string[] strings,
        CancellationToken token, int maximumColumn = 16_384)
    {
        var column = 0;
        foreach (var cell in row.Elements(Sheet + "c"))
        {
            token.ThrowIfCancellationRequested();
            var address = (string?)cell.Attribute("r");
            if (address is null) address = ColumnName(++column) + rowNumber.ToString(CultureInfo.InvariantCulture);
            else
            {
                var explicitColumn = ParseCellColumn(address, rowNumber);
                if (explicitColumn <= column) throw Invalid();
                column = explicitColumn;
            }
            if (column > maximumColumn) yield break;
            var value = cell.Element(Sheet + "v")?.Value ?? string.Empty;
            var type = (string?)cell.Attribute("t");
            if (type == "s" && value.Length != 0)
            {
                if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index < 0 || index >= strings.Length) throw Invalid();
                value = strings[index];
            }
            else if (type == "inlineStr") value = SpreadsheetText(cell.Element(Sheet + "is"));
            else if (type == "b") value = value switch { "1" => "TRUE", "0" => "FALSE", "" => "", _ => throw Invalid() };
            yield return new(address, column, value, cell.Element(Sheet + "f"));
        }
    }

    private static string SpreadsheetText(XElement? value) => value is null ? string.Empty :
        string.Concat(value.Descendants(Sheet + "t").Where(element => !element.Ancestors(Sheet + "rPh").Any()).Select(element => element.Value));

    private static string ColumnName(int number)
    {
        if (number > 16_384) throw Limit();
        var result = string.Empty;
        while (number > 0) { number--; result = (char)('A' + number % 26) + result; number /= 26; }
        return result;
    }

    private static int ParseCellColumn(string address, int expectedRow)
    {
        if (address.Length is < 2 or > 10) throw Invalid();
        var index = 0;
        var column = 0;
        while (index < address.Length && address[index] is >= 'A' and <= 'Z')
        {
            if (index >= 3) throw Invalid();
            column = checked(column * 26 + address[index++] - 'A' + 1);
        }
        for (var digit = index; digit < address.Length; digit++)
            if (!char.IsAsciiDigit(address[digit])) throw Invalid();
        if (column is < 1 or > 16_384 || index == address.Length || address[index] == '0' ||
            !int.TryParse(address.AsSpan(index), NumberStyles.None, CultureInfo.InvariantCulture, out var row) ||
            row != expectedRow) throw Invalid();
        return column;
    }

    private static bool HasVisuals(XElement? root) => root is not null && root.DescendantsAndSelf().Any(element =>
        element.Name.LocalName is "drawing" or "pict" or "object" or "altChunk" or "pic" or "chart" or "oleObj" or "cxnSp");

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int maximum, CancellationToken token)
    {
        if (stream.CanSeek && stream.Length - stream.Position > maximum) throw Limit();
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var read = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
            if (read == 0) break;
            if (output.Length + read > maximum) throw Limit();
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static AttachmentReadException Limit() => new("attachment_resource_limit", "附件超过本机单次解析上限；请拆分文件后重试，未静默截断正文。");
    private static AttachmentReadException Invalid() => new("attachment_invalid_format", "附件内部结构无效或引用缺失，未将其标为完整读取。");

    private sealed class Output(CancellationToken token, Action<AttachmentTextUnit, string>? write = null,
        int maximumTextBytes = MaximumExtractedTextBytes, int maximumUnits = MaximumUnits)
    {
        private long _textBytes;
        private int _unitCount;
        private readonly List<string> _notices = [];
        private readonly HashSet<string> _listedNotices = new(StringComparer.Ordinal);
        internal List<AttachmentTextUnit> Units { get; } = [];
        internal bool IsStreaming => write is not null;
        internal int UnitCount => _unitCount;
        internal bool HasUnreadVisuals { get; set; }
        internal bool HasPendingOcr { get; set; }
        internal int? PdfPageCount { get; set; }
        internal void Notice(string text) { if (_listedNotices.Add(text)) _notices.Add(text); }
        internal string PendingNotice => string.Join("；", _notices);
        internal void AppendRemainingNotice()
        {
            if (_notices.Count != 0) AddUnit("读取说明", "", false, HasUnreadVisuals);
        }
        internal void Add(string locator, string text, bool isOcr = false, bool unreadVisuals = false)
        {
            token.ThrowIfCancellationRequested();
            if (text.Any(character => char.IsControl(character) && character is not '\r' and not '\n' and not '\t')) throw Invalid();
            if (!IsStreaming)
            {
                _textBytes = checked(_textBytes + Utf8.GetByteCount(text));
                if (_textBytes > maximumTextBytes) throw Limit();
            }
            HasUnreadVisuals |= unreadVisuals;
            if (text.Length == 0 && !unreadVisuals) return;
            if (text.Length == 0) { AddUnit(locator, string.Empty, isOcr, unreadVisuals); return; }
            for (var offset = 0; offset < text.Length;)
            {
                token.ThrowIfCancellationRequested();
                var length = Math.Min(MaximumUnitCharacters, text.Length - offset);
                if (offset + length < text.Length && char.IsHighSurrogate(text[offset + length - 1])) length--;
                AddUnit(offset == 0 ? locator : locator + "（续）", text.Substring(offset, length), isOcr, unreadVisuals);
                offset += length;
            }
        }
        internal void AddSequentialText(string locator, IEnumerable<string> fragments)
        {
            var buffer = new StringBuilder();
            var continued = false;
            foreach (var fragment in fragments)
            {
                for (var offset = 0; offset < fragment.Length;)
                {
                    token.ThrowIfCancellationRequested();
                    var count = Math.Min(fragment.Length - offset, MaximumUnitCharacters - buffer.Length);
                    if (count > 0 && offset + count < fragment.Length && char.IsHighSurrogate(fragment[offset + count - 1]))
                        count--;
                    buffer.Append(fragment, offset, count);
                    offset += count;
                    if (offset < fragment.Length) Flush();
                }
            }
            if (buffer.Length != 0) Flush();

            void Flush()
            {
                Add(continued ? locator + "（续）" : locator, buffer.ToString());
                continued = true;
                buffer.Clear();
            }
        }
        private void AddUnit(string locator, string text, bool isOcr, bool visuals)
        {
            if (!IsStreaming && _unitCount >= maximumUnits) throw Limit();
            var unit = new AttachmentTextUnit(checked(++_unitCount), locator, text, isOcr, visuals);
            if (write is null) Units.Add(unit);
            else
            {
                write(unit, PendingNotice);
                _notices.Clear();
            }
        }
        internal AttachmentParseResult Result(string format) => new(format, Units.AsReadOnly(), _notices.AsReadOnly(), HasUnreadVisuals)
        { HasPendingOcr = HasPendingOcr, PdfPageCount = PdfPageCount };
    }

    private sealed record PartRelation(string Id, string Type, string Target, bool External);
    private sealed class Package : IDisposable
    {
        private readonly ZipArchive _zip;
        private readonly Dictionary<string, ZipArchiveEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
        private readonly Output _output;
        private readonly CancellationToken _token;
        private long _expandedXml;
        internal bool IsStreaming => _output.IsStreaming;
        private readonly HashSet<string> _streamedParts = new(StringComparer.OrdinalIgnoreCase);
        internal Package(Stream source, Output output, CancellationToken token)
        {
            _output = output; _token = token;
            _zip = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
            try
            {
                if (_zip.Entries.Count > 10_000) throw Limit();
                foreach (var entry in _zip.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.FullName.Length > 512 || entry.FullName.StartsWith('/') || entry.FullName.Contains('\\') || entry.FullName.Contains(':') ||
                        entry.FullName.Split('/').Any(part => part is "." or "..") || !_entries.TryAdd(entry.FullName, entry)) throw Invalid();
                }
            }
            catch { _zip.Dispose(); throw; }
        }
        internal bool Contains(string path) => _entries.ContainsKey(path);
        private OfficeXmlWindowStream OpenXmlWindows(string path)
        {
            // Follow a part once. Repeated relationships cannot trigger repeated inflation.
            if (!_streamedParts.Add(path) || !_entries.TryGetValue(path, out var entry)) throw Invalid();
            if (entry.Length < 1 || entry.CompressedLength < 1) throw Invalid();
            if (entry.Length > MaximumZipEntryBytes && entry.Length / entry.CompressedLength > 1_000) throw Limit();
            return new(entry.Open(), entry.Length, _token);
        }
        internal IEnumerable<XElement> ReadWordBodyBlocks(string path) =>
            ReadXmlWindows(path, Word + "document", Word + "body");

        internal IEnumerable<XElement> ReadSheetRows(string path) =>
            ReadXmlWindows(path, Sheet + "worksheet", Sheet + "sheetData", Sheet + "row");

        private IEnumerable<XElement> ReadXmlWindows(string path, XName root, XName container, XName? record = null)
        {
            using var input = OpenXmlWindows(path);
            using var reader = XmlReader.Create(input, new XmlReaderSettings
                { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersFromEntities = 0 });
            if (reader.MoveToContent() != XmlNodeType.Element || reader.LocalName != root.LocalName ||
                reader.NamespaceURI != root.NamespaceName) throw Invalid();
            var inRows = false;
            var sawContainer = false;
            while (true)
            {
                _token.ThrowIfCancellationRequested();
                input.StartWindow();
                if (!reader.Read()) break;
                if (reader.Depth > 128) throw Limit();
                if (reader.Depth == 1)
                {
                    var isContainer = reader.NodeType == XmlNodeType.Element && reader.LocalName == container.LocalName &&
                        reader.NamespaceURI == container.NamespaceName;
                    if (isContainer && sawContainer) throw Invalid();
                    sawContainer |= isContainer;
                    inRows = isContainer && !reader.IsEmptyElement;
                }
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (inRows && reader.Depth == 2 && (record is null ||
                    reader.LocalName == record.LocalName && reader.NamespaceURI == record.NamespaceName))
                {
                    using var subtree = reader.ReadSubtree();
                    var row = XElement.Load(subtree, LoadOptions.PreserveWhitespace);
                    if (row.Descendants().Any(element => element.Ancestors().Skip(125).Any())) throw Limit();
                    yield return row;
                }
                else if (record is not null && reader.LocalName is ("drawing" or "legacyDrawing" or "oleObject"))
                {
                    _output.HasUnreadVisuals = true;
                    _output.Notice(OfficeVisualNotice);
                }
            }
            if (record is null && !sawContainer) throw Invalid();
        }
        internal XDocument Xml(string path)
        {
            _token.ThrowIfCancellationRequested();
            if (!_entries.TryGetValue(path, out var entry)) throw Invalid();
            if (entry.Length is < 0 or > MaximumZipEntryBytes || _expandedXml + entry.Length > MaximumZipExpandedBytes) throw Limit();
            using var source = entry.Open();
            using var bytes = new MemoryStream();
            var buffer = new byte[32 * 1024];
            while (true)
            {
                _token.ThrowIfCancellationRequested();
                var read = source.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                if (bytes.Length + read > MaximumZipEntryBytes) throw Limit();
                if ((_expandedXml += read) > MaximumZipExpandedBytes) throw Limit();
                bytes.Write(buffer, 0, read);
            }
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                MaxCharactersInDocument = MaximumZipEntryBytes, MaxCharactersFromEntities = 0, CloseInput = false };
            bytes.Position = 0;
            using (var check = XmlReader.Create(bytes, settings))
                while (check.Read()) { _token.ThrowIfCancellationRequested(); if (check.Depth > 128) throw Limit(); }
            bytes.Position = 0;
            using var reader = XmlReader.Create(bytes, settings);
            var document = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
            _token.ThrowIfCancellationRequested();
            return document;
        }
        internal IReadOnlyList<PartRelation> Relations(string part)
        {
            var slash = part.LastIndexOf('/');
            var path = (slash < 0 ? string.Empty : part[..(slash + 1)]) + "_rels/" + part[(slash + 1)..] + ".rels";
            if (!Contains(path)) return [];
            var result = new List<PartRelation>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var value in Xml(path).Root?.Elements() ?? [])
            {
                _token.ThrowIfCancellationRequested();
                var id = (string?)value.Attribute("Id") ?? throw Invalid();
                var type = (string?)value.Attribute("Type") ?? throw Invalid();
                var target = (string?)value.Attribute("Target") ?? throw Invalid();
                if (!ids.Add(id) || id.Length > 256 || type.Length > 1024 || target.Length > 2048) throw Invalid();
                var external = string.Equals((string?)value.Attribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase);
                if (external) _output.Notice(ExternalNotice);
                result.Add(new(id, type, target, external));
            }
            return result.AsReadOnly();
        }
        internal string Resolve(string source, string target)
        {
            if (target.Contains('\\') || target.StartsWith("//", StringComparison.Ordinal)) throw Invalid();
            var baseUri = new Uri("https://attachment-package.invalid/" + source);
            if (!Uri.TryCreate(baseUri, target, out var resolved) || resolved.Scheme != "https" || resolved.Host != baseUri.Host ||
                resolved.UserInfo.Length != 0 || resolved.Query.Length != 0 || resolved.Fragment.Length != 0) throw Invalid();
            var path = Uri.UnescapeDataString(resolved.AbsolutePath).TrimStart('/');
            if (path.Contains('\\') || path.Split('/').Any(part => part is "." or "..") || !Contains(path)) throw Invalid();
            return path;
        }
        public void Dispose() => _zip.Dispose();
    }
}
