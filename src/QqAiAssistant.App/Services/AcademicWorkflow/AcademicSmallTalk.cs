using System.Text;
using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>
/// Messages that carry nothing to organize: an acknowledgement, a laugh, thanks, a greeting, a sticker or punctuation
/// alone. Anything with a digit, a link, a picture, a file or a material is never small talk, nor is a message being
/// rechecked, repaired or looked up.
/// </summary>
internal static class AcademicSmallTalk
{
    private const int MaximumLength = 40;
    private const int MaximumCoreLength = 10;

    private static readonly HashSet<string> Phrases = new(StringComparer.Ordinal)
    {
        "收到", "收到收到", "好的", "好滴", "好嘞", "好哒", "好吧", "好耶", "好家伙",
        "谢谢", "谢谢老师", "谢谢学长", "谢谢学姐", "谢谢大家", "谢谢你", "感谢", "感谢老师", "多谢", "thanks", "thx",
        "辛苦了", "辛苦", "老师辛苦了", "辛苦老师", "晚安", "早安", "早", "早上好", "午安",
        "笑死", "笑死我了", "牛", "牛逼", "牛啊", "厉害", "太强了", "强", "是的", "对", "对的", "对对", "确实",
        "可以", "行", "冲", "冲冲冲", "加油", "绷不住了", "啊这", "无语", "救命", "哭", "呜呜",
        "收到谢谢", "好的谢谢", "好的收到", "收到老师", "好的老师", "嗯嗯好的", "了解", "明白", "明白了", "知道了", "懂了",
        "ok", "okk", "okay"
    };

    // A laugh, a hum or a cheer, repeated any number of times.
    private static readonly Regex Repeated = new("^(?:哈|嗯|哦|噢|喔|啊|好|嘿|呵|h|w|ok|k|6|草|绷)+$",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    // A sticker or face written as a short bracketed word, such as [表情].
    private static readonly Regex Placeholder = new(@"\[[^\[\]\d]{1,8}\]", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private const string TrailingParticles = "啦了呀哈啊哦呢嘞滴捏噢嗷哇吖";

    internal static bool IsSmallTalk(AcademicNotice notice)
    {
        ArgumentNullException.ThrowIfNull(notice);
        if (notice.IsImageText || notice.IsMaterialOnlyMessage || notice.MediaReferences.Count > 0 || notice.VisualImages.Count > 0 ||
            notice.AttachedMaterials.Count > 0 || notice.LinkedUrls.Count > 0 || notice.LinkedMaterial is not null ||
            notice.LinkedMaterialUnread || notice.RecheckTarget is not null || notice.RepairFeedback is not null ||
            notice.LookupStatus is not null) return false;
        return IsSmallTalkText(notice.Text);
    }

    internal static bool IsSmallTalkText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (text.Length > MaximumLength || text.Contains("http", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("www.", StringComparison.OrdinalIgnoreCase)) return false;
        string stripped;
        try { stripped = Placeholder.Replace(text, ""); }
        catch (RegexMatchTimeoutException) { return false; }
        var core = new StringBuilder();
        foreach (var rune in stripped.EnumerateRunes())
            if (Rune.IsLetter(rune) || Rune.IsDigit(rune)) core.Append(rune.ToString().ToLowerInvariant());
        var words = core.ToString();
        // Stickers, emoji or punctuation alone.
        if (words.Length == 0) return true;
        if (words.Length > MaximumCoreLength || words.Any(char.IsDigit) && words.Any(character => character != '6')) return false;
        var trimmed = words.TrimEnd(TrailingParticles.ToCharArray());
        try
        {
            return Repeated.IsMatch(words) || Phrases.Contains(words) || trimmed.Length > 0 && Phrases.Contains(trimmed);
        }
        catch (RegexMatchTimeoutException) { return false; }
    }
}
