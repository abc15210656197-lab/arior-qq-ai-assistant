using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicProviderIdentityTests
{
    [Fact]
    public void UsesOnlyTheNonemptyChatGptAccountEmailAndStoresAnOpaqueStamp()
    {
        static string? Stamp(string json)
        {
            using var data = JsonDocument.Parse(json);
            return CodexCliAppServerPool.AccountStamp(data.RootElement);
        }
        var one = Stamp("""{"account":{"type":"chatgpt","email":"One@example.test","planType":"plus"}}""");
        Assert.NotNull(one);
        Assert.DoesNotContain("@", one);
        Assert.Equal(one, Stamp("""{"account":{"type":"chatgpt","email":"one@example.test","planType":"pro"}}"""));
        Assert.NotEqual(one, Stamp("""{"account":{"type":"chatgpt","email":"two@example.test","planType":"plus"}}"""));
        Assert.Null(Stamp("""{"account":{"type":"chatgpt","email":null,"planType":"plus"}}"""));
        Assert.Null(Stamp("""{"account":{"type":"apiKey"}}"""));
    }
}
