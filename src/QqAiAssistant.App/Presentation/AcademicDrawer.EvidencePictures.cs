using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

/// <summary>
/// The pictures of an evidence message, loaded when its evidence is first opened. For a message that is only a picture,
/// the picture is the original and the saved quote is text recognized on this PC: that text moves behind a fold.
/// </summary>
internal sealed class AcademicEvidencePictures(AcademicSource source) : INotifyPropertyChanged
{
    public AcademicSource Source => source;
    public IReadOnlyList<ImageSource> Images { get; private set; } = [];
    public bool ImageOnly { get; private set; }
    public string? Notice { get; private set; }
    public bool HasImages => Images.Count > 0;
    public bool HasNotice => !string.IsNullOrWhiteSpace(Notice);
    /// <summary>The message is only pictures and they are shown: the recognized text is folded away.</summary>
    public bool HidesText => ImageOnly && HasImages;
    public bool ShowsText => !HidesText;
    internal bool Requested { get; set; }
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Apply(AcademicEvidenceImages value)
    {
        Images = value.Jpegs.Select(Decode).OfType<ImageSource>().ToArray();
        ImageOnly = value.ImageOnly;
        Notice = value.Notice;
        foreach (var name in new[] { nameof(Images), nameof(ImageOnly), nameof(Notice), nameof(HasImages), nameof(HasNotice),
                     nameof(HidesText), nameof(ShowsText) })
            PropertyChanged?.Invoke(this, new(name));
    }

    internal bool Shows(AcademicSource other) => HidesText && other.GroupId == source.GroupId && other.MessageId == source.MessageId;

    internal static ImageSource? Decode(byte[] jpeg)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(jpeg, writable: false);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is NotSupportedException or FileFormatException or InvalidOperationException)
        {
            return null;
        }
    }
}

internal partial class AcademicDrawer
{
    private readonly Dictionary<(string Group, string Message), Task<AcademicEvidenceImages>> _evidencePictures = [];

    private async void EvidenceExpander_OnExpanded(object sender, RoutedEventArgs args)
    {
        // Only the evidence fold itself, not a fold nested inside it.
        if (!ReferenceEquals(sender, args.OriginalSource) || sender is not Expander { DataContext: var context }) return;
        var pictures = context switch
        {
            AcademicDrawerRow row => row.Pictures,
            ProposalRow proposal => proposal.Pictures,
            _ => null
        };
        if (pictures is null || pictures.Requested || _detached) return;
        pictures.Requested = true;
        AcademicEvidenceImages images;
        try { images = await ReadEvidencePicturesAsync(pictures.Source); }
        catch (Exception)
        {
            pictures.Requested = false;
            return;
        }
        if (!_detached) pictures.Apply(images);
    }

    /// <summary>One read per evidence message, shared by the evidence folds and the week detail; a failed read is forgotten.</summary>
    private async Task<AcademicEvidenceImages> ReadEvidencePicturesAsync(AcademicSource source)
    {
        var key = (source.GroupId, source.MessageId);
        if (!_evidencePictures.TryGetValue(key, out var read))
        {
            if (_evidencePictures.Count >= 64) _evidencePictures.Clear();
            read = _evidencePictures[key] = Task.Run(() => _source.ReadEvidenceImagesAsync(source));
        }
        try { return await read; }
        catch (Exception)
        {
            if (_evidencePictures.TryGetValue(key, out var held) && ReferenceEquals(held, read)) _evidencePictures.Remove(key);
            throw;
        }
    }

    private long _weekDetailPicturesRequest;

    /// <summary>
    /// Shows the pictures of the opened week item's evidence messages under its QQ 原文 when the advanced option asks for
    /// them. A result for an item that is no longer open is dropped; no pictures, or a failed read, shows nothing.
    /// </summary>
    private async Task LoadWeekDetailPicturesAsync(AcademicDrawerRow row)
    {
        var request = ++_weekDetailPicturesRequest;
        WeekDetailsPictures.ItemsSource = null;
        WeekDetailsPictures.Visibility = Visibility.Collapsed;
        if (_detached) return;
        var sources = row.Sources.Select(evidence => evidence.Source)
            .DistinctBy(source => (source.GroupId, source.MessageId)).ToArray();
        if (sources.Length == 0) return;
        var images = new List<ImageSource>();
        try
        {
            // The options sit behind the workflow lock that background readers hold for seconds; read them off the UI thread.
            var options = await Task.Run(() => _source.AdvancedOptions);
            if (!options.WeekDetailPictures || !IsCurrentWeekDetailPictures(request, row)) return;
            foreach (var source in sources)
            {
                var read = await ReadEvidencePicturesAsync(source);
                if (!IsCurrentWeekDetailPictures(request, row)) return;
                images.AddRange(read.Jpegs.Select(AcademicEvidencePictures.Decode).OfType<ImageSource>());
            }
        }
        catch (Exception) { return; }
        if (images.Count == 0) return;
        WeekDetailsPictures.ItemsSource = images;
        WeekDetailsPictures.Visibility = Visibility.Visible;
    }

    private bool IsCurrentWeekDetailPictures(long request, AcademicDrawerRow row) =>
        !_detached && request == _weekDetailPicturesRequest && _weekDetailsOpen &&
        WeekDetailsForm.DataContext is AcademicDrawerRow shown && shown.Item.Id == row.Item.Id;

    internal sealed partial class AcademicDrawerRow
    {
        private AcademicEvidencePictures? _pictures;

        public AcademicEvidencePictures? Pictures
        {
            get
            {
                if (_pictures is not null || Item.Sources.OrderBy(source => source.IsCommunity).FirstOrDefault() is not { } primary)
                    return _pictures;
                _pictures = new(primary);
                _pictures.PropertyChanged += (_, _) =>
                {
                    PropertyChanged?.Invoke(this, new(nameof(ScheduleTextVisible)));
                    PropertyChanged?.Invoke(this, new(nameof(ScheduleShownByPicture)));
                };
                return _pictures;
            }
        }

        /// <summary>A time quote taken from the same picture-only message is the same recognized text; the picture shows it.</summary>
        public bool ScheduleTextVisible => ScheduleEvidence is not { } schedule || Pictures?.Shows(schedule.Source) != true;
        public bool ScheduleShownByPicture => !ScheduleTextVisible;
    }
}
