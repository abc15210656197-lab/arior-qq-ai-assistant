using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App;

public partial class App
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _timetableInboxAttempts = new(StringComparer.Ordinal);

    private static async Task ImportStagedAcademicDataAsync(AcademicWorkflowController workflow, string account,
        MainWindowViewModel viewModel, AriorMemoryDocument memoryDocument)
    {
        var timetableReady = await ImportStagedTimetableAsync(workflow, account, viewModel);
        var inbox = new ProtectedConversationGroupingStore();
        var digest = ConversationGroupingPreferences.AccountDigest(account);
        byte[]? payload = null;
        var profileReady = false;
        try
        {
            payload = await Task.Run(() => inbox.ReadAcademicProfileInbox(digest));
            if (payload is null) { profileReady = true; return; }
            using var json = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 10 });
            var root = json.RootElement;
            if (root.GetProperty("Account").GetString() != digest) throw new FormatException();
            var profile = root.GetProperty("Profile").Deserialize<AcademicProfile>() ?? throw new FormatException();
            await workflow.ImportProfileAsync(profile, account);
            await Task.Run(() => inbox.AcknowledgeAcademicProfileInbox(digest, payload));
            profileReady = true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            viewModel.AddApplicationNotice("原个人资料导入尚未完成，下次启动时会重试；可先在记忆管理中编辑个人资料。");
        }
        finally
        {
            if (payload is not null) CryptographicOperations.ZeroMemory(payload);
            if (timetableReady && profileReady && workflow.HasPersonalMemoryContext(account))
                viewModel.ConfigurePersonalMemoryMigration(hasDraft =>
                    workflow.MergeLegacyPersonalMemory(memoryDocument, account, hasDraft));
        }
    }

    private static async Task<bool> ImportStagedTimetableAsync(AcademicWorkflowController workflow, string account,
        MainWindowViewModel viewModel)
    {
        var inbox = new ProtectedConversationGroupingStore();
        var digest = ConversationGroupingPreferences.AccountDigest(account);
        byte[]? payload = null;
        try
        {
            payload = await Task.Run(() => inbox.ReadTimetableInbox(digest));
            if (payload is null) return true;
            var timetable = await Task.Run(() =>
            {
                using var json = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 4 });
                var root = json.RootElement;
                if (root.GetProperty("Account").GetString() != digest) throw new FormatException();
                var firstMonday = DateOnly.ParseExact(root.GetProperty("WeekOne").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                return NjuTimetableImport.Parse(root.GetProperty("Text").GetString()!, firstMonday);
            });
            await workflow.ImportTimetableAsync(timetable.TermId, timetable.TermName, NjuTimetableImport.SourceUrl,
                timetable.Occurrences, DateTimeOffset.UtcNow, account);
            await Task.Run(() => inbox.AcknowledgeTimetableInbox(digest, payload));
            viewModel.AddApplicationNotice($"已同步南大课表 · {timetable.Occurrences.Length:N0} 次上课。");
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            viewModel.AddApplicationNotice("暂存的南大课表导入未完成，可在学业日程里重新导入。");
            return false;
        }
        finally
        {
            if (payload is not null) CryptographicOperations.ZeroMemory(payload);
        }
    }
}
