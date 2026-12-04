namespace QqAiAssistant.Contracts.Messages;

public static class QqMention
{
    public const string All = "all";

    /// <summary>The structured OneBot target. A visible name and ordinary @ text never supply an identity.</summary>
    public static bool TryGetTargetId(MessageElement element, out string targetId)
    {
        targetId = string.Empty;
        if (element.Kind != MessageElementKind.Mention ||
            !element.Attributes.TryGetValue("target_id", out var value)) return false;
        if (value == All)
        {
            targetId = All;
            return true;
        }
        if (value.Length is < 1 or > 20 || !value.All(char.IsAsciiDigit) ||
            !ulong.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _)) return false;
        targetId = value.TrimStart('0');
        return targetId.Length != 0;
    }

    public static string DisplayText(MessageElement element) => element.QqMentionDisplayName is { } name
        ? "@" + name : SourceTextEncoding.GetVisibleText(element);
}
