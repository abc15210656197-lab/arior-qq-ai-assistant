using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App;

public partial class App
{
    private const string AcademicReplayArgument = "--academic-replay";
    private const string AcademicReplayTitle = "Arior · 学业日程回放";
    private const string AcademicReplayDirectory = @"D:\QQ-AI-Assistant\Temp\AcademicReplay";

    private async Task OpenAcademicReplayAsync(string[] args)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        if (args is not [_, var path] || !Path.IsPathFullyQualified(path) ||
            !string.Equals(Path.GetExtension(path), ".arior-replay", StringComparison.OrdinalIgnoreCase))
        {
            FailAcademicReplay("请选择有效的 Arior 回放文件。");
            return;
        }

        Mutex? lease = null;
        var ownsLease = false;
        AcademicReplayDrawerSource? source = null;
        AcademicDrawer? drawer = null;
        void Release()
        {
            drawer?.Detach();
            drawer = null;
            try { source?.Dispose(); }
            finally
            {
                source = null;
                if (ownsLease) lease!.ReleaseMutex();
                lease?.Dispose();
                ownsLease = false;
                lease = null;
            }
        }

        try
        {
            var (replayId, snapshot) = await Task.Run(() => ReadAcademicReplay(path));
            lease = new Mutex(false, @"Local\Arior.AcademicReplay." + replayId);
            try { ownsLease = lease.WaitOne(0); }
            catch (AbandonedMutexException) { ownsLease = true; }
            if (!ownsLease)
            {
                Release();
                FailAcademicReplay("这份回放已打开，请使用已有的验收窗口。");
                return;
            }

            var directory = Path.Combine(AcademicReplayDirectory, replayId);
            source = await Task.Run(() => AcademicReplayDrawerSource.Open(directory, snapshot.Items,
                snapshot.Questions, snapshot.UnrelatedReasons, timetables: snapshot.Timetables));
            drawer = new AcademicDrawer(source, chatWindowOnly: true);
            var window = CreateAcademicReplayWindow(drawer);
            drawer.CloseRequested += window.Close;
            window.Closed += (_, _) => Release();
            MainWindow = window;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            window.Show();
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            Release();
            var message = error is JsonException or InvalidDataException or CryptographicException
                ? "无法验证回放文件。请使用当前 Windows 帐户生成的 Arior 回放。"
                : "回放验收窗口未能打开，请检查回放文件和本地存储是否可访问。";
            FailAcademicReplay(message);
        }
    }

    private static (string Id, AcademicReplaySnapshot Snapshot) ReadAcademicReplay(string path)
    {
        var encrypted = File.ReadAllBytes(path);
        var json = ProtectedData.Unprotect(encrypted, "Arior.AcademicReplay.v1"u8.ToArray(),
            DataProtectionScope.CurrentUser);
        try
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            options.Converters.Add(new JsonStringEnumConverter());
            var snapshot = JsonSerializer.Deserialize<AcademicReplaySnapshot>(json, options);
            if (snapshot is not { Items: { } items, Questions: { } questions } ||
                items.Any(item => item is null || string.IsNullOrWhiteSpace(item.Id) || item.Sources is null ||
                    item.Value is null || item.Sources.Any(source => source is null)) ||
                questions.Any(question => question is null || string.IsNullOrWhiteSpace(question.Id) || question.Source is null) ||
                items.DistinctBy(item => item.Id, StringComparer.Ordinal).Count() != items.Length ||
                questions.DistinctBy(question => question.Id, StringComparer.Ordinal).Count() != questions.Length)
                throw new InvalidDataException("The replay items or questions are incomplete.");

            var digest = SHA256.HashData(json);
            return (Convert.ToHexStringLower(digest.AsSpan(0, 16)), snapshot);
        }
        finally { CryptographicOperations.ZeroMemory(json); }
    }

    private Window CreateAcademicReplayWindow(AcademicDrawer drawer)
    {
        // The clock and workflow remain live. Weather is unrelated to an offline replay.
        drawer.SidebarWeatherCard.Visibility = Visibility.Collapsed;
        var sidebar = new Border
        {
            Background = (Brush)FindResource("AccentBrush"),
            Padding = new Thickness(16, 15, 8, 12),
            Child = drawer.SidebarContent
        };
        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(228) });
        layout.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(drawer, 1);
        layout.Children.Add(sidebar);
        layout.Children.Add(drawer);

        var workArea = SystemParameters.WorkArea;
        var window = new Window
        {
            Title = AcademicReplayTitle,
            Width = Math.Min(1420, workArea.Width),
            Height = Math.Min(910, workArea.Height),
            MinWidth = Math.Min(840, workArea.Width),
            MinHeight = Math.Min(540, workArea.Height),
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Background = (Brush)FindResource("AcademicGoldPaper"),
            FontFamily = (FontFamily)FindResource("AppReadingFont"),
            UseLayoutRounding = true,
            Content = layout
        };
        return window;
    }

    private void FailAcademicReplay(string message)
    {
        MessageBox.Show(message, AcademicReplayTitle, MessageBoxButton.OK, MessageBoxImage.Information);
        Shutdown(1);
    }

    private sealed record AcademicReplaySnapshot(AcademicItem[] Items, AcademicClarificationQuestion[] Questions,
        Dictionary<string, string>? UnrelatedReasons = null, AcademicTimetable[]? Timetables = null);
}
