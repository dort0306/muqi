using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Muqi.Application;

namespace Muqi.PlayerHost;

internal sealed class TimelinePreview
{
    private const double Width = 180;
    private ThumbnailRequest request;
    private readonly Slider timeline;
    private readonly Canvas layer;
    public Border Card { get; }
    private readonly Image image = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock placeholder = new() { Text = "正在加载预览…", HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock time = new() { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) };
    private readonly DispatcherTimer throttle = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private CancellationTokenSource? capture;
    private long requested, attempted = -1, frameAt = -1;
    private string requestedLabel = "", frameLabel = "";
    private int generation;

    public TimelinePreview(ThumbnailRequest request, Slider timeline, Canvas layer)
    {
        this.request = request;
        this.timeline = timeline;
        this.layer = layer;
        placeholder.Foreground = Brushes.White;
        time.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        var frame = new Grid { Height = 96, Background = Brushes.Black };
        frame.Children.Add(placeholder);
        frame.Children.Add(image);
        var content = new StackPanel();
        content.Children.Add(frame);
        content.Children.Add(time);
        Card = new Border { Width = Width, Padding = new Thickness(5), Visibility = Visibility.Collapsed,
            BorderThickness = new Thickness(1), Child = content };
        Card.SetResourceReference(Border.BackgroundProperty, "Panel");
        Card.SetResourceReference(Border.BorderBrushProperty, "Line");
        AutomationProperties.SetName(Card, "进度画面预览");
        layer.Children.Add(Card);
        throttle.Tick += (_, _) => StartCapture();
    }

    public void Update(long value, long duration, string label)
    {
        requestedLabel = label;
        // Keep the sample inside the last decodable second and reuse it within the same second.
        requested = Math.Min(value, Math.Max(0, duration - 250)) / 1000 * 1000;
        double x = 7 + Math.Max(0, timeline.ActualWidth - 14) * value / Math.Max(1, duration);
        Point origin = timeline.TranslatePoint(new Point(), layer);
        Canvas.SetLeft(Card, origin.X + Math.Clamp(x - Width / 2, 0, Math.Max(0, timeline.ActualWidth - Width)));
        Canvas.SetBottom(Card, layer.ActualHeight - origin.Y + 5);
        Card.Visibility = Visibility.Visible;
        if (image.Source == null && requested != attempted)
        {
            placeholder.Text = "正在加载预览…";
            placeholder.Visibility = Visibility.Visible;
        }
        ShowTime();
        Schedule();
    }

    public void Close()
    {
        Card.Visibility = Visibility.Collapsed;
        throttle.Stop();
        generation++;
        capture?.Cancel();
        attempted = frameAt = -1;
        image.Source = null;
    }

    public void ChangeMedia(ThumbnailRequest next)
    {
        Close();
        request = next;
    }

    private void Schedule()
    {
        if (Card.IsVisible && capture == null && requested != attempted) throttle.Start();
    }

    private void ShowTime() => time.Text = image.Source != null && requested != frameAt
        ? $"{requestedLabel} · 画面 {frameLabel}" : requestedLabel;

    private async void StartCapture()
    {
        throttle.Stop();
        long target = requested;
        string label = requestedLabel;
        int started = generation;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        capture = timeout;
        var media = request;
        byte[]? jpeg = await Task.Run(() => ThumbnailCapture.Take(media, timeout.Token, target));
        capture = null;
        if (!Card.IsVisible) return;
        if (started == generation)
        {
            attempted = target;
            BitmapFrame? decoded = null;
            if (jpeg != null)
            {
                try
                {
                    using var stream = new MemoryStream(jpeg, writable: false);
                    decoded = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                }
                catch (Exception error) when (error is IOException or FormatException or NotSupportedException or ArgumentException) { }
            }
            if (decoded != null)
            {
                image.Source = decoded;
                frameAt = target;
                frameLabel = label;
                placeholder.Visibility = Visibility.Collapsed;
            }
            else if (target == requested)
            {
                image.Source = null;
                placeholder.Text = "无法预览此位置";
                placeholder.Visibility = Visibility.Visible;
            }
            ShowTime();
        }
        Schedule();
    }
}
