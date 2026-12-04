using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private string _greetingTemplate = ChooseGreeting(DateTime.Now);
    private readonly HashSet<string> _shownGreetingTemplates = new(StringComparer.Ordinal);
    private DateTimeOffset _greetingChangedAt = DateTimeOffset.Now;
    private string _displayName = ClientPreferences.DefaultDisplayName;
    private string _displayNameDraft = ClientPreferences.DefaultDisplayName;
    private string _displayNameStatus = string.Empty;
    private Func<string, Task>? _saveDisplayName;
    private long _displayNameSaveVersion;
    private long _displayNameCommittedVersion;

    public string WorkspaceGreeting => _greetingTemplate.Replace("{name}", _displayName, StringComparison.Ordinal);
    public string DisplayNameDraft
    {
        get => _displayNameDraft;
        set
        {
            if (SetProperty(ref _displayNameDraft, value)) DisplayNameStatus = string.Empty;
        }
    }
    public string DisplayNameStatus { get => _displayNameStatus; private set => SetProperty(ref _displayNameStatus, value); }
    public RelayCommand SaveDisplayNameCommand { get; private set; } = null!;

    public void ConfigureDisplayName(string displayName, Action<string> save)
        => ConfigureDisplayNamePersistence(displayName, value => { save(value); return Task.CompletedTask; });

    internal void ConfigureDisplayNamePersistence(string displayName, Func<string, Task> save)
    {
        _saveDisplayName = save;
        ApplyDisplayName(ClientPreferences.NormalizeDisplayName(displayName) ?? ClientPreferences.DefaultDisplayName);
    }

    private void SaveDisplayName() => _ = SaveDisplayNameAsync();

    private async Task SaveDisplayNameAsync()
    {
        var draft = DisplayNameDraft;
        var name = ClientPreferences.NormalizeDisplayName(draft);
        if (name is null)
        {
            DisplayNameStatus = "请输入 1–40 个字符作为显示名。";
            return;
        }
        var version = ++_displayNameSaveVersion;
        try { if (_saveDisplayName is { } save) await save(name); }
        catch (Exception)
        {
            if (!_disposed && version == _displayNameSaveVersion && draft == DisplayNameDraft)
                DisplayNameStatus = "显示名未能保存，请稍后重试。";
            return;
        }
        if (_disposed || version < _displayNameCommittedVersion) return;
        _displayNameCommittedVersion = version;
        _displayName = name;
        OnPropertyChanged(nameof(WorkspaceGreeting));
        if (version == _displayNameSaveVersion && draft == DisplayNameDraft)
        {
            DisplayNameDraft = name;
            DisplayNameStatus = "已保存";
        }
    }

    private void ApplyDisplayName(string name)
    {
        _displayName = name;
        DisplayNameDraft = name;
        OnPropertyChanged(nameof(WorkspaceGreeting));
    }

    internal void RefreshGreeting(DateTimeOffset now, bool force = false)
    {
        if (!force && now - _greetingChangedAt < TimeSpan.FromMinutes(30)) return;
        _shownGreetingTemplates.Add(_greetingTemplate);
        _greetingTemplate = ChooseGreeting(now.LocalDateTime, _greetingTemplate, _shownGreetingTemplates);
        _greetingChangedAt = now;
        OnPropertyChanged(nameof(WorkspaceGreeting));
    }

    internal static string ChooseGreeting(DateTime now, string? previous = null, HashSet<string>? shown = null)
    {
        var choices = GreetingChoices(now).Where(text => text != previous).ToArray();
        var available = choices.Where(text => shown is null || !shown.Contains(text)).ToArray();
        if (available.Length == 0)
        {
            shown?.Clear();
            available = choices;
        }
        var selected = available[Random.Shared.Next(available.Length)];
        shown?.Add(selected);
        return selected;
    }

    internal static IReadOnlyList<string> GreetingChoices(DateTime now)
    {
        string[] choices = now.Hour switch
        {
            >= 6 and < 12 => ["Good morning, {name}", "Welcome, {name}", "Hey there, {name}", "Coffee and Arior time?"],
            >= 12 and < 17 => ["Good afternoon, {name}", "Hi {name}, how are you?", "What’s new?", "Back at it"],
            >= 17 and < 21 => ["{name} returns!", "Good evening, {name}", "Evening, {name}", "How was your day?"],
            _ => ["How’s it going?", "What’s on your mind tonight?", "Hello, night owl"]
        };
        if (now.Hour is not (>= 6 and < 12)) return choices;
        return now.DayOfWeek switch
        {
            DayOfWeek.Saturday => [..choices, "Welcome to the weekend", "Happy Saturday, {name}", "What’s on your mind?"],
            DayOfWeek.Sunday => [..choices, "Welcome to the weekend", "What’s on your mind?", "Sunday session?", "Happy Sunday, {name}"],
            DayOfWeek.Friday => [..choices, "Happy Friday, {name}", "That Friday feeling"],
            _ => [..choices, $"Happy {now.DayOfWeek}, {{name}}"]
        };
    }
}
