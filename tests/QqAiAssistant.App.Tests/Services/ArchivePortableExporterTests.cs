using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class ArchivePortableExporterTests
{
    private const string Account = "10001";
    private const string GroupId = "20001";

    [Fact]
    public void ExportsConversationsChatHistoryAndAcademicWorkspaceOfflineWithReadableChinese()
    {
        using var dir = new ExportTestDirectory();
        var t1 = new DateTimeOffset(2026, 9, 1, 1, 15, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 9, 2, 2, 30, 0, TimeSpan.Zero);

        dir.Archive.Ingest([
            CreateEnvelope("m1", "第一行通知\n第二行补充（含中文标点）", t1),
            CreateEnvelope("m2", "第二天作业截止提醒", t2)
        ]);

        var sessionId = Guid.NewGuid().ToString("N");
        var turnId = Guid.NewGuid().ToString("N");
        dir.Archive.SaveChatHistoryTurn(
            Account,
            sessionId,
            "本周作业汇总",
            t1,
            t2,
            turnId,
            "{\"question\":\"这周有什么作业？\",\"answer\":\"已记录第二天作业截止提醒。\"}",
            progressPayload: null,
            academicPayload: "{\"cards\":[{\"title\":\"作业提醒\"}]}");

        dir.Archive.WriteAcademicWorkflowState(
            Account,
            previous: null,
            payload: "{\"items\":[{\"id\":\"a1\",\"title\":\"期中考试安排\"}]}",
            upserts: [],
            removed: []);

        var progressUpdates = new List<ArchiveExportProgress>();
        var result = ArchivePortableExporter.Export(
            dir.Archive,
            dir.ExportParent,
            new Progress<ArchiveExportProgress>(update => progressUpdates.Add(update)),
            CancellationToken.None,
            TimeZoneInfo.Utc);

        Assert.Equal(1, result.ConversationsExported);
        Assert.Equal(2, result.MessagesExported);
        Assert.Equal(1, result.ChatSessionsExported);
        Assert.True(result.IncludedAcademicWorkspace);
        Assert.True(Directory.Exists(result.OutputDirectory));

        var manifestPath = Path.Combine(result.OutputDirectory, "manifest.json");
        var readmePath = Path.Combine(result.OutputDirectory, "README.txt");
        var chatPath = Path.Combine(result.OutputDirectory, "chat-history.json");
        var academicPath = Path.Combine(result.OutputDirectory, "academic-workspace.json");
        Assert.True(File.Exists(manifestPath));
        Assert.True(File.Exists(readmePath));
        Assert.True(File.Exists(chatPath));
        Assert.True(File.Exists(academicPath));

        var mdFiles = Directory.GetFiles(Path.Combine(result.OutputDirectory, "conversations"), "*.md");
        var jsonlFiles = Directory.GetFiles(Path.Combine(result.OutputDirectory, "conversations"), "*.jsonl");
        var mdPath = Assert.Single(mdFiles);
        var jsonlPath = Assert.Single(jsonlFiles);

        var mdText = File.ReadAllText(mdPath, Encoding.UTF8);
        Assert.Contains("# 软件工程通知群", mdText);
        Assert.Contains("## 2026-09-01", mdText);
        Assert.Contains("## 2026-09-02", mdText);
        Assert.Contains("第一行通知", mdText);
        Assert.Contains("  第二行补充（含中文标点）", mdText);
        Assert.Contains("第二天作业截止提醒", mdText);

        var jsonlLines = File.ReadAllLines(jsonlPath, Encoding.UTF8);
        Assert.Equal(2, jsonlLines.Length);
        Assert.Contains("第二天作业截止提醒", jsonlLines[1]);

        var chatJson = File.ReadAllText(chatPath, Encoding.UTF8);
        Assert.Contains("本周作业汇总", chatJson);
        Assert.Contains("这周有什么作业？", chatJson);

        var academicJson = File.ReadAllText(academicPath, Encoding.UTF8);
        Assert.Contains("期中考试安排", academicJson);
        using var _ = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
    }

    [Fact]
    public void ExportHonorsCancellation()
    {
        using var dir = new ExportTestDirectory();
        dir.Archive.Ingest([CreateEnvelope("m-cancel", "测试取消", new DateTimeOffset(2026, 9, 3, 0, 0, 0, TimeSpan.Zero))]);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() =>
            ArchivePortableExporter.Export(dir.Archive, dir.ExportParent, cancellationToken: cts.Token));
    }

    private static SourceMessageEnvelope CreateEnvelope(string id, string text, DateTimeOffset timestampUtc)
    {
        var conversation = new ConversationRef(Account, ConversationKind.Group, GroupId);
        var message = new CanonicalMessage(
            MessageIdentity.CreateStableNative(GroupId, id),
            GroupId,
            "软件工程通知群",
            "10002",
            "助教",
            timestampUtc,
            timestampUtc,
            timestampUtc,
            [new MessageElement(0, MessageElementKind.Text, text)],
            conversation);
        var observation = new MessageObservation(
            "obs-" + id,
            message.MessageId,
            MessageSourceType.NapCatRealtime,
            "batch-" + id,
            id,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id))),
            "synthetic/v1",
            "synthetic/1",
            new SourceTimestampMetadata(timestampUtc.ToString("O", CultureInfo.InvariantCulture), SourceTimestampKind.Iso8601,
                SourceTimeZoneStatus.ExplicitOffset, originalUtcOffsetMinutes: 0, fractionalSecondDigits: 7),
            [],
            timestampUtc);
        return new SourceMessageEnvelope(message, observation);
    }

    private sealed class ExportTestDirectory : IDisposable
    {
        private const string Parent = @"D:\QQ-AI-Assistant\Temp\archive-portable-exporter-tests";
        private readonly string _root = Path.Combine(Parent, Guid.NewGuid().ToString("N"));
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

        internal string ExportParent { get; }
        internal EncryptedMessageArchive Archive { get; }

        internal ExportTestDirectory()
        {
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), _root);
            Directory.CreateDirectory(_root);
            ExportParent = Path.Combine(_root, "exports");
            Archive = EncryptedMessageArchive.OpenForTests(Path.Combine(_root, "messages.db"), _key);
            Archive.BindAccount(Account);
        }

        public void Dispose()
        {
            Archive.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            var resolved = Path.GetFullPath(_root);
            if (!string.Equals(Path.GetDirectoryName(resolved), Parent, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Disposable export test path escaped parent.");
            }

            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), resolved);
            if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
        }
    }
}
