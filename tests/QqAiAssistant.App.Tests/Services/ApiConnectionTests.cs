using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class ApiConnectionTests
{
    [Theory]
    [InlineData("https://api.deepseek.com/v1", "https://api.deepseek.com/v1/")]
    [InlineData("https://dashscope.aliyuncs.com/compatible-mode/v1/", "https://dashscope.aliyuncs.com/compatible-mode/v1/")]
    [InlineData("  http://127.0.0.1:11434/v1  ", "http://127.0.0.1:11434/v1/")]
    public void AnHttpsOrLocalAddressIsAcceptedAndEndsWithOneSlash(string text, string expected)
    {
        Assert.True(ApiConnection.TryParseBaseUrl(text, out var uri));
        Assert.Equal(expected, uri.AbsoluteUri);
        Assert.Equal(expected + "chat/completions", new Uri(uri, "chat/completions").AbsoluteUri);
    }

    [Theory]
    [InlineData("")]
    [InlineData("api.deepseek.com/v1")]
    [InlineData("http://api.deepseek.com/v1")]
    [InlineData("https://user:secret@api.example.com/v1")]
    [InlineData("https://api.example.com/v1?key=secret")]
    [InlineData("https://api.example.com/v1#fragment")]
    [InlineData("ftp://api.example.com/v1")]
    public void PlainRemoteHttpCredentialsQueriesAndOtherSchemesAreRefused(string text) =>
        Assert.False(ApiConnection.TryParseBaseUrl(text, out _));

    [Fact]
    public void ApiModelsAreWellFormedIdsOutsideTheCodexCatalogAndOnlyBailianQwenIsTuned()
    {
        Assert.True(ApiConnection.IsApiModel("deepseek-chat"));
        Assert.True(ApiConnection.IsApiModel(QwenAiDefaults.ModelId));
        Assert.False(ApiConnection.IsApiModel("gpt-6.1-terra"));
        Assert.False(ApiConnection.IsApiModel("bad id"));
        // The test process runs with a synthetic Bailian connection.
        Assert.True(ApiConnection.IsBailian);
        Assert.True(ApiConnection.IsQwenTuned(QwenAiDefaults.FlashModelId));
        Assert.False(ApiConnection.IsQwenTuned("qwen3.8-max-latest"));
        Assert.Equal(new[] { "阿里云百炼", "DeepSeek", "OpenAI", "自定义" }, ApiConnection.Presets.Select(preset => preset.Name));
        Assert.All(ApiConnection.Presets.Where(preset => preset.BaseUrl is not null),
            preset => Assert.True(ApiConnection.TryParseBaseUrl(preset.BaseUrl, out _)));
    }
}
