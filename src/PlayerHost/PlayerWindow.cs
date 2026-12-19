using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using System.Windows.Threading;
using System.Xml;
using Muqi.Application;
using Muqi.Domain;
using Muqi.Infrastructure;
using Muqi.Ui;

namespace Muqi.PlayerHost;

internal sealed class PlayerWindow : Window
{
    private static readonly DrawingImage PlayThumbnail = ThumbnailIcon("play");
    private static readonly DrawingImage PauseThumbnail = ThumbnailIcon("pause");
    private readonly HostChannel channel;
    private PlayerRequest request;
    private readonly VideoSurface surface = new() { Focusable = false };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private WatchTracker watch = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly List<Segment> segments;
    private readonly HashSet<string> autoUsed = [];
    private SegmentPrompt prompt = new();
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly TextBlock timecode = new() { Text = "00:00", FontFamily = new FontFamily("Cascadia Mono, Consolas"),
        FontSize = 12, VerticalAlignment = VerticalAlignment.Center, MinWidth = 48, TextAlignment = TextAlignment.Right };
    private readonly TextBlock durationLabel = new() { Text = "--:--", FontFamily = new FontFamily("Cascadia Mono, Consolas"),
        FontSize = 12, VerticalAlignment = VerticalAlignment.Center, MinWidth = 48, Margin = new Thickness(4, 0, 0, 0) };
    private readonly Slider timeline = new() { IsEnabled = false, VerticalAlignment = VerticalAlignment.Center };
    private readonly Canvas chapterMarks = new() { IsHitTestVisible = false, Height = 16, VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(7, 0, 7, 0) };
    private readonly Grid video = new() { Background = Brushes.Transparent };
    private readonly Border chrome;
    private readonly WindowFrame windowFrame;
    private readonly Appearance appearance;
    private readonly Border statusCard;
    private readonly Border titleCard, osdCard;
    private readonly TextBlock titleText;
    private readonly IconGlyph osdGlyph;
    private readonly TextBlock osdText;
    private readonly Button closeButton;
    private readonly DispatcherTimer osdTimer = new() { Interval = TimeSpan.FromMilliseconds(1400) };
    private readonly Button fullscreenButton, mute, chaptersButton, settingsButton;
    private readonly Slider volume;
    private readonly Button pause, previousEpisode, nextEpisode;
    private readonly ThumbButtonInfo thumbnailPause;
    private readonly Button skip;
    private readonly Button undo;
    private readonly Button audio;
    private readonly Button subtitles;
    private readonly Border cue;
    private readonly TimelinePreview preview;
    private bool compact;
    private Mpv? mpv;
    private string state = "Opening";
    private long sequence, position, duration, lastSave, lastNatural = -1, openingAt;
    private long? mark, undoPosition, seekTarget;
    private long undoUntil, seekStarted;
    private Segment? active;
    private bool showSkipButton;
    private bool played, seekable, draggingTimeline, updatingTimeline, closing, finished, fullscreen, resumePending;
    private bool allowPosition, endBySeek, keyboardNavigation, screenReaderActive;
    private long lastInteraction, nextReaderCheck;
    private ScreenPoint cursor;
    private WindowState windowBeforeFullscreen;
    private int poll;
    private ContextMenu? currentMenu;
    private Task latestUpdate = Task.CompletedTask;
    private bool awaitingEpisode;
    private readonly DispatcherTimer danmuTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private DanmuOverlay? danmu;
    private CancellationTokenSource? danmuLookup;
    private string lastDanmuFrame = "";
    private (long Time, int Width) lastDanmuSample = (-1, 0);

    public PlayerWindow(HostChannel channel, PlayerRequest request)
    {
        this.channel = channel;
        this.request = request;
        showSkipButton = request.ShowSkipButton;
        segments = [.. request.Segments];
        Title = "栖幕 Muqi · " + request.Title;
        Width = 1180; Height = 750; MinWidth = 560; MinHeight = 340;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        appearance = new Appearance(System.Windows.Application.Current.Resources, Dispatcher, request.Theme);
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/Muqi.PlayerHost;component/PlayerTheme.xaml", UriKind.Relative) });
        Background = Brushes.Black;
        SetResourceReference(ForegroundProperty, "Ink");
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        FontSize = 13;
        InputMethod.SetIsInputMethodEnabled(this, false);
        var panel = new Grid { Focusable = true, ClipToBounds = true, UseLayoutRounding = true };
        panel.RowDefinitions.Add(new RowDefinition());
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var controls = new Grid();
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        controls.ColumnDefinitions.Add(new ColumnDefinition());
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        chrome = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(12, 8, 12, 8), Child = controls };
        chrome.SetResourceReference(Border.BackgroundProperty, "Surface");
        chrome.SetResourceReference(Border.BorderBrushProperty, "Line");

        var overlayLayer = new Grid();
        video.Children.Add(surface);
        void ToggleFromVideo()
        {
            if (!IsActive || closing || finished) return;
            Keyboard.Focus(panel);
            ToggleFullscreen();
        }
        surface.DoubleClicked += ToggleFromVideo;
        surface.RightClicked += () => { if (!closing) SettingsMenu(atPointer: true); };
        panel.PreviewMouseRightButtonUp += (_, e) =>
        {
            if (closing) return;
            e.Handled = true;
            SettingsMenu(atPointer: true);
        };
        video.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount != 2) return;
            e.Handled = true;
            ToggleFromVideo();
        };
        panel.Children.Add(video);
        panel.Children.Add(overlayLayer);
        var previewLayer = new Canvas { IsHitTestVisible = false };
        Grid.SetRowSpan(previewLayer, 2);

        // Transport cluster: previous, a filled play control and next.
        var transport = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0) };
        controls.Children.Add(transport);
        previousEpisode = EpisodeButton(transport, "上一集", "skip-back", EpisodeDirection.Previous, request.CanPlayPrevious);
        pause = ControlButton(transport, "暂停", "pause", TogglePause);
        pause.Style = (Style)FindResource("PlayerPlay");
        pause.IsEnabled = false;
        nextEpisode = EpisodeButton(transport, "下一集", "skip-forward", EpisodeDirection.Next, request.CanPlayNext);
        thumbnailPause = ThumbnailButton(pause, PauseThumbnail, TogglePause);
        TaskbarItemInfo = new TaskbarItemInfo
        {
            ThumbButtonInfos = new ThumbButtonInfoCollection
            {
                ThumbnailButton(previousEpisode, ThumbnailIcon("skip-back"), () => ChangeEpisode(EpisodeDirection.Previous)),
                thumbnailPause,
                ThumbnailButton(nextEpisode, ThumbnailIcon("skip-forward"), () => ChangeEpisode(EpisodeDirection.Next))
            }
        };

        // Timeline row: elapsed time, scrubber with chapter marks, total time.
        timecode.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        var timelineRow = new Grid { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 12, 0) };
        timelineRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        timelineRow.ColumnDefinitions.Add(new ColumnDefinition());
        timelineRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(timelineRow, 1);
        controls.Children.Add(timelineRow);
        timelineRow.Children.Add(timecode);
        var timelineArea = new Grid();
        Grid.SetColumn(timelineArea, 1);
        timelineRow.Children.Add(timelineArea);
        timelineArea.Children.Add(timeline);
        timelineArea.Children.Add(chapterMarks);
        durationLabel.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        Grid.SetColumn(durationLabel, 2);
        timelineRow.Children.Add(durationLabel);
        preview = new TimelinePreview(new(request.Lease, request.NativeLibrary), timeline, previewLayer);
        AutomationProperties.SetName(timeline, "播放进度（毫秒）");
        ToolTipService.SetShowOnDisabled(timeline, true);
        timeline.ToolTip = "媒体载入后可定位";
        timeline.ValueChanged += (_, e) =>
        {
            if (updatingTimeline) return;
            if (draggingTimeline) PreviewAt((long)e.NewValue);
            else Seek((long)e.NewValue);
        };
        timeline.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) =>
        {
            draggingTimeline = true;
            PreviewAt((long)timeline.Value);
        }), true);
        timeline.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, e) =>
        {
            draggingTimeline = false;
            preview.Close();
            if (e.Canceled || !Seek((long)timeline.Value)) UpdateTimeline(seekTarget ?? position);
        }), true);
        timeline.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Left or Key.Right or Key.Home or Key.End)
            {
                Seek(e.Key switch { Key.Home => 0, Key.End => duration, Key.Left => position - 10_000, _ => position + 10_000 },
                    osd: true);
                e.Handled = true;
            }
        };
        volume = new Slider { Minimum = 0, Maximum = 100, Value = Math.Clamp(request.Volume, 0, 100),
            Width = 66, TickFrequency = 1, IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0) };
        AutomationProperties.SetName(volume, "音量");
        volume.ValueChanged += (_, _) => { mpv?.Set("volume", Format(volume.Value)); UpdateVolumeIcon(); };
        volume.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) =>
            ShowOsd(volume.Value <= 0 ? "volume-x" : "volume-2", $"音量 {volume.Value:0}%")), true);

        // Right cluster: volume, then track, chapter, settings and fullscreen menus.
        var strip = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(strip, 2);
        controls.Children.Add(strip);
        mute = ControlButton(strip, "静音", "volume-2", ToggleMute);
        strip.Children.Add(volume);
        var gap = new Border { Width = 1, Margin = new Thickness(9, 8, 9, 8), Opacity = .85 };
        gap.SetResourceReference(Border.BackgroundProperty, "Line");
        strip.Children.Add(gap);
        audio = ControlButton(strip, "音轨", "audio-lines", () => TrackMenu("audio"));
        subtitles = ControlButton(strip, "字幕", "captions", () => TrackMenu("sub"));
        chaptersButton = ControlButton(strip, "章节", "list-video", ChaptersMenu);
        settingsButton = ControlButton(strip, "播放设置", "settings-2", () => SettingsMenu());
        fullscreenButton = ControlButton(strip, "全屏", "maximize", ToggleFullscreen);

        // Overlay layer: fullscreen title/close pills, transient feedback and segment prompts.
        var topLayer = new DockPanel { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(14), LastChildFill = false };
        overlayLayer.Children.Add(topLayer);
        titleCard = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 7, 16, 7), Visibility = Visibility.Collapsed };
        titleCard.SetResourceReference(Border.BackgroundProperty, "Panel");
        titleCard.SetResourceReference(Border.BorderBrushProperty, "LineSoft");
        titleText = new TextBlock { Text = request.Title, FontSize = 13, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, MaxWidth = 620, TextTrimming = TextTrimming.CharacterEllipsis };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        titleCard.Child = titleText;
        DockPanel.SetDock(titleCard, Dock.Left);
        topLayer.Children.Add(titleCard);
        closeButton = Button(topLayer, "停止播放", "x", Close, true);
        closeButton.Style = (Style)FindResource("PlayerCompact");
        closeButton.SetResourceReference(BackgroundProperty, "Panel");
        closeButton.SetResourceReference(BorderBrushProperty, "LineSoft");
        closeButton.BorderThickness = new Thickness(1);
        closeButton.Visibility = Visibility.Collapsed;
        DockPanel.SetDock(closeButton, Dock.Right);

        osdGlyph = new IconGlyph { Width = 16, Height = 16, Margin = new Thickness(0, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center };
        osdGlyph.SetResourceReference(IconGlyph.ForegroundProperty, "Accent");
        osdText = new TextBlock { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
        osdText.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        var osdRow = new StackPanel { Orientation = Orientation.Horizontal };
        osdRow.Children.Add(osdGlyph);
        osdRow.Children.Add(osdText);
        osdCard = new Border { CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1),
            Padding = new Thickness(13, 8, 16, 8), HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 18),
            Child = osdRow, Visibility = Visibility.Collapsed };
        osdCard.SetResourceReference(Border.BackgroundProperty, "Panel");
        osdCard.SetResourceReference(Border.BorderBrushProperty, "Line");
        AutomationProperties.SetName(osdCard, "播放提示");
        overlayLayer.Children.Add(osdCard);
        osdTimer.Tick += (_, _) => FadeOsd();

        status.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        statusCard = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7),
            Padding = new Thickness(11, 6, 12, 6), Margin = new Thickness(14, 0, 0, 14), MaxWidth = 420,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Child = status };
        statusCard.SetResourceReference(Border.BackgroundProperty, "Panel");
        statusCard.SetResourceReference(Border.BorderBrushProperty, "Line");
        overlayLayer.Children.Add(statusCard);

        var cueButtons = new StackPanel { Orientation = Orientation.Horizontal };
        skip = Button(cueButtons, "跳过片段", "skip-forward", DoSkip);
        skip.Style = (Style)FindResource("PlayerPrimary");
        undo = Button(cueButtons, "撤销跳过", "rotate-ccw", UndoSkip);
        undo.Style = (Style)FindResource(typeof(Button));
        ToolTipService.SetIsEnabled(skip, false);
        ToolTipService.SetIsEnabled(undo, false);
        skip.Margin = undo.Margin = new Thickness(0);
        cue = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 22, 18), Padding = new Thickness(3), CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1), Child = cueButtons, Visibility = Visibility.Collapsed
        };
        cue.SetResourceReference(Border.BackgroundProperty, "Panel");
        cue.SetResourceReference(Border.BorderBrushProperty, "Line");
        overlayLayer.Children.Add(cue);

        Grid.SetRow(chrome, 1);
        panel.Children.Add(chrome);
        panel.Children.Add(previewLayer);
        windowFrame = WindowFrame.Install(this, panel);
        chrome.SizeChanged += (_, e) => windowFrame.Height = Math.Min(windowFrame.MaxHeight, e.NewSize.Height);
        surface.ClipAround(chrome, cue, statusCard, preview.Card, titleCard, closeButton, osdCard);
        skip.Visibility = undo.Visibility = Visibility.Collapsed;
        PreviewKeyDown += Keys;
        PreviewMouseDown += (_, _) => { keyboardNavigation = false; RevealFullscreenControls(); };
        PreviewMouseUp += (_, _) => RevealFullscreenControls();
        PreviewMouseWheel += (_, _) => RevealFullscreenControls();
        Deactivated += (_, _) => { cue.Visibility = Visibility.Collapsed; preview.Close(); };
        Activated += (_, _) => { RevealFullscreenControls(); RefreshCue(clock.ElapsedMilliseconds); };
        SizeChanged += (_, _) => ApplyCompact();
        timeline.SizeChanged += (_, _) => DrawChapters();
        timer.Tick += (_, _) => Tick();
        danmuTimer.Tick += (_, _) => DrawDanmu();
        Loaded += (_, _) => { Activate(); Keyboard.Focus(panel); Open(); _ = WatchDesktopAsync(); };
        Closing += CloseGracefully;
        Closed += (_, _) => appearance.Dispose();
        ShowStatus("正在打开媒体…");
    }

    private Button ControlButton(Panel parent, string title, string icon, Action action)
    {
        var button = Button(parent, title, icon, action, true);
        button.Style = (Style)FindResource("PlayerCompact");
        return button;
    }

    private Button EpisodeButton(Panel parent, string title, string icon, EpisodeDirection direction, bool available)
    {
        var button = ControlButton(parent, title, icon, () => ChangeEpisode(direction));
        button.IsEnabled = available;
        if (!available) button.ToolTip = $"{title}当前不可用";
        ToolTipService.SetShowOnDisabled(button, true);
        return button;
    }

    private void SetEpisodeButtons(bool previous, bool next)
    {
        previousEpisode.IsEnabled = previous;
        nextEpisode.IsEnabled = next;
        previousEpisode.ToolTip = previous ? "上一集" : "上一集当前不可用";
        nextEpisode.ToolTip = next ? "下一集" : "下一集当前不可用";
    }

    private static ThumbButtonInfo ThumbnailButton(Button control, DrawingImage icon, Action action)
    {
        var button = new ThumbButtonInfo { Description = (string)control.ToolTip, ImageSource = icon };
        BindingOperations.SetBinding(button, ThumbButtonInfo.IsEnabledProperty,
            new Binding(nameof(IsEnabled)) { Source = control });
        button.Click += (_, _) => action();
        return button;
    }

    private static DrawingImage ThumbnailIcon(string icon)
    {
        var drawing = new DrawingGroup();
        drawing.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 24, 24))));
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(52, 112, 192)), 2.4)
        {
            StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round
        };
        drawing.Children.Add(new GeometryDrawing(null, pen, Geometry.Parse(LucidePaths.Paths[icon])));
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    private static Button Button(Panel parent, string title, string icon, Action action, bool only = false)
    {
        var button = new Button();
        Caption(button, title, icon);
        Icons.SetOnly(button, only);
        button.Click += (_, _) => action();
        parent.Children.Add(button);
        return button;
    }

    private static void Caption(Button button, string title, string? icon = null)
    {
        if (!Equals(button.Content, title))
        {
            button.Content = title;
            button.ToolTip = title;
            AutomationProperties.SetName(button, title);
        }
        if (icon != null) Icons.SetName(button, icon);
    }

    private void Open()
    {
        try
        {
            string address = request.Lease.Address;
            bool network = Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == "http" &&
                uri.Host == "127.0.0.1" && uri.AbsolutePath.StartsWith("/media/", StringComparison.Ordinal) &&
                uri.UserInfo.Length == 0 && uri.Query.Length == 0;
            if (!network && (!Path.IsPathFullyQualified(address) || !Names.IsVideo(Path.GetFileName(address))))
                throw new IOException("媒体地址未经授权。");
            mpv = new Mpv(request.NativeLibrary, surface.VideoHandle, network);
            mpv.Set("volume", Format(volume.Value));
            if (!mpv.Command("loadfile", address, "replace")) throw new IOException("无法打开媒体。");
            openingAt = clock.ElapsedMilliseconds;
            timer.Start();
        }
        catch (Exception error) when (error is IOException or EntryPointNotFoundException or BadImageFormatException)
        {
            Failed(error is IOException ? error.Message : "当前 libmpv 构建不兼容。");
        }
    }

    private async Task WatchDesktopAsync()
    {
        try
        {
            while (!closing)
            {
                var frame = await channel.ReadAsync(CancellationToken.None);
                if (closing) return;
                if (frame.Type == "stop") break;
                if (frame.Type == "play" && awaitingEpisode) OpenNext(HostChannel.Payload<PlayerRequest>(frame));
                if (frame.Type == "show-skip") SetSkipPrompt(HostChannel.Payload<bool>(frame), false);
                if (frame.Type == "theme") appearance.Set(HostChannel.Payload<ThemePreference>(frame));
            }
        }
        catch (IOException) { }
        if (!closing) Close();
    }

    private void OpenNext(PlayerRequest next)
    {
        if (state == "Ended") Activate();
        request = next;
        awaitingEpisode = finished = played = seekable = allowPosition = endBySeek = resumePending = draggingTimeline = false;
        sequence = position = duration = lastSave = 0;
        poll = 0;
        lastNatural = -1;
        seekTarget = mark = undoPosition = null;
        active = null;
        watch = new WatchTracker();
        prompt = new SegmentPrompt();
        autoUsed.Clear();
        segments.Clear();
        segments.AddRange(next.Segments);
        showSkipButton = next.ShowSkipButton;
        state = "Opening";
        Title = "栖幕 Muqi · " + next.Title;
        titleText.Text = next.Title;
        preview.ChangeMedia(new(next.Lease, next.NativeLibrary));
        SetEpisodeButtons(next.CanPlayPrevious, next.CanPlayNext);
        timecode.Text = "00:00";
        durationLabel.Text = "--:--";
        UpdateTimeline(0);
        UpdatePauseControls(false);
        ShowStatus("正在打开媒体…");
        Open();
    }

    private void Tick()
    {
        if (mpv is null || finished) return;
        for (int i = 0; i < 100; i++)
        {
            var next = mpv.NextEvent();
            if (next.Id == 0) break;
            if (next.Id == 17) surface.ObserveVideoWindow();
            if (next.Id == 8) FileLoaded();
            if (next.Id == 21)
            {
                allowPosition = true;
                if (seekTarget.HasValue)
                {
                    position = mpv.Milliseconds("time-pos");
                    seekTarget = null;
                    resumePending = false;
                    if (played) Emit(true);
                }
            }
            if (next.Id == 7)
            {
                if (next.Reason == 0 && played)
                {
                    Finish();
                }
                else Failed("媒体未能播放。请检查文件、网络连接或解码依赖。");
                return;
            }
        }

        long now = clock.ElapsedMilliseconds;
        if (!allowPosition && now - openingAt > 30_000) { Failed("打开媒体超时。"); return; }
        if (seekTarget.HasValue && now - seekStarted > 5_000)
        {
            seekTarget = null;
            resumePending = false;
            watch.Interrupt();
        }
        if (!allowPosition) return;
        if (mpv.Flag("eof-reached") && !endBySeek && !seekTarget.HasValue && played)
        {
            Finish();
            return;
        }
        bool isPaused = mpv.Flag("pause");
        bool buffering = mpv.Flag("paused-for-cache");
        string before = state;
        state = seekTarget.HasValue ? "Seeking" : buffering ? "Buffering" : isPaused ? "Paused" : "Playing";
        if (state == "Playing" && before != state) RevealFullscreenControls();
        if (seekTarget is null && mpv.Get("time-pos") is { } time &&
            double.TryParse(time, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) && double.IsFinite(seconds))
        {
            position = (long)Math.Clamp(seconds * 1000, 0, 1e14);
            if (state == "Playing" && !resumePending)
            {
                played = true;
                watch.Sample(position, duration, now, mpv.Number("speed"));
            }
            else
            {
                watch.Interrupt();
                lastNatural = -1;
            }
        }
        if (!draggingTimeline) UpdateTimeline(seekTarget ?? position);
        pause.IsEnabled = true;
        UpdatePauseControls(isPaused);
        timecode.Text = Time(position);
        durationLabel.Text = duration > 0 ? Time(duration) : "--:--";
        ShowStatus(state switch { "Buffering" => "正在缓冲…", "Seeking" => "正在定位…", _ => null });
        UpdateSkip(now, state == "Playing" && !resumePending);
        if (fullscreen) UpdateFullscreenControls(now);
        if (before != state || now - lastSave >= 5000)
        {
            Emit(true);
            lastSave = now;
        }
        else if (++poll % 4 == 0) Emit(false);
    }

    private void UpdateTimeline(long value)
    {
        // Playback samples move the thumb without generating another seek.
        updatingTimeline = true;
        try { timeline.Value = value; }
        finally { updatingTimeline = false; }
    }

    private void PreviewAt(long value)
    {
        if (IsActive && seekable && duration > 0) preview.Update(value, duration, Time(value));
    }

    private void ApplyCompact()
    {
        // Narrow windows keep every command reachable by folding the sliders away.
        bool narrow = ActualWidth < 880;
        if (narrow == compact) return;
        compact = narrow;
        volume.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        durationLabel.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
    }

    private void DrawChapters()
    {
        chapterMarks.Children.Clear();
        if (duration <= 0) return;
        double width = timeline.ActualWidth;
        if (width <= 24) return;
        foreach (long start in segments.Where(x => x.End <= duration && x.Start > 0).Select(x => x.Start)
            .Distinct().OrderBy(x => x).Take(240))
        {
            var tick = new System.Windows.Shapes.Rectangle { Width = 2, Height = 7, RadiusX = 1, RadiusY = 1 };
            tick.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "Muted");
            tick.Opacity = .75;
            Canvas.SetLeft(tick, 7 + (width - 14) * Math.Clamp(start, 0, duration) / (double)duration - 1);
            Canvas.SetTop(tick, (chapterMarks.Height - 7) / 2);
            chapterMarks.Children.Add(tick);
        }
    }

    private void ShowOsd(string icon, string text)
    {
        osdGlyph.Glyph = icon;
        osdText.Text = text;
        osdCard.BeginAnimation(OpacityProperty, null);
        osdCard.Opacity = 1;
        osdCard.Visibility = Visibility.Visible;
        osdTimer.Stop();
        osdTimer.Start();
    }

    private void FadeOsd()
    {
        osdTimer.Stop();
        if (!osdCard.IsVisible) return;
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(240));
        fade.Completed += (_, _) =>
        {
            osdCard.BeginAnimation(OpacityProperty, null);
            osdCard.Visibility = Visibility.Collapsed;
        };
        osdCard.BeginAnimation(OpacityProperty, fade);
    }

    private void UpdateVolumeIcon()
    {
        if (mpv is null) return;
        // Keep the caption owned by ToggleMute so "取消静音" is not overwritten by a level update.
        string icon = mpv.Flag("mute") || volume.Value <= 0 ? "volume-x" : volume.Value < 45 ? "volume-1" : "volume-2";
        Icons.SetName(mute, icon);
    }

    private void FileLoaded()
    {
        if (mpv is null) return;
        duration = mpv.Milliseconds("duration");
        surface.ObserveVideoWindow();
        seekable = request.Lease.Seekable && mpv.Flag("seekable") && duration > 0;
        timeline.Maximum = Math.Max(1, duration);
        timeline.IsEnabled = seekable;
        timeline.ToolTip = seekable ? null : "当前媒体不支持定位";
        foreach (var subtitle in request.Lease.SubtitleFiles ?? [])
        {
            if (!SubtitleAllowed(subtitle.Address)) continue;
            string flags = "auto";
            if (subtitle.Match.Forced) flags += "+forced";
            if (subtitle.Match.HearingImpaired) flags += "+hearing-impaired";
            mpv.QueueCommand("sub-add", subtitle.Address, flags, subtitle.Name, subtitle.Match.Language ?? "und");
        }
        LoadChapterSegments();
        DrawChapters();
        if (seekable && request.Start > 0 && request.Start < duration)
        {
            resumePending = true;
            Seek(request.Start, update: false);
        }
        if (request.Danmu is { Match: { } match, ServerAddress: { } address })
            _ = LoadAutomaticDanmuAsync(address, match);
    }

    private bool SubtitleAllowed(string address)
    {
        if (Uri.TryCreate(request.Lease.Address, UriKind.Absolute, out var video) && video.Scheme == "http")
            return Uri.TryCreate(address, UriKind.Absolute, out var subtitle) && subtitle.Scheme == video.Scheme &&
                subtitle.Authority == video.Authority && subtitle.UserInfo.Length == 0 && subtitle.Query.Length == 0 &&
                subtitle.Fragment.Length == 0 && subtitle.AbsolutePath.StartsWith(video.AbsolutePath + "/sub/", StringComparison.Ordinal);
        return Path.IsPathFullyQualified(address) &&
            string.Equals(Path.GetDirectoryName(address), Path.GetDirectoryName(request.Lease.Address), StringComparison.OrdinalIgnoreCase) &&
            SubtitleNames.Match(Path.GetFileName(request.Lease.Address), Path.GetFileName(address)) != null;
    }

    private void LoadChapterSegments()
    {
        if (mpv is null || duration <= 0) return;
        int count = (int)Math.Clamp(mpv.Number("chapter-list/count"), 0, 2000);
        for (int i = 0; i < count; i++)
        {
            var title = mpv.Get($"chapter-list/{i}/title")?.Trim().ToUpperInvariant();
            SegmentKind? kind = title switch
            {
                "INTRO" or "OPENING" or "OP" or "片头" => SegmentKind.Intro,
                "CREDITS" or "ENDING" or "ED" or "片尾" => SegmentKind.Credits,
                _ => null
            };
            if (kind is null) continue;
            long start = mpv.Milliseconds($"chapter-list/{i}/time");
            long end = i + 1 < count ? mpv.Milliseconds($"chapter-list/{i + 1}/time") : duration;
            long max = kind == SegmentKind.Intro ? 180_000 : 300_000;
            if (end - start < 10_000 || end - start > max || end > duration) continue;
            string id = $"chapter:{request.Lease.Version}:{kind}:{start}:{end}";
            if (segments.All(s => s.Id != id)) segments.Add(new(id, kind.Value, start, end, false, "Chapter"));
        }
    }

    private void UpdateSkip(long now, bool natural)
    {
        var previous = lastNatural;
        lastNatural = natural ? position : -1;
        if (seekTarget.HasValue) { RefreshCue(now); return; }
        var candidates = segments.Where(x => x.End <= duration && x.Contains(position)).ToArray();
        bool preferred = candidates.Any(x => x.Origin == "Manual");
        var eligible = candidates.Where(x => x.Origin != "Disabled" && (!preferred || x.Origin == "Manual")).ToArray();
        active = seekable && eligible.Length == 1 ? eligible[0] : null;
        if (active is { } current)
        {
            Caption(skip, current.Kind switch
            {
                SegmentKind.Intro => "跳过片头", SegmentKind.Credits => "跳过片尾",
                SegmentKind.Recap => "跳过前情", _ => "跳过预告"
            });
            bool automatic = current.Kind switch { SegmentKind.Intro => request.AutoIntro, SegmentKind.Credits => request.AutoCredits, _ => false };
            if (natural && automatic && current.Confirmed && previous >= 0 && previous < current.Start &&
                position - previous <= 1500 && autoUsed.Add(current.Id)) DoSkip();
        }
        RefreshCue(now);
    }

    private void SetSkipPrompt(bool visible, bool save)
    {
        showSkipButton = visible;
        if (visible) prompt.Observe(null, clock.ElapsedMilliseconds, false);
        RefreshCue(clock.ElapsedMilliseconds);
        if (save) Emit(false, showSkip: visible);
    }

    private void RefreshCue(long now)
    {
        if (undoPosition.HasValue && now >= undoUntil) undoPosition = null;
        bool showSkip = prompt.Observe(active?.Id, now, showSkipButton);
        skip.Visibility = showSkip && !undoPosition.HasValue ? Visibility.Visible : Visibility.Collapsed;
        undo.Visibility = undoPosition.HasValue ? Visibility.Visible : Visibility.Collapsed;
        cue.Visibility = IsActive && !closing && !finished && WindowState != WindowState.Minimized &&
            currentMenu?.IsOpen != true && (skip.Visibility == Visibility.Visible || undoPosition.HasValue)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DoSkip()
    {
        if (active is not { } segment) return;
        long original = position;
        if (!Seek(segment.End)) return;
        autoUsed.Add(segment.Id);
        undoPosition = original;
        undoUntil = clock.ElapsedMilliseconds + 5000;
        RefreshCue(clock.ElapsedMilliseconds);
    }

    private void UndoSkip()
    {
        if (undoPosition is long original && clock.ElapsedMilliseconds < undoUntil) Seek(original);
        undoPosition = null;
        RefreshCue(clock.ElapsedMilliseconds);
    }

    private bool Seek(long target, bool update = true, bool osd = false)
    {
        if (mpv is null || !seekable || finished) return false;
        long actual = Math.Clamp(target, 0, duration);
        if (!mpv.Command("seek", Format(actual / 1000.0), "absolute+exact")) return false;
        if (osd) ShowOsd(actual < position ? "skip-back" : "skip-forward", Time(actual));
        endBySeek = duration - actual <= 250;
        seekTarget = actual;
        seekStarted = clock.ElapsedMilliseconds;
        watch.Interrupt();
        lastNatural = -1;
        active = null;
        RefreshCue(clock.ElapsedMilliseconds);
        if (update) state = "Seeking";
        return true;
    }

    private void Finish()
    {
        state = endBySeek ? "Stopped" : "Ended";
        if (!endBySeek) watch.FinishNaturally();
        if (!endBySeek && request.KeepWindowOnEnd)
        {
            WindowFrame.AllowForeground(request.DesktopProcessId);
            WaitForEpisode("播放已结束");
            Emit(true);
            return;
        }
        finished = true;
        Emit(true);
        Close();
    }

    private void TogglePause()
    {
        if (mpv is null || !allowPosition || finished || closing) return;
        bool paused = !mpv.Flag("pause");
        if (!mpv.Set("pause", paused ? "yes" : "no")) return;
        UpdatePauseControls(paused);
        if (paused)
        {
            watch.Interrupt();
            lastNatural = -1;
            state = "Paused";
            Emit(true);
        }
        ShowOsd(paused ? "pause" : "play", paused ? "已暂停" : "播放");
    }

    private void UpdatePauseControls(bool paused)
    {
        string caption = paused ? "播放" : "暂停";
        if (Equals(pause.Content, caption)) return;
        Caption(pause, caption, paused ? "play" : "pause");
        thumbnailPause.Description = caption;
        thumbnailPause.ImageSource = paused ? PlayThumbnail : PauseThumbnail;
    }

    private void ChangeEpisode(EpisodeDirection direction)
    {
        if (closing || awaitingEpisode || !(direction == EpisodeDirection.Previous ? previousEpisode : nextEpisode).IsEnabled) return;
        state = "Stopped";
        bool save = !finished;
        WaitForEpisode("正在打开所选分集…");
        Emit(save, episodeChange: direction);
    }

    private void WaitForEpisode(string message)
    {
        awaitingEpisode = finished = true;
        timer.Stop();
        danmuLookup?.Cancel();
        SetDanmuVisible(false);
        danmu = null;
        if (currentMenu is { } menu) menu.IsOpen = false;
        preview.Close();
        cue.Visibility = Visibility.Collapsed;
        FadeOsd();
        chapterMarks.Children.Clear();
        pause.IsEnabled = timeline.IsEnabled = seekable = allowPosition = false;
        timeline.ToolTip = "媒体载入后可定位";
        SetEpisodeButtons(false, false);
        surface.StopObservingVideoWindow();
        mpv?.Dispose();
        mpv = null;
        ShowStatus(message);
        RevealFullscreenControls();
    }

    private void TrackMenu(string type)
    {
        if (mpv is null) return;
        string property = type == "audio" ? "aid" : "sid";
        var menu = new ContextMenu();
        bool isSubtitle = type == "sub";
        MenuItem? off = isSubtitle ? Add(menu, "关闭字幕", () => mpv.Set(property, "no")) : null;
        bool any = false, selected = false;
        int count = (int)Math.Clamp(mpv.Number("track-list/count"), 0, 256);
        for (int i = 0; i < count; i++)
        {
            string prefix = $"track-list/{i}/";
            if (mpv.Get(prefix + "type") != type || mpv.Get(prefix + "id") is not { } id) continue;
            any = true;
            string? language = SubtitleNames.DisplayLanguage(mpv.Get(prefix + "lang"));
            string? title = mpv.Get(prefix + "title");
            string? codec = mpv.Get(prefix + "codec")?.ToUpperInvariant();
            bool external = mpv.Flag(prefix + "external");
            var parts = new List<string> { $"#{id}" };
            if (isSubtitle) parts.Add(external ? "外挂" : "内嵌");
            if (language != null) parts.Add(language);
            if (!string.IsNullOrWhiteSpace(title)) parts.Add(title);
            if (codec != null) parts.Add(codec);
            if (isSubtitle && mpv.Flag(prefix + "forced")) parts.Add("强制");
            if (isSubtitle && mpv.Flag(prefix + "hearing-impaired")) parts.Add("SDH");
            var item = Add(menu, string.Join(" · ", parts), () => mpv.Set(property, id));
            item.IsCheckable = true;
            item.IsChecked = mpv.Flag(prefix + "selected");
            selected |= item.IsChecked;
        }
        if (!any) Add(menu, isSubtitle ? "无可用字幕轨道" : "无可选音轨", () => {}).IsEnabled = false;
        if (off != null) { off.IsCheckable = true; off.IsChecked = !selected; }
        ShowMenu(menu, type == "audio" ? audio : subtitles);
    }

    private void ChaptersMenu()
    {
        if (mpv is null) return;
        var menu = new ContextMenu();
        int count = (int)Math.Clamp(mpv.Number("chapter-list/count"), 0, 200);
        for (int i = 0; i < count; i++)
        {
            long start = mpv.Milliseconds($"chapter-list/{i}/time");
            Add(menu, $"{Time(start)}  {mpv.Get($"chapter-list/{i}/title") ?? $"章节 {i + 1}"}",
                () => Seek(start)).IsEnabled = seekable;
        }
        if (count == 0) Add(menu, "无章节", () => {}).IsEnabled = false;
        ShowMenu(menu, chaptersButton);
    }

    private void SettingsMenu(bool atPointer = false)
    {
        var menu = new ContextMenu();
        Add(menu, "后退 10 秒", () => Seek(position - 10_000)).IsEnabled = seekable;
        Add(menu, "前进 10 秒", () => Seek(position + 10_000)).IsEnabled = seekable;
        Add(menu, "停止播放", Close);
        menu.Items.Add(new Separator());
        Add(menu, "加载弹幕…", LoadDanmu).IsEnabled = allowPosition && !finished;
        var showDanmu = Add(menu, "显示弹幕", () => SetDanmuVisible(!danmuTimer.IsEnabled));
        showDanmu.IsEnabled = danmu != null && !finished;
        showDanmu.IsCheckable = true;
        showDanmu.IsChecked = danmuTimer.IsEnabled;
        menu.Items.Add(new Separator());
        foreach (double speed in new[] { .5, .75, 1, 1.25, 1.5, 1.75, 2 })
            Add(menu, $"{speed:0.##}×", () => { mpv?.Set("speed", Format(speed)); ShowOsd("activity", $"速度 {speed:0.##}×"); });
        menu.Items.Add(new Separator());
        var showPrompt = Add(menu, "显示片头片尾跳过按钮", () => SetSkipPrompt(!showSkipButton, true));
        showPrompt.IsCheckable = true;
        showPrompt.IsChecked = showSkipButton;
        Add(menu, Topmost ? "取消置顶" : "窗口置顶", () => Topmost = !Topmost);
        Add(menu, "用当前位置标记起点", () => { mark = position; }).IsEnabled = seekable;
        foreach (var kind in Enum.GetValues<SegmentKind>())
            Add(menu, $"标记{SegmentLabel(kind)}终点", () => AddSegment(kind)).IsEnabled = seekable && mark is not null && position > mark;
        if (active is { Origin: "Chapter", Confirmed: false } chapter)
            Add(menu, "确认当前章节标记", () => SaveSegment(chapter with { Confirmed = true }));
        if (active is { } segment)
            Add(menu, "禁用当前片段", () => SaveSegment(segment with { Confirmed = false, Origin = "Disabled" }));
        Add(menu, "播放信息", () =>
        {
            string decoding = mpv?.Get("hwdec-current") is { } mode && mode != "no" ? $"硬解 {mode}" : "软件解码";
            MessageBox.Show(this, $"{request.Title}\n" +
                $"{mpv?.Get("video-codec") ?? "无视频"} · {mpv?.Get("audio-codec-name") ?? "无音频"}\n" +
                $"分辨率 {mpv?.Get("width")} × {mpv?.Get("height")} · {decoding}", "播放信息");
        });
        ShowMenu(menu, atPointer ? video : settingsButton, atPointer ? PlacementMode.MousePoint : PlacementMode.Top);
    }

    private void LoadDanmu()
    {
        danmuLookup?.Cancel();
        var dialog = new DanmuDialog(request.Danmu?.Title ?? request.Title, request.Danmu?.ServerAddress) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Overlay == null || closing || finished) return;
        ApplyDanmu(dialog.Overlay);
    }

    private async Task LoadAutomaticDanmuAsync(string address, DanmuMatch match)
    {
        using var lookup = new CancellationTokenSource();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lookup.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        danmuLookup = lookup;
        try
        {
            var service = new DanmuService(address);
            var comments = await service.MatchAndLoadAsync(match, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (comments is not { Count: > 0 })
            {
                ShowOsd("captions", "未匹配到可显示的弹幕，可在播放设置中手动加载");
                return;
            }
            var overlay = await Task.Run(() => new DanmuOverlay(comments), deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            ApplyDanmu(overlay);
        }
        catch (OperationCanceledException) when (lookup.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidDataException or HttpRequestException or XmlException or JsonException or
            ArgumentException or OperationCanceledException)
        {
            if (!lookup.IsCancellationRequested) ShowOsd("captions", "自动加载弹幕失败，可在播放设置中手动加载");
        }
        finally { if (ReferenceEquals(danmuLookup, lookup)) danmuLookup = null; }
    }

    private void ApplyDanmu(DanmuOverlay overlay)
    {
        danmu = overlay;
        SetDanmuVisible(true);
        if (danmuTimer.IsEnabled) ShowOsd("captions", $"已加载 {overlay.Count} 条弹幕");
    }

    private void SetDanmuVisible(bool visible)
    {
        lastDanmuSample = (-1, 0);
        if (visible)
        {
            danmuTimer.Start();
            DrawDanmu();
        }
        else
        {
            danmuTimer.Stop();
            mpv?.HideDanmu();
            lastDanmuFrame = "";
        }
    }

    private void DrawDanmu()
    {
        if (mpv == null || danmu == null || closing || finished || video.ActualHeight <= 0) return;
        int width = (int)Math.Clamp(Math.Round(720 * video.ActualWidth / video.ActualHeight), 1, 16384);
        long time = mpv.Milliseconds("time-pos");
        if (lastDanmuSample == (time, width)) return;
        bool resized = lastDanmuSample.Width != width;
        lastDanmuSample = (time, width);
        string frame = danmu.Frame(time, width);
        if (frame == lastDanmuFrame && !resized) return;
        if (!mpv.ShowDanmu(frame, width))
        {
            SetDanmuVisible(false);
            ShowOsd("captions", "播放引擎未能显示弹幕");
            return;
        }
        lastDanmuFrame = frame;
    }

    private void AddSegment(SegmentKind kind)
    {
        if (mark is not long start || position <= start || position > duration) return;
        SaveSegment(new Segment(Guid.NewGuid().ToString(), kind, start, position, true, "Manual"));
        mark = null;
    }

    private void SaveSegment(Segment segment)
    {
        segments.RemoveAll(x => x.Id == segment.Id);
        segments.Add(segment);
        DrawChapters();
        Emit(false, segment);
    }

    private static string SegmentLabel(SegmentKind kind) => kind switch
    {
        SegmentKind.Intro => "片头", SegmentKind.Credits => "片尾", SegmentKind.Recap => "前情", _ => "预告"
    };

    private MenuItem Add(ContextMenu menu, string text, Action action)
    {
        var item = new MenuItem { Header = text, Style = (Style)FindResource(typeof(MenuItem)) };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
        return item;
    }

    private void Keys(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBoxBase or PasswordBox || currentMenu?.IsOpen == true) return;
        RevealFullscreenControls();
        if (e.Key is Key.Tab or Key.A or Key.J) keyboardNavigation = true;
        if (e.OriginalSource == timeline && e.Key is Key.Left or Key.Right) return;
        switch (e.Key)
        {
            case Key.Space when e.OriginalSource == previousEpisode || e.OriginalSource == nextEpisode:
                return;
            case Key.Space:
                if (!e.IsRepeat) TogglePause();
                break;
            case Key.Left: Seek(position - 10_000); break;
            case Key.Right: Seek(position + 10_000); break;
            case Key.Up: volume.Value = Math.Min(100, volume.Value + 5); ShowOsd("volume-2", $"音量 {volume.Value:0}%"); break;
            case Key.Down: volume.Value = Math.Max(0, volume.Value - 5); ShowOsd(volume.Value <= 0 ? "volume-x" : "volume-1", $"音量 {volume.Value:0}%"); break;
            case Key.F: ToggleFullscreen(); break;
            case Key.Escape when fullscreen: ToggleFullscreen(); break;
            case Key.M: ToggleMute(); break;
            case Key.A: audio.Focus(); TrackMenu("audio"); break;
            case Key.J: subtitles.Focus(); TrackMenu("sub"); break;
            case Key.S when showSkipButton && active != null: DoSkip(); break;
            case Key.U when undoPosition.HasValue: UndoSkip(); break;
            default: return;
        }
        e.Handled = true;
    }

    private void ToggleFullscreen()
    {
        fullscreen = !fullscreen;
        titleCard.Visibility = closeButton.Visibility = fullscreen ? Visibility.Visible : Visibility.Collapsed;
        Caption(fullscreenButton, fullscreen ? "退出全屏" : "全屏", fullscreen ? "minimize" : "maximize");
        // In fullscreen the video spans the bar's row, so visibility only changes its clipped region.
        Grid.SetRowSpan(video, fullscreen ? 2 : 1);
        if (fullscreen) RevealFullscreenControls();
        else chrome.Visibility = Visibility.Visible;
        if (fullscreen)
        {
            windowBeforeFullscreen = WindowState;
            WindowState = WindowState.Normal;
            windowFrame.SetCaptionVisible(false);
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowState = WindowState.Normal;
            windowFrame.SetCaptionVisible(true);
            WindowState = windowBeforeFullscreen;
        }
    }

    private void ToggleMute()
    {
        if (mpv == null) return;
        bool muted = !mpv.Flag("mute");
        if (!mpv.Set("mute", muted ? "yes" : "no")) return;
        Caption(mute, muted ? "取消静音" : "静音", muted ? "volume-x" : volume.Value < 45 ? "volume-1" : "volume-2");
        ShowOsd(muted ? "volume-x" : volume.Value < 45 ? "volume-1" : "volume-2", muted ? "静音" : $"音量 {volume.Value:0}%");
    }

    private void ShowMenu(ContextMenu menu, FrameworkElement anchor, PlacementMode placement = PlacementMode.Top)
    {
        if (currentMenu is { } previous) previous.IsOpen = false;
        RevealFullscreenControls();
        currentMenu = menu;
        menu.Style = (Style)FindResource(typeof(ContextMenu));
        menu.PlacementTarget = anchor;
        menu.Placement = placement;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(currentMenu, menu)) currentMenu = null;
            RevealFullscreenControls();
        };
        cue.Visibility = Visibility.Collapsed;
        menu.IsOpen = true;
    }

    private void RevealFullscreenControls()
    {
        if (!fullscreen) return;
        lastInteraction = clock.ElapsedMilliseconds;
        chrome.Visibility = Visibility.Visible;
    }

    private void UpdateFullscreenControls(long now)
    {
        // The embedded native video surface can receive mouse input before WPF does.
        if (IsActive && GetCursorPos(out var point) && point != cursor)
        {
            cursor = point;
            var local = video.PointFromScreen(new Point(point.X, point.Y));
            if (new Rect(video.RenderSize).Contains(local)) RevealFullscreenControls();
        }
        bool keepVisible = state != "Playing" || (keyboardNavigation && chrome.IsKeyboardFocusWithin) ||
            chrome.IsMouseCaptureWithin || draggingTimeline || currentMenu?.IsOpen == true || now - lastInteraction < 3000;
        bool shown = keepVisible || ScreenReaderActive(now);
        chrome.Visibility = shown ? Visibility.Visible : Visibility.Hidden;
        if (fullscreen)
        {
            var pill = shown ? Visibility.Visible : Visibility.Collapsed;
            titleCard.Visibility = pill;
            closeButton.Visibility = pill;
        }
    }

    private bool ScreenReaderActive(long now)
    {
        if (now < nextReaderCheck) return screenReaderActive;
        nextReaderCheck = now + 3000;
        screenReaderActive = SystemParametersInfo(0x0046, 0, out bool reader, 0) && reader; // SPI_GETSCREENREADER
        if (screenReaderActive) return true;

        // Windows Narrator does not set SPI_GETSCREENREADER.
        var narrators = Process.GetProcessesByName("Narrator");
        screenReaderActive = narrators.Length > 0;
        foreach (var narrator in narrators) narrator.Dispose();
        return screenReaderActive;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct ScreenPoint(int X, int Y);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out ScreenPoint point);

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint parameter, [MarshalAs(UnmanagedType.Bool)] out bool value, uint flags);

    private void ShowStatus(string? message)
    {
        status.Text = message ?? "";
        statusCard.Visibility = message == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Failed(string message)
    {
        danmuLookup?.Cancel();
        if (danmuTimer.IsEnabled) SetDanmuVisible(false);
        finished = true;
        pause.IsEnabled = false;
        preview.Close();
        cue.Visibility = Visibility.Collapsed;
        state = "Error";
        RevealFullscreenControls();
        ShowStatus(message);
        timer.Stop();
        Emit(false, detail: message);
    }

    private void Emit(bool save, Segment? segment = null, string? detail = null, bool? showSkip = null,
        EpisodeDirection? episodeChange = null)
    {
        var update = new PlayerUpdate(request.Session, ++sequence, state, position, duration, played,
            watch.Completed, save && seekTarget is null && !resumePending, segment, detail, showSkip, (int)volume.Value,
            episodeChange);
        latestUpdate = SendAsync(update);
    }

    private async Task SendAsync(PlayerUpdate update)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await channel.SendAsync("player", update, timeout.Token); }
        catch (IOException) { }
        catch (OperationCanceledException) { }
    }

    private async void CloseGracefully(object? sender, CancelEventArgs e)
    {
        e.Cancel = true;
        if (closing) return;
        closing = true;
        danmuLookup?.Cancel();
        danmuTimer.Stop();
        WindowFrame.AllowForeground(request.DesktopProcessId);
        pause.IsEnabled = previousEpisode.IsEnabled = nextEpisode.IsEnabled = false;
        preview.Close();
        cue.Visibility = Visibility.Collapsed;
        timer.Stop();
        if (!finished) { state = "Stopped"; Emit(true); }
        await latestUpdate;
        surface.StopObservingVideoWindow();
        mpv?.Dispose();
        mpv = null;
        await Dispatcher.InvokeAsync(() =>
        {
            Closing -= CloseGracefully;
            Close();
        });
    }

    private static string Format(double value) => value.ToString(CultureInfo.InvariantCulture);
    private static string Time(long value)
    {
        var time = TimeSpan.FromMilliseconds(value);
        return time.TotalHours >= 1 ? $"{(long)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes:00}:{time.Seconds:00}";
    }
}

