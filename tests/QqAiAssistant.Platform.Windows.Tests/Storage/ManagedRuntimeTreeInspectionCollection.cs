namespace QqAiAssistant.Platform.Windows.Tests.Storage;

/// <summary>
/// Production preflight deliberately inspects the entire fixed runtime tree.
/// It must not overlap another test creating, deleting, or temporarily changing
/// ACLs on GUID fixtures inside that same tree. This collection is exclusive
/// against every other collection; production validation remains unchanged.
/// </summary>
[CollectionDefinition(ManagedRuntimeTreeInspectionCollection.Name, DisableParallelization = true)]
public sealed class ManagedRuntimeTreeInspectionCollection
{
    public const string Name = "Exclusive managed D-drive runtime tree inspection";
}
