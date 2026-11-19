using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Storage;
using Xunit.Abstractions;

namespace QqAiAssistant.App.Tests.Services;

public sealed class QwenFlashLiveSmokeFactAttribute : FactAttribute
{
    public QwenFlashLiveSmokeFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("QQAI_RUN_QWEN_FLASH_LIVE_SMOKE") != "1")
            Skip = "Explicit real paid Flash smoke. Enable QQAI_RUN_QWEN_FLASH_LIVE_SMOKE=1 only for the authorized synthetic request.";
    }
}

/// <summary>
/// Explicit real upstream test, separate from the mock-only native integration suite.
/// Reads the existing fixed DPAPI credential; every engine profile and checkpoint belongs
/// to fresh, host-owned GUID profiles with the production tree's inherited ACLs, matching NativeFixture.
/// No archive, QQ session, personal document or stored history is opened.
/// Test artifacts are deliberately retained; this test does not recursively delete anything.
/// </summary>
[Collection(HarnessNativeCollection.Name)]
public sealed class QwenFlashLiveHarnessSmokeTests(ITestOutputHelper output)
{
    private const string EvidenceId = "synthetic_flash_smoke_source";
    private const string SyntheticMaterial = "This is synthetic test material only. The exact test code is OK.";

    [QwenFlashLiveSmokeFact]
    public Task RealPinnedEngineAndProductionGatewayAnswerOnlySyntheticFlashMaterial() => RunSmokeAsync(false);

    [QwenFlashLiveSmokeFact]
    public Task RealImageToolSendsSyntheticPixelsToFlashWithoutAnAnswerInThePrompt() => RunSmokeAsync(true);

    [QwenFlashLiveSmokeFact]
    public Task RealFileToolReturnsSyntheticFileContentToFlashWithoutAnAnswerInThePrompt() => RunSmokeAsync(false, true);

    [QwenFlashLiveSmokeFact]
    public Task RealPdfPageToolRendersAnImageOnlyDocumentAndSendsItsPixelsToFlash() => RunSmokeAsync(false, true, true);

    private async Task RunSmokeAsync(bool vision, bool file = false, bool pdf = false)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var stage = "verified_host_runtime";
        var active = true;
        BoundedRealUpstream? probeTransport = null;
        try
        {
            // The production engine intentionally rejects profiles outside its fixed runtime,
            // and rejects independently protected child ACLs inside that tree. Use the same
            // verified capability as NativeFixture; create only fresh host-owned profiles.
            var runtime = WindowsStorageProbe.RunForManagedApplication(AppContext.BaseDirectory, timeout.Token);
            Assert.Equal(FixedRuntimeLayout.ProductionRoot, runtime.Root, ignoreCase: true);
            stage = "credential_readonly";
            // The credential store performs its own fixed path, reparse and ACL checks on every read.
            // This read-only adapter is never passed to a writer, host, archive or credential-save method.
            var credentialLayout = FixedRuntimeLayout.CreateProduction();
            var credentials = new QwenProtectedCredentialStore(runtime);
            Assert.True(credentials.IsConfigured);
            var keyPath = Path.Combine(credentialLayout.State, "qwen-api-key.dpapi");
            var beforeKey = KeyMetadata(keyPath);
            using var catalog = new QwenAiClient(credentials.ReadApiKey, requestTimeout: TimeSpan.FromSeconds(60));
            var scope = Guid.NewGuid();
            bool ScopeIsActive(Guid generation) => active && generation == scope;
            var dummy = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var materialToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            using var upstream = probeTransport = new BoundedRealUpstream();
            await using var gateway = new HarnessProviderGateway(ScopeIsActive, credentials.ReadApiKey,
                () => null, dummy, upstream, requestTimeout: TimeSpan.FromSeconds(75));
            await using var materials = new HarnessMaterialMcpServer(ScopeIsActive, materialToken);

            stage = "pinned_native_engine";
            var enginePath = Path.GetFullPath(HarnessEngineArtifact.ExecutablePath);
            ManagedPathGuard.ValidateExistingPathChain(credentialLayout, enginePath);
            Assert.True(File.Exists(enginePath));
            Assert.Equal("1.19.4-qqai.3", HarnessEngineArtifact.Version);
            await using (var binary = File.OpenRead(enginePath))
                Assert.True(Convert.ToHexString(await SHA256.HashDataAsync(binary, timeout.Token)) == HarnessEngineArtifact.Sha256);
            var profiles = 0;
            var host = new HarnessRuntimeHost(runtime, enginePath, HarnessEngineArtifact.Sha256, options =>
            {
                Assert.True(Path.GetFullPath(options.ExecutablePath) == enginePath);
                Assert.StartsWith(Path.Combine(runtime.Root, "Temp", "Harness") + Path.DirectorySeparatorChar,
                    Path.GetFullPath(options.ProfileDirectory), StringComparison.OrdinalIgnoreCase);
                Assert.Equal(Path.Combine(runtime.Root, "Temp", "Harness"),
                    Path.GetDirectoryName(Path.GetFullPath(options.ProfileDirectory)), ignoreCase: true);
                Assert.True(Guid.TryParseExact(Path.GetFileName(options.ProfileDirectory), "N", out _));
                Interlocked.Increment(ref profiles);
                return new StageReportingEngine(new HarnessEngineClient(options), value => stage = value);
            });
            var client = new HarnessLocalAiClient("qwen", catalog, gateway, materials, host,
                dummy, materialToken, ScopeIsActive, () => credentials.IsConfigured);
            stage = "catalog";
            var models = await client.GetModelsAsync(timeout.Token);
            Assert.Contains(models, model => model.Id == QwenAiDefaults.FlashModelId);
            HarnessImageMaterialSource? imageMaterials = null;
            HarnessFileMaterialSource? fileMaterials = null;
            const string imageEvidence = "synthetic_flash_image_source";
            const string fileEvidence = "synthetic_flash_file_source";
            if (vision)
            {
                var fixture = Path.Combine(FixedRuntimeLayout.ProductionRoot, "Temp", "qq-image-check-20261028.png");
                ManagedPathGuard.ValidateExistingPathChain(credentialLayout, fixture);
                Assert.True(new FileInfo(fixture).Length is > 0 and < 2 * 1024 * 1024);
                var descriptor = new HarnessImageMaterialDescriptor(new string('A', 64), imageEvidence,
                    "Synthetic non-personal visual fixture", DateTimeOffset.UtcNow, 0);
                imageMaterials = new(scope, [descriptor], true, async (_, token) =>
                {
                    var bytes = await File.ReadAllBytesAsync(fixture, token);
                    try
                    {
                        var assetId = Convert.ToHexString(SHA256.HashData(bytes));
                        return new HarnessImageAsset(assetId, "attachment_" + assetId + "_1", "image/png", bytes, 65536);
                    }
                    finally { CryptographicOperations.ZeroMemory(bytes); }
                });
            }
            if (file)
            {
                var descriptor = new HarnessFileMaterialDescriptor(new string('B', 64), fileEvidence,
                    pdf ? "synthetic-visual.pdf" : "synthetic-code.txt", "Synthetic non-personal file fixture", DateTimeOffset.UtcNow, 0);
                fileMaterials = new(scope, [descriptor], true, (item, unit, offset, maximum, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    if (unit != 1) throw new HarnessMaterialReadException("invalid_file_page");
                    var text = pdf ? "" : "Synthetic file test code: 593826.";
                    var info = new AttachmentDocumentInfo(item.Id, item.DisplayName, pdf ? "pdf" : "txt", 1,
                        text.Length, pdf, pdf ? "No extracted text. Read the PDF page image to inspect its visual content." : "", item.SourceMessageId, pdf);
                    return Task.FromResult(HarnessFileMaterialPageBuilder.Build(item, info,
                        new(1, "Synthetic paragraph 1", text, HasUnreadVisuals: pdf, IsStatusOnly: pdf), offset, maximum));
                }, pdf ? async (item, page, token) =>
                {
                    var fixture = Path.Combine(FixedRuntimeLayout.ProductionRoot, "Temp", "qq-pdf-visual-check-20261029.pdf");
                    ManagedPathGuard.ValidateExistingPathChain(credentialLayout, fixture);
                    var original = await File.ReadAllBytesAsync(fixture, token);
                    try
                    {
                        var info = new AttachmentDocumentInfo(item.Id, item.DisplayName, "pdf", 1, 0, true, "Synthetic image-only PDF", item.SourceMessageId, true);
                        var rendered = await AttachmentPdfPageReader.PrepareAsync(info, original, page, token, item.SourceMessageId);
                        Assert.Equal(1, rendered.PageCount);
                        return rendered.Image;
                    }
                    finally { CryptographicOperations.ZeroMemory(original); }
                } : null);
            }
            stage = "begin_question";
            // The explicit cumulative ceiling belongs only to this smoke; no user preference is changed.
            await using var question = await client.BeginQuestionAsync(new(scope, QwenAiDefaults.FlashModelId,
                "none", TokenLimit: 500_000, NativeChatId: null, MaximumOutputTokens: 128)
                { ImageMaterials = imageMaterials, FileMaterials = fileMaterials }, timeout.Token);
            stage = "native_completion";
            var completion = await question.CompleteAsync(new(QwenAiDefaults.FlashModelId,
                vision ? "Use the QQ image reading tool to look at the supplied synthetic image. Reply with the six-digit number visible in the pixels and its source citation only. The number is not supplied as text."
                    : pdf ? "Use the QQ PDF page image tool to look at page 1 of the supplied synthetic image-only PDF. Reply with the six-digit number visible in the page pixels and its source citation only. The PDF has no text layer and the number is not supplied in the question or filename."
                    : file ? "Call materials_qqai_file_list first. Copy the full file_id value from its directory output into materials_qqai_file_read and read unit 1. Reply with the six-digit code from the returned file content and its source citation only. The code is not supplied in the question or filename."
                    : "Read the supplied synthetic material. Reply with its exact test code and its source citation only.",
                vision ? [new(imageEvidence, "[图片] Synthetic visual fixture; use the image tool to inspect the pixels.", "Synthetic non-personal image")]
                    : file ? [new(fileEvidence, "[文件 synthetic-code.txt] Use the file tool to read its content.", "Synthetic non-personal file")]
                    : [new(EvidenceId, SyntheticMaterial, "Synthetic live smoke material; no personal data")])
                { ReasoningEffort = "none", MaximumOutputTokens = 128 }, timeout.Token);

            output.WriteLine(JsonSerializer.Serialize(new
            {
                Completed = completion.Status == AiCompletionStatus.Completed,
                ExpectedCodeMatched = completion.Answer.Contains(vision || pdf ? "749574" : file ? "593826" : "OK", StringComparison.Ordinal),
                ExpectedSourceMatched = completion.Answer.Contains("[message_id:" + (vision ? imageEvidence : file ? fileEvidence : EvidenceId) + "]", StringComparison.Ordinal),
                PreparedFiles = question.FileReadStatus.PreparedFiles, ReturnedFilePages = question.FileReadStatus.ReturnedPages,
                FailedFiles = question.FileReadStatus.FailedFiles, UpstreamRequests = upstream.Requests,
                ModelUsagePresent = completion.Usage is { TotalTokens: > 0 },
                PendingTokens = question.BudgetStatus.PendingReservationTokens,
                UncertainTokens = question.BudgetStatus.UncertainReservedTokens,
                ProfileCount = profiles, RouteMatched = upstream.AllRequestsMatched
            }));
            stage = "verify_completion";
            Assert.True(completion.Status == AiCompletionStatus.Completed);
            stage = "verify_code";
            Assert.True(completion.Answer.Contains(vision || pdf ? "749574" : file ? "593826" : "OK", StringComparison.Ordinal));
            stage = "verify_citation";
            Assert.True(completion.Answer.Contains("[message_id:" + (vision ? imageEvidence : file ? fileEvidence : EvidenceId) + "]", StringComparison.Ordinal));
            stage = "verify_delivered_material";
            if (vision || pdf)
            {
                if (vision) Assert.Equal(1, question.ImageReadStatus.DeliveredImages);
                if (pdf) Assert.Equal(1, question.ImageReadStatus.DeliveredFilePages);
                Assert.True(upstream.SawImageInput);
            }
            if (file && !pdf)
            {
                Assert.Equal(1, question.FileReadStatus.PreparedFiles);
                Assert.True(question.FileReadStatus.ReturnedPages > 0);
            }
            stage = "verify_usage";
            Assert.True(completion.Usage is { TotalTokens: > 0 });
            var usage = question.BudgetStatus;
            Assert.True(usage.StartedRequests is >= 1 and <= BoundedRealUpstream.MaximumRequests);
            Assert.True(usage.UsageReportedRequests == usage.StartedRequests);
            Assert.True(usage.ActualTotalTokens is > 0 and <= 500_000);
            Assert.True(usage.PendingReservationTokens == 0 && usage.UncertainReservedTokens == 0);
            stage = "verify_route_and_storage";
            Assert.True(upstream.Requests == usage.StartedRequests && upstream.AllRequestsMatched);
            Assert.True(profiles == 1);
            Assert.True(beforeKey == KeyMetadata(keyPath));
            output.WriteLine(JsonSerializer.Serialize(new
            {
                Success = true, Model = QwenAiDefaults.FlashModelId, NativeEnginePinned = true,
                NativeProfiles = profiles, UpstreamRequests = upstream.Requests,
                UsageReportedRequests = usage.UsageReportedRequests, ActualTotalTokens = usage.ActualTotalTokens,
                FixedResponseMatched = true, SourceCitationMatched = true,
                VisionToolTest = vision, ActualImageInputObserved = upstream.SawImageInput,
                DeliveredImages = question.ImageReadStatus.DeliveredImages,
                DeliveredPdfPages = question.ImageReadStatus.DeliveredFilePages,
                FileToolTest = file, PdfPageToolTest = pdf, ReturnedFilePages = question.FileReadStatus.ReturnedPages,
                ContainsQqData = false, PersonalFilesRead = false, CredentialModified = false,
                RawProviderBodyLogged = false, ArtifactsRetainedInOwnedDDriveProfiles = true,
                IndependentProtectedRootCreated = false, ProductionAclChanged = false
            }));
        }
        catch (Exception error)
        {
            if (probeTransport is not null) output.WriteLine(JsonSerializer.Serialize(new
            {
                SafeTransportDiagnostics = true, Requests = probeTransport.Requests,
                probeTransport.RequestCeilingReached, probeTransport.SawSyntheticFileText,
                probeTransport.AllRequestsMatched, probeTransport.Phase, probeTransport.TransportFault,
                ToolShapes = probeTransport.ToolShapes.ToArray(),
                Statuses = probeTransport.Statuses.ToArray()
            }));
            // No raw native/provider exception, prompt, answer, header or secret reaches TRX/output.
            var category = error switch
            {
                OperationCanceledException => "timeout_or_cancelled",
                QwenCredentialException => "credential_unavailable",
                HarnessQuestionBudgetException failure => failure.Code switch
                {
                    "harness_budget_exceeded" => "probe_budget_exceeded",
                    "harness_request_too_large" => "request_too_large",
                    "harness_usage_unknown" => "usage_unconfirmed",
                    _ => "budget_gateway_failure"
                },
                LocalAiException failure => failure.Code switch
                {
                    "harness_upstream_rejected" => "provider_rejected",
                    "harness_budget_exceeded" => "probe_budget_exceeded",
                    "harness_usage_unconfirmed" => "usage_unconfirmed",
                    "engine_timeout" => "engine_timeout",
                    "engine_start" => "engine_start_failure",
                    "engine_integrity" => "engine_integrity_failure",
                    "engine_response" => "engine_response_invalid",
                    "engine_events" => "engine_event_channel_failure",
                    _ => "application_failure"
                },
                Xunit.Sdk.XunitException => "verification_failed",
                ArgumentException => "invalid_local_argument",
                System.ComponentModel.Win32Exception => "native_process_start_failure",
                StoragePreflightException => "runtime_preflight_failure",
                CryptographicException => "protected_storage_failure",
                JsonException => "invalid_local_json",
                InvalidDataException => "invalid_local_data",
                InvalidOperationException => "invalid_local_state",
                IOException => "local_io_failure",
                HttpRequestException => "transport_failure",
                _ => "local_or_transport_failure"
            };
            var closedCode = error is LocalAiException local && local.Code is
                "engine_upstream" or "engine_exited" or "engine_model" or "engine_request" or "engine_response" or
                "harness_upstream_failed" or "harness_usage_unconfirmed" or
                "citation_unknown" or "citation_format_invalid" or "harness_request_invalid" ? local.Code : "none";
            throw new Xunit.Sdk.XunitException("Authorized synthetic Flash smoke failed; stage=" + stage + "; category=" + category + "; code=" + closedCode);
        }
        finally { active = false; }
    }

    /// <summary>Closed stage names only; never reads native/provider error bodies, prompts or secrets.</summary>
    private sealed class StageReportingEngine(HarnessEngineClient engine, Action<string> stage) : IHarnessEngineClient
    {
        public Task StartAsync(ReadOnlyMemory<byte> restoredCheckpoint = default, CancellationToken token = default)
        { stage("native_engine_start"); return engine.StartAsync(restoredCheckpoint, token); }
        public Task<string> CreateSessionAsync(string title, CancellationToken token = default)
        { stage("native_session_create"); return engine.CreateSessionAsync(title, token); }
        public Task<HarnessEngineAnswer> PromptAsync(string sessionId, string messageId, string provider, string model,
            IReadOnlyList<object> parts, string instructions, string? variant = null,
            IProgress<HarnessEngineProgress>? progress = null, CancellationToken token = default)
        { stage("native_prompt"); return engine.PromptAsync(sessionId, messageId, provider, model, parts, instructions, variant, progress, token); }
        public Task AdmitAsync(string sessionId, string messageId, string provider, string model,
            IReadOnlyList<object> parts, string instructions, string? variant = null, CancellationToken token = default)
        { stage("native_admit"); return engine.AdmitAsync(sessionId, messageId, provider, model, parts, instructions, variant, token); }
        public Task<HarnessEngineAnswer> CompactAsync(string sessionId, string originMessageId, string provider,
            string model, IProgress<HarnessEngineProgress>? progress = null, CancellationToken token = default)
        { stage("native_compact"); return engine.CompactAsync(sessionId, originMessageId, provider, model, progress, token); }
        public Task AbortAsync(string sessionId, CancellationToken token = default) => engine.AbortAsync(sessionId, token);
        public Task<byte[]> CheckpointAsync(CancellationToken token = default)
        { stage("native_checkpoint"); return engine.CheckpointAsync(token); }
        public ValueTask DisposeAsync() => engine.DisposeAsync();
    }

    private static (long Bytes, DateTime WrittenUtc, DateTime CreatedUtc) KeyMetadata(string path)
    { var file = new FileInfo(path); return (file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc); }

    /// <summary>Real network transport with a closed endpoint and six forwards at most; never records bodies or headers.</summary>
    private sealed class BoundedRealUpstream : DelegatingHandler
    {
        internal const int MaximumRequests = 6;
        private int _requests;
        internal int Requests => Volatile.Read(ref _requests);
        internal bool AllRequestsMatched { get; private set; } = true;
        internal bool SawImageInput { get; private set; }
        internal bool RequestCeilingReached { get; private set; }
        internal bool SawSyntheticFileText { get; private set; }
        internal HashSet<string> ToolShapes { get; } = new(StringComparer.Ordinal);
        internal List<int> Statuses { get; } = [];
        internal string Phase { get; private set; } = "not_started";
        internal string TransportFault { get; private set; } = "none";
        internal BoundedRealUpstream() : base(new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(10), MaxConnectionsPerServer = 1
        }) { }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Phase = "request_entered";
            if (Interlocked.Increment(ref _requests) > MaximumRequests)
            { RequestCeilingReached = true; throw new HttpRequestException("Synthetic smoke upstream request ceiling reached."); }
            var matched = request.Method == HttpMethod.Post && request.RequestUri ==
                HarnessProviderGateway.GetApprovedEndpoint("qwen", HarnessProviderRequestKind.ChatCompletions);
            using (var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token)))
            {
                Phase = "body_parsed";
                var root = body.RootElement;
                SawSyntheticFileText |= root.GetRawText().Contains("593826", StringComparison.Ordinal);
                foreach (var message in root.GetProperty("messages").EnumerateArray())
                    if (message.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                        foreach (var call in calls.EnumerateArray())
                            if (call.TryGetProperty("function", out var function) && function.TryGetProperty("name", out var functionName))
                            {
                                var safeName = functionName.GetString() switch
                                { "materials_qqai_file_list" => "file_list", "materials_qqai_file_read" => "file_read", _ => "other_tool" };
                                try
                                {
                                    using var args = JsonDocument.Parse(function.GetProperty("arguments").GetString()!);
                                    var argRoot = args.RootElement;
                                    var exact = argRoot.TryGetProperty("file_id", out var fileId) && fileId.GetString() == new string('B', 64);
                                    var length = fileId.ValueKind == JsonValueKind.String ? fileId.GetString()!.Length : 0;
                                    ToolShapes.Add(safeName + ":id_exact=" + exact + ":id_length=" + length +
                                        ":unit_present=" + argRoot.TryGetProperty("unit", out _) +
                                        ":offset_present=" + argRoot.TryGetProperty("offset", out _));
                                }
                                catch { ToolShapes.Add(safeName + ":arguments_not_in_expected_shape"); }
                            }
                matched &= root.GetProperty("model").GetString() == QwenAiDefaults.FlashModelId &&
                    root.GetProperty("enable_thinking").ValueKind == JsonValueKind.False &&
                    root.GetProperty("max_completion_tokens").GetInt32() == 128 &&
                    !root.TryGetProperty("reasoning_effort", out _);
                SawImageInput |= root.GetProperty("messages").EnumerateArray().Any(message =>
                    message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array &&
                    content.EnumerateArray().Any(part => part.TryGetProperty("type", out var type) && type.GetString() == "image_url"));
            }
            Phase = "route_checked";
            if (!matched) { AllRequestsMatched = false; throw new HttpRequestException("Synthetic smoke route validation failed."); }
            Phase = "upstream_send";
            HttpResponseMessage response;
            try { response = await base.SendAsync(request, token); }
            catch (HttpRequestException failure) { TransportFault = failure.HttpRequestError.ToString(); throw; }
            catch (OperationCanceledException) { TransportFault = "cancelled"; throw; }
            Statuses.Add((int)response.StatusCode);
            Phase = "upstream_response";
            return response;
        }
    }
}
