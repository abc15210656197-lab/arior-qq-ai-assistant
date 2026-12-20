using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services;

public sealed record ArchiveExportProgress(int CompletedConversations, int TotalConversations, long ExportedMessages,
    string CurrentStage);

public sealed record ArchivePortableExportResult(string OutputDirectory, int ConversationsExported,
    long MessagesExported, int ChatSessionsExported, bool IncludedAcademicWorkspace, DateTimeOffset ExportedAtUtc);

/// <summary>
/// Exports all archived conversations, chat history sessions, and academic workspace state into human-readable
/// Markdown and JSON files under a timestamped directory. Strictly read-only and works completely offline.
/// </summary>
public static class ArchivePortableExporter
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions ReadableJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
    private static readonly JsonSerializerOptions CompactJsonLineOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static ArchivePortableExportResult Export(EncryptedMessageArchive archive, string targetParentDirectory,
        IProgress<ArchiveExportProgress>? progress = null, CancellationToken cancellationToken = default,
        TimeZoneInfo? displayTimeZone = null)
    {
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetParentDirectory);
        if (!Path.IsPathFullyQualified(targetParentDirectory))
        {
            throw new ArgumentException("导出目录必须是完整的绝对路径。", nameof(targetParentDirectory));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var zone = displayTimeZone ?? TimeZoneInfo.Local;
        var exportedAtUtc = DateTimeOffset.UtcNow;
        var parentFull = Path.GetFullPath(targetParentDirectory);
        Directory.CreateDirectory(parentFull);

        var outputDirectory = CreateUniqueExportDirectory(parentFull, exportedAtUtc, zone);
        var completed = false;
        try
        {
            var conversationsDirectory = Path.Combine(outputDirectory, "conversations");
            Directory.CreateDirectory(conversationsDirectory);

        progress?.Report(new ArchiveExportProgress(0, 0, 0, "正在读取归档目录…"));
        var catalog = archive.ReadExportCatalog();
        var totalConversations = catalog.Conversations.Count;
        long totalMessages = 0;
        var exportedConversations = new List<ExportedConversationManifestEntry>(totalConversations);

        for (var index = 0; index < totalConversations; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var conversation = catalog.Conversations[index];
            var baseFileName = BuildSafeConversationBaseName(index + 1, conversation.DisplayName, conversation.ScopeKey);
            var markdownRelative = Path.Combine("conversations", baseFileName + ".md");
            var jsonlRelative = Path.Combine("conversations", baseFileName + ".jsonl");
            var markdownPath = Path.Combine(outputDirectory, markdownRelative);
            var jsonlPath = Path.Combine(outputDirectory, jsonlRelative);

            long conversationMessages = 0;
            using (var mdWriter = new StreamWriter(markdownPath, append: false, Utf8NoBom))
            using (var jsonlWriter = new StreamWriter(jsonlPath, append: false, Utf8NoBom))
            {
                var exportedLocal = TimeZoneInfo.ConvertTime(exportedAtUtc, zone);
                mdWriter.WriteLine($"# {conversation.DisplayName}");
                mdWriter.WriteLine();
                mdWriter.WriteLine($"- 会话标识：`{conversation.ScopeKey}`");
                mdWriter.WriteLine($"- 类型：{(conversation.Kind == ConversationKind.Private ? "私聊" : "群聊")}");
                mdWriter.WriteLine($"- 导出时间：{exportedLocal:yyyy-MM-dd HH:mm:ss zzz}");

                string? currentDateHeading = null;
                conversationMessages = archive.ForEachConversationMessage(conversation.ScopeKey, message =>
                {
                    var localTime = TimeZoneInfo.ConvertTime(message.ServerTimestampUtc, zone);
                    var dateHeading = localTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    if (!string.Equals(currentDateHeading, dateHeading, StringComparison.Ordinal))
                    {
                        currentDateHeading = dateHeading;
                        mdWriter.WriteLine();
                        mdWriter.WriteLine($"## {dateHeading}");
                        mdWriter.WriteLine();
                    }

                    WriteMarkdownMessage(mdWriter, localTime, message);
                    WriteJsonlMessage(jsonlWriter, localTime, message);
                }, cancellationToken);
            }

            totalMessages += conversationMessages;
            exportedConversations.Add(new ExportedConversationManifestEntry(
                conversation.ScopeKey,
                conversation.DisplayName,
                conversation.Kind.ToString(),
                conversationMessages,
                markdownRelative.Replace('\\', '/'),
                jsonlRelative.Replace('\\', '/')));

            progress?.Report(new ArchiveExportProgress(
                index + 1,
                totalConversations,
                totalMessages,
                $"已导出 {index + 1}/{totalConversations}：{conversation.DisplayName}"));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var chatSessionsExported = 0;
        if (catalog.AccountId is not null && catalog.ChatSessions.Count > 0)
        {
            progress?.Report(new ArchiveExportProgress(totalConversations, totalConversations, totalMessages,
                "正在导出问答历史…"));
            chatSessionsExported = ExportChatHistory(archive, catalog.AccountId, catalog.ChatSessions,
                Path.Combine(outputDirectory, "chat-history.json"), cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var includedAcademic = false;
        if (!string.IsNullOrWhiteSpace(catalog.AcademicWorkflowStateJson))
        {
            progress?.Report(new ArchiveExportProgress(totalConversations, totalConversations, totalMessages,
                "正在导出学业工作区…"));
            ExportAcademicWorkspace(catalog.AcademicWorkflowStateJson,
                Path.Combine(outputDirectory, "academic-workspace.json"));
            includedAcademic = true;
        }

        cancellationToken.ThrowIfCancellationRequested();
        WriteManifestAndReadme(outputDirectory, exportedAtUtc, zone, catalog.AccountId, exportedConversations,
            totalMessages, chatSessionsExported, includedAcademic);

        completed = true;
        progress?.Report(new ArchiveExportProgress(totalConversations, totalConversations, totalMessages, "导出完成"));
        return new ArchivePortableExportResult(outputDirectory, exportedConversations.Count, totalMessages,
            chatSessionsExported, includedAcademic, exportedAtUtc);
        }
        finally
        {
            if (!completed)
            {
                try
                {
                    if (Directory.Exists(outputDirectory))
                        Directory.Delete(outputDirectory, recursive: true);
                }
                catch { /* Best-effort cleanup of incomplete plaintext export. */ }
            }
        }
    }

    private static string CreateUniqueExportDirectory(string parentDirectory, DateTimeOffset utcNow, TimeZoneInfo zone)
    {
        var stamp = TimeZoneInfo.ConvertTime(utcNow, zone).ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var baseName = $"Arior-Export-{stamp}";
        var candidate = Path.Combine(parentDirectory, baseName);
        if (!Directory.Exists(candidate))
        {
            Directory.CreateDirectory(candidate);
            return candidate;
        }

        for (var suffix = 2; suffix < 1000; suffix++)
        {
            var next = Path.Combine(parentDirectory, $"{baseName}-{suffix}");
            if (!Directory.Exists(next))
            {
                Directory.CreateDirectory(next);
                return next;
            }
        }

        throw new IOException("无法创建唯一的导出子目录，请先清理目标文件夹后重试。");
    }

    private static string BuildSafeConversationBaseName(int ordinal, string displayName, string scopeKey)
    {
        var invalidChars = Path.GetInvalidFileNameChars().ToHashSet();
        var builder = new StringBuilder(48);
        foreach (var ch in displayName.Trim())
        {
            if (invalidChars.Contains(ch) || char.IsControl(ch) || char.GetUnicodeCategory(ch) == UnicodeCategory.Format)
            {
                builder.Append('_');
            }
            else
            {
                builder.Append(ch);
            }

            if (builder.Length >= 36) break;
        }

        var clean = builder.ToString().Trim(' ', '.');
        if (string.IsNullOrEmpty(clean)) clean = "conversation";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scopeKey)))[..8];
        return $"{ordinal:D3}-{clean}-{hash}";
    }

    private static void WriteMarkdownMessage(StreamWriter writer, DateTimeOffset localTime, CanonicalMessage message)
    {
        var text = message.VisibleText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = text.Split('\n');
        writer.WriteLine($"- [{localTime:HH:mm:ss}] **{message.SenderDisplayName}** (`{message.SenderId}`): {lines[0]}");
        for (var index = 1; index < lines.Length; index++)
        {
            writer.WriteLine($"  {lines[index]}");
        }
    }

    private static void WriteJsonlMessage(StreamWriter writer, DateTimeOffset localTime, CanonicalMessage message)
    {
        var entry = new ExportedMessageJsonLine(
            message.MessageId,
            message.GroupId,
            message.GroupDisplayName,
            message.SenderId,
            message.SenderDisplayName,
            message.ServerTimestampUtc,
            localTime.ToString("O", CultureInfo.InvariantCulture),
            message.VisibleText,
            message.Elements.Select(element => new ExportedElementRecord(
                element.Position,
                element.Kind.ToString(),
                SourceTextEncoding.GetVisibleText(element),
                element.Attributes.Count == 0 ? null : element.Attributes)).ToArray());
        writer.WriteLine(JsonSerializer.Serialize(entry, CompactJsonLineOptions));
    }

    private static int ExportChatHistory(EncryptedMessageArchive archive, string accountId,
        IReadOnlyList<ArchiveChatSession> sessions, string destinationPath, CancellationToken cancellationToken)
    {
        var exportedSessions = new List<ExportedChatSessionRecord>(sessions.Count);
        foreach (var session in sessions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var turns = archive.ReadAllChatHistoryTurnsForExport(accountId, session.SessionId, cancellationToken);
            var turnRecords = turns.Select(turn => new ExportedChatTurnRecord(
                turn.Sequence,
                turn.TurnId,
                ParseStructuredOrRaw(turn.Payload),
                turn.AcademicPayload is null ? null : ParseStructuredOrRaw(turn.AcademicPayload)))
                .ToArray();
            exportedSessions.Add(new ExportedChatSessionRecord(
                session.SessionId,
                session.Title,
                session.CreatedAtUtc,
                session.UpdatedAtUtc,
                turnRecords));
        }

        var payload = JsonSerializer.SerializeToUtf8Bytes(new { sessions = exportedSessions }, ReadableJsonOptions);
        File.WriteAllBytes(destinationPath, payload);
        return exportedSessions.Count;
    }

    private static void ExportAcademicWorkspace(string stateJson, string destinationPath)
    {
        try
        {
            using var document = JsonDocument.Parse(stateJson);
            using var stream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
            using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
            {
                Indented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });
            document.WriteTo(writer);
            writer.Flush();
        }
        catch (JsonException)
        {
            File.WriteAllText(destinationPath, stateJson, Utf8NoBom);
        }
    }

    private static void WriteManifestAndReadme(string outputDirectory, DateTimeOffset exportedAtUtc, TimeZoneInfo zone,
        string? accountId, IReadOnlyList<ExportedConversationManifestEntry> conversations, long totalMessages,
        int chatSessionsExported, bool includedAcademic)
    {
        var manifest = new
        {
            format = "qqai-portable-export-v1",
            exportedAtUtc,
            exportedAtLocal = TimeZoneInfo.ConvertTime(exportedAtUtc, zone).ToString("O", CultureInfo.InvariantCulture),
            accountId,
            conversationsExported = conversations.Count,
            messagesExported = totalMessages,
            chatSessionsExported,
            includedAcademicWorkspace = includedAcademic,
            conversations
        };
        File.WriteAllBytes(Path.Combine(outputDirectory, "manifest.json"),
            JsonSerializer.SerializeToUtf8Bytes(manifest, ReadableJsonOptions));

        var localTime = TimeZoneInfo.ConvertTime(exportedAtUtc, zone);
        var readme = $"""
            南大 QQ AI 学业助手（Arior）· 离线明文归档导出说明
            =================================================

            导出时间：{localTime:yyyy-MM-dd HH:mm:ss zzz}
            导出会话：{conversations.Count} 个
            导出消息：{totalMessages:N0} 条
            问答会话：{chatSessionsExported} 段
            学业工作区：{(includedAcademic ? "已导出（academic-workspace.json）" : "无记录")}

            文件说明：
            - conversations/*.md    按会话拆分的 Markdown 可读聊天记录（含日期小标题与发送时间）
            - conversations/*.jsonl 无损结构化消息流（每行一条 JSON，方便脚本处理或迁移）
            - chat-history.json     AI 问答历史与学业提议卡片（如有）
            - academic-workspace.json 学业通知与日程工作区状态（如有）
            - manifest.json         导出清单与各会话文件索引

            重要提示：
            此目录内全部文件均为未加密的明文备份，包含群聊记录与本地笔记；请勿直接上传至公开网盘或分享给无关人员。
            """;
        File.WriteAllText(Path.Combine(outputDirectory, "README.txt"), readme, Utf8NoBom);
    }

    private static JsonElement ParseStructuredOrRaw(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(json);
        }
    }

    private sealed record ExportedConversationManifestEntry(string ScopeKey, string DisplayName, string Kind,
        long MessageCount, string MarkdownFile, string JsonlFile);

    private sealed record ExportedMessageJsonLine(string MessageId, string ScopeKey, string ConversationName,
        string SenderId, string SenderDisplayName, DateTimeOffset ServerTimestampUtc, string LocalTime,
        string VisibleText, IReadOnlyList<ExportedElementRecord> Elements);

    private sealed record ExportedElementRecord(int Position, string Kind, string Text,
        IReadOnlyDictionary<string, string>? Attributes);

    private sealed record ExportedChatSessionRecord(string SessionId, string Title, DateTimeOffset CreatedAtUtc,
        DateTimeOffset UpdatedAtUtc, IReadOnlyList<ExportedChatTurnRecord> Turns);

    private sealed record ExportedChatTurnRecord(long Sequence, string TurnId, JsonElement Payload,
        JsonElement? AcademicPayload);
}
