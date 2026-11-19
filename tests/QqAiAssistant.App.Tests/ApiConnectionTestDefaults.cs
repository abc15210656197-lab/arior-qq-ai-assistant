using System.Runtime.CompilerServices;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests;

/// <summary>
/// The API Key tests describe Aliyun Bailian's qwen3.8 behaviour, which applies to a Bailian connection. Every test
/// process starts with that synthetic connection; no test changes it, so parallel tests see the same one.
/// </summary>
internal static class ApiConnectionTestDefaults
{
    [ModuleInitializer]
    internal static void UseBailian() =>
        ApiConnection.Set(new ApiConnectionSettings(new Uri(ApiConnection.BailianBaseUrl + "/"), SupportsImages: true, QwenAiDefaults.ModelId));
}
