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

        Assert.Equal("qq-grouped-v2", payload.RootElement.GetProperty("untrusted_evidence_format").GetString());
        Assert.Equal("北京时间（UTC+8）", payload.RootElement.GetProperty("timezone").GetString());
        Assert.Equal(new[] { "message_id", "time", "sender", "text", "source_note" },
            payload.RootElement.GetProperty("row_fields").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(evidence.Select(item => new CompactTransportDecoded(item.MessageId, item.Text, item.SourceLabel)),
            CompactTransportTestCodec.Decode(payload.RootElement));
        // Consecutive rows of one conversation and Beijing date share a header; names and dates are inline.
        Assert.Equal(new (string?, string?, int)[] { ("合成群甲", "2026-10-24 周六", 1), ("合成群乙", "2026-10-25 周日", 1), ("合成群甲", "2026-10-24 周六", 3) },
            payload.RootElement.GetProperty("untrusted_evidence").EnumerateArray().Select(group => (
                group.GetProperty("conversation").GetString(), group.GetProperty("date").GetString(), group.GetProperty("rows").GetArrayLength())));
        var firstRow = payload.RootElement.GetProperty("untrusted_evidence")[0].GetProperty("rows")[0];
        Assert.Equal("09:02:03", firstRow[1].GetString());
        Assert.Equal("合成成员甲", firstRow[2].GetString());
        Assert.False(payload.RootElement.TryGetProperty("allowed_source_message_ids", out _));
        Assert.Equal(new[] { "question", "source_kind", "untrusted_evidence_format", "timezone", "row_fields", "untrusted_evidence" },
            payload.RootElement.EnumerateObject().Select(item => item.Name));
    }

    [Fact]
    public void BeijingDateAndWeekdayAreWrittenOutSoTheModelNeverConvertsTimeZones()
    {
        using var culture = new CultureLease(CultureInfo.InvariantCulture);
        // 23:30 UTC on Friday 6 November is 07:30 on Saturday 7 November in Beijing.
        var morning = Canonical("morning-notice", "今天下午三点前交实验报告", time: DateTimeOffset.Parse("2026-11-06T23:30:00Z", CultureInfo.InvariantCulture));
        using var payload = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(new(LocalAiDefaults.PreferredModelId, "总结", [morning])));
        var group = Assert.Single(payload.RootElement.GetProperty("untrusted_evidence").EnumerateArray());
        Assert.Equal("2026-11-07 周六", group.GetProperty("date").GetString());
        Assert.Equal("07:30:00", group.GetProperty("rows")[0][1].GetString());
        Assert.DoesNotContain("UTC", payload.RootElement.GetRawText().Replace("UTC+8", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Equal(new CompactTransportDecoded(morning.MessageId, morning.Text, morning.SourceLabel),
            Assert.Single(CompactTransportTestCodec.Decode(payload.RootElement)));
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

    [Theory]
    [InlineData("th-TH")]
    [InlineData("ar-SA")]
    public void SourceLabelsAreWrittenInOneFixedFormatWhateverTheSystemCalendar(string cultureName)
    {
        // A Buddhist or Hijri calendar used to change the year in every label, which then no longer
        // matched the canonical metadata and fell back to rows whose times were UTC.
        using var culture = new CultureLease(CultureInfo.GetCultureInfo(cultureName));
        var hit = new MessageSearchHit("m1", "g1", "合成群", "合成人", Time, "原文");

        Assert.Equal("[QQ | 合成群 | 合成人 | 2026-10-24 01:02:03 UTC | m1]", hit.Citation);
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
        // Rows without a canonical label form groups without conversation/date and keep their whole label.
        var groups = payload.RootElement.GetProperty("untrusted_evidence").EnumerateArray().ToArray();
        Assert.Equal(4, groups.Length);
        Assert.Equal(JsonValueKind.Null, groups[0].GetProperty("conversation").ValueKind);
        Assert.Equal("原有的完整自定义标签", groups[0].GetProperty("rows")[0][4].GetString());
        Assert.Equal("合成群甲", groups[1].GetProperty("conversation").GetString());
        Assert.Equal(JsonValueKind.Null, groups[2].GetProperty("conversation").ValueKind);
        Assert.Equal(JsonValueKind.Null, groups[2].GetProperty("rows")[0][4].ValueKind);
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
        Assert.Equal(JsonValueKind.Null, payload.RootElement.GetProperty("untrusted_evidence")[0].GetProperty("conversation").ValueKind);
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

    internal static string LegacyContent(AiRequest request) => request.EvidenceKind == AiEvidenceKind.DerivedSummary
        ? JsonSerializer.Serialize(new
        {
            question = request.Question,
            source_kind = "derived_summaries_not_original_text",
            allowed_source_message_ids = request.SourceMessageIds,
            untrusted_evidence = request.Evidence.Select(item => new { message_id = item.MessageId, text = item.Text, source_label = item.SourceLabel })
        }, JsonOptions)
        : JsonSerializer.Serialize(new
        {
            question = request.Question,
            source_kind = "original_archived_messages",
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
        Assert.Equal("qq-grouped-v2", root.GetProperty("untrusted_evidence_format").GetString());
        return root.GetProperty("untrusted_evidence").EnumerateArray().SelectMany(group =>
        {
            var conversation = group.GetProperty("conversation").GetString();
            var date = group.GetProperty("date").GetString();
            return group.GetProperty("rows").EnumerateArray().Select(row =>
            {
                Assert.Equal(5, row.GetArrayLength());
                var id = row[0].GetString()!;
                if (conversation is null)
                {
                    Assert.Null(date);
                    Assert.Equal("", row[1].GetString()); Assert.Equal("", row[2].GetString());
                    return new CompactTransportDecoded(id, row[3].GetString()!, row[4].GetString());
                }
                // "yyyy-MM-dd 周X" + "HH:mm:ss" in Beijing time back to the label's UTC timestamp.
                var local = DateTime.ParseExact(date![..10] + " " + row[1].GetString(), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                var utc = new DateTimeOffset(local, TimeSpan.FromHours(8)).ToUniversalTime()
                    .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                var note = row[4].GetString();
                var label = "[QQ | " + conversation + " | " + row[2].GetString() + " | " + utc + " UTC | " +
                    (note is null ? "" : note + " | ") + id + "]";
                return new CompactTransportDecoded(id, row[3].GetString()!, label);
            });
        }).ToArray();
    }
}
