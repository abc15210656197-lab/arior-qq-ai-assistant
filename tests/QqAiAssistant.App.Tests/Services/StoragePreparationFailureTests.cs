using QqAiAssistant.App.Services;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class StoragePreparationFailureTests
{
    [Fact]
    public void CapacityShowsActualAmountAndFiveGiBBoundary()
    {
        Assert.Equal("D 盘可用空间 4.50 GiB，至少需要 5 GiB。", StoragePreparationFailure.DescribeCapacity(9L * 1024 * 1024 * 1024 / 2));
    }
    [Theory]
    [InlineData("Managed path has an untrusted owner or ACL: synthetic", "权限")]
    [InlineData("Managed path contains a reparse point: synthetic", "链接目录")]
    public void ClosedStorageCausesStaySpecificWithoutRawException(string detail, string label)
    {
        var shown = StoragePreparationFailure.Describe(new StoragePreflightException(detail));
        Assert.Contains(label, shown);
        Assert.DoesNotContain("synthetic", shown);
    }
    [Fact]
    public void UnknownExceptionNeverEchoesArbitraryDetails()
    {
        Assert.DoesNotContain("PRIVATE_MARKER", StoragePreparationFailure.Describe(new Exception("PRIVATE_MARKER")));
    }
}
