using QqAiAssistant.SecurityPolicy;

namespace QqAiAssistant.Platform.Windows.Tests.Security;

public sealed class SplashTransientMissingPolicyTests
{
    [Theory]
    [InlineData(ManagedChildAclInspector.SplashProfile + @"\EBWebView\Default\Cache\removed")]
    [InlineData(@"d:\qq-ai-assistant\temp\webview2splash\removed")]
    public void OnlyTheFixedProfileDescendantsMayVanish(string path)
    {
        Assert.True(ManagedSplashCachePolicy.IsTransientMissingDescendant(path, new FileNotFoundException()));
        Assert.True(ManagedSplashCachePolicy.IsTransientMissingDescendant(path, new DirectoryNotFoundException()));
    }

    [Theory]
    [InlineData(ManagedChildAclInspector.SplashProfile)]
    [InlineData(ManagedChildAclInspector.SplashProfile + "\\")]
    [InlineData(@"D:\QQ-AI-Assistant\Temp")]
    [InlineData(@"D:\QQ-AI-Assistant")]
    [InlineData(@"D:\QQ-AI-Assistant\Data\Database\removed")]
    [InlineData(@"D:\QQ-AI-Assistant\Temp\WebView2SplashOther\removed")]
    [InlineData(@"C:\QQ-AI-Assistant\Temp\WebView2Splash\removed")]
    [InlineData(@"Temp\WebView2Splash\removed")]
    [InlineData(ManagedChildAclInspector.SplashProfile + @"\..\other\removed")]
    public void BoundaryAncestorsOtherDataFalsePrefixesAndEscapesStayStrict(string path)
    {
        Assert.False(ManagedSplashCachePolicy.IsTransientMissingDescendant(path, new FileNotFoundException()));
        Assert.False(ManagedSplashCachePolicy.IsTransientMissingDescendant(path, new DirectoryNotFoundException()));
    }

    [Fact]
    public void ErrorTextInnerExceptionsAndGenericIoDoNotEstablishTransientAbsence()
    {
        var path = ManagedChildAclInspector.SplashProfile + @"\removed";
        Exception[] errors =
        [
            new IOException("The file disappeared.", unchecked((int)0x80070002)),
            new IOException("The directory disappeared.", unchecked((int)0x80070003)),
            new UnauthorizedAccessException("File missing", new FileNotFoundException()),
            new IOException("Wrapped missing", new DirectoryNotFoundException()),
            new DifferentHResultFileNotFoundException()
        ];
        Assert.All(errors, exception => Assert.False(ManagedSplashCachePolicy.IsTransientMissingDescendant(path, exception)));
    }

    [Fact]
    public void LiveTraversalCannotEnableToleranceWithoutAStrictBoundaryRecheck()
    {
        Assert.Throws<ArgumentNullException>(() => ManagedTreeTraversal.FindFirstViolation(
            ManagedChildAclInspector.SplashProfile, _ => { }, _ => [], _ => FileAttributes.Normal,
            (_, _) => true, allowTransientSplashMissing: true));
    }

    private sealed class DifferentHResultFileNotFoundException : FileNotFoundException
    {
        public DifferentHResultFileNotFoundException() { HResult = unchecked((int)0x80070005); }
    }
}
