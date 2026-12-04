using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.Harness;

public sealed record HarnessQuestionOptions(Guid ScopeGeneration, string ModelId,
    string? ReasoningEffort = null, long TokenLimit = 0, string? NativeChatId = null,
    IReadOnlyList<HarnessImageAsset>? Assets = null, int MaximumOutputTokens = AiQuestionBudgetSettings.DefaultMaximumOutputTokens)
{
    public HarnessImageMaterialSource? ImageMaterials { get; init; }
    public HarnessFileMaterialSource? FileMaterials { get; init; }
    internal bool FullReadArchive { get; init; }
    internal Func<string, HarnessImageAsset?>? FullReadImageLookup { get; init; }
    // Empty for routing. Otherwise only explicitly captured attachments or mentioned cards are eligible.
    internal IReadOnlySet<string>? ExplicitInputIds { get; init; }
    public bool EnablePublicWeb { get; init; }
}

/// <summary>
/// What one question actually lets the model read: tool lists, engine permissions and every
/// prompt derive from this single value, so a prompt never mentions a tool that is not offered.
/// </summary>
public readonly record struct HarnessMediaOffer(bool Images, bool Files, bool PageImages)
{
    public bool Any => Images || Files;
}

/// <summary>Returns a distinct capability-bound client; no ambient/current question pointer is used.</summary>
public interface IHarnessQuestionLifecycle
{
    Task<IHarnessQuestionSession> BeginQuestionAsync(HarnessQuestionOptions options,
        CancellationToken cancellationToken = default);
}

public interface IHarnessQuestionSession : IStreamingLocalAiClient, ILocalAiRequestInputSizer, IAsyncDisposable
{
    HarnessQuestionBudgetStatus BudgetStatus { get; }
    internal bool UsesQwenReasoningPolicy => false;
    string? DerivedConversationMemory { get; }
    string? PersistenceNotice => null;
    HarnessImageReadStatus ImageReadStatus => HarnessImageReadStatus.Empty;
    /// <summary>Actually delivered visual sources, including user-selected images sent directly.</summary>
    IReadOnlySet<string> ReadVisualSourceIds => ImageReadStatus.DeliveredSourceIds;
    HarnessFileReadStatus FileReadStatus => HarnessFileReadStatus.Empty;
    IReadOnlySet<string> ReadFileSourceIds => new HashSet<string>(StringComparer.Ordinal);
    HarnessMediaOffer MediaOffer => new(ImageReadStatus.CandidateImages > 0, FileReadStatus.CandidateFiles > 0, false);
    HarnessMediaOffer FullReadMaterialOffer(IReadOnlyList<AiEvidence> evidence) => MediaOffer;
    Task<string?> CompactHistoryAsync(IReadOnlyList<AiConversationTurn> olderHistory,
        CancellationToken cancellationToken = default);
}

public interface IHarnessEngineClient : IAsyncDisposable
{
    Task StartAsync(ReadOnlyMemory<byte> restoredCheckpoint = default, CancellationToken token = default);
    Task<string> CreateSessionAsync(string title, CancellationToken token = default);
    Task<HarnessEngineAnswer> PromptAsync(string sessionId, string messageId, string provider, string model,
        IReadOnlyList<object> parts, string instructions, string? variant = null,
        IProgress<HarnessEngineProgress>? progress = null, CancellationToken token = default);
    Task AdmitAsync(string sessionId, string messageId, string provider, string model,
        IReadOnlyList<object> parts, string instructions, string? variant = null, CancellationToken token = default);
    Task<HarnessEngineAnswer> CompactAsync(string sessionId, string originMessageId, string provider,
        string model, IProgress<HarnessEngineProgress>? progress = null, CancellationToken token = default);
    Task AbortAsync(string sessionId, CancellationToken token = default);
    Task<byte[]> CheckpointAsync(CancellationToken token = default);
}

/// <summary>All fields are host-selected; this never contains the real upstream credential.</summary>
public sealed record HarnessRuntimeConfiguration(string Provider, string ModelId, string ReasoningEffort,
    int MaximumOutputTokens, Uri GatewayBaseUri, string DummyBearerToken,
    Uri MaterialServerUri, string MaterialBearerToken, bool EnableImages, string CheckpointId)
{
    public bool EnableImageTools { get; init; }
    public bool EnableFileTools { get; init; }
    public bool EnableFilePageImageTool { get; init; }
    public bool EnablePublicWebTools { get; init; }
    internal bool IsolatedTextTurn { get; init; }
}

public interface IHarnessRuntimeHost
{
    Task<IHarnessEngineClient> StartAsync(HarnessRuntimeConfiguration configuration,
        CancellationToken token = default);
    Task SaveCheckpointAsync(string checkpointId, IHarnessEngineClient engine, CancellationToken token = default);
    Task<string?> ReadDerivedMemoryAsync(string key, CancellationToken token = default);
    Task SaveDerivedMemoryAsync(string key, string memory, CancellationToken token = default);
}
