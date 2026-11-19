using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;

namespace QqAiAssistant.App.Presentation;

internal sealed record WorkspaceLandmarkFrames(string Id, BitmapSource[] Entrance, BitmapSource[] Exit, ImageSource Still)
{
    private static readonly string[] Landmarks = ["nandaxing", "beidalou", "duxia", "suzhou"];
    private static readonly Lazy<IReadOnlyDictionary<string, DrawingImage>> StillArt = new(LoadStillArt);

    internal static WorkspaceLandmarkFrames? LoadRandom() => LoadRandom(excluding: null);

    internal static WorkspaceLandmarkFrames? LoadRandom(string? excluding)
    {
        var choices = Landmarks.Where(name => name != excluding).ToArray();
        return Load(choices[Random.Shared.Next(choices.Length)]);
    }

    internal static WorkspaceLandmarkFrames? Load(string name)
    {
        try
        {
            using var resource = typeof(WorkspaceLandmarkFrames).Assembly.GetManifestResourceStream($"landmarks.{name}.zip");
            if (resource is null) return null;
            using var archive = new ZipArchive(resource, ZipArchiveMode.Read);
            var entrance = Read("in", 24);
            var exit = Read("out", 12);
            var last = entrance[^1];
            var still = StillArt.Value.TryGetValue(name, out var artwork) &&
                artwork.Width == last.Width && artwork.Height == last.Height ? (ImageSource)artwork : last;
            return new(name, entrance, exit, still);

            BitmapSource[] Read(string prefix, int count)
            {
                var frames = new BitmapSource[count];
                for (var index = 0; index < count; index++)
                {
                    using var source = (archive.GetEntry(FormattableString.Invariant($"{prefix}{index:00}.png")) ??
                        throw new InvalidDataException("Missing workspace landmark frame.")).Open();
                    using var data = new MemoryStream();
                    source.CopyTo(data);
                    data.Position = 0;
                    var decoded = BitmapFrame.Create(data, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    BitmapSource frame = decoded.Format == PixelFormats.Bgra32
                        ? decoded : new FormatConvertedBitmap(decoded, PixelFormats.Bgra32, null, 0);
                    var stride = frame.PixelWidth * 4;
                    var pixels = new byte[stride * frame.PixelHeight];
                    frame.CopyPixels(pixels, stride, 0);
                    for (var alpha = 3; alpha < pixels.Length; alpha += 4)
                        pixels[alpha] = (byte)Math.Min(255, Math.Round(pixels[alpha] * 1.9));
                    var visible = BitmapSource.Create(frame.PixelWidth, frame.PixelHeight, frame.DpiX, frame.DpiY,
                        PixelFormats.Bgra32, null, pixels, stride);
                    visible.Freeze();
                    frames[index] = visible;
                }
                return frames;
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or FileFormatException)
        {
            return null;
        }
    }

    private static IReadOnlyDictionary<string, DrawingImage> LoadStillArt()
    {
        var result = new Dictionary<string, DrawingImage>(StringComparer.Ordinal);
        try
        {
            using var stream = typeof(WorkspaceLandmarkFrames).Assembly.GetManifestResourceStream("landmarks.WorkspaceLandmarkArt.xaml");
            if (stream is null) return result;
            using var xml = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            if (XamlReader.Load(xml, true) is not ResourceDictionary artwork) return result;
            foreach (var name in Landmarks)
            {
                if (artwork[name] is not DrawingImage { CanFreeze: true } image) continue;
                image.Freeze();
                result.Add(name, image);
            }
        }
        catch (Exception exception) when (exception is IOException or XmlException or XamlParseException)
        {
            // Keep the last animation frame available if the embedded drawing cannot be loaded.
        }
        return result;
    }
}
