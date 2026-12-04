using System.Globalization;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private AttachmentAiReadingSettings? _attachmentAiReading;

    public AttachmentAiReadingSettings? AttachmentAiReading
    {
        get => _attachmentAiReading;
        internal set => SetProperty(ref _attachmentAiReading, value);
    }
}

public sealed class AttachmentAiReadingSettings : ObservableObject
{
    private readonly ClientPreferences _preferences;
    private bool _readGif;
    private string _fileTokenLimit;
    private string _status = string.Empty;
    private bool _isSaving;

    internal AttachmentAiReadingSettings(ClientPreferences preferences)
    {
        _preferences = preferences;
        var saved = preferences.AttachmentAiReading;
        _readGif = saved.ReadGif;
        _fileTokenLimit = saved.FileTokenLimit.ToString(CultureInfo.InvariantCulture);
        SaveCommand = new(SaveAsync);
    }

    public bool ReadGif
    {
        get => _readGif;
        set
        {
            if (SetProperty(ref _readGif, value)) Status = string.Empty;
        }
    }

    public string FileTokenLimit
    {
        get => _fileTokenLimit;
        set
        {
            if (SetProperty(ref _fileTokenLimit, value)) Status = string.Empty;
        }
    }

    public string Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    public AsyncRelayCommand SaveCommand { get; }

    public bool IsSaving
    {
        get => _isSaving;
        private set => SetProperty(ref _isSaving, value);
    }

    private async Task SaveAsync()
    {
        if (!int.TryParse(FileTokenLimit.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var limit))
        {
            Status = "请输入 0 或有效的正整数。";
            return;
        }

        var requested = new AttachmentAiReadingOptions(ReadGif, limit);
        IsSaving = true;
        try
        {
            await _preferences.SaveAttachmentAiReadingAsync(requested);
            Status = "已保存，用于下次读取。";
        }
        catch (Exception)
        {
            Status = "附件读取设置保存失败，仍使用上次保存的设置。";
        }
        finally
        {
            IsSaving = false;
        }
    }
}
