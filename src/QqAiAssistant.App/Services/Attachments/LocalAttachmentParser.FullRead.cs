using System.Globalization;
using System.IO;
using System.Threading.Channels;
using QqAiAssistant.App.Services.Harness;
using UglyToad.PdfPig;

namespace QqAiAssistant.App.Services.Attachments;

public sealed partial class LocalAttachmentParser
{
    internal static bool SupportsFullReadDocument(string displayName) =>
        Path.GetExtension(displayName).ToLowerInvariant() is ".docx" or ".pptx" or ".xlsx" or ".pdf";

    internal static HarnessFileReadLease OpenFullReadDocument(Stream original, HarnessFileMaterialDescriptor file,
        Action<CancellationToken> verify,
        Func<AttachmentPdfPageReader.RenderSession, int, CancellationToken, Task<HarnessImageAsset>> readPageImage,
        CancellationToken lifetimeToken, bool preferPdfPageImages = false)
    {
        var format = Path.GetExtension(file.DisplayName).TrimStart('.').ToLowerInvariant();
        verify(lifetimeToken);
        original.Position = 0;
        return format == "pdf"
            ? OpenPdfFullRead(original, file, verify, readPageImage, preferPdfPageImages)
            : new OfficeFullRead(original, file, format, verify, lifetimeToken).CreateLease();
    }

    private static HarnessFileReadLease OpenPdfFullRead(Stream original, HarnessFileMaterialDescriptor file,
        Action<CancellationToken> verify,
        Func<AttachmentPdfPageReader.RenderSession, int, CancellationToken, Task<HarnessImageAsset>> readPageImage,
        bool preferPdfPageImages)
    {
        PdfDocument document;
        try { document = PdfDocument.Open(new AttachmentReadStream(original)); }
        catch (Exception error) when (error is not OperationCanceledException) { throw Invalid(); }
        var renderer = new AttachmentPdfPageReader.RenderSession(original, fullRead: true);
        var owner = new PdfFullReadOwner(original, document, renderer);
        var current = 0;
        var page = 0;
        var chunks = new Queue<AttachmentTextUnit>();
        var unit = default(AttachmentTextUnit);
        int? visualPage = null;
        var output = new Output(CancellationToken.None, (text, _) => chunks.Enqueue(text));
        var info = new AttachmentDocumentInfo(file.Id, file.DisplayName, "pdf", int.MaxValue, 0, false,
            string.Empty, file.SourceMessageId);
        return new HarnessFileReadLease(async (number, offset, maxBytes, token) =>
        {
            verify(token);
            if (number < 1 || number != current && (number != current + 1 || chunks.Count == 0 && page >= document.NumberOfPages))
                throw new HarnessMaterialReadException("invalid_file_page");
            if (number != current)
            {
                visualPage = null;
                if (chunks.Count == 0)
                {
                    renderer.ReleasePage();
                    var nextPage = page + 1;
                    string text;
                    bool visuals;
                    try { (text, visuals) = ReadPdfPage(document, nextPage); }
                    catch (Exception error) when (error is not OperationCanceledException) { throw Invalid(); }
                    var requiresOcr = string.IsNullOrWhiteSpace(text);
                    var usedOcr = requiresOcr && !preferPdfPageImages;
                    if (usedOcr)
                    {
                        text = await WindowsAttachmentOcr.ReadPdfPageTextAsync(renderer, nextPage, token).ConfigureAwait(false)
                            ?? string.Empty;
                    }
                    if (requiresOcr && !usedOcr) text = string.Empty;
                    verify(token);
                    page = nextPage;
                    visualPage = requiresOcr ? page : null;
                    var locator = "第 " + page.ToString(CultureInfo.InvariantCulture) + " 页" + (usedOcr ? " · OCR" : string.Empty);
                    output.Add(locator, text, isOcr: usedOcr, unreadVisuals: visuals);
                }
                unit = chunks.Dequeue();
                current = number;
            }
            verify(token);
            var result = HarnessFileMaterialPageBuilder.Build(file, info, unit!, offset, maxBytes);
            var hasNext = chunks.Count != 0 || page < document.NumberOfPages;
            return result with
            {
                NextUnitNumber = hasNext ? result.NextUnitNumber : null,
                TotalUnits = hasNext ? 0 : current,
                VisualPageNumber = offset == 0 ? visualPage : null
            };
        }, async (number, token) =>
        {
            verify(token);
            if (number < 1 || number > document.NumberOfPages) throw new HarnessMaterialReadException("invalid_file_page");
            var retainBitmapOnFailure = preferPdfPageImages && number == visualPage;
            try
            {
                var image = await readPageImage(renderer, number, token).ConfigureAwait(false);
                retainBitmapOnFailure = false;
                try { verify(token); return image; }
                catch { image.Dispose(); throw; }
            }
            finally
            {
                // Keep a failed render's bitmap for immediate OCR, never across delivery of an encoded image.
                if (!retainBitmapOnFailure || token.IsCancellationRequested) renderer.ReleasePage();
            }
        }, owner)
        {
            PdfPageCount = document.NumberOfPages,
            ReadPdfPageTextFallback = preferPdfPageImages ? ReadCurrentScanTextAsync : null
        };

        async Task<string?> ReadCurrentScanTextAsync(int number, CancellationToken token)
        {
            verify(token);
            if (number != visualPage) throw new HarnessMaterialReadException("invalid_file_page");
            try
            {
                var text = await WindowsAttachmentOcr.ReadPdfPageTextAsync(renderer, number, token).ConfigureAwait(false);
                verify(token);
                return string.IsNullOrWhiteSpace(text) ? null : text;
            }
            finally { renderer.ReleasePage(); }
        }
    }

    private sealed class PdfFullReadOwner(Stream original, PdfDocument document, AttachmentPdfPageReader.RenderSession renderer) : IDisposable
    {
        public void Dispose()
        {
            try { renderer.Dispose(); }
            finally
            {
                try { document.Dispose(); }
                finally { original.Dispose(); }
            }
        }
    }

    // XmlReader consumes a worksheet sequentially. The ZIP's declared length is checked against the actual
    // inflation, and no XML element can make the reader buffer an unbounded amount of decompressed input.
    private sealed class OfficeXmlWindowStream(Stream input, long declaredLength, CancellationToken token) : Stream
    {
        private long _total;
        private long _windowStart;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        internal void StartWindow() => _windowStart = _total;
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty) return 0;
            token.ThrowIfCancellationRequested();
            var remaining = Math.Min(declaredLength - _total, MaximumZipEntryBytes - (_total - _windowStart));
            var read = input.Read(buffer[..(int)Math.Min(buffer.Length, remaining + 1)]);
            if (read > declaredLength - _total || read == 0 && _total != declaredLength) throw Invalid();
            if (read > remaining) throw Limit();
            _total += read;
            return read;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) input.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class OfficeFullRead
    {
        private readonly Stream _original;
        private readonly HarnessFileMaterialDescriptor _file;
        private readonly string _format;
        private readonly Action<CancellationToken> _verify;
        private readonly CancellationTokenSource _stop;
        private readonly Channel<(AttachmentTextUnit Unit, string Notice)> _units = Channel.CreateBounded<(AttachmentTextUnit, string)>(
            new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true });
        private (AttachmentTextUnit Unit, string Notice)? _current;
        private readonly Task _producer;

        internal OfficeFullRead(Stream original, HarnessFileMaterialDescriptor file, string format,
            Action<CancellationToken> verify, CancellationToken lifetimeToken)
        {
            _original = original;
            _file = file;
            _format = format;
            _verify = verify;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
            _producer = Task.Run(Produce);
        }

        internal HarnessFileReadLease CreateLease() =>
            new(ReadAsync, (_, _) => throw new HarnessMaterialReadException("file_page_image_unsupported"), new OfficeOwner(this));

        private void Produce()
        {
            Exception? failure = null;
            try
            {
                var token = _stop.Token;
                var output = new Output(token, (unit, notice) =>
                    _units.Writer.WriteAsync((unit, notice), token).AsTask().GetAwaiter().GetResult());
                switch (_format)
                {
                    case "docx": ParseWord(_original, output, token); break;
                    case "pptx": ParsePresentation(_original, output, token); break;
                    case "xlsx": ParseWorkbook(_original, output, token); break;
                    default: throw Invalid();
                }
                if (output.UnitCount == 0 && !output.HasUnreadVisuals)
                    throw new HarnessMaterialReadException("file_content_unavailable");
                output.AppendRemainingNotice();
            }
            catch (Exception error) when (error is OperationCanceledException or AttachmentReadException or HarnessMaterialReadException)
            { failure = error; }
            catch { failure = Invalid(); }
            finally { _units.Writer.Complete(failure); }
        }

        private async Task<HarnessFileMaterialPage> ReadAsync(int number, int offset, int maxBytes, CancellationToken token)
        {
            _verify(token);
            var previous = _current?.Unit.Number ?? 0;
            if (number < 1 || number != previous && number != previous + 1)
                throw new HarnessMaterialReadException("invalid_file_page");
            if (number != previous)
            {
                try { _current = await _units.Reader.ReadAsync(token).ConfigureAwait(false); }
                catch (ChannelClosedException error) when (error.InnerException is AttachmentReadException attachment) { throw attachment; }
                catch (ChannelClosedException error) when (error.InnerException is HarnessMaterialReadException material) { throw material; }
                catch (ChannelClosedException) { throw new HarnessMaterialReadException("file_content_unavailable"); }
            }
            _verify(token);
            var (unit, notice) = _current!.Value;
            var info = new AttachmentDocumentInfo(_file.Id, _file.DisplayName, _format, int.MaxValue, 0, false, notice, _file.SourceMessageId);
            var result = HarnessFileMaterialPageBuilder.Build(_file, info, unit, offset, maxBytes);
            if (result.NextUnitNumber.HasValue)
            {
                try
                {
                    if (!await _units.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                    {
                        _verify(token);
                        return result with { NextUnitNumber = null, TotalUnits = number };
                    }
                }
                catch (Exception error) when (error is AttachmentReadException or HarnessMaterialReadException)
                { /* Deliver this unit and report the terminal failure on the next read. */ }
            }
            _verify(token);
            return result with { TotalUnits = 0 };
        }

        private sealed class OfficeOwner(OfficeFullRead state) : IDisposable
        {
            public void Dispose()
            {
                state._stop.Cancel();
                try { state._producer.GetAwaiter().GetResult(); }
                finally
                {
                    state._stop.Dispose();
                    state._original.Dispose();
                }
            }
        }
    }
}
