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

    private static ImageSource? Decode(byte[] jpeg)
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
        var key = (pictures.Source.GroupId, pictures.Source.MessageId);
        if (!_evidencePictures.TryGetValue(key, out var read))
        {
            if (_evidencePictures.Count >= 64) _evidencePictures.Clear();
            read = _evidencePictures[key] = Task.Run(() => _source.ReadEvidenceImagesAsync(pictures.Source));
        }
        AcademicEvidenceImages images;
        try { images = await read; }
        catch (Exception)
        {
            _evidencePictures.Remove(key);
            pictures.Requested = false;
            return;
        }
        if (!_detached) pictures.Apply(images);
    }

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
