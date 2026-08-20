using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

public sealed class ManagedPathGuardTests
{
    [Theory]
    [InlineData(@"E:\outside")]
    [InlineData(@"D:\FixtureRootSibling")]
    public void ValidateExistingPathChain_RejectsLexicalEscape(string candidate)
    {
        var layout = FixedRuntimeLayout.CreateForTests(@"D:\FixtureRoot");

        Assert.Throws<StoragePreflightException>(() =>
            ManagedPathGuard.ValidateExistingPathChain(layout, candidate));
    }
}
