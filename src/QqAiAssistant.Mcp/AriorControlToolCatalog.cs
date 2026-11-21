using System.Text.Json.Nodes;

namespace QqAiAssistant.Mcp;

public static class AriorControlToolCatalog
{
    public static IReadOnlyList<string> Names { get; } = Array.AsReadOnly(new[]
    {
        "arior_status", "arior_list_group_memories", "arior_get_group_memory",
        "arior_retry_failed_recent_week", "arior_pause_memory", "arior_reset_review_rule_learning", "arior_retry_group_backfill",
        "arior_list_backfill_issues", AriorControlProtocol.RecheckAcademicItem
    });

    public static JsonArray CreateDefinitions() => new(
        Definition(Names[0], "读取 Arior 连接、记忆任务和进度状态，不操作窗口。", true),
        Definition(Names[1], "列出当前未隐藏群聊的记忆状态，不读取 QQ 原消息。", true),
        Definition(Names[2], "读取指定未隐藏群的记忆正文、用户修订和已确认补充。", true, group: true),
        Definition(Names[3], "只重试失败且未隐藏群的最近七天归档，保留成功结果，本轮不新增问题。立即返回任务状态；超时先用 arior_status 查询，勿自动重发。", false, idempotent: false),
        Definition(Names[4], "暂停当前记忆整理并保留进度。立即返回任务状态。", false),
        Definition(Names[5], "从零开始当前账号的待确认规则学习：清除旧规则与学习记录，保留群聊背景和用户补充。仅在学习任务能安全停止时执行，返回清理核验计数；超时先查状态，勿自动重发。", false,
            idempotent: false, destructive: true),
        Definition(Names[6], "只补查当前账号指定未隐藏群在完全相同起止时间上的失败或暂停回执，从已存位置继续。立即回执，用 arior_status 查看结果；不返回 QQ 原消息。", false,
            group: true, idempotent: false, window: true),
        Definition(Names[7], "列出当前账号未隐藏群聊最近 14 天内未完成（失败或暂停）的补查请求：群号、完全相同的起止时间、状态和原因代码，可直接用于 arior_retry_group_backfill；不返回 QQ 原消息。", true),
        Definition(AriorControlProtocol.RecheckAcademicItem, "让 Arior 重新核对当前账号已授权来源中的一条学业事项。立即返回受理结果，使用 arior_status 查询进度。超时请先查询，勿自动重发。", false,
            item: true, idempotent: false));

    private static JsonObject Definition(string name, string description, bool readOnly, bool group = false, bool idempotent = true,
        bool destructive = false, bool window = false, bool item = false) => new()
    {
        ["name"] = name, ["description"] = description,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object", ["additionalProperties"] = false,
            ["properties"] = Properties(group, window, item),
            ["required"] = window ? new JsonArray("group_id", "start_utc", "end_utc") :
                group ? new JsonArray("group_id") : item ? new JsonArray("item_id") : new JsonArray()
        },
        ["annotations"] = new JsonObject
        {
            ["readOnlyHint"] = readOnly, ["destructiveHint"] = destructive,
            ["idempotentHint"] = idempotent, ["openWorldHint"] = false
        }
    };

    private static JsonObject Properties(bool group, bool window, bool item)
    {
        var properties = new JsonObject();
        if (item) properties["item_id"] = new JsonObject
            { ["type"] = "string", ["pattern"] = "^[0-9a-f]{32}$", ["minLength"] = 32, ["maxLength"] = 32 };
        if (group) properties["group_id"] = new JsonObject
            { ["type"] = "string", ["pattern"] = "^[0-9]{1,20}$", ["minLength"] = 1, ["maxLength"] = 20 };
        if (window)
        {
            properties["start_utc"] = new JsonObject { ["type"] = "string", ["format"] = "date-time" };
            properties["end_utc"] = new JsonObject { ["type"] = "string", ["format"] = "date-time" };
        }
        return properties;
    }
}
