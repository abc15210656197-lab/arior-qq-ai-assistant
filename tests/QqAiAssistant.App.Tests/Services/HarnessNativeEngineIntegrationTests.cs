using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class HarnessNativeFactAttribute : FactAttribute
{
    public HarnessNativeFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("QQAI_RUN_NATIVE_HARNESS_TESTS") != "1")
            Skip = "Explicit native engine integration; enable QQAI_RUN_NATIVE_HARNESS_TESTS=1. All upstream responses are local synthetic HTTP handler fixtures.";
    }
}

public sealed class HarnessNativeTheoryAttribute : TheoryAttribute
{
    public HarnessNativeTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("QQAI_RUN_NATIVE_HARNESS_TESTS") != "1")
            Skip = "Explicit native engine integration; enable QQAI_RUN_NATIVE_HARNESS_TESTS=1. All upstream responses are local synthetic HTTP handler fixtures.";
    }
}

[CollectionDefinition(HarnessNativeCollection.Name, DisableParallelization = true)]
public sealed class HarnessNativeCollection
{
    public const string Name = "Isolated native harness integration";
}

/// <summary>
/// Executes the shipped, hash-pinned native binary through the production host and adapter.
/// There is no credential-store access and every upstream request terminates in MockProvider.
/// Only profiles and encrypted artifact keys recorded by this fixture may be removed.
/// </summary>
[Collection(HarnessNativeCollection.Name)]
public sealed class HarnessNativeEngineIntegrationTests
{
    private const string CurrentMaterial = "SYNTHETIC_NATIVE_CURRENT_MATERIAL_621bbcc4";
    private const string OldDialogue = "SYNTHETIC_NATIVE_OLDER_DERIVED_2b71d19e";
    private const string Memory = "SYNTHETIC_NATIVE_DERIVED_MEMORY_NOT_SOURCE_88eb9f14";
    private const string Answer = "SYNTHETIC_NATIVE_FINAL_ANSWER";
    private const string FileText = "SYNTHETIC_NATIVE_ACTUAL_FILE_TEXT_d6f34fe2";
    private const string CitationAliasPrefix = @"q(?:[0-9a-f]{4}|[0-9a-f]{12})_";
    private static readonly string FileId = new('B', 64);
    private static readonly Lazy<VerifiedRuntimeLayout> Runtime = new(() =>
        WindowsStorageProbe.RunForManagedApplication(AppContext.BaseDirectory));

    [HarnessNativeFact]
    public async Task NativeHostCompactionAndMaterialToolRoundShareOneQuestionBudgetAndRestoreCitations()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var fixture = await NativeFixture.CreateAsync(Scenario.CompactAndRead, timeout.Token);
        var beforeCatalog = await Assert.ThrowsAsync<LocalAiException>(() => fixture.Client.BeginQuestionAsync(
            fixture.Options(), timeout.Token));
        Assert.Equal("model_not_listed", beforeCatalog.Code);
        Assert.Empty(fixture.Host.Profiles);
        var models = await fixture.Client.GetModelsAsync(timeout.Token);
        Assert.Equal(QwenAiDefaults.ModelId, Assert.Single(models).Id);
        var sourceId = "synthetic_native_source_" + Guid.NewGuid().ToString("N");
        var options = fixture.Options();
        var descriptor = new HarnessFileMaterialDescriptor(FileId, sourceId, "synthetic-native.txt", "合成群文件", DateTimeOffset.UtcNow, 0);
        var files = new HarnessFileMaterialSource(options.ScopeGeneration, [descriptor], true, (item, unit, offset, maximum, token) =>
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(1, unit);
            var info = new AttachmentDocumentInfo(item.Id, item.DisplayName, "txt", 1, FileText.Length, false, "", item.SourceMessageId);
            return Task.FromResult(HarnessFileMaterialPageBuilder.Build(item, info, new(1, "第 1 段", FileText), offset, maximum));
        });
        await using var question = await fixture.Client.BeginQuestionAsync(options with { FileMaterials = files }, timeout.Token);

        var memory = await question.CompactHistoryAsync([new("Earlier synthetic question", OldDialogue)], timeout.Token);
        Assert.Equal(Memory, memory);
        Assert.Equal(Memory, question.DerivedConversationMemory);
        Assert.Equal(110, question.BudgetStatus.ActualTotalTokens);
        Assert.Equal(1, question.BudgetStatus.UsageReportedRequests);
        Assert.Equal(Memory, await question.CompactHistoryAsync([new("Earlier synthetic question", OldDialogue)], timeout.Token));
        Assert.Equal(1, fixture.Provider.Calls); // Identical history is not compacted and charged twice within the question.

        var request = new AiRequest(QwenAiDefaults.ModelId, "Read all current synthetic material and cite it.",
            [new(sourceId, CurrentMaterial, "本机合成材料 · 第1段")])
        { MaximumOutputTokens = 256, ReasoningEffort = "none" };
        AiCompletion completion;
        try { completion = await question.CompleteStreamingAsync(request, cancellationToken: timeout.Token); }
        catch (LocalAiException error)
        {
            throw new Xunit.Sdk.XunitException("Synthetic native file round failed: " + error.Code +
                "; upstream calls=" + fixture.Provider.Calls + "; mock failure=" + fixture.Provider.Failure +
                "; native diagnostics=" + fixture.Host.NativeFailure);
        }

        Assert.Equal(AiCompletionStatus.Completed, completion.Status);
        Assert.Contains(Answer, completion.Answer, StringComparison.Ordinal);
        Assert.Contains("[message_id:" + sourceId + "]", completion.Answer, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"\[message_id:" + CitationAliasPrefix, completion.Answer);
        Assert.Equal(220, completion.Usage!.TotalTokens);
        Assert.Equal(330, question.BudgetStatus.ActualTotalTokens);
        Assert.Equal(3, question.BudgetStatus.StartedRequests);
        Assert.Equal(3, question.BudgetStatus.UsageReportedRequests);
        Assert.Equal(0, question.BudgetStatus.PendingReservationTokens);
        Assert.Equal(HarnessBudgetState.Open, question.BudgetStatus.State);
        Assert.True(fixture.Provider.SawCompaction);
        Assert.True(fixture.Provider.SawDerivedMemoryInCurrentRequest);
        Assert.True(fixture.Provider.SawActualMaterialToolResult);
        Assert.Equal(1, question.FileReadStatus.ReturnedPages);
        Assert.Equal(3, fixture.Provider.Calls);
        Assert.Equal(1, fixture.Catalog.Calls);
        Assert.Equal(2, fixture.Host.Profiles.Count);
        Assert.Equal(2, fixture.Host.SavedCheckpoints);
        Assert.Equal(1, fixture.Host.SavedMemories);
        Assert.All(fixture.Host.Configurations, config => Assert.Equal("qwen", config.Provider));
    }

    [HarnessNativeFact]
    public async Task NativePngFilePartReachesMockGatewayWithExactAuthorizedHashAndVisualReservation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var fixture = await NativeFixture.CreateAsync(Scenario.Image, timeout.Token);
        await fixture.Client.GetModelsAsync(timeout.Token);
        // A complete 1x1 PNG is kept solely in memory; no local/remote file lookup is involved.
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aL1sAAAAASUVORK5CYII=");
        var hash = Convert.ToHexString(SHA256.HashData(png));
        var sourceId = "attachment_" + hash + "_1";
        using var asset = new HarnessImageAsset(hash, sourceId, "image/png", png, 512,
            "本机合成原生图片；无真实用户材料");
        fixture.Provider.ExpectedImageHash = hash;
        await using var question = await fixture.Client.BeginQuestionAsync(fixture.Options() with { Assets = [asset] }, timeout.Token);
        AiCompletion completion;
        try
        {
            completion = await question.CompleteAsync(new(QwenAiDefaults.ModelId, "Describe only this selected synthetic image.",
                [new(sourceId, "Explicitly selected synthetic PNG; inspect the native image part.", "用户附件 · synthetic.png · 图片")])
            { MaximumOutputTokens = 256, ReasoningEffort = "none" }, timeout.Token);
        }
        catch (LocalAiException error)
        {
            throw new Xunit.Sdk.XunitException("Synthetic native image failed: " + error.Code +
                "; upstream calls=" + fixture.Provider.Calls + "; budget=" + question.BudgetStatus +
                "; mock failure=" + fixture.Provider.Failure +
                "; native diagnostics=" + fixture.Host.NativeFailure);
        }

        Assert.Equal(AiCompletionStatus.Completed, completion.Status);
        Assert.Contains("[message_id:" + sourceId + "]", completion.Answer, StringComparison.Ordinal);
        Assert.True(fixture.Provider.SawAuthorizedImage);
        Assert.Equal(1, fixture.Provider.Calls);
        Assert.Equal(110, question.BudgetStatus.ActualTotalTokens);
        Assert.True(question.BudgetStatus.LastRequestedReservationTokens >= HarnessProviderRequestPolicy.InputFramingReserve + 512 + 256);
        Assert.True(Assert.Single(fixture.Host.Configurations).EnableImages);
    }

    [HarnessNativeFact]
    public async Task NativeRequestStopsAtQuestionBudgetBeforeAnyUpstreamCallAndCannotContinue()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var fixture = await NativeFixture.CreateAsync(Scenario.BudgetDenied, timeout.Token);
        await fixture.Client.GetModelsAsync(timeout.Token);
        await using var question = await fixture.Client.BeginQuestionAsync(fixture.Options() with { TokenLimit = 5000 }, timeout.Token);
        var request = new AiRequest(QwenAiDefaults.ModelId, "Synthetic budget refusal only.",
            [new("synthetic_budget_source", "This material must never reach an upstream handler.", "本机合成材料 · 第1段")])
        { MaximumOutputTokens = 256, ReasoningEffort = "none" };
        await Assert.ThrowsAsync<LocalAiException>(() => question.CompleteAsync(request, timeout.Token));
        Assert.Single(fixture.Host.Profiles); // A real engine was started; this is not a facade-only refusal.
        Assert.Equal(0, fixture.Provider.Calls);
        Assert.Equal(0, question.BudgetStatus.StartedRequests);
        Assert.Equal(0, question.BudgetStatus.ActualTotalTokens);
        Assert.True(question.BudgetStatus.LastRequestedReservationTokens > question.BudgetStatus.TokenLimit);
        Assert.NotEqual(HarnessBudgetState.Open, question.BudgetStatus.State);
        await Assert.ThrowsAsync<LocalAiException>(() => question.CompleteAsync(request, timeout.Token));
        Assert.Single(fixture.Host.Profiles);
        Assert.Equal(0, fixture.Provider.Calls);
    }

    [HarnessNativeFact]
    public async Task NativeSubscriptionUsesResponsesAndTheSameMeteredQuestionGateway()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var fixture = await NativeFixture.CreateAsync(Scenario.Responses, timeout.Token);
        await fixture.Client.GetModelsAsync(timeout.Token);
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aL1sAAAAASUVORK5CYII=");
        var hash = Convert.ToHexString(SHA256.HashData(png));
        using var asset = new HarnessImageAsset(hash, "attachment_" + hash + "_1", "image/png", png, 512, "合成图像");
        fixture.Provider.ExpectedImageHash = hash;
        await using var question = await fixture.Client.BeginQuestionAsync(fixture.Options() with { Assets = [asset] }, timeout.Token);
        AiCompletion answer;
        try
        {
            answer = await question.CompleteAsync(new(LocalAiDefaults.PreferredModelId, "Read synthetic material only.",
                [new(asset.SourceEvidenceId, CurrentMaterial)]) { ReasoningEffort = "low", MaximumOutputTokens = 256 }, timeout.Token);
        }
        catch (LocalAiException error)
        {
            throw new Xunit.Sdk.XunitException("Synthetic native Responses image failed: " + error.Code +
                "; upstream calls=" + fixture.Provider.Calls + "; mock failure=" + fixture.Provider.Failure +
                "; native diagnostics=" + fixture.Host.NativeFailure);
        }
        Assert.Equal(AiCompletionStatus.Completed, answer.Status);
        Assert.Contains("[message_id:" + asset.SourceEvidenceId + "]", answer.Answer);
        Assert.True(fixture.Provider.SawAuthorizedImage);
        Assert.Equal(110, question.BudgetStatus.ActualTotalTokens);
        Assert.Equal(1, fixture.Provider.Calls);
    }

    [HarnessNativeTheory]
    [InlineData(false, NativeStreamOutcome.MissingUsage, 0L)]
    [InlineData(true, NativeStreamOutcome.MissingUsage, 0L)]
    [InlineData(false, NativeStreamOutcome.MissingTerminal, 0L)]
    [InlineData(true, NativeStreamOutcome.MissingTerminal, 0L)]
    [InlineData(false, NativeStreamOutcome.Disconnected, 0L)]
    [InlineData(true, NativeStreamOutcome.Disconnected, 0L)]
    [InlineData(false, NativeStreamOutcome.MissingUsage, 500_000L)]
    [InlineData(true, NativeStreamOutcome.MissingUsage, 500_000L)]
    public async Task NativeFinalReplyWithoutUsageHonorsTerminalAndQuestionLimit(
        bool responses, NativeStreamOutcome stream, long tokenLimit)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var scenario = responses ? Scenario.ResponsesReply : Scenario.ChatReply;
        await using var fixture = await NativeFixture.CreateAsync(scenario, timeout.Token, stream);
        var model = Assert.Single(await fixture.Client.GetModelsAsync(timeout.Token)).Id;
        var options = fixture.Options() with { TokenLimit = tokenLimit };
        await using var question = await fixture.Client.BeginQuestionAsync(options, timeout.Token);
        const string sourceId = "synthetic_native_unknown_usage";
        var request = new AiRequest(model, "Read the selected synthetic material.",
            [new(sourceId, CurrentMaterial)])
        { ReasoningEffort = options.ReasoningEffort, MaximumOutputTokens = 256 };

        var expectComplete = stream == NativeStreamOutcome.MissingUsage && tokenLimit == 0;
        if (expectComplete)
        {
            AiCompletion completion;
            try { completion = await question.CompleteStreamingAsync(request, cancellationToken: timeout.Token); }
            catch (LocalAiException error)
            {
                throw new Xunit.Sdk.XunitException("Synthetic native answer without usage failed: " + error.Code +
                    "; upstream calls=" + fixture.Provider.Calls + "; budget=" + question.BudgetStatus +
                    "; mock failure=" + fixture.Provider.Failure +
                    "; native diagnostics=" + fixture.Host.NativeFailure);
            }
            Assert.Equal(AiCompletionStatus.Completed, completion.Status);
            Assert.Equal(Answer + " [message_id:" + sourceId + "]", completion.Answer.Trim());
            Assert.Null(completion.Usage);
        }
        else
        {
            await Assert.ThrowsAsync<LocalAiException>(() =>
                question.CompleteStreamingAsync(request, cancellationToken: timeout.Token));
        }

        Assert.Null(fixture.Provider.Failure);
        Assert.Equal(1, fixture.Provider.StreamResponses);
        Assert.Equal(stream == NativeStreamOutcome.Disconnected ? 1 : 0, fixture.Provider.Interruptions);
        var budget = question.BudgetStatus;
        Assert.Equal(HarnessBudgetState.UsageUnknown, budget.State);
        Assert.Equal(expectComplete, budget.HasCompletedReplyWithUnknownUsage);
        Assert.Equal(tokenLimit, budget.TokenLimit);
        Assert.Null(budget.ActualUsage);
        Assert.Equal(0, budget.UsageReportedRequests);
        Assert.Equal(0, budget.PendingReservationTokens);
        Assert.True(budget.UncertainReservedTokens > 0);
        Assert.Equal(1, budget.StartedRequests);
        var calls = fixture.Provider.Calls;
        Assert.Equal(1, calls);
        Assert.Single(fixture.Host.Profiles);

        await Assert.ThrowsAsync<LocalAiException>(() =>
            question.CompleteStreamingAsync(request with { Question = "A distinct request in the same synthetic question." },
                cancellationToken: timeout.Token));
        Assert.Equal(calls, fixture.Provider.Calls);
        Assert.Equal(1, question.BudgetStatus.StartedRequests);
    }

    public enum NativeStreamOutcome { ReportedUsage, MissingUsage, MissingTerminal, Disconnected }

    private enum Scenario { CompactAndRead, Image, BudgetDenied, Responses, ChatReply, ResponsesReply }

    private static bool UsesResponses(Scenario scenario) => scenario is Scenario.Responses or Scenario.ResponsesReply;

    private sealed class NativeFixture : IAsyncDisposable
    {
        private readonly Guid _scope = Guid.NewGuid();
        private readonly string _chat = "synthetic-native-" + Guid.NewGuid().ToString("N");
        private NativeFixture(Scenario scenario, NativeStreamOutcome stream)
        {
            _provider = UsesResponses(scenario) ? "codex" : "qwen";
            _model = UsesResponses(scenario) ? LocalAiDefaults.PreferredModelId : QwenAiDefaults.ModelId;
            Catalog = new(_model);
            Provider = new(scenario, stream);
            var dummy = "synthetic-native-gateway-" + Guid.NewGuid().ToString("N");
            var materialToken = "synthetic-native-material-" + Guid.NewGuid().ToString("N");
            Gateway = new(new(generation => generation == _scope), (binding, kind) =>
            {
                Assert.Equal(_provider, binding.Provider);
                Assert.Equal(_model, binding.Model);
                return new(HarnessProviderGateway.GetApprovedEndpoint(binding.Provider, kind),
                    _provider == "codex" ? new string('A', 64) : MockProvider.Credential);
            }, dummy, Provider);
            Materials = new(generation => generation == _scope, materialToken);
            Host = new(Runtime.Value);
            Client = new(_provider, Catalog, Gateway, Materials, Host, dummy, materialToken,
                generation => generation == _scope, () => true);
        }
        internal MockProvider Provider { get; }
        private readonly string _provider, _model;
        internal CatalogOnly Catalog { get; }
        internal HarnessProviderGateway Gateway { get; }
        internal HarnessMaterialMcpServer Materials { get; }
        internal RecordingHost Host { get; }
        internal HarnessLocalAiClient Client { get; }
        internal HarnessQuestionOptions Options() => new(_scope, _model, _provider == "codex" ? "low" : "none", NativeChatId: _chat, MaximumOutputTokens: 256);
        internal static async Task<NativeFixture> CreateAsync(Scenario scenario, CancellationToken token,
            NativeStreamOutcome stream = NativeStreamOutcome.ReportedUsage)
        {
            Assert.Equal("1.19.4-qqai.3", HarnessEngineArtifact.Version);
            await using var executable = File.OpenRead(HarnessEngineArtifact.ExecutablePath);
            Assert.Equal(HarnessEngineArtifact.Sha256, Convert.ToHexString(await SHA256.HashDataAsync(executable, token)));
            var fixture = new NativeFixture(scenario, stream);
            try
            {
                await fixture.Gateway.StartAsync(token);
                await fixture.Materials.StartAsync(token);
                return fixture;
            }
            catch { await fixture.DisposeAsync(); throw; }
        }
        public async ValueTask DisposeAsync()
        {
            await Gateway.DisposeAsync();
            await Materials.DisposeAsync();
            await Host.DeleteOwnedArtifactsAndProfilesAsync();
        }
    }

    private sealed class CatalogOnly(string model) : ILocalAiClient
    {
        internal int Calls;
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref Calls); return Task.FromResult<IReadOnlyList<AiModel>>([new(model)]); }
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The catalog cannot perform a completion; the actual native engine is required.");
    }

    private sealed class RecordingHost : IHarnessRuntimeHost
    {
        private readonly HarnessRuntimeHost _host;
        private readonly ProtectedArtifactStore _artifacts;
        private readonly string _profileParent;
        private readonly HashSet<string> _ownedKeys = new(StringComparer.Ordinal);
        internal List<string> Profiles { get; } = [];
        internal List<HarnessRuntimeConfiguration> Configurations { get; } = [];
        internal int SavedCheckpoints;
        internal int SavedMemories;
        internal string? NativeFailure;
        internal RecordingHost(VerifiedRuntimeLayout runtime)
        {
            _artifacts = new(runtime, ProtectedArtifactArea.HarnessCheckpoints);
            _profileParent = Path.GetFullPath(Path.Combine(runtime.Root, "Temp", "Harness"));
            _host = new(runtime, HarnessEngineArtifact.ExecutablePath, HarnessEngineArtifact.Sha256, options =>
            {
                var profile = Path.GetFullPath(options.ProfileDirectory);
                Assert.Equal(_profileParent, Path.GetDirectoryName(profile), ignoreCase: true);
                Assert.True(Guid.TryParseExact(Path.GetFileName(profile), "N", out _));
                Assert.DoesNotContain(profile, Profiles, StringComparer.OrdinalIgnoreCase);
                Profiles.Add(profile);
                return new DiagnosticEngine(new HarnessEngineClient(options), value => NativeFailure = value);
            });
        }
        private void OwnNewKey(string key)
        {
            if (_ownedKeys.Contains(key)) return;
            Assert.False(_artifacts.Contains(key), "Synthetic test must never read or remove a pre-existing encrypted artifact.");
            _ownedKeys.Add(key);
        }
        public Task<IHarnessEngineClient> StartAsync(HarnessRuntimeConfiguration configuration, CancellationToken token = default)
        { OwnNewKey(configuration.CheckpointId); Configurations.Add(configuration); return _host.StartAsync(configuration, token); }
        public async Task SaveCheckpointAsync(string checkpointId, IHarnessEngineClient engine, CancellationToken token = default)
        { OwnNewKey(checkpointId); await _host.SaveCheckpointAsync(checkpointId, engine, token); SavedCheckpoints++; }
        public Task<string?> ReadDerivedMemoryAsync(string key, CancellationToken token = default)
        { OwnNewKey(key); return _host.ReadDerivedMemoryAsync(key, token); }
        public async Task SaveDerivedMemoryAsync(string key, string memory, CancellationToken token = default)
        { OwnNewKey(key); await _host.SaveDerivedMemoryAsync(key, memory, token); SavedMemories++; }
        internal async Task DeleteOwnedArtifactsAndProfilesAsync()
        {
            foreach (var key in _ownedKeys) { await _artifacts.DeleteAsync(key); Assert.False(_artifacts.Contains(key)); }
            foreach (var profile in Profiles)
            {
                Assert.Equal(_profileParent, Path.GetDirectoryName(Path.GetFullPath(profile)), ignoreCase: true);
                Assert.True(Guid.TryParseExact(Path.GetFileName(profile), "N", out _));
                if (!Directory.Exists(profile)) continue;
                for (string? ancestor = profile; ancestor is not null; ancestor = Path.GetDirectoryName(ancestor))
                    Assert.False((File.GetAttributes(ancestor) & FileAttributes.ReparsePoint) != 0);
                AssertNoReparsePoints(profile);
                Directory.Delete(profile, recursive: true);
                Assert.False(Directory.Exists(profile));
            }
        }
        private static void AssertNoReparsePoints(string directory)
        {
            Assert.False((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0);
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(entry);
                Assert.False((attributes & FileAttributes.ReparsePoint) != 0);
                if ((attributes & FileAttributes.Directory) != 0) AssertNoReparsePoints(entry);
            }
        }
    }

    private sealed class DiagnosticEngine(HarnessEngineClient engine, Action<string> record) : IHarnessEngineClient
    {
        public Task StartAsync(ReadOnlyMemory<byte> restoredCheckpoint = default, CancellationToken token = default) => engine.StartAsync(restoredCheckpoint, token);
        public Task<string> CreateSessionAsync(string title, CancellationToken token = default) => engine.CreateSessionAsync(title, token);
        public async Task<HarnessEngineAnswer> PromptAsync(string sessionId, string messageId, string provider, string model,
            IReadOnlyList<object> parts, string instructions, string? variant = null,
            IProgress<HarnessEngineProgress>? progress = null, CancellationToken token = default)
        {
            try { return await engine.PromptAsync(sessionId, messageId, provider, model, parts, instructions, variant, progress, token); }
            catch
            {
                // This engine contains only this fixture's synthetic sources and fake credential.
                // Capture the native closed/error data before the owned process is disposed.
                try
                {
                    using var diagnosticTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    using var messages = await engine.ReadMessagesAsync(sessionId, diagnosticTimeout.Token);
                    var errors = messages.RootElement.EnumerateArray().Where(message =>
                            message.TryGetProperty("info", out var info) && info.TryGetProperty("error", out _))
                        .Select(message => message.GetProperty("info").GetProperty("error").GetRawText());
                    record(string.Join(";", errors));
                }
                catch { record("Native error data unavailable."); }
                throw;
            }
        }
        public Task AdmitAsync(string sessionId, string messageId, string provider, string model, IReadOnlyList<object> parts,
            string instructions, string? variant = null, CancellationToken token = default) => engine.AdmitAsync(sessionId, messageId, provider, model, parts, instructions, variant, token);
        public Task<HarnessEngineAnswer> CompactAsync(string sessionId, string originMessageId, string provider, string model,
            IProgress<HarnessEngineProgress>? progress = null, CancellationToken token = default) => engine.CompactAsync(sessionId, originMessageId, provider, model, progress, token);
        public Task AbortAsync(string sessionId, CancellationToken token = default) => engine.AbortAsync(sessionId, token);
        public Task<byte[]> CheckpointAsync(CancellationToken token = default) => engine.CheckpointAsync(token);
        public ValueTask DisposeAsync() => engine.DisposeAsync();
    }

    private sealed class MockProvider(Scenario scenario, NativeStreamOutcome stream) : HttpMessageHandler
    {
        internal const string Credential = "sk-synthetic-native-harness-never-a-real-key";
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);
        private int _streamResponses, _interruptions;
        internal int StreamResponses => Volatile.Read(ref _streamResponses);
        internal int Interruptions => Volatile.Read(ref _interruptions);
        internal string? Failure { get; private set; }
        internal bool SawCompaction;
        internal bool SawDerivedMemoryInCurrentRequest;
        internal bool SawActualMaterialToolResult;
        internal bool SawAuthorizedImage;
        internal string? ExpectedImageHash;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var call = Interlocked.Increment(ref _calls);
            try { return await CreateResponseAsync(request, call, token); }
            catch (Exception error) when (error is Xunit.Sdk.XunitException or JsonException or
                KeyNotFoundException or InvalidOperationException)
            {
                // Only this fixture's synthetic fields can appear in these assertion details.
                Failure = error.GetType().Name + ": " + error.Message;
                throw;
            }
        }

        private async Task<HttpResponseMessage> CreateResponseAsync(HttpRequestMessage request, int call, CancellationToken token)
        {
            if (UsesResponses(scenario))
            {
                Assert.Equal(HarnessProviderGateway.GetApprovedEndpoint("codex", HarnessProviderRequestKind.Responses), request.RequestUri);
                Assert.Equal(new string('A', 64), request.Headers.Authorization!.Parameter);
                using var captured = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
                var body = captured.RootElement;
                Assert.Equal(LocalAiDefaults.PreferredModelId, body.GetProperty("model").GetString());
                Assert.False(body.GetProperty("store").GetBoolean());
                Assert.False(body.TryGetProperty("max_output_tokens", out _));
                var alias = Regex.Match(body.GetRawText(), CitationAliasPrefix + "1").Value;
                Assert.NotEmpty(alias);
                if (scenario == Scenario.Responses)
                {
                    var nativeImage = body.GetProperty("input").EnumerateArray()
                        .Where(item => item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                        .SelectMany(item => item.GetProperty("content").EnumerateArray())
                        .Single(item => item.TryGetProperty("type", out var type) && type.GetString() == "input_image");
                    var imageUrl = nativeImage.GetProperty("image_url").GetString()!;
                    var imageBytes = Convert.FromBase64String(imageUrl[(imageUrl.IndexOf(',') + 1)..]);
                    Assert.Equal(ExpectedImageHash, Convert.ToHexString(SHA256.HashData(imageBytes)));
                    SawAuthorizedImage = true;
                }
                var responseText = Answer + " [message_id:" + alias + "]";
                var item = new { id = "msg_synthetic_response", type = "message", role = "assistant", status = "completed",
                    content = new[] { new { type = "output_text", text = responseText, annotations = Array.Empty<object>() } } };
                var events = new List<object>
                {
                    new { type = "response.created", sequence_number = 0, response = new { id = "resp_synthetic", created_at = 1L, model = LocalAiDefaults.PreferredModelId, status = "in_progress" } },
                    new { type = "response.output_item.added", sequence_number = 1, output_index = 0, item = new { id = item.id, type = "message", role = "assistant", status = "in_progress", content = Array.Empty<object>() } },
                    new { type = "response.content_part.added", sequence_number = 2, item_id = item.id, output_index = 0, content_index = 0, part = new { type = "output_text", text = "", annotations = Array.Empty<object>() } },
                    new { type = "response.output_text.delta", sequence_number = 3, item_id = item.id, output_index = 0, content_index = 0, delta = responseText },
                    new { type = "response.output_text.done", sequence_number = 4, item_id = item.id, output_index = 0, content_index = 0, text = responseText },
                    new { type = "response.output_item.done", sequence_number = 5, output_index = 0, item }
                };
                if (stream is NativeStreamOutcome.ReportedUsage or NativeStreamOutcome.MissingUsage)
                {
                    var response = new Dictionary<string, object>
                    {
                        ["id"] = "resp_synthetic",
                        ["created_at"] = 1L,
                        ["model"] = LocalAiDefaults.PreferredModelId,
                        ["status"] = "completed",
                        ["output"] = new[] { item }
                    };
                    if (stream == NativeStreamOutcome.ReportedUsage)
                        response["usage"] = new { input_tokens = 100, output_tokens = 10, total_tokens = 110 };
                    events.Add(new { type = "response.completed", sequence_number = 6, response });
                }
                return StreamResponse(string.Concat(events.Select(Chunk)));
            }
            Assert.Equal(HarnessProviderGateway.GetApprovedEndpoint("qwen", HarnessProviderRequestKind.ChatCompletions), request.RequestUri);
            Assert.Equal(Credential, request.Headers.Authorization!.Parameter);
            using var document = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            var root = document.RootElement;
            Assert.Equal(QwenAiDefaults.ModelId, root.GetProperty("model").GetString());
            Assert.Equal(256, root.GetProperty("max_completion_tokens").GetInt32());
            Assert.False(root.GetProperty("store").GetBoolean());
            Assert.True(root.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
            var messages = root.GetProperty("messages");
            var raw = messages.GetRawText();
            object delta;
            var finish = "stop";
            if (scenario == Scenario.CompactAndRead && call == 1)
            {
                Assert.Contains(OldDialogue, raw, StringComparison.Ordinal);
                Assert.DoesNotContain(CurrentMaterial, raw, StringComparison.Ordinal);
                SawCompaction = true;
                delta = new { content = Memory };
            }
            else
            {
                Assert.NotEqual(Scenario.BudgetDenied, scenario);
                var alias = Regex.Match(raw, CitationAliasPrefix + "1").Value;
                Assert.NotEmpty(alias);
                if (scenario == Scenario.Image)
                {
                    var image = messages.EnumerateArray().Where(message => message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                        .SelectMany(message => message.GetProperty("content").EnumerateArray()).Single(part =>
                            part.TryGetProperty("type", out var type) && type.GetString() == "image_url");
                    var uri = image.GetProperty("image_url").GetProperty("url").GetString()!;
                    const string prefix = "data:image/png;base64,";
                    Assert.StartsWith(prefix, uri, StringComparison.Ordinal);
                    var bytes = Convert.FromBase64String(uri[prefix.Length..]);
                    Assert.Equal(ExpectedImageHash, Convert.ToHexString(SHA256.HashData(bytes)));
                    SawAuthorizedImage = true;
                    delta = new { content = Answer + " [message_id:" + alias + "]" };
                }
                else if (scenario == Scenario.ChatReply)
                {
                    delta = new { content = Answer + " [message_id:" + alias + "]" };
                }
                else if (call == 2)
                {
                    Assert.Contains(CurrentMaterial, raw, StringComparison.Ordinal);
                    SawDerivedMemoryInCurrentRequest = raw.Contains(Memory, StringComparison.Ordinal);
                    Assert.True(SawDerivedMemoryInCurrentRequest);
                    Assert.DoesNotContain(FileText, raw, StringComparison.Ordinal);
                    Assert.Contains(root.GetProperty("tools").EnumerateArray(), tool =>
                        tool.GetProperty("function").GetProperty("name").GetString() == HarnessLocalAiClient.FileReadTool);
                    delta = new { tool_calls = new[] { new { index = 0, id = "call_native_synthetic_read", type = "function",
                        function = new { name = HarnessLocalAiClient.FileReadTool,
                            arguments = JsonSerializer.Serialize(new { file_id = FileId, unit = 1, offset = 0 }) } } } };
                    finish = "tool_calls";
                }
                else
                {
                    Assert.Equal(3, call);
                    var tool = Assert.Single(messages.EnumerateArray(), message => message.GetProperty("role").GetString() == "tool");
                    Assert.Contains(FileText, tool.GetRawText(), StringComparison.Ordinal);
                    Assert.Contains("source_kind", tool.GetRawText(), StringComparison.Ordinal);
                    SawActualMaterialToolResult = true;
                    delta = new { content = Answer + " [message_id:" + alias + "]" };
                }
            }
            var text = Chunk(new { id = "chatcmpl_native_synthetic_" + call, @object = "chat.completion.chunk", created = 1, model = QwenAiDefaults.ModelId,
                choices = new[] { new { index = 0, delta, finish_reason = (string?)null } } }) +
                Chunk(new { id = "chatcmpl_native_synthetic_" + call, @object = "chat.completion.chunk", created = 1, model = QwenAiDefaults.ModelId,
                    choices = new[] { new { index = 0, delta = new { }, finish_reason = finish } } });
            if (stream == NativeStreamOutcome.ReportedUsage)
                text += Chunk(new { id = "chatcmpl_native_synthetic_" + call, @object = "chat.completion.chunk", created = 1,
                    model = QwenAiDefaults.ModelId, choices = Array.Empty<object>(),
                    usage = new { prompt_tokens = 100, completion_tokens = 10, total_tokens = 110 } });
            if (stream is NativeStreamOutcome.ReportedUsage or NativeStreamOutcome.MissingUsage)
                text += "data: [DONE]\n\n";
            return StreamResponse(text);
        }

        private static string Chunk(object value) => "data: " + JsonSerializer.Serialize(value) + "\n\n";

        private HttpResponseMessage StreamResponse(string text)
        {
            Interlocked.Increment(ref _streamResponses);
            HttpContent content = stream == NativeStreamOutcome.Disconnected
                ? new StreamContent(new InterruptedReadStream(Encoding.UTF8.GetBytes(text),
                    () => Interlocked.Increment(ref _interruptions)))
                : new StringContent(text, Encoding.UTF8);
            content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return new(HttpStatusCode.OK) { Content = content };
        }

        private sealed class InterruptedReadStream(byte[] bytes, Action recordInterruption) : MemoryStream(bytes, writable: false)
        {
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (Position != Length) return base.ReadAsync(buffer, cancellationToken);
                recordInterruption();
                return ValueTask.FromException<int>(new IOException("Synthetic provider disconnected before the terminal event."));
            }
        }
    }
}
