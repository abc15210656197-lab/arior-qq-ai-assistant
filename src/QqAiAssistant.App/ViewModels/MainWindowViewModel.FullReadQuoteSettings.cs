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
public sealed class FullReadQuoteSetting(bool stopOnDuplicates = false, Action<bool>? save = null) : ObservableObject
{
    private int _selectedIndex = stopOnDuplicates ? 1 : 0;
    private string _saveError = string.Empty;

    public string SaveError { get => _saveError; private set => SetProperty(ref _saveError, value); }

    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            if (value is not (0 or 1) || value == _selectedIndex) return;
            try
            {
                save?.Invoke(value == 1);
                _selectedIndex = value;
                SaveError = string.Empty;
            }
            catch (Exception)
            {
                SaveError = "重复引文处理设置未能保存，请重试。";
            }
            OnPropertyChanged();
        }
    }
}
