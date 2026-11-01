using System.Security.AccessControl;
using System.Security.Principal;
using QqAiAssistant.SecurityPolicy;

namespace QqAiAssistant.Platform.Windows.Tests.Security;

/// <summary>Pure synthetic descriptors only; no real profile, file, ACL or user key is changed.</summary>
public sealed class SplashManagedChildAclPolicyTests
{
    private const string User = "S-1-5-21-101-202-303-1001";
    private const string OtherUser = "S-1-5-21-101-202-303-1002";
    private const string Default = ManagedChildAclInspector.SplashProfile + @"\EBWebView\Default";
    private const string Sid = ManagedChildAclInspector.CacheCapabilitySid;

    [Theory]
    [InlineData("Cache")]
    [InlineData("Network")]
    [InlineData("Shared Dictionary")]
    public void ExactCacheBoundaryAllowsOnlyObservedExplicitCapabilityPair(string leaf)
    {
        Assert.True(Inspect(Default + "\\" + leaf, true, Pair(false)).IsAcceptable);
    }

    [Theory]
    [InlineData("Cache")]
    [InlineData("Network")]
    [InlineData("Shared Dictionary")]
    public void DescendantDirectoriesRequireTheObservedPairToBeInherited(string leaf)
    {
        Assert.True(Inspect(Default + "\\" + leaf + @"\child", true, Pair(true)).IsAcceptable);
        Assert.False(Inspect(Default + "\\" + leaf + @"\child", true, Pair(false)).IsAcceptable);
        Assert.False(Inspect(Default + "\\" + leaf, true, Pair(true)).IsAcceptable);
    }

    [Theory]
    [InlineData("Cache")]
    [InlineData("Network")]
    [InlineData("Shared Dictionary")]
    public void DescendantFilesAllowOnlyOneInheritedModifyCapabilityAce(string leaf)
    {
        Assert.True(Inspect(Default + "\\" + leaf + @"\child\data.bin", false,
            Ace("A", "ID", "0x1301bf", Sid)).IsAcceptable);
        Assert.False(Inspect(Default + "\\" + leaf, false,
            Ace("A", "ID", "0x1301bf", Sid)).IsAcceptable);
        Assert.False(Inspect(Default + "\\" + leaf + @"\data.bin", false,
            Ace("A", "", "0x1301bf", Sid)).IsAcceptable);
    }

    [Theory]
    [InlineData(@"Local Storage\leveldb")]
    [InlineData("Session Storage")]
    public void DirectStorageFilesAcceptOnlyExplicitEveryoneExecuteDenyWithoutPropagation(string parent)
    {
        var extra = Ace("D", "", "0x20", "S-1-1-0");
        Assert.True(Inspect(Default + "\\" + parent + @"\000001.log", false, extra).IsAcceptable);
        Assert.False(Inspect(Default + "\\" + parent, true, extra).IsAcceptable);
        Assert.False(Inspect(Default + "\\" + parent + @"\child\000001.log", false, extra).IsAcceptable);
        Assert.False(Inspect(Default + "\\" + parent + @"\000001.log", false,
            Ace("D", "ID", "0x20", "S-1-1-0")).IsAcceptable);
        Assert.False(Inspect(Default + "\\" + parent + @"\000001.log", false,
            Ace("A", "", "0x20", "S-1-1-0")).IsAcceptable);
    }

    [Theory]
    [InlineData(@"D:\QQ-AI-Assistant\Data\Database\Cache")]
    [InlineData(@"D:\QQ-AI-Assistant\Temp\WebView2Splash2\EBWebView\Default\Cache")]
    [InlineData(@"D:\QQ-AI-Assistant\Temp\WebView2Splash\EBWebView\Profile 1\Cache")]
    [InlineData(@"D:\QQ-AI-Assistant\Temp\WebView2Splash\EBWebView\Default\CacheOther")]
    [InlineData(@"D:\QQ-AI-Assistant\Temp\WebView2Splash\EBWebView\Default\Code Cache")]
    [InlineData(@"D:\QQ-AI-Assistant\Temp\WebView2Splash\EBWebView\Default\Cache\..\Cookies")]
    [InlineData(@"C:\QQ-AI-Assistant\Temp\WebView2Splash\EBWebView\Default\Cache")]
    [InlineData(@"Temp\WebView2Splash\EBWebView\Default\Cache")]
    public void CapabilityPairIsRejectedOutsideTheExactFixedCacheTrees(string path)
    {
        Assert.False(Inspect(path, true, Pair(false)).IsAcceptable);
    }

    [Theory]
    [InlineData("FA")]
    [InlineData("0x40000")]
    [InlineData("0x80000")]
    [InlineData("0x1701bf")]
    [InlineData("0x1301be")]
    public void CapabilityRightsCannotBeBroadenedOrSubstituted(string mask)
    {
        Assert.False(Inspect(Default + @"\Cache", true,
            Ace("A", "", mask, Sid) + Ace("A", "OICIIO", "0xe0010000", Sid)).IsAcceptable);
        Assert.False(Inspect(Default + @"\Cache\data.bin", false,
            Ace("A", "ID", mask, Sid)).IsAcceptable);
    }

    [Theory]
    [InlineData("S-1-1-0")]
    [InlineData("S-1-15-2-1")]
    [InlineData("S-1-15-3-1")]
    [InlineData("S-1-15-3-1024-383163529-2283503678-3996510087-3897825583-3293653302-8786444-1403901404-1483412308")]
    public void OtherUsersPackagesOrCapabilitySidsAreNotWhitelisted(string sid)
    {
        Assert.False(Inspect(Default + @"\Cache", true, Pair(false, sid)).IsAcceptable);
    }

    [Fact]
    public void DenyPartialDuplicateAndWrongPropagationCapabilityRulesAreRejected()
    {
        Assert.False(Inspect(Default + @"\Cache", true,
            Ace("D", "", "0x1301bf", Sid) + Ace("A", "OICIIO", "0xe0010000", Sid)).IsAcceptable);
        Assert.False(Inspect(Default + @"\Cache", true, Ace("A", "", "0x1301bf", Sid)).IsAcceptable);
        Assert.False(Inspect(Default + @"\Cache", true, Pair(false) + Ace("A", "", "0x1301bf", Sid)).IsAcceptable);
        Assert.False(Inspect(Default + @"\Cache", true,
            Ace("A", "", "0x1301bf", Sid) + Ace("A", "OICI", "0xe0010000", Sid)).IsAcceptable);
        Assert.False(Inspect(Default + @"\Cache\data.bin", false,
            Ace("D", "ID", "0x1301bf", Sid)).IsAcceptable);
    }

    [Theory]
    [InlineData("FA")]
    [InlineData("0x40000")]
    [InlineData("0x2")]
    [InlineData("0x1200a9")]
    public void EveryoneCannotGainStorageReadWriteOrDaclPermissions(string mask)
    {
        Assert.False(Inspect(Default + @"\Session Storage\000001.log", false,
            Ace("A", "", mask, "S-1-1-0")).IsAcceptable);
        Assert.False(Inspect(Default + @"\Session Storage\000001.log", false,
            Ace("D", "", mask, "S-1-1-0")).IsAcceptable);
    }

    [Fact]
    public void StorageExecuteDenyExceptionCannotApplyToAnotherTrusteeOrAnotherDirectory()
    {
        var extra = Ace("D", "", "0x20", "S-1-1-0");
        Assert.False(Inspect(Default + @"\Local Storage\000001.log", false, extra).IsAcceptable);
        Assert.False(Inspect(Default + @"\Session StorageOther\000001.log", false, extra).IsAcceptable);
        Assert.False(Inspect(@"D:\QQ-AI-Assistant\Data\Database\000001.log", false, extra).IsAcceptable);
        Assert.False(Inspect(Default + @"\Session Storage\000001.log", false,
            Ace("D", "", "0x20", Sid)).IsAcceptable);
        Assert.False(Inspect(Default + @"\Session Storage\000001.log", false,
            Ace("A", "", "0x20", "S-1-1-0")).IsAcceptable);
    }

    [Fact]
    public void NarrowExceptionsNeverReplaceCanonicalInheritedTrusteesOrOwnership()
    {
        Assert.False(Inspect(Default + @"\Cache", true, Pair(false), owner: OtherUser).IsAcceptable);
        Assert.False(Inspect(Default + @"\Cache", true, Pair(false), protect: true).IsAcceptable);
        Assert.False(Inspect(Default + @"\Cache", true, Pair(false), omitUser: true).IsAcceptable);
        Assert.False(Inspect(Default + @"\Cache", true, Pair(false), canonicalFlags: "OICI").IsAcceptable);
        Assert.False(Inspect(Default + @"\Cache", true, Pair(false) +
            Ace("A", "", "FR", "S-1-1-0")).IsAcceptable);
        Assert.True(Inspect(@"D:\QQ-AI-Assistant\Data\Database", true, "").IsAcceptable);
        Assert.True(Inspect(@"D:\QQ-AI-Assistant\Data\Database\messages.db", false, "").IsAcceptable);
    }

    private static string Pair(bool inherited, string sid = Sid) =>
        Ace("A", inherited ? "ID" : "", "0x1301bf", sid) +
        Ace("A", inherited ? "OICIIOID" : "OICIIO", "0xe0010000", sid);

    private static string Ace(string type, string flags, string mask, string sid) => $"({type};{flags};{mask};;;{sid})";

    private static ManagedChildAclDecision Inspect(string path, bool directory, string extras,
        string owner = User, bool protect = false, bool omitUser = false, string? canonicalFlags = null)
    {
        var flags = canonicalFlags ?? (directory ? "OICIID" : "ID");
        var canonical = Ace("A", flags, "FA", "SY") + Ace("A", flags, "FA", "BA") +
            (omitUser ? "" : Ace("A", flags, "FA", User));
        FileSystemSecurity security = directory ? new DirectorySecurity() : new FileSecurity();
        security.SetSecurityDescriptorSddlForm($"O:{owner}D:{(protect ? "P" : "AI")}{extras}{canonical}");
        return new ManagedChildAclInspector(new SecurityIdentifier(User)).Inspect(path, directory, security);
    }
}
