using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

public sealed class VerifiedLayoutBoundaryTests
{
    [Fact]
    public void ProductionLayoutFactory_IsNotPublic()
    {
        var publicFactory = typeof(FixedRuntimeLayout).GetMethod(
            "CreateProduction",
            System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.Static);

        Assert.Null(publicFactory);
    }

    [Fact]
    public void ManagedFileSystem_RequiresVerifiedCapability()
    {
        var constructors = typeof(ManagedRuntimeFileSystem).GetConstructors();

        var constructor = Assert.Single(constructors);
        Assert.Equal(
            [typeof(VerifiedRuntimeLayout)],
            constructor.GetParameters().Select(parameter => parameter.ParameterType));
    }
}
