using System.Text.Encodings.Web;
using System.Text.Json;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;
using QqAiAssistant.Sources.Import.Fixtures;
using QqAiAssistant.SourceProbe;

if (args.Length == 4 && args[0] == "--analyze-login-trace" && args[2] == "--root-pid" &&
    int.TryParse(args[3], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var rootPid) && rootPid > 0)
{
    var diagnostic = LoginTraceAnalyzer.Analyze(args[1], rootPid);
    Console.WriteLine(JsonSerializer.Serialize(diagnostic,
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    return diagnostic.Completed ? 0 : 1;
}

if (args.Length == 1 && args[0] == "--login-phase")
{
    var diagnostic = await LoginPhaseDiagnostic.RunAsync();
    Console.WriteLine(JsonSerializer.Serialize(diagnostic));
    return diagnostic.Status == LoginPhaseDiagnosticStatus.StatusReceived ? 0 : 1;
}

if (args.Length == 1 && args[0] == "--live-status")
{
    var diagnostic = await LiveStatusDiagnostic.RunAsync();
    Console.WriteLine(JsonSerializer.Serialize(diagnostic));
    return diagnostic.Online ? 0 : 1;
}
if (args.Length == 1 && args[0] == "--diagnose-history-conflict")
{
    var diagnostic = await HistoryConflictDiagnostic.RunAsync();
    Console.WriteLine(JsonSerializer.Serialize(diagnostic, new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    }));
    return diagnostic.Status == HistoryConflictDiagnosticStatus.Completed ? 0 : 1;
}
if (args.Length == 1 && args[0] == "--diagnose-history-direction")
{
    var diagnostic = await HistoryDirectionDiagnostic.RunAsync();
    Console.WriteLine(JsonSerializer.Serialize(diagnostic, new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    }));
    return diagnostic.Status == HistoryDirectionDiagnosticStatus.Completed ? 0 : 1;
}
if (args.Any(argument => argument.StartsWith("--", StringComparison.Ordinal)))
{
    Console.Error.WriteLine("Use --live-status, --login-phase, --diagnose-history-conflict, --diagnose-history-direction, --analyze-login-trace <managed D ETL> --root-pid <positive PID>, or a fixture search query.");
    return 2;
}

var query = args.Length == 0 ? "校园卡" : string.Join(' ', args).Trim();
if (string.IsNullOrWhiteSpace(query) || query.Length > 200)
{
    Console.Error.WriteLine("Query must contain between 1 and 200 characters.");
    return 2;
}

var fixturePath = Path.Combine(
    AppContext.BaseDirectory,
    "Fixtures",
    "academic-group.ndjson");
var source = new FixtureMessageSource(
    fixturePath,
    batchId: "probe-batch",
    observedAt: DateTimeOffset.Parse("2026-08-20T14:00:00Z"));
var catalog = new InMemoryMessageCatalog();
var ingestion = await catalog.IngestAsync(ValidatedMessageSource.Create(source));
var scopeManager = new ActiveQueryScopeManager();
var scope = new QueryScope(
    ["group-cs-2026"],
    DateTimeOffset.Parse("2026-08-17T00:00:00Z"),
    DateTimeOffset.Parse("2026-08-21T00:00:00Z"));
var proposal = scopeManager.Propose(scope);
var active = scopeManager.Apply(
    proposal,
    scopeManager.Confirm(proposal));
var hits = new ScopedMessageQueryService(scopeManager, catalog)
    .Search(active.Generation, query);

var result = new
{
    dataMode = "sanitized-fixture-only",
    query,
    ingestion,
    activeScope = new
    {
        generation = active.Generation,
        groups = active.Scope.GroupIds,
        startUtcInclusive = active.Scope.StartUtcInclusive,
        endUtcExclusive = active.Scope.EndUtcExclusive
    },
    hits
};
Console.WriteLine(JsonSerializer.Serialize(
    result,
    new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    }));
return 0;
