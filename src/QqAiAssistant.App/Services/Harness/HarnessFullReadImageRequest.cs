using System.Buffers;
using System.Buffers.Text;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace QqAiAssistant.App.Services.Harness;

internal sealed record HarnessFullReadImagePart(HarnessImageAsset Asset, string SourceId, long VisualTokens);

/// <summary>Scope-authorized archive images stay out of the local runner's JSON and are streamed to the model.</summary>
internal sealed class HarnessFullReadImageRequest : HttpContent
{
    private const int InputChunkSize = 48 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly byte[] _prefix;
    private readonly byte[] _suffix;
    private readonly byte[] _closingPart;
    private readonly (byte[] Header, HarnessFullReadImagePart Part)[] _images;

    internal HarnessFullReadImageRequest(HarnessPreparedProviderRequest original, IReadOnlyList<HarnessFullReadImagePart> images)
    {
        var chat = original.Kind == HarnessProviderRequestKind.ChatCompletions;
        _closingPart = chat ? "\"}}"u8.ToArray() : "\"}"u8.ToArray();
        var root = JsonNode.Parse(original.Json)!.AsObject();
        if (!chat && root["input"] is JsonValue rawInput && rawInput.TryGetValue<string>(out var input))
            root["input"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = input });
        var messages = root[chat ? "messages" : "input"]!.AsArray();
        // The runner may append tool results, but the first user message is the parent-bound batch.
        var user = messages.OfType<JsonObject>().FirstOrDefault(message => (string?)message["role"] == "user") ??
            throw new HarnessProviderRequestException("harness_invalid_request");
        var textType = chat ? "text" : "input_text";
        var content = user["content"] as JsonArray;
        if (content is null)
        {
            content = new JsonArray();
            if (user["content"] is JsonValue value && value.TryGetValue<string>(out var text))
                content.Add(new JsonObject { ["type"] = textType, ["text"] = text });
            user["content"] = content;
        }
        var marker = "fullread_" + Guid.NewGuid().ToString("N");
        content.Add(marker);
        var json = root.ToJsonString(JsonOptions);
        var markerStart = json.IndexOf("\"" + marker + "\"", StringComparison.Ordinal);
        _prefix = Encoding.UTF8.GetBytes(json[..markerStart]);
        _suffix = Encoding.UTF8.GetBytes(json[(markerStart + marker.Length + 2)..]);

        _images = new (byte[], HarnessFullReadImagePart)[images.Count];
        var metadataBytes = (long)_prefix.Length + _suffix.Length;
        for (var i = 0; i < images.Count; i++)
        {
            var image = images[i];
            var label = JsonSerializer.Serialize(new { type = textType, text = Label(image.SourceId) }, JsonOptions);
            var uri = "data:" + image.Asset.MimeType + ";base64,";
            var header = Encoding.UTF8.GetBytes((i == 0 ? string.Empty : ",") + label + "," +
                (chat ? "{\"type\":\"image_url\",\"image_url\":{\"detail\":\"auto\",\"url\":\"" :
                    "{\"type\":\"input_image\",\"detail\":\"auto\",\"image_url\":\"") + uri);
            _images[i] = (header, image);
            metadataBytes += header.Length + _closingPart.Length;
            ImagePayloadBytes += Base64Length(image.Asset.EncodedByteCount);
            VisualTokens += image.VisualTokens;
        }
        MetadataBytes = metadataBytes;
        Headers.ContentType = new("application/json");
    }

    internal long MetadataBytes { get; }
    internal long ImagePayloadBytes { get; }
    internal long VisualTokens { get; }
    internal static long Base64Length(int length) => ((long)length + 2) / 3 * 4;
    internal static string Label(string sourceId) => "以下原生图片对应授权原文引用 [message_id:" + sourceId + "]。";

    protected override bool TryComputeLength(out long length)
    {
        length = MetadataBytes + ImagePayloadBytes;
        return true;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        var input = ArrayPool<byte>.Shared.Rent(InputChunkSize);
        var output = ArrayPool<byte>.Shared.Rent(Base64.GetMaxEncodedToUtf8Length(InputChunkSize));
        try
        {
            await stream.WriteAsync(_prefix, cancellationToken).ConfigureAwait(false);
            foreach (var (header, part) in _images)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
                await using var image = part.Asset.OpenEncodedRead();
                var remaining = part.Asset.EncodedByteCount;
                while (remaining > 0)
                {
                    var count = Math.Min(remaining, InputChunkSize);
                    await image.ReadExactlyAsync(input.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    var status = Base64.EncodeToUtf8(input.AsSpan(0, count), output, out _, out var written);
                    if (status != OperationStatus.Done) throw new IOException("Could not encode the authorized image.");
                    await stream.WriteAsync(output.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                    remaining -= count;
                }
                await stream.WriteAsync(_closingPart, cancellationToken).ConfigureAwait(false);
            }
            await stream.WriteAsync(_suffix, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(output, clearArray: true);
            ArrayPool<byte>.Shared.Return(input, clearArray: true);
        }
    }
}
