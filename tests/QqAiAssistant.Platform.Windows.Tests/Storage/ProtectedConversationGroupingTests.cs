using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

public sealed class ProtectedConversationGroupingTests
{
    [Fact]
    public void CurrentUserProtectionRestoresGroupingMetadataWithoutPlaintextStorage()
    {
        var plaintext = Encoding.UTF8.GetBytes("{\"categories\":[\"通知与学业\"],\"assignments\":{\"123456\":\"academic\"}}");
        var encrypted = WindowsProtectedSecret.Protect(plaintext);
        var restored = WindowsProtectedSecret.Unprotect(encrypted);
        try
        {
            Assert.Equal(plaintext, restored);
            Assert.False(encrypted.AsSpan().IndexOf(plaintext) >= 0);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(encrypted);
            CryptographicOperations.ZeroMemory(restored);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("../account")]
    [InlineData("D:\\other")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("GGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGG")]
    public void AnAccountCannotSupplyAFilesystemPath(string digest)
    {
        var store = new ProtectedConversationGroupingStore();
        Assert.Throws<InvalidDataException>(() => store.Read(digest));
        Assert.Throws<InvalidDataException>(() => store.Write(digest, new byte[] { 1 }));
    }
}
