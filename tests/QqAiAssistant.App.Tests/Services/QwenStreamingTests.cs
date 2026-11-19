using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class QwenStreamingTests
{
    private const string SyntheticKey = "sk-synthetic-stream-test-only-not-real";
    private const string Done = "data: [DONE]\n\n";

    [Fact]
    public async Task StreamingUsesApprovedEndpointClosedOptionsActualUsageAndRestoresCitations()
    {
        var updates = new List<AiStreamingProgress>();
        var handler = new StreamHandler(body =>
        {
            var alias = Alias(body);
            return Bytes(Chunk("周五") + Chunk($"提交。[message_id:{alias}]") + Finish() + Usage() + Done, 7);
        });
        using var client = Client(handler);
        var answer = await client.CompleteStreamingAsync(Request(), new InlineProgress(updates.Add));
        Assert.Equal("周五提交。[message_id:fixture:42]", answer.Answer);
        Assert.Equal(AiCompletionStatus.Completed, answer.Status);
        Assert.Equal(new AiTokenUsage(20, 10, 30), answer.Usage);
        Assert.Equal(2, updates.Count);
        Assert.Equal("周五", updates[0].Text);
        Assert.Equal(updates[^1].Text.Length, updates[^1].ReceivedCharacters);
        Assert.DoesNotContain("fixture:42", updates[^1].Text, StringComparison.Ordinal);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(ApiConnection.BailianBaseUrl + "/chat/completions", handler.Endpoint!.AbsoluteUri);
        Assert.Equal("Bearer " + SyntheticKey, handler.Authorization);
        Assert.Equal("text/event-stream", handler.Accept);
        Assert.DoesNotContain(SyntheticKey, handler.Body!, StringComparison.Ordinal);
        using var wire = JsonDocument.Parse(handler.Body!);
        Assert.Equal(new[] { "model", "messages", "enable_thinking", "max_tokens", "stream", "stream_options" },
            wire.RootElement.EnumerateObject().Select(property => property.Name));
        Assert.True(wire.RootElement.GetProperty("stream").GetBoolean());
        Assert.True(wire.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.False(wire.RootElement.GetProperty("enable_thinking").GetBoolean());
        Assert.Equal(QwenAiDefaults.MaximumOutputTokens, wire.RootElement.GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public async Task StreamingFinalUsageKeepsReportedCacheHitsAsPartOfPromptTokens()
    {
        const string usage = "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":20,\"completion_tokens\":10,\"total_tokens\":30,\"prompt_tokens_details\":{\"cached_tokens\":12}}}\n\n";
        using var client = Client(new StreamHandler(_ => Bytes(Chunk("合成回答") + Finish() + usage + Done, 3)));
        var answer = await client.CompleteStreamingAsync(Request());
        Assert.Equal(20, answer.Usage!.InputTokens);
        Assert.Equal(30, answer.Usage.TotalTokens);
        Assert.Equal(12, answer.Usage.CachedInputTokens);
        Assert.Equal(1, answer.Usage.CachedInputReportedRequests);
    }

    [Fact]
    public async Task FirstPreviewArrivesBeforeTheResponseFinishes()
    {
        var seen = new TaskCompletionSource<AiStreamingProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StreamHandler(_ => new PausedStream(Encoding.UTF8.GetBytes(Chunk("第一段")),
            Encoding.UTF8.GetBytes(Chunk("第二段") + Finish() + Done), release.Task));
        using var client = Client(handler);
        var result = client.CompleteStreamingAsync(Request(), new InlineProgress(update => seen.TrySetResult(update)));
        Assert.Equal("第一段", (await seen.Task.WaitAsync(TimeSpan.FromSeconds(3))).Text);
        Assert.False(result.IsCompleted);
        release.SetResult();
        Assert.Equal("第一段第二段", (await result.WaitAsync(TimeSpan.FromSeconds(3))).Answer);
    }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4096)]
    public async Task Utf8CharactersAndSseFramesCanCrossArbitraryNetworkReadBoundaries(int size)
    {
        using var client = Client(new StreamHandler(_ => Bytes(Chunk("南大🌟") + Chunk("图书馆") + Finish() + Done, size)));
        Assert.Equal("南大🌟图书馆", (await client.CompleteStreamingAsync(Request())).Answer);
    }

    [Fact]
    public async Task MultilineSseDataCommentsBomAndCrLfAreHandledWithoutBecomingText()
    {
        var data = "\uFEFF: heartbeat\r\n\r\nevent: message\r\nid: harmless\r\nretry: 1000\r\n" +
            "data: {\r\ndata: \"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"样例\"},\"finish_reason\":null}]\r\ndata: }\r\n\r\n" +
            Finish().Replace("\n", "\r\n") + Done.Replace("\n", "\r\n");
        using var client = Client(new StreamHandler(_ => Bytes(data, 2)));
        Assert.Equal("样例", (await client.CompleteStreamingAsync(Request())).Answer);
    }

    [Theory]
    [InlineData(false, true)] [InlineData(true, false)] [InlineData(false, false)]
    public async Task MissingFinishOrDoneNeverProducesCompletedAnswer(bool finish, bool done)
    {
        var handler = new StreamHandler(_ => Bytes(Chunk("未完成") + (finish ? Finish() : "") + (done ? Done : "")));
        using var client = Client(handler);
        var failure = await Assert.ThrowsAsync<LocalAiException>(() => client.CompleteStreamingAsync(Request()));
        Assert.Equal("incomplete_stream", failure.Code);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("length", AiCompletionStatus.Incomplete)]
    [InlineData("content_filter", AiCompletionStatus.Refused)]
    public async Task TruncationAndRefusalRemainExplicit(string reason, AiCompletionStatus expected)
    {
        using var client = Client(new StreamHandler(_ => Bytes(Chunk("部分回答") + Finish(reason) + Done)));
        Assert.Equal(expected, (await client.CompleteStreamingAsync(Request())).Status);
    }

    [Theory]
    [InlineData("{\"choices\":[],\"choices\":[]}")]
    [InlineData("{\"choices\":[{\"index\":0,\"delta\":{\"content\":\"a\",\"content\":\"b\"},\"finish_reason\":null}]}")]
    [InlineData("{\"choices\":[{\"index\":1,\"delta\":{\"content\":\"a\"},\"finish_reason\":null}]}")]
    [InlineData("{\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":null},{\"index\":1,\"delta\":{},\"finish_reason\":null}]}")]
    [InlineData("[]")]
    [InlineData("not-json")]
    public async Task MalformedOrAmbiguousFramesAreRejected(string frame)
    {
        using var client = Client(new StreamHandler(_ => Bytes("data: " + frame + "\n\n" + Finish() + Done)));
        Assert.Equal("invalid_response", (await Assert.ThrowsAsync<LocalAiException>(() =>
            client.CompleteStreamingAsync(Request()))).Code);
    }

    [Theory]
    [InlineData("{\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[]},\"finish_reason\":null}]}")]
    [InlineData("{\"choices\":[{\"index\":0,\"delta\":{\"function_call\":{}},\"finish_reason\":null}]}")]
    [InlineData("{\"choices\":[{\"index\":0,\"delta\":{\"role\":\"user\"},\"finish_reason\":null}]}")]
    [InlineData("{\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"hidden thought\"},\"finish_reason\":null}]}")]
    [InlineData("{\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"unknown\"}]}")]
    [InlineData("{\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}")]
    public async Task ToolCallsOtherRolesReasoningAndUnknownFinishCannotBecomeAnswers(string frame)
    {
        using var client = Client(new StreamHandler(_ => Bytes("data: " + frame + "\n\n" + Done)));
        Assert.Equal("unsupported_response", (await Assert.ThrowsAsync<LocalAiException>(() =>
            client.CompleteStreamingAsync(Request()))).Code);
    }

    [Fact]
    public async Task UnknownCitationAfterPreviewIsRemovedFromTheFinalAnswer()
    {
        var previews = new List<AiStreamingProgress>();
        using var client = Client(new StreamHandler(_ => Bytes(Chunk("看似回答[message_id:unknown]") + Finish() + Done)));
        var completion = await client.CompleteStreamingAsync(Request(), new InlineProgress(previews.Add));
        // The previewed marker never reaches the final answer as a source; it is counted for disclosure.
        Assert.Equal("看似回答", completion.Answer);
        Assert.Equal(1, completion.DroppedCitations);
        Assert.NotEmpty(previews);
    }

    [Fact]
    public async Task TextAfterFinishAndRepeatedUsageAreNotSilentlyAccepted()
    {
        foreach (var response in new[]
                 {
                     Chunk("a") + Finish() + Chunk("late") + Done,
                     Chunk("a") + Finish() + Usage() + Usage() + Done,
                     Chunk("a") + Finish() + Finish() + Done
                 })
        {
            using var client = Client(new StreamHandler(_ => Bytes(response)));
            Assert.Equal("invalid_response", (await Assert.ThrowsAsync<LocalAiException>(() =>
                client.CompleteStreamingAsync(Request()))).Code);
        }
    }

    [Fact]
    public async Task MissingAndMalformedUsageAreNotEstimated()
    {
        foreach (var usage in new[] { "", "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":-1,\"completion_tokens\":1,\"total_tokens\":0}}\n\n" })
        {
            using var client = Client(new StreamHandler(_ => Bytes(Chunk("样例") + Finish() + usage + Done)));
            Assert.Null((await client.CompleteStreamingAsync(Request())).Usage);
        }
    }

    [Fact]
    public async Task ExactAnswerLimitIsAllowedButLargerAnswerIsRejected()
    {
        using var exact = Client(new StreamHandler(_ => Bytes(Chunk(new string('x', 400_000)) + Finish() + Done)));
        Assert.Equal(400_000, (await exact.CompleteStreamingAsync(Request())).Answer.Length);
        using var oversized = Client(new StreamHandler(_ => Bytes(Chunk(new string('x', 400_001)) + Finish() + Done)));
        Assert.Equal("response_too_large", (await Assert.ThrowsAsync<LocalAiException>(() =>
            oversized.CompleteStreamingAsync(Request()))).Code);
    }

    [Fact]
    public async Task OversizedWireDataIsRejectedWithAndWithoutContentLength()
    {
        var heartbeat = ": heartbeat\n\n";
        var response = string.Concat(Enumerable.Repeat(heartbeat,
            QwenAiClient.MaximumStreamingResponseBytes / heartbeat.Length + 1));
        var bytes = Encoding.UTF8.GetBytes(response);
        foreach (var knownLength in new[] { true, false })
        {
            var handler = new StreamHandler(_ => new ChunkedStream(bytes, 4096), knownLength: knownLength ? bytes.Length : null);
            using var client = Client(handler);
            Assert.Equal("response_too_large", (await Assert.ThrowsAsync<LocalAiException>(() =>
                client.CompleteStreamingAsync(Request()))).Code);
            Assert.Equal(1, handler.Calls);
        }
    }

    [Fact]
    public async Task SseEnvelopeOverheadAboveTheNonStreamingLimitDoesNotRejectANormalAnswer()
    {
        var emptyChunk = Chunk("");
        var response = string.Concat(Enumerable.Repeat(emptyChunk,
            LocalAiClient.MaximumResponseBytes / Encoding.UTF8.GetByteCount(emptyChunk) + 1)) +
            Chunk("合成正文很短") + Finish() + Usage() + Done;
        Assert.True(Encoding.UTF8.GetByteCount(response) > LocalAiClient.MaximumResponseBytes);
        Assert.True(Encoding.UTF8.GetByteCount(response) < QwenAiClient.MaximumStreamingResponseBytes);
        using var client = Client(new StreamHandler(_ => Bytes(response)));
        Assert.Equal("合成正文很短", (await client.CompleteStreamingAsync(Request())).Answer);
    }

    [Fact]
    public async Task IndividualSseEventStillHasTheSmallerLimit()
    {
        var padding = new string(' ', LocalAiClient.MaximumResponseBytes + 1);
        using var client = Client(new StreamHandler(_ => Bytes("data: " + padding + "{}\n\n")));
        Assert.Equal("response_too_large", (await Assert.ThrowsAsync<LocalAiException>(() =>
            client.CompleteStreamingAsync(Request()))).Code);
    }

    [Theory]
    [InlineData(401, "authentication_failed")] [InlineData(403, "authentication_failed")]
    [InlineData(402, "rate_limited")] [InlineData(429, "rate_limited")]
    [InlineData(302, "redirect_rejected")] [InlineData(500, "request_failed")]
    public async Task ProviderErrorsNeverRetryFallbackOrExposeResponseBody(int status, string code)
    {
        var handler = new StreamHandler(_ => Bytes(SyntheticKey + " private-body"), (HttpStatusCode)status);
        using var client = Client(handler);
        var failure = await Assert.ThrowsAsync<LocalAiException>(() => client.CompleteStreamingAsync(Request()));
        Assert.Equal(code, failure.Code);
        Assert.Null(failure.InnerException);
        Assert.DoesNotContain(SyntheticKey, failure.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("private-body", failure.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task NonSseContentAndErrorEventsCannotCauseAnAutomaticNonStreamingRetry()
    {
        var wrongType = new StreamHandler(_ => Bytes("private-body"), mediaType: "application/json");
        using var first = Client(wrongType);
        Assert.Equal("unsupported_response", (await Assert.ThrowsAsync<LocalAiException>(() =>
            first.CompleteStreamingAsync(Request()))).Code);
        Assert.Equal(1, wrongType.Calls);
        var errorEvent = new StreamHandler(_ => Bytes("event: error\ndata: private-body\n\n"));
        using var second = Client(errorEvent);
        Assert.Equal("request_failed", (await Assert.ThrowsAsync<LocalAiException>(() =>
            second.CompleteStreamingAsync(Request()))).Code);
        Assert.Equal(1, errorEvent.Calls);
    }

    [Fact]
    public async Task InvalidUtf8IsRejectedWithoutEchoingUntrustedInput()
    {
        using var client = Client(new StreamHandler(_ => new ChunkedStream([0x64, 0x61, 0x74, 0x61, 0x3A, 0xFF, 0x0A], 1)));
        Assert.Equal("invalid_response", (await Assert.ThrowsAsync<LocalAiException>(() =>
            client.CompleteStreamingAsync(Request()))).Code);
    }

    [Fact]
    public async Task CancellationAfterFirstPreviewCannotReturnLateCompletedResponse()
    {
        using var cancel = new CancellationTokenSource();
        var handler = new StreamHandler(_ => Bytes(Chunk("第一段") + Chunk("迟到第二段") + Finish() + Done, 4));
        using var client = Client(handler);
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.CompleteStreamingAsync(Request(),
            new InlineProgress(_ => cancel.Cancel()), cancel.Token));
        Assert.Equal(cancel.Token, failure.CancellationToken);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task TimeoutDuringStreamingReadIsSanitizedAndDoesNotRetry()
    {
        var handler = new StreamHandler(_ => new PausedStream([], [], new TaskCompletionSource().Task));
        using var client = new QwenAiClient(() => SyntheticKey, handler, TimeSpan.FromMilliseconds(50));
        Assert.Equal("timeout", (await Assert.ThrowsAsync<LocalAiException>(() =>
            client.CompleteStreamingAsync(Request()))).Code);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task PreCancelledDisposedWrongModelAndMissingKeyNeverReachTransport()
    {
        var handler = new StreamHandler(_ => Bytes(""));
        using var client = Client(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.CompleteStreamingAsync(Request(),
            cancellationToken: new CancellationToken(true)));
        await Assert.ThrowsAsync<LocalAiException>(() => client.CompleteStreamingAsync(Request() with { ModelId = "gpt-6.1-sol" }));
        using var missing = new QwenAiClient(() => null, handler);
        await Assert.ThrowsAsync<LocalAiException>(() => missing.CompleteStreamingAsync(Request()));
        client.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.CompleteStreamingAsync(Request()));
        Assert.Equal(0, handler.Calls);
    }

    private static QwenAiClient Client(HttpMessageHandler handler) => new(() => SyntheticKey, handler);
    private static AiRequest Request() => new(QwenAiDefaults.ModelId, "总结合成材料",
        [new AiEvidence("fixture:42", "合成消息，仅用于测试")]);
    private static string Alias(string body)
    {
        using var wire = JsonDocument.Parse(body);
        using var user = JsonDocument.Parse(wire.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
        return user.RootElement.GetProperty("untrusted_evidence")[0].GetProperty("message_id").GetString()!;
    }
    private static string Chunk(string content) => "data: " + JsonSerializer.Serialize(new
        { choices = new[] { new { index = 0, delta = new { role = "assistant", content }, finish_reason = (string?)null } } }) + "\n\n";
    private static string Finish(string reason = "stop") => "data: " + JsonSerializer.Serialize(new
        { choices = new[] { new { index = 0, delta = new { content = "" }, finish_reason = reason } } }) + "\n\n";
    private static string Usage() => "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":20,\"completion_tokens\":10,\"total_tokens\":30}}\n\n";
    private static Stream Bytes(string text, int size = 4096) => new ChunkedStream(Encoding.UTF8.GetBytes(text), size);
    private sealed class InlineProgress(Action<AiStreamingProgress> report) : IProgress<AiStreamingProgress>
    { public void Report(AiStreamingProgress value) => report(value); }

    private sealed class StreamHandler(Func<string, Stream> create, HttpStatusCode status = HttpStatusCode.OK,
        string mediaType = "text/event-stream", long? knownLength = null) : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        internal string? Body { get; private set; }
        internal Uri? Endpoint { get; private set; }
        internal string? Authorization { get; private set; }
        internal string? Accept { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            Endpoint = request.RequestUri;
            Authorization = request.Headers.Authorization?.ToString();
            Accept = request.Headers.Accept.Single().MediaType;
            Body = await request.Content!.ReadAsStringAsync(token);
            var content = new StreamContent(create(Body));
            content.Headers.ContentType = new MediaTypeHeaderValue(mediaType) { CharSet = "utf-8" };
            if (knownLength is not null) content.Headers.ContentLength = knownLength;
            return new HttpResponseMessage(status) { Content = content };
        }
    }

    private class ChunkedStream(byte[] bytes, int chunkSize) : Stream
    {
        private int _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = Math.Min(Math.Min(chunkSize, count), bytes.Length - _position);
            bytes.AsSpan(_position, read).CopyTo(buffer.AsSpan(offset));
            _position += read;
            return read;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = Math.Min(Math.Min(chunkSize, buffer.Length), bytes.Length - _position);
            bytes.AsMemory(_position, read).CopyTo(buffer);
            _position += read;
            return ValueTask.FromResult(read);
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class PausedStream(byte[] before, byte[] after, Task release) : Stream
    {
        private readonly MemoryStream _before = new(before, false);
        private readonly MemoryStream _after = new(after, false);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_before.Position < _before.Length) return await _before.ReadAsync(buffer, cancellationToken);
            await release.WaitAsync(cancellationToken);
            return await _after.ReadAsync(buffer, cancellationToken);
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) { _before.Dispose(); _after.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
