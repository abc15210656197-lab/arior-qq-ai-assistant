using QqAiAssistant.Core.Storage;

namespace QqAiAssistant.Core.Tests.Storage;

public sealed class FixedRuntimeLayoutTests
{
    [Fact]
    public void ProductionLayout_IsPinnedToApprovedDRoot()
    {
        var layout = FixedRuntimeLayout.CreateProduction();

        Assert.Equal(@"D:\QQ-AI-Assistant", layout.Root);
        Assert.Equal(@"D:\QQ-AI-Assistant\Data\Database", layout.Database);
        Assert.Equal(@"D:\QQ-AI-Assistant\Temp", layout.Temp);
    }

    [Theory]
    [InlineData("relative")]
    [InlineData(".\\relative")]
    [InlineData("D:\\")]
    public void TestLayout_RejectsUnsafeRoot(string root)
    {
        Assert.Throws<ArgumentException>(() =>
            FixedRuntimeLayout.CreateForTests(root));
    }

    [Theory]
    [InlineData(@"..\escape")]
    [InlineData(@"Data\..\escape")]
    [InlineData(@".\Data")]
    [InlineData(@"E:\outside")]
    [InlineData(@"folder:name")]
    public void ResolveUnderRoot_RejectsEscapeOrAmbiguousSegments(string relativePath)
    {
        var layout = FixedRuntimeLayout.CreateForTests(@"D:\FixtureRoot");

        Assert.Throws<ArgumentException>(() =>
            layout.ResolveUnderRoot(relativePath));
    }

    [Fact]
    public void ResolveUnderRoot_NormalizesSafeNestedPath()
    {
        var layout = FixedRuntimeLayout.CreateForTests(@"D:\FixtureRoot\");

        var result = layout.ResolveUnderRoot(@"Data\Messages");

        Assert.Equal(@"D:\FixtureRoot\Data\Messages", result);
    }
}
