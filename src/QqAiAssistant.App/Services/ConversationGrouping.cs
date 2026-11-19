using System.Collections.ObjectModel;
using System.Collections.Frozen;

namespace QqAiAssistant.App.Services;

public sealed record ConversationCategory(string Id, string Name, bool IsBuiltIn = true);

public sealed record ConversationGroupingState(
    IReadOnlyList<ConversationCategory> Categories,
    IReadOnlyDictionary<string, string> Assignments,
    IReadOnlySet<string> CollapsedCategoryIds)
{
    public ConversationGroupingDiscoveryState? Discovery { get; init; }
    public IReadOnlySet<string> BulkIgnoredGroupIds { get; init; } = FrozenSet<string>.Empty;
    /// <summary>
    /// Conversations whose image-and-file mode differs from the default (official groups attach all, everything
    /// else none). Only explicit choices are kept, so a conversation without one follows its category.
    /// </summary>
    public IReadOnlyDictionary<string, ConversationMediaMode> MediaAssociations { get; init; } =
        FrozenDictionary<string, ConversationMediaMode>.Empty;
}

/// <summary>How a selected conversation's QQ images and files reach the model.</summary>
public enum ConversationMediaMode
{
    /// <summary>Not given to the model.</summary>
    None,
    /// <summary>Listed for the model, which reads the ones it needs through its material tools.</summary>
    OnDemand,
    /// <summary>All attached with the question.</summary>
    All
}

public sealed record ConversationGroupingDiscoveryState
{
    public ConversationGroupingDiscoveryState(IEnumerable<string> knownScopeKeys, IEnumerable<string> pendingScopeKeys,
        IEnumerable<string> notifiedScopeKeys)
    {
        KnownScopeKeys = knownScopeKeys.ToFrozenSet(StringComparer.Ordinal);
        PendingScopeKeys = pendingScopeKeys.ToFrozenSet(StringComparer.Ordinal);
        NotifiedScopeKeys = notifiedScopeKeys.ToFrozenSet(StringComparer.Ordinal);
    }
    public IReadOnlySet<string> KnownScopeKeys { get; }
    public IReadOnlySet<string> PendingScopeKeys { get; }
    public IReadOnlySet<string> NotifiedScopeKeys { get; }
}

public static class ConversationGroupingDefaults
{
    public static ConversationGroupingState CreateState() => new(
        Array.AsReadOnly(new[]
        {
            new ConversationCategory("academic", "通知与学业"),
            new ConversationCategory("social", "民间水群"),
            new ConversationCategory("clubs", "兴趣社团"),
            new ConversationCategory("campus", "校园生活"),
            new ConversationCategory("unclassified", "待分类")
        }),
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal)),
        new HashSet<string>(StringComparer.Ordinal));
}

/// <summary>Local name hints only. A category never asserts a group's administrative identity.</summary>
public static class ConversationGroupClassifier
{
    public static string Classify(string displayName, string? remark = null)
    {
        var name = (displayName ?? string.Empty) + " " + (remark ?? string.Empty);
        bool Has(params string[] hints) => hints.Any(hint => name.Contains(hint, StringComparison.OrdinalIgnoreCase));

        // Explicit informal names take priority over incidental academic words.
        if (Has("民间", "水群", "吹水", "闲聊", "唠嗑", "新生咨询", "迎新交流")) return "social";
        // Room usage is campus logistics, even when the room contains a piano.
        if (Has("宿舍", "寝室", "楼栋", "楼层", "防撞车", "琴房", "钢琴使用", "失物", "二手", "拼车", "外卖", "快递", "食堂")) return "campus";
        if (Has("通知", "教务", "辅导员", "班委", "老师", "教师", "小队", "小组", "课题", "课程", "课堂", "选课", "答疑",
            "微积分", "线性代数", "高等数学", "概率", "离散数学", "程序设计", "数据结构", "计算机", "智能c", "物理", "化学",
            "英语", "听说", "读写", "学术", "悦读", "转专业", "辅修", "年级", "级信物", "级技科", "级-技科", "健雄书院")) return "academic";
        if (Has("摄协", "摄影", "钢琴社", "琴社", "协会", "社团", "乐团", "合唱", "辩论", "辩协", "志愿者", "志愿服务", "网球", "羽毛球", "乒乓", "篮球", "足球", "游泳", "健身", "跑团", "动漫", "桌游", "吉他", "舞蹈", "书法", "绘画")) return "clubs";
        // Administrative classes generally include an explicit numbered class suffix.
        if (System.Text.RegularExpressions.Regex.IsMatch(name, @"(?:\d{2,4}级|\d{2,4}-\d{2,4}).{0,20}\d+班", System.Text.RegularExpressions.RegexOptions.CultureInvariant)) return "academic";
        return "unclassified";
    }
}
