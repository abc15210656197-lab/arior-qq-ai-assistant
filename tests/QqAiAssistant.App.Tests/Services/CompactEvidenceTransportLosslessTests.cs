using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Search.Query;
using Xunit.Abstractions;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>In-memory transport contracts only; no archive, credentials, HTTP, or AI service is opened.</summary>
public sealed class CompactEvidenceTransportLosslessTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset Time = DateTimeOffset.Parse("2026-10-24T01:02:03Z", CultureInfo.InvariantCulture);
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [Fact]
    public void CompactRowsKeepExactTextOrderDuplicatesAndDictionaryReconstructableLabels()
    {
        using var culture = new CultureLease(CultureInfo.InvariantCulture);
        AiEvidence[] evidence =
        [
            Canonical("native-first", "  第一条\r\n\t\"\\🌸e\u0301 \u202E正文\u202C  "),
            Canonical("native-second", "重复文本", group: "合成群乙", sender: "合成成员乙", time: Time.AddDays(1)),
            Canonical("native-third", "重复文本"),
            Canonical("native-first", "  第一条\r\n\t\"\\🌸e\u0301 \u202E正文\u202C  "),
            Canonical("native-retained", "历史文本与空白 \n\t ", unavailable: true)
        ];
        var request = new AiRequest(LocalAiDefaults.PreferredModelId, "按原顺序完整读取", evidence,
            SourceMessageIds: ["native-third", "native-first", "native-retained"]);
        using var payload = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(request));

        Assert.Equal("qq-compact-v1", payload.RootElement.GetProperty("untrusted_evidence_format").GetString());
        Assert.Equal("UTC", payload.RootElement.GetProperty("timezone").GetString());
        Assert.Equal(new[] { "message_id", "text", "group", "sender", "date", "time", "source_note" },
            payload.RootElement.GetProperty("row_fields").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(evidence.Select(item => new CompactTransportDecoded(item.MessageId, item.Text, item.SourceLabel)),
            CompactTransportTestCodec.Decode(payload.RootElement));
        Assert.Equal(new[] { "合成群甲", "合成群乙" }, Strings(payload.RootElement, "groups"));
        Assert.Equal(new[] { "合成成员甲", "合成成员乙" }, Strings(payload.RootElement, "senders"));
        Assert.Equal(new[] { "20261024", "20261025" }, Strings(payload.RootElement, "dates"));
        Assert.Equal(request.SourceMessageIds, Strings(payload.RootElement, "allowed_source_message_ids").Select(value => value!));
        Assert.Equal(new[] { "question", "source_kind", "allowed_source_message_ids", "untrusted_evidence_format", "row_fields", "groups", "senders", "dates", "timezone", "untrusted_evidence" },
            payload.RootElement.EnumerateObject().Select(item => item.Name));
    }

    [Theory]
    [InlineData("")]
    [InlineData("en-US")]
    [InlineData("zh-CN")]
    [InlineData("ar-SA")]
    public void CurrentCalendarCannotChangeOrLoseAnAlreadyProducedSourceLabel(string cultureName)
    {
        using var culture = new CultureLease(CultureInfo.GetCultureInfo(cultureName));
        var evidence = Canonical("culture-sensitive-source", "原文完全不变", unavailable: true);
        var request = new AiRequest(LocalAiDefaults.PreferredModelId, "总结", [evidence]);

        using var payload = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(request));

        // Noncanonical/calendar-specific labels may use legacy fallback. Either
        // representation must reconstruct the exact supplied label, not a new one.
        Assert.Equal(new CompactTransportDecoded(evidence.MessageId, evidence.Text, evidence.SourceLabel),
            Assert.Single(CompactTransportTestCodec.Decode(payload.RootElement)));
    }

    [Fact]
    public void MixedCanonicalLegacyAndNullLabelsRetainOrderWithoutLeakingUnusedMetadata()
    {
        using var culture = new CultureLease(CultureInfo.InvariantCulture);
        const string hiddenGroup = "metadata-only-group-must-not-appear";
        const string hiddenSender = "metadata-only-sender-must-not-appear";
        const string hiddenResource = "resource-only-title-must-not-appear";
        const string hiddenUrl = "https://invalid.example/metadata-only-secret";
        var hidden = new AiSourceMetadata(hiddenGroup, hiddenSender, Time.AddYears(-5),
            [new(hiddenResource, hiddenUrl, "private-resource-kind")]);
        AiEvidence[] evidence =
        [
            new("legacy-first", "旧格式原文 \"\\\r\n", "原有的完整自定义标签", hidden),
            Canonical("known-middle", "标准原文"),
            new("null-label", "  \t\r\n", null, hidden),
            Canonical("known-last", "保留版本", unavailable: true)
        ];
        var serialized = LocalAiRequestSizer.BuildUserContent(new(LocalAiDefaults.PreferredModelId, "总结", evidence));
        using var payload = JsonDocument.Parse(serialized);

        Assert.Equal(evidence.Select(item => new CompactTransportDecoded(item.MessageId, item.Text, item.SourceLabel)),
            CompactTransportTestCodec.Decode(payload.RootElement));
        foreach (var secret in new[] { hiddenGroup, hiddenSender, hiddenResource, hiddenUrl, "private-resource-kind" })
            Assert.DoesNotContain(secret, serialized, StringComparison.Ordinal);
        var rows = payload.RootElement.GetProperty("untrusted_evidence").EnumerateArray().ToArray();
        Assert.Equal(-1, rows[0][2].GetInt32());
        Assert.Equal(-1, rows[0][3].GetInt32());
        Assert.Equal(-1, rows[0][4].GetInt32());
        Assert.Equal(JsonValueKind.Null, rows[2][6].ValueKind);
    }

    [Fact]
    public void ResourcesRemainLocalEvenForCanonicalMetadataAndUnknownQualityNotesUseFallback()
    {
        using var culture = new CultureLease(CultureInfo.InvariantCulture);
        var original = Canonical("resource-source", "[文件 合成课件.pdf]");
        original = original with
        {
            Metadata = original.Metadata! with
            {
                Resources = [new("metadata-resource-private", "https://invalid.example/not-automatically-shared", "文件")]
            }
        };
        var custom = Canonical("custom-note", "自定义质量标签");
        custom = custom with
        {
            SourceLabel = custom.SourceLabel!.Replace("custom-note]", "【未知质量标记，必须逐字保留】 | custom-note]", StringComparison.Ordinal)
        };
        var serialized = LocalAiRequestSizer.BuildUserContent(new(LocalAiDefaults.PreferredModelId, "总结", [custom, original]));
        using var payload = JsonDocument.Parse(serialized);

        Assert.Equal(new[] { custom, original }.Select(item => new CompactTransportDecoded(item.MessageId, item.Text, item.SourceLabel)),
            CompactTransportTestCodec.Decode(payload.RootElement));
        Assert.DoesNotContain("metadata-resource-private", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("not-automatically-shared", serialized, StringComparison.Ordinal);
        Assert.Equal(-1, payload.RootElement.GetProperty("untrusted_evidence")[0][2].GetInt32());
    }

    [Theory]
    [InlineData(AiEvidenceKind.Original)]
    [InlineData(AiEvidenceKind.DerivedSummary)]
    public void LegacyOnlyOriginalAndAllDerivedRequestsKeepTheLegacyWireSchema(AiEvidenceKind kind)
    {
        using var culture = new CultureLease(CultureInfo.InvariantCulture);
        var evidence = kind == AiEvidenceKind.DerivedSummary
            ? Canonical("derived-source", "派生摘要必须仍是派生资料")
            : new AiEvidence("legacy-source", "旧标签原文", "完整旧标签", new("不会上传的群", "不会上传的成员", Time, []));
        var request = new AiRequest(LocalAiDefaults.PreferredModelId, "完整问题", [evidence], kind, ["allowed-original-source"]);

        var actual = LocalAiRequestSizer.BuildUserContent(request);

        Assert.Equal(LegacyContent(request), actual);
        using var payload = JsonDocument.Parse(actual);
        Assert.False(payload.RootElement.TryGetProperty("untrusted_evidence_format", out _));
        Assert.False(payload.RootElement.TryGetProperty("groups", out _));
        Assert.Equal(new[] { "message_id", "text", "source_label" },
            payload.RootElement.GetProperty("untrusted_evidence")[0].EnumerateObject().Select(item => item.Name));
        Assert.DoesNotContain(CompactEvidenceTransport.Instructions,
            LocalAiRequestSizer.BuildMessages(request)[0].content, StringComparison.Ordinal);
    }

    [Fact]
    public void SharedMetadataReducesUtf8BytesWithoutChangingDecodedEvidence()
    {
        using var culture = new CultureLease(CultureInfo.InvariantCulture);
        var evidence = Enumerable.Range(0, 2_000).Select(index => Canonical("source-" + index.ToString("D5", CultureInfo.InvariantCulture),
            "完整短消息 " + index, group: "合成群：一个重复出现但应仅传一次的完整名称",
            sender: "重复出现的合成成员" + index % 4, time: Time.AddSeconds(index))).ToArray();
        var request = new AiRequest(LocalAiDefaults.PreferredModelId, "总结全部，不抽样", evidence);
        var compact = LocalAiRequestSizer.BuildUserContent(request);
        var legacy = LegacyContent(request);
        var compactBytes = Encoding.UTF8.GetByteCount(compact);
        var legacyBytes = Encoding.UTF8.GetByteCount(legacy);
        output.WriteLine($"Synthetic 2000-row body: compact={compactBytes}, legacy={legacyBytes} UTF-8 bytes; saved={legacyBytes - compactBytes}.");

        Assert.True(compactBytes < legacyBytes * 0.60,
            $"Expected shared framing to save at least 40%; compact={compactBytes}, legacy={legacyBytes} UTF-8 bytes.");
        using var payload = JsonDocument.Parse(compact);
        Assert.Equal(evidence.Select(item => new CompactTransportDecoded(item.MessageId, item.Text, item.SourceLabel)),
            CompactTransportTestCodec.Decode(payload.RootElement));
    }

    internal static AiEvidence Canonical(string id, string text, string group = "合成群甲", string sender = "合成成员甲",
        DateTimeOffset? time = null, bool unavailable = false)
    {
        var timestamp = time ?? Time;
        var label = new MessageSearchHit(id, "synthetic-group", group, sender, timestamp, text).Citation;
        if (unavailable) label = label[..^(id.Length + 1)] + "【历史留存；曾遇来源内容缺失或冲突，当前内容不确定】 | " + id + "]";
        return new(id, text, label, new(group, sender, timestamp, []));
    }

    internal static string LegacyContent(AiRequest request) => JsonSerializer.Serialize(new
    {
        question = request.Question,
        source_kind = request.EvidenceKind == AiEvidenceKind.DerivedSummary ? "derived_summaries_not_original_text" : "original_archived_messages",
        allowed_source_message_ids = request.SourceMessageIds,
        untrusted_evidence = request.Evidence.Select(item => new { message_id = item.MessageId, text = item.Text, source_label = item.SourceLabel })
    }, JsonOptions);

    private static string?[] Strings(JsonElement root, string property) =>
        root.GetProperty(property).EnumerateArray().Select(item => item.GetString()).ToArray();

    private sealed class CultureLease : IDisposable
    {
        private readonly CultureInfo _previous = CultureInfo.CurrentCulture;
        internal CultureLease(CultureInfo culture) { CultureInfo.CurrentCulture = culture; }
        public void Dispose() => CultureInfo.CurrentCulture = _previous;
    }
}

internal sealed record CompactTransportDecoded(string MessageId, string Text, string? SourceLabel);

/// <summary>Independent decoder for the documented compact framing, not a call into its encoder internals.</summary>
internal static class CompactTransportTestCodec
{
    internal static IReadOnlyList<CompactTransportDecoded> Decode(JsonElement root)
    {
        if (!root.TryGetProperty("untrusted_evidence_format", out _))
            return root.GetProperty("untrusted_evidence").EnumerateArray().Select(row => new CompactTransportDecoded(
                row.GetProperty("message_id").GetString()!, row.GetProperty("text").GetString()!,
                row.GetProperty("source_label").GetString())).ToArray();
        var groups = root.GetProperty("groups").EnumerateArray().Select(item => item.GetString()!).ToArray();
        var senders = root.GetProperty("senders").EnumerateArray().Select(item => item.GetString()!).ToArray();
        var dates = root.GetProperty("dates").EnumerateArray().Select(item => item.GetString()!).ToArray();
        return root.GetProperty("untrusted_evidence").EnumerateArray().Select(row =>
        {
            Assert.Equal(7, row.GetArrayLength());
            var id = row[0].GetString()!;
            if (row[2].GetInt32() == -1)
            {
                Assert.Equal(-1, row[3].GetInt32()); Assert.Equal(-1, row[4].GetInt32());
                Assert.Equal("", row[5].GetString());
                return new CompactTransportDecoded(id, row[1].GetString()!, row[6].GetString());
            }
            var day = DateOnly.ParseExact(dates[row[4].GetInt32()], "yyyyMMdd", CultureInfo.InvariantCulture)
                .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var time = TimeOnly.ParseExact(row[5].GetString()!, "HHmmss", CultureInfo.InvariantCulture)
                .ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            var note = row[6].GetString();
            var label = "[QQ | " + groups[row[2].GetInt32()] + " | " + senders[row[3].GetInt32()] +
                " | " + day + " " + time + " UTC | " + (note is null ? "" : note + " | ") + id + "]";
            return new CompactTransportDecoded(id, row[1].GetString()!, label);
        }).ToArray();
    }
}
