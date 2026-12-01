using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class ModelMonitorBackgroundSourcesTests
{
    [Fact]
    public void Background_scope_joins_opaque_ids_without_using_group_names_or_unrelated_message_groups()
    {
        var hub = new ModelActivityHub();
        var request = new AiRequest("test", "整理",
        [
            new("m1", "来自甲群的原文") { QqMessageSources = [new("group-a", "同名群", "original-a")] },
            new("m2", "来自丙群的原文") { QqMessageSources = [new("group-c", "没有背景的群", "original-c")] }
        ])
        {
            IsAcademicExtraction = true,
            GroupBackgroundScope = new Dictionary<string, string> { ["group-b"] = "同名群" },
            DynamicContextMemory = string.Join("\n",
                "群聊背景用于理解当前消息",
                Summary("group-a", "甲群独有的说明"),
                Card("group-b", "乙群独有的知识卡"),
                Summary("unknown", "没有可信身份的说明"),
                JsonSerializer.Serialize(new { knowledge_card = new { scope = "global", text = "全局资料" } }))
        };

        using var call = Begin(hub, request);
        var material = BackgroundMaterial(Assert.Single(hub.GetSnapshot().ActiveCalls));
        Assert.Equal(2, material.Count);
        Assert.Collection(material.GroupBackgroundTargets,
            group => AssertTarget(group, "group-a", "甲群独有的说明", "乙群独有的知识卡"),
            group => AssertTarget(group, "group-b", "乙群独有的知识卡", "甲群独有的说明"));
    }

    [Fact]
    public void Concurrent_background_requests_keep_their_own_snapshot_and_ignore_unscoped_placeholders()
    {
        var hub = new ModelActivityHub();
        var request = new AiRequest("test", "整理", [])
        {
            IsAcademicMemoryLearning = true,
            IsAcademicGroupBackground = true,
            AcademicGroupName = "同名群",
            DynamicContextMemory = "{\"user_confirmed_clarifications\":null,\"user_group_note\":null}"
        };
        var scoped = request with
        {
            PriorGroupBackground = new("group-b", "同名群", "本群已保存的原始片段"),
            GroupBackgroundScope = new Dictionary<string, string> { ["group-b"] = "同名群" }
        };
        using var without = Begin(hub, request);
        using var withPrior = Begin(hub, scoped);
        var active = hub.GetSnapshot().ActiveCalls;
        Assert.Empty(BackgroundMaterial(active.Single(call => call.CallId == without.CallId)).GroupBackgroundTargets);
        var target = Assert.Single(BackgroundMaterial(active.Single(call => call.CallId == withPrior.CallId)).GroupBackgroundTargets);
        Assert.Equal("group-b", target.GroupId);
        Assert.Equal("本群已保存的原始片段", target.InputSnapshot);
    }

    [Fact]
    public void Learning_context_resolves_only_scoped_rows_inside_the_recorded_background_input()
    {
        var hub = new ModelActivityHub();
        var request = new AiRequest("test", "从反馈学习", [])
        {
            IsAcademicMemoryLearning = true,
            GroupBackgroundScope = new Dictionary<string, string> { ["group-a"] = "同名群" },
            DynamicContextMemory = JsonSerializer.Serialize(new
            {
                group_background = string.Join("\n", "群聊背景用于理解当前消息",
                    Card("group-a", "本群知识"), Card("group-b", "没有可信身份")),
                notes = "与群背景无关的文字"
            })
        };
        using var call = Begin(hub, request);
        var target = Assert.Single(BackgroundMaterial(Assert.Single(hub.GetSnapshot().ActiveCalls)).GroupBackgroundTargets);
        AssertTarget(target, "group-a", "本群知识", "与群背景无关的文字");
    }

    [Fact]
    public void Prior_background_evidence_is_counted_in_background_instead_of_Qq_messages()
    {
        const string original = "新群消息";
        const string prior = "群记忆旧段落";
        const string label = "{\"record_scope\":\"previous_memory\",\"paragraph_id\":\"p1\"}";
        var hub = new ModelActivityHub();
        var request = new AiRequest("test", "增量归并",
        [
            new("r1", original) { QqMessageSources = [new("group-a", "甲群", "archive-1")] },
            new("r2", prior, label) { IsPriorGroupBackground = true }
        ])
        {
            IsAcademicMemoryLearning = true,
            IsAcademicGroupBackground = true,
            PriorGroupBackground = new("group-a", "甲群", prior)
        };

        using var call = Begin(hub, request);
        var batch = Assert.Single(hub.GetSnapshot().ActiveCalls);
        Assert.Equal(Encoding.UTF8.GetByteCount(prior) + Encoding.UTF8.GetByteCount(label), BackgroundMaterial(batch).Bytes);
        var qq = Assert.Single(batch.Materials, material => material.Kind == ModelMaterialKind.QqMessages);
        Assert.Equal(Encoding.UTF8.GetByteCount(original), qq.Bytes);
        Assert.Equal(1, qq.Count);
    }

    private static string Summary(string groupId, string text) => JsonSerializer.Serialize(new
    {
        group_id = AcademicExtractionWire.BackgroundGroupId(groupId), group_name = "同名群", derived_group_background = text
    }, ReadableJson);

    private static string Card(string groupId, string content) => JsonSerializer.Serialize(new
    {
        knowledge_card = new { scope = "group", group_id = AcademicExtractionWire.BackgroundGroupId(groupId), text = content }
    }, ReadableJson);

    private static void AssertTarget(ModelMonitorGroupBackgroundTarget target, string id, string text, string otherText)
    {
        Assert.Equal(id, target.GroupId);
        Assert.Equal("同名群", target.GroupName);
        Assert.Contains(text, target.InputSnapshot, StringComparison.Ordinal);
        Assert.DoesNotContain(otherText, target.InputSnapshot, StringComparison.Ordinal);
    }

    private static readonly JsonSerializerOptions ReadableJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static ModelActivityLease Begin(ModelActivityHub hub, AiRequest request) =>
        hub.BeginCall(TokenAuditProvider.CodexCli, request, request.ModelId, null,
            1600, 400, 200, null, false, false, CancellationToken.None, out _);

    private static ModelActivityMaterial BackgroundMaterial(ModelActivityCallSnapshot call) =>
        Assert.Single(call.Materials, material => material.Kind == ModelMaterialKind.GroupBackground);
}
