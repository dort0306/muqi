using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Muqi.Infrastructure;

namespace Muqi.Desktop;

public sealed class ArtworkImage : Image
{
    private static readonly SemaphoreSlim Decoders = new(3);
    private CancellationTokenSource? pending;

    public static readonly DependencyProperty CacheKeyProperty = DependencyProperty.Register(nameof(CacheKey),
        typeof(string), typeof(ArtworkImage), new PropertyMetadata(null));
    public static readonly DependencyProperty EpisodeProperty = DependencyProperty.Register(nameof(Episode),
        typeof(EpisodePreview), typeof(ArtworkImage), new PropertyMetadata(null));

    public string? CacheKey
    {
        get => (string?)GetValue(CacheKeyProperty);
        set => SetValue(CacheKeyProperty, value);
    }

    public int DecodeWidth { get; set; } = 300;
    public EpisodePreview? Episode
    {
        get => (EpisodePreview?)GetValue(EpisodeProperty);
        set => SetValue(EpisodeProperty, value);
    }

    public ArtworkImage()
    {
        Loaded += (_, _) => RefreshImage();
        Unloaded += (_, _) => { pending?.Cancel(); Source = null; };
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if ((e.Property == CacheKeyProperty || e.Property == EpisodeProperty) && IsLoaded) RefreshImage();
    }

    private async void RefreshImage()
    {
        pending?.Cancel();
        Source = null;
        var episode = Episode;
        string? file = ArtworkCache.LocalPath(CacheKey);
        if (episode == null && file == null) return;
        using var stop = new CancellationTokenSource();
        pending = stop;
        int width = DecodeWidth;
        try
        {
            if (episode != null && (file == null || !File.Exists(file))) file = await episode.GetAsync(stop.Token);
            if (file == null) return;
            await Decoders.WaitAsync(stop.Token);
            try
            {
                var image = await Task.Run(() => Decode(file, width, stop.Token), stop.Token);
                if (!stop.IsCancellationRequested && ReferenceEquals(pending, stop)) Source = image;
            }
            finally { Decoders.Release(); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException
            or NotSupportedException or FileFormatException or ArgumentException or System.Runtime.InteropServices.COMException) { }
        finally { if (ReferenceEquals(pending, stop)) pending = null; }
    }

    private static BitmapImage? Decode(string file, int width, CancellationToken ct)
    {
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (input.Length is < 4 or > 10 * 1024 * 1024) return null;
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        if (!ArtworkCache.HasSafeJpegDimensions(bytes)) return null;
        ct.ThrowIfCancellationRequested();
        using var buffer = new MemoryStream(bytes, writable: false);
        var image = new BitmapImage();
        image.BeginInit();
        image.StreamSource = buffer;
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = width;
        image.EndInit();
        image.Freeze();
        ArtworkCache.Touch(file);
        return image;
    }
}
