using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.OneBotGateway;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Storage;
using Xunit.Abstractions;

namespace QqAiAssistant.App.Tests.Services;

public sealed class QqPdfDiagnosticFactAttribute : FactAttribute
{
    public QqPdfDiagnosticFactAttribute()
    { if (Environment.GetEnvironmentVariable("QQAI_RUN_QQ_PDF_DIAGNOSTIC") != "1") Skip = "Explicit selected QQ PDF diagnostic only."; }
}

/// <summary>One named user-selected school PDF; source reads and in-memory parsing only. Never prints private data.</summary>
public sealed class QqPdfLiveDiagnosticTests(ITestOutputHelper output)
{
    [QqPdfDiagnosticFact]
    public async Task DistinguishMessageRefreshFileAddressAndDownloadFailuresForTheSelectedPdf()
    {
        var stage = "runtime";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        try
        {
            var runtime = WindowsStorageProbe.RunForManagedApplication(AppContext.BaseDirectory, timeout.Token);
            using var client = new LoopbackOneBotClient(new(new("http://127.0.0.1:3000/"), new("ws://127.0.0.1:3001/"), LocalOneBotCredentials.ReadToken(runtime)));
            var login = await client.GetLoginInfoAsync(timeout.Token);
            var group = (await client.GetGroupsAsync(timeout.Token)).Single(item => item.GroupName == "2026南大转专业&&辅修交流群");
            var conversation = new ConversationRef(login.UserId, ConversationKind.Group, group.GroupId);
            var sent = DateTimeOffset.Parse("2026-10-27T11:58:11Z");
            const string name = "南京大学2026—2027学年第一学期学生体质健康测试通知.pdf";
            SourceMessageEnvelope? found = null; string? cursor = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            stage = "bounded_selected_source";
            for (var index = 0; index < 4; index++)
            {
                var page = await client.GetConversationHistoryPageAsync(new(conversation, group.GroupName), cursor, 100, timeout.Token);
                found = page.Messages.FirstOrDefault(item => item.Message.ServerTimestampUtc == sent && item.Message.Elements.Any(element =>
                    element.Kind == MessageElementKind.File && element.Text == "[文件 " + name + "]"));
                if (found is not null || page.OlderCursor is null || !seen.Add(page.OlderCursor)) break;
                cursor = page.OlderCursor;
            }
            Assert.NotNull(found);
            var element = found.Message.Elements.Single(item => item.Kind == MessageElementKind.File && item.Text == "[文件 " + name + "]");
            var fileId = element.Attributes["file_id"];
            output.WriteLine(JsonSerializer.Serialize(new { SourceLocated = true,
                CanonicalMatchesRetained = found.Message.MessageId == "msg_native_53e439bf4922ed08ca4340e20eaff1283bf27d5c00a15b294b5005e8f0df4251",
                NativeReferencePresent = found.Observation.ExternalId is not null, NativeFileIdLength = fileId.Length,
                NativeFileIdIsGuid = Guid.TryParse(fileId, out _) }));
            Uri? messageUrl = null; Uri? groupUrl = null;
            stage = "exact_message_refresh";
            try
            {
                var fresh = await client.GetMessageFileReferenceAsync(found.Message, found.Observation.ExternalId!, element.Position, timeout.Token);
                output.WriteLine(JsonSerializer.Serialize(new { Phase = "exact_message", Success = true, FileIdMatches = fresh.FileId == fileId, HasWebUrl = fresh.Url is not null }));
                messageUrl = fresh.Url;
            }
            catch (OneBotGatewayException failure) { output.WriteLine(JsonSerializer.Serialize(new { Phase = "exact_message", Success = false, Failure = failure.Failure.ToString() })); }
            stage = "group_file_url";
            try { groupUrl = await client.GetGroupFileUrlAsync(group.GroupId, fileId, timeout.Token);
                output.WriteLine(JsonSerializer.Serialize(new { Phase = "group_file_url", Success = true })); }
            catch (OneBotGatewayException failure) { output.WriteLine(JsonSerializer.Serialize(new { Phase = "group_file_url", Success = false, Failure = failure.Failure.ToString() })); }
            stage = "group_file_catalog";
            try
            {
                var catalog = await client.GetGroupRootFilesAsync(group.GroupId, timeout.Token);
                var matches = catalog.Files.Where(item => item.FileId == fileId).ToArray();
                output.WriteLine(JsonSerializer.Serialize(new { Phase = "group_file_catalog", Success = true, ExactIdMatches = matches.Length,
                    SameNameMatches = catalog.Files.Count(item => item.Name == name), BusIdPresent = matches.Any(item => item.BusId != 0) }));
                if (groupUrl is null && matches.Length == 1)
                {
                    try { groupUrl = await client.GetGroupFileUrlAsync(group.GroupId, fileId, timeout.Token);
                        output.WriteLine(JsonSerializer.Serialize(new { Phase = "group_file_url_after_catalog", Success = true })); }
                    catch (OneBotGatewayException failure) { output.WriteLine(JsonSerializer.Serialize(new { Phase = "group_file_url_after_catalog", Success = false, Failure = failure.Failure.ToString() })); }
                }
            }
            catch (OneBotGatewayException failure) { output.WriteLine(JsonSerializer.Serialize(new { Phase = "group_file_catalog", Success = false, Failure = failure.Failure.ToString() })); }
            var url = messageUrl ?? groupUrl;
            if (url is null)
            {
                stage = "native_file_stream";
                using var snapshot = await client.ReadMessageFileStreamAsync(found.Message, found.Observation.ExternalId!, element.Position, timeout.Token);
                try
                {
                    stage = "native_snapshot_parse";
                    var parsed = await new LocalAttachmentParser().ParseAsync(snapshot, name, timeout.Token);
                    Assert.NotEmpty(parsed.Units);
                    output.WriteLine(JsonSerializer.Serialize(new { Phase = "native_stream_parsed", Success = true,
                        Bytes = snapshot.Length, Units = parsed.Units.Count, TextCharacters = parsed.Units.Sum(item => (long)item.Text.Length),
                        parsed.HasUnreadVisuals, ArchiveOpened = false, ModelCalled = false, QqMessageSent = false,
                        NativePathsOpened = false, UrlsOrCredentialsLogged = false }));
                    return;
                }
                finally { if (snapshot.TryGetBuffer(out var raw)) CryptographicOperations.ZeroMemory(raw.AsSpan()); }
            }
            stage = "download_and_parse";
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None });
            using var response = await http.GetAsync(LiveDesktopSession.ValidateQqDownload(url.AbsoluteUri), HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            output.WriteLine(JsonSerializer.Serialize(new { Phase = "download", Status = (int)response.StatusCode, HasLength = response.Content.Headers.ContentLength is > 0 }));
            if (!response.IsSuccessStatusCode) return;
            using var content = new MemoryStream();
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            await AttachmentWorkspace.CopyBoundedAsync(stream, content, timeout.Token);
            try
            {
                content.Position = 0;
                var parsed = await new LocalAttachmentParser().ParseAsync(content, name, timeout.Token);
                output.WriteLine(JsonSerializer.Serialize(new { Phase = "parsed", Success = true, Bytes = content.Length, Units = parsed.Units.Count,
                    TextCharacters = parsed.Units.Sum(item => (long)item.Text.Length), parsed.HasUnreadVisuals,
                    ArchiveOpened = false, ModelCalled = false, QqMessageSent = false, UrlsOrCredentialsLogged = false }));
            }
            finally { if (content.TryGetBuffer(out var bytes)) CryptographicOperations.ZeroMemory(bytes.AsSpan()); }
        }
        catch (Exception failure)
        { throw new Xunit.Sdk.XunitException("Selected PDF diagnostic failed; stage=" + stage + "; category=" + (failure is OneBotGatewayException source ? source.Failure.ToString() : failure is OperationCanceledException ? "cancelled" : "local_validation")); }
    }
}
