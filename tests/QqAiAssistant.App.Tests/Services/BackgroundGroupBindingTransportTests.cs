using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class BackgroundGroupBindingTransportTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Personal_context_binds_same_named_groups_by_identity_and_current_aliases_on_both_providers(bool compact)
    {
        var request = new AiRequest(LocalAiDefaults.PreferredModelId, "总结", [Evidence("one", "group-a", compact),
            Evidence("two", "group-b", compact), Evidence("three", "group-a", compact), new("no-metadata", "原文")])
        { DynamicContextMemory = "user_confirmed_clarifications: 用户已确认的背景" };
        var wire = CitationAliasTransport.Create(request, () => "0123456789ab").WireRequest;
        foreach (var text in new[] { LocalAiRequestSizer.BuildUserContent(wire), QwenWireCachePolicy.BuildMaterialContent(wire) })
        {
            using var body = JsonDocument.Parse(text);
            if (compact)
            {
                // Compact transport mounts background_group_id directly on each group header instead of repeating every message_id.
                Assert.False(body.RootElement.TryGetProperty("background_group_bindings", out _));
                var groups = body.RootElement.GetProperty("untrusted_evidence").EnumerateArray().ToArray();
                Assert.Equal(4, groups.Length);
                Assert.Equal(AcademicExtractionWire.BackgroundGroupId("group-a"), groups[0].GetProperty("background_group_id").GetString());
                Assert.Equal(AcademicExtractionWire.BackgroundGroupId("group-b"), groups[1].GetProperty("background_group_id").GetString());
                Assert.Equal(AcademicExtractionWire.BackgroundGroupId("group-a"), groups[2].GetProperty("background_group_id").GetString());
                Assert.False(groups[3].TryGetProperty("background_group_id", out _));
                Assert.Equal(wire.Evidence[0].MessageId, groups[0].GetProperty("rows")[0][0].GetString());
                Assert.Equal(wire.Evidence[1].MessageId, groups[1].GetProperty("rows")[0][0].GetString());
                Assert.Equal(wire.Evidence[2].MessageId, groups[2].GetProperty("rows")[0][0].GetString());
            }
            else
            {
                var bindings = body.RootElement.GetProperty("background_group_bindings").EnumerateArray().ToArray();
                Assert.Equal(2, bindings.Length);
                Assert.Equal(AcademicExtractionWire.BackgroundGroupId("group-a"), bindings[0].GetProperty("background_group_id").GetString());
                Assert.Equal(AcademicExtractionWire.BackgroundGroupId("group-b"), bindings[1].GetProperty("background_group_id").GetString());
                Assert.Equal(new[] { wire.Evidence[0].MessageId, wire.Evidence[2].MessageId },
                    bindings[0].GetProperty("message_ids").EnumerateArray().Select(value => value.GetString()));
                Assert.Equal(wire.Evidence[1].MessageId, Assert.Single(bindings[1].GetProperty("message_ids").EnumerateArray()).GetString());
            }
            Assert.Equal(request.Evidence.Select(item => item.Text), CompactTransportTestCodec.Decode(body.RootElement).Select(item => item.Text));
            Assert.Equal(compact, body.RootElement.TryGetProperty("untrusted_evidence_format", out _));
        }
        Assert.Contains("background_group_id", LocalAiRequestSizer.BuildMessages(wire)[0].content);
        Assert.Contains("background_group_id", QwenWireCachePolicy.BuildMessages(wire)[0].content);
    }

    [Fact]
    public void Ordinary_requests_keep_their_existing_wire_and_bound_without_personal_context()
    {
        var request = new AiRequest(LocalAiDefaults.PreferredModelId, "总结", [Evidence("one", "group-a", true)])
        { DynamicContextMemory = "普通历史学习背景" };
        using var body = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(request));
        Assert.False(body.RootElement.TryGetProperty("background_group_bindings", out _));
        Assert.DoesNotContain("background_group_bindings", LocalAiRequestSizer.BuildMessages(request)[0].content);
        Assert.Equal("", BackgroundGroupBindingTransport.Guidance(request));
        Assert.Equal(LocalAiRequestSizer.BuildUserContent(request),
            BackgroundGroupBindingTransport.AddToBody(LocalAiRequestSizer.BuildUserContent(request), request));
    }

    [Fact]
    public void Binding_wire_is_in_exact_request_size_and_incremental_packing_bound()
    {
        var evidence = Enumerable.Range(0, 120).Select(index => Evidence("message-" + index, "group-" + index % 3, true)).ToArray();
        var request = new AiRequest(LocalAiDefaults.PreferredModelId, "总结", evidence)
        { DynamicContextMemory = "user_group_note: 用户确认背景" };
        var messages = LocalAiRequestSizer.BuildMessages(request);
        var actual = messages.Sum(message => Encoding.UTF8.GetByteCount(message.content));
        Assert.Equal(actual + 1024, LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request));
        var empty = request with { Evidence = [] };
        long bound = LocalAiRequestSizer.GetInputUtf8ByteUpperBound(empty) + CompactEvidenceTransport.HeaderReserveBytes;
        var packing = new CompactEvidenceTransport.PackingSizer(includeBackgroundBindings: true);
        foreach (var item in evidence) { bound += packing.Measure(item) + 1; packing.Accept(item); }
        Assert.True(bound >= LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request));
        using var body = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(request));
        Assert.False(body.RootElement.TryGetProperty("background_group_bindings", out _));
        var groupIds = body.RootElement.GetProperty("untrusted_evidence").EnumerateArray()
            .Select(group => group.GetProperty("background_group_id").GetString())
            .Distinct(StringComparer.Ordinal).ToArray();
        Assert.Equal(3, groupIds.Length);
    }

    private static AiEvidence Evidence(string id, string groupId, bool compact)
    {
        var item = CompactEvidenceTransportLosslessTests.Canonical(id, "逐字原文", group: "同名群");
        return item with { Metadata = item.Metadata! with { GroupId = groupId }, SourceLabel = compact ? item.SourceLabel : "legacy" };
    }
}
