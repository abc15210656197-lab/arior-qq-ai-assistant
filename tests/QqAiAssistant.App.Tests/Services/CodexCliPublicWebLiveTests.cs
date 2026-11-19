using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;
using Xunit.Abstractions;

namespace QqAiAssistant.App.Tests.Services;

public sealed class CodexCliPublicWebLiveFactAttribute : FactAttribute
{
    public CodexCliPublicWebLiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("QQAI_VERIFY_PUBLIC_WEB") != "1")
            Skip = "Explicit opt-in uses the real signed Codex CLI for one public question.";
    }
}

public sealed class CodexCliPublicWebLiveTests(ITestOutputHelper output)
{
    [CodexCliPublicWebLiveFact]
    public async Task PublicQuestionCompletesWithToolSourcedLinks()
    {
        Assert.Equal("1", Environment.GetEnvironmentVariable("QQAI_VERIFY_PUBLIC_WEB"));
        var question = Environment.GetEnvironmentVariable("QQAI_PUBLIC_WEB_QUESTION");
        Assert.False(string.IsNullOrWhiteSpace(question), "Set QQAI_PUBLIC_WEB_QUESTION to a public, standalone question.");
        var questionSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(question!)));
        var enabled = Environment.GetEnvironmentVariable("QQAI_PUBLIC_WEB_CONTROL") != "1";
        await using var artifact = OpenArtifact(Environment.GetEnvironmentVariable("QQAI_PUBLIC_WEB_OUTPUT"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var request = new AiRequest(CodexCliAiClient.ModelId, question!, []) { EnablePublicWeb = enabled };
        var timer = Stopwatch.StartNew();
        AiCompletion result;
        try
        {
            result = await new CodexCliAiClient().CompleteAsync(request, timeout.Token);
        }
        catch (LocalAiException error)
        {
            await WriteArtifactAsync(artifact, new { enabled, model = request.ModelId, questionSha256, error = error.Code, seconds = timer.Elapsed.TotalSeconds });
            throw;
        }
        await WriteArtifactAsync(artifact, new
        {
            enabled,
            model = request.ModelId,
            questionSha256,
            status = result.Status.ToString(),
            result.FinishReason,
            sourceCount = result.PublicWebSources.Count,
            sources = result.PublicWebSources,
            result.Answer,
            result.Usage,
            seconds = timer.Elapsed.TotalSeconds
        });
        output.WriteLine($"Codex CLI public web enabled={enabled}, status={result.Status}, sources={result.PublicWebSources.Count}.");
        Assert.Equal(AiCompletionStatus.Completed, result.Status);
        Assert.False(string.IsNullOrWhiteSpace(result.Answer));
        if (enabled)
        {
            Assert.NotEmpty(result.PublicWebSources);
            Assert.All(result.PublicWebSources, source => Assert.True(AnswerLinkPolicy.TryGetWebUri(source.Url, out _)));
        }
        else
        {
            Assert.Empty(result.PublicWebSources);
        }
    }

    private static FileStream? OpenArtifact(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var layout = FixedRuntimeLayout.CreateProduction();
        Assert.True(Path.IsPathFullyQualified(path));
        var fullPath = Path.GetFullPath(path);
        Assert.True(fullPath.StartsWith(Path.TrimEndingDirectorySeparator(layout.Temp) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase), "The optional artifact must be under Arior's managed Temp directory.");
        Assert.Equal(".json", Path.GetExtension(fullPath), ignoreCase: true);
        ManagedPathGuard.ValidateExistingPathChain(layout, fullPath);
        return new(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 4096, useAsync: true);
    }

    private static Task WriteArtifactAsync(FileStream? artifact, object result) =>
        artifact is null ? Task.CompletedTask : JsonSerializer.SerializeAsync(artifact, result,
            new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
}
