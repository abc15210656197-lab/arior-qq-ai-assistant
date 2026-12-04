namespace QqAiAssistant.App.Services;

public sealed partial class ModelActivityHub
{
    private static readonly AsyncLocal<TriggerScope?> Trigger = new();

    internal static IDisposable PushTriggerReason(ModelPlanetKind planet, string reason)
    {
        var scope = new TriggerScope(planet, reason, Trigger.Value);
        Trigger.Value = scope;
        return scope;
    }

    internal static string? CurrentTriggerReason(ModelPlanetKind planet)
    {
        // Only calls belonging to this operation's planet inherit its reason.
        return Trigger.Value is { } scope && scope.Planet == planet ? scope.Reason : null;
    }

    private sealed record TriggerScope(ModelPlanetKind Planet, string Reason, TriggerScope? Previous) : IDisposable
    {
        public void Dispose() => Trigger.Value = Previous;
    }
}
