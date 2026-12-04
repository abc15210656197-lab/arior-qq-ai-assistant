namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private FullReadQuoteSetting _fullReadQuoteHandling = new();

    public FullReadQuoteSetting FullReadQuoteHandling
    {
        get => _fullReadQuoteHandling;
        internal set => SetProperty(ref _fullReadQuoteHandling, value);
    }

    internal bool StopOnDuplicateFullReadQuotes => FullReadQuoteHandling.SelectedIndex == 1;
}

/// <summary>The workspace and its chat windows share one saved preference for duplicate quotes.</summary>
public sealed class FullReadQuoteSetting : ObservableObject
{
    private readonly Func<bool, Task> _save;
    private readonly Func<bool>? _readSaved;
    private int _selectedIndex;
    private string _saveError = string.Empty;
    private long _saveVersion;

    public FullReadQuoteSetting(bool stopOnDuplicates = false, Action<bool>? save = null)
        : this(stopOnDuplicates, value => { save?.Invoke(value); return Task.CompletedTask; }, null) { }

    internal FullReadQuoteSetting(bool stopOnDuplicates, Func<bool, Task> save, Func<bool>? readSaved)
    {
        _selectedIndex = stopOnDuplicates ? 1 : 0;
        _save = save;
        _readSaved = readSaved;
    }

    public string SaveError { get => _saveError; private set => SetProperty(ref _saveError, value); }

    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            if (value is not (0 or 1) || value == _selectedIndex) return;
            var previous = _selectedIndex;
            _selectedIndex = value;
            _ = PersistAsync(value, previous, ++_saveVersion);
        }
    }

    private async Task PersistAsync(int value, int previous, long version)
    {
        try
        {
            var save = _save(value == 1);
            OnPropertyChanged(nameof(SelectedIndex));
            await save;
            if (version == _saveVersion) SaveError = string.Empty;
        }
        catch (Exception)
        {
            if (version != _saveVersion) return;
            _selectedIndex = _readSaved is { } saved ? (saved() ? 1 : 0) : previous;
            SaveError = "重复引文处理设置未能保存，请重试。";
            OnPropertyChanged(nameof(SelectedIndex));
        }
    }
}
