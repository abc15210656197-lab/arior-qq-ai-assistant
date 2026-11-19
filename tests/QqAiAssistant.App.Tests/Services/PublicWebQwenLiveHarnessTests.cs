using System.Security.Cryptography;
using System.Text.Json;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Storage;
using Xunit.Abstractions;

namespace QqAiAssistant.App.Tests.Services;

public sealed class PublicWebQwenLiveFactAttribute : FactAttribute
{
    public PublicWebQwenLiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("QQAI_RUN_PUBLIC_WEB_QWEN_LIVE") != "1")
            Skip = "Opt-in real Qwen/OpenCode and public web test. No archived or personal material is used.";
    }
}

[Collection(HarnessNativeCollection.Name)]
public sealed class PublicWebQwenLiveHarnessTests(ITestOutputHelper output)
{
    [PublicWebQwenLiveFact]
    public async Task RealOpenCodeCanFindReadAndCitePublicSourcesWithoutAnArchive()
    {
        var query = Environment.GetEnvironmentVariable("QQAI_PUBLIC_WEB_QUESTION");
        Assert.False(string.IsNullOrWhiteSpace(query), "Provide one public question before starting the live comparison.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        var model = Environment.GetEnvironmentVariable("QQAI_PUBLIC_WEB_QWEN_MODEL") ?? QwenAiDefaults.ModelId;
        Assert.True(QwenAiDefaults.IsApprovedModel(model), "Select a configured Arior Qwen model.");
        var stage = "runtime";
        var web = new ObservedPublicWebService();
        try
        {
            var runtime = WindowsStorageProbe.RunForManagedApplication(AppContext.BaseDirectory, token);
            stage = "credential";
            var credential = new QwenProtectedCredentialStore(runtime);
            Assert.True(credential.IsConfigured, "The existing Arior Qwen API credential is unavailable.");
            using var catalog = new QwenAiClient(credential.ReadApiKey, requestTimeout: TimeSpan.FromSeconds(60));
            var dummy = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var materialToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await using var gateway = new HarnessProviderGateway(_ => false, credential.ReadApiKey, () => null,
                dummy, requestTimeout: TimeSpan.FromSeconds(90));
            await using var materials = new HarnessMaterialMcpServer(_ => false, materialToken, web);
            var host = new HarnessRuntimeHost(runtime, HarnessEngineArtifact.ExecutablePath, HarnessEngineArtifact.Sha256);
            var client = new HarnessLocalAiClient("qwen", catalog, gateway, materials, host,
                dummy, materialToken, _ => false, () => credential.IsConfigured);
            stage = "catalog";
            var models = await client.GetModelsAsync(token);
            Assert.Contains(models, item => item.Id == model);
            var effort = model == QwenAiDefaults.FlashModelId ? "none" : "medium";
            stage = "open_code";
            await using var question = await client.BeginQuestionAsync(new(Guid.NewGuid(), model,
                effort, TokenLimit: 160_000, MaximumOutputTokens: 1024) { EnablePublicWeb = true }, token);
            var completion = await question.CompleteAsync(new(model, query!, [])
            {
                EnablePublicWeb = true, ReasoningEffort = effort, MaximumOutputTokens = 1024
            }, token);
            stage = "readback";
            output.WriteLine(JsonSerializer.Serialize(new
            {
                Model = model, WebSearches = web.Searches, WebReads = web.Reads,
                OpenedSources = completion.PublicWebSources.Select(source => source.Url),
                StartedRequests = question.BudgetStatus.StartedRequests,
                UsageReportedRequests = question.BudgetStatus.UsageReportedRequests,
                VerifiedTokens = question.BudgetStatus.ActualTotalTokens,
                Status = completion.Status
            }));
            Assert.Equal(AiCompletionStatus.Completed, completion.Status);
            Assert.True(web.Reads > 0, "The model did not try reading a public webpage.");
            Assert.NotEmpty(completion.PublicWebSources);
            Assert.Contains(completion.PublicWebSources,
                source => completion.Answer.Contains(source.Url, StringComparison.Ordinal));
            Assert.True(completion.Usage is { TotalTokens: > 0 });
            Assert.Equal(question.BudgetStatus.StartedRequests, question.BudgetStatus.UsageReportedRequests);
        }
        catch (Exception failure)
        {
            var code = failure switch
            {
                LocalAiException error => error.Code,
                HarnessQuestionBudgetException error => error.Code,
                StoragePreflightException error => StorageFailureCode(error.Message),
                OperationCanceledException => "timeout_or_cancelled",
                _ => failure.GetType().Name
            };
            throw new Xunit.Sdk.XunitException($"OpenCode public web run did not complete; section={stage}, code={code}, search={web.Searches}, read={web.Reads}.");
        }
    }

    private static string StorageFailureCode(string message)
    {
        // Preflight messages may contain a local path. Report only known categories.
        if (message == "D drive has less than 5 GiB free.") return "runtime_disk_space";
        if (message.Contains("reparse point", StringComparison.OrdinalIgnoreCase)) return "runtime_reparse_point";
        if (message.Contains("owner or ACL", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("ACL is not restricted", StringComparison.OrdinalIgnoreCase)) return "runtime_acl";
        if (message.Contains("write-through probe", StringComparison.OrdinalIgnoreCase)) return "runtime_write_probe";
        if (message.Contains("managed root", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("managed application directory", StringComparison.OrdinalIgnoreCase)) return "runtime_managed_path";
        if (message.StartsWith("D drive", StringComparison.Ordinal) ||
            message.StartsWith("The Windows system drive", StringComparison.Ordinal)) return "runtime_volume";
        return "runtime_preflight";
    }

    private sealed class ObservedPublicWebService : IPublicWebService
    {
        private int _searches;
        private int _reads;
        internal int Searches => Volatile.Read(ref _searches);
        internal int Reads => Volatile.Read(ref _reads);

        public Task<IReadOnlyList<PublicWebResult>> SearchAsync(string query, CancellationToken token)
        {
            Interlocked.Increment(ref _searches);
            return PublicWebService.Shared.SearchAsync(query, token);
        }

        public Task<PublicWebResult> ReadAsync(string url, CancellationToken token)
        {
            Interlocked.Increment(ref _reads);
            return PublicWebService.Shared.ReadAsync(url, token);
        }
    }
}
