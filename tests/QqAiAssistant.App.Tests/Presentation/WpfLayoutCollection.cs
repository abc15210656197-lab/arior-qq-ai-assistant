namespace QqAiAssistant.App.Tests.Presentation;

// Native WPF theme/font resources are process-wide; layout fixtures must not
// initialize them on several independent STA threads at the same time.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WpfLayoutCollection
{
    public const string Name = "Synthetic WPF layout";
}
