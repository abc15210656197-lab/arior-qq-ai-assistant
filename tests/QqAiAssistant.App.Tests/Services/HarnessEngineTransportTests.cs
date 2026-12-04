using System.IO;
using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class HarnessEngineTransportTests
{
    [Fact]
    public async Task ExecutableVerificationReadsBytesEvenWithUnchangedFileMetadata()
    {
        var path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"synthetic-harness-engine-{Guid.NewGuid():N}.bin");
        var original = Encoding.ASCII.GetBytes("fixture A");
        var modified = Encoding.ASCII.GetBytes("fixture B");
        var sha256 = Convert.ToHexString(SHA256.HashData(original));
        try
        {
            await File.WriteAllBytesAsync(path, original);
            var length = new FileInfo(path).Length;
            var lastWrite = File.GetLastWriteTimeUtc(path);
            await HarnessEngineClient.VerifyExecutableAsync(path, sha256, CancellationToken.None);

            await File.WriteAllBytesAsync(path, modified);
            File.SetLastWriteTimeUtc(path, lastWrite);
            Assert.Equal(length, new FileInfo(path).Length);
            Assert.Equal(lastWrite, File.GetLastWriteTimeUtc(path));
            var error = await Assert.ThrowsAsync<LocalAiException>(
                () => HarnessEngineClient.VerifyExecutableAsync(path, sha256, CancellationToken.None));

            Assert.Equal("engine_integrity", error.Code);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task BoundedReaderKeepsBufferedLinesAndHandlesSplitCrlfAndFinalLine()
    {
        var first = new string('中', 4095);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(first + "\r\n\r\n尾行\r"));
        using var source = new StreamReader(stream, new UTF8Encoding(false, true));
        var reader = new HarnessEngineClient.BoundedLineReader(source);

        Assert.Equal(first, await reader.ReadAsync(4096, CancellationToken.None));
        Assert.Equal(string.Empty, await reader.ReadAsync(1, CancellationToken.None));
        Assert.Equal("尾行\r", await reader.ReadAsync(3, CancellationToken.None));
        Assert.Null(await reader.ReadAsync(3, CancellationToken.None));
    }

    [Fact]
    public async Task BoundedReaderRejectsAnOverLimitLine()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(new string('a', 4097) + "\n"));
        using var source = new StreamReader(stream);
        var reader = new HarnessEngineClient.BoundedLineReader(source);

        var error = await Assert.ThrowsAsync<LocalAiException>(() => reader.ReadAsync(4096, CancellationToken.None));

        Assert.Equal("engine_response_size", error.Code);
    }

    [Theory]
    [InlineData("""{"type":"session.idle","properties":{"sessionID":"ses_current"}}""", true)]
    [InlineData("""{"payload":{"type":"session.status","properties":{"sessionID":"ses_current","status":{"type":"idle"}}}}""", true)]
    [InlineData("""{"type":"message.updated","properties":{"info":{"sessionID":"ses_current","role":"assistant","finish":"stop","time":{"completed":1}}}}""", true)]
    [InlineData("""{"type":"message.updated","properties":{"info":{"sessionID":"ses_current","role":"assistant","finish":"tool-calls","time":{"completed":1}}}}""", false)]
    [InlineData("""{"type":"session.idle","properties":{"sessionID":"ses_other"}}""", false)]
    [InlineData("""{"type":"session.status","properties":{"sessionID":"ses_current","status":{"type":"busy"}}}""", false)]
    public async Task TerminalEventsWakeOnlyTheirSessionAndCoalesce(string payload, bool expected)
    {
        var sse = $"data: {payload}\r\n\r\ndata: {payload}\r\n\r\n";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(sse));
        using var source = new StreamReader(stream);
        using var wake = new SemaphoreSlim(0, 1);
        var reader = new HarnessEngineClient.BoundedLineReader(source);

        var error = await Assert.ThrowsAsync<LocalAiException>(() =>
            HarnessEngineClient.PumpEventsAsync(reader, "ses_current", null, wake, CancellationToken.None));

        Assert.Equal("engine_events_closed", error.Code);
        Assert.Equal(expected, await wake.WaitAsync(0));
        Assert.False(await wake.WaitAsync(0));
    }
}
