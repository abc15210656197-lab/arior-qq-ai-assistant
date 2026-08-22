namespace QqAiAssistant.App.Models;

public enum GroupCollectionMode
{
    None,
    BackfillOnOpen,
    Continuous
}

public sealed record GroupCollectionModeChoice(
    GroupCollectionMode Mode,
    string Label);
