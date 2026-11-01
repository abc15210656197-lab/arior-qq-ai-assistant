using System.IO;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;

namespace QqAiAssistant.App.Tests.Services;

public sealed class QqFileSnapshotReaderTests
{
    private static readonly Uri Url = new("https://gzc-download.ftn.qq.com/synthetic");
    [Fact]
    public async Task WorkingUrlDoesNotInvokeTheNativeDownload()
    {
        var native = 0; var checks = 0;
        using var bytes = await QqFileSnapshotReader.ReadAsync(_ => Task.FromResult(Url), (_, _) => Task.FromResult(new MemoryStream([1, 2, 3])),
            _ => { native++; throw new InvalidOperationException(); }, () => checks++, default);
        Assert.Equal(0, native); Assert.Equal(3, bytes.Length); Assert.Equal(0, bytes.Position); Assert.Equal(3, checks);
    }
    [Theory]
    [InlineData("qq_source_rejected")]
    [InlineData("qq_download_address_rejected")]
    [InlineData("qq_source_transport")]
    public async Task UnavailableUrlUsesOnlyTheCapturedNativeCapability(string code)
    {
        var native = 0; var urlReads = 0;
        using var bytes = await QqFileSnapshotReader.ReadAsync(_ => throw new AttachmentReadException(code, "synthetic"),
            (_, _) => { urlReads++; throw new InvalidOperationException(); },
            _ => { native++; return Task.FromResult(new MemoryStream([4, 5])); }, () => { }, default);
        Assert.Equal(1, native); Assert.Equal(0, urlReads); Assert.Equal(new byte[] { 4, 5 }, bytes.ToArray());
    }
    [Theory]
    [InlineData("outside_scope")]
    [InlineData("source_changed")]
    [InlineData("file_size")]
    public async Task IdentityAndSizeFailuresNeverSwitchCapabilities(string code)
    {
        var native = 0;
        var error = await Assert.ThrowsAsync<AttachmentReadException>(() => QqFileSnapshotReader.ReadAsync(
            _ => throw new AttachmentReadException(code, "synthetic"), (_, _) => throw new InvalidOperationException(),
            _ => { native++; return Task.FromResult(new MemoryStream([1])); }, () => { }, default));
        Assert.Equal(code, error.Code); Assert.Equal(0, native);
    }
    [Fact]
    public async Task RevokedSourceDisposesAndClearsAnAlreadyDownloadedSnapshot()
    {
        var checks = 0; var snapshot = new TrackingStream(); snapshot.Write([1, 2, 3]); var raw = snapshot.GetBuffer();
        await Assert.ThrowsAsync<AttachmentReadException>(() => QqFileSnapshotReader.ReadAsync(_ => Task.FromResult(Url),
            (_, _) => Task.FromResult<MemoryStream>(snapshot), null,
            () => { if (++checks == 3) throw new AttachmentReadException("outside_scope", "synthetic"); }, default));
        Assert.True(snapshot.Disposed); Assert.All(raw, value => Assert.Equal(0, value));
    }
    [Fact]
    public async Task CancellationBeforeWorkNeverStartsEitherTransfer()
    {
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel(); var calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => QqFileSnapshotReader.ReadAsync(
            _ => { calls++; return Task.FromResult(Url); }, (_, _) => { calls++; return Task.FromResult(new MemoryStream([1])); },
            _ => { calls++; return Task.FromResult(new MemoryStream([1])); }, () => { }, cancelled.Token));
        Assert.Equal(0, calls);
    }
    [Fact]
    public async Task EmptyNativeResultCannotBecomeAParsedAttachment()
    {
        var snapshot = new TrackingStream();
        var error = await Assert.ThrowsAsync<AttachmentReadException>(() => QqFileSnapshotReader.ReadAsync(
            _ => throw new AttachmentReadException("qq_source_rejected", "synthetic"), (_, _) => throw new InvalidOperationException(),
            _ => Task.FromResult<MemoryStream>(snapshot), () => { }, default));
        Assert.Equal("file_size", error.Code); Assert.True(snapshot.Disposed);
    }
    private sealed class TrackingStream : MemoryStream
    {
        internal bool Disposed;
        protected override void Dispose(bool disposing) { if (disposing) Disposed = true; base.Dispose(disposing); }
    }
}
