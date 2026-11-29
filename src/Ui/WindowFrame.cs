using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;

namespace Muqi.Ui;

internal sealed class WindowFrame : Border
{
    private static readonly BitmapImage BrandImage = LoadBrandImage();
    private static readonly BitmapFrame WindowIcon = BitmapFrame.Create(BrandUri("ico"));
    private readonly Window window;
    private readonly WindowChrome frame;
    private readonly DockPanel shell = new();
    private bool insetQueued;

    private WindowFrame(Window window, bool fullControls)
    {
        this.window = window;
        window.Icon = WindowIcon;
        Height = MaxHeight = 39;
        BorderThickness = new Thickness(0, 0, 0, 1);
        SetResourceReference(BackgroundProperty, "TitleBar");
        SetResourceReference(BorderBrushProperty, "Line");

        var row = new DockPanel { Margin = new Thickness(16, 0, 7, 0) };
        Child = row;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(actions, Dock.Right);
        row.Children.Add(actions);
        if (fullControls)
        {
            AddButton(actions, "最小化", "minus", () => SystemCommands.MinimizeWindow(window));
            var size = AddButton(actions, "最大化", "square", () =>
            {
                if (window.WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(window);
                else SystemCommands.MaximizeWindow(window);
            });
            window.StateChanged += (_, _) => Describe(size, window.WindowState == WindowState.Maximized ? "还原" : "最大化",
                window.WindowState == WindowState.Maximized ? "copy" : "square");
        }
        AddButton(actions, "关闭", "x", window.Close, closing: true);

        var mark = new Border
        {
            Background = new ImageBrush(BrandImage) { Stretch = Stretch.Uniform },
            Width = 22,
            Height = 22,
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        row.Children.Add(mark);
        var title = new TextBlock { FontWeight = FontWeights.SemiBold, FontSize = 14, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        title.SetBinding(TextBlock.TextProperty, new Binding(nameof(Window.Title)) { Source = window });
        row.Children.Add(title);

        frame = new WindowChrome { CaptionHeight = Height - 6, ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(0), UseAeroCaptionButtons = false };
        window.WindowStyle = WindowStyle.None;
        SetCaptionVisible(true);
        window.StateChanged += (_, _) => QueueInsetUpdate();
        window.LocationChanged += (_, _) => QueueInsetUpdate();
        window.SizeChanged += (_, _) => QueueInsetUpdate();
        window.DpiChanged += (_, _) => QueueInsetUpdate();
        SizeChanged += (_, _) => QueueInsetUpdate();
    }

    private static Uri BrandUri(string extension) =>
        new($"pack://application:,,,/{typeof(WindowFrame).Assembly.GetName().Name};component/Assets/muqi.{extension}");

    private static BitmapImage LoadBrandImage()
    {
        var image = new BitmapImage(BrandUri("png"));
        image.Freeze();
        return image;
    }

    public static WindowFrame Install(Window window, UIElement content, bool fullControls = true)
    {
        window.Content = null;
        FocusFeedback.Track(window);
        var caption = new WindowFrame(window, fullControls);
        DockPanel.SetDock(caption, Dock.Top);
        caption.shell.Children.Add(caption);
        caption.shell.Children.Add(content);
        window.Content = caption.shell;
        return caption;
    }

    public static void AllowForeground(int processId)
    {
        if (processId > 0) AllowSetForegroundWindow(processId);
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    public void SetCaptionVisible(bool visible)
    {
        Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        WindowChrome.SetWindowChrome(window, visible ? frame : null);
        if (!visible) shell.Margin = new Thickness(0);
        else QueueInsetUpdate();
    }

    private void QueueInsetUpdate()
    {
        if (insetQueued) return;
        insetQueued = true;
        Dispatcher.InvokeAsync(UpdateInsets, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void UpdateInsets()
    {
        insetQueued = false;
        var inset = new Thickness(0);
        if (Visibility == Visibility.Visible && window.WindowState == WindowState.Maximized)
        {
            nint handle = new WindowInteropHelper(window).Handle;
            nint monitor = MonitorFromWindow(handle, 2); // MONITOR_DEFAULTTONEAREST
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            var origin = new PixelPoint();
            if (handle != 0 && GetMonitorInfo(monitor, ref info) && GetClientRect(handle, out var client) &&
                ClientToScreen(handle, ref origin))
            {
                // A borderless maximized window may extend behind the taskbar or past the monitor edge.
                var dpi = VisualTreeHelper.GetDpi(window);
                inset = new Thickness(Math.Max(0, info.Work.Left - origin.X) / dpi.DpiScaleX,
                    Math.Max(0, info.Work.Top - origin.Y) / dpi.DpiScaleY,
                    Math.Max(0, origin.X + client.Right - info.Work.Right) / dpi.DpiScaleX,
                    Math.Max(0, origin.Y + client.Bottom - info.Work.Bottom) / dpi.DpiScaleY);
            }
        }
        shell.Margin = inset;
        frame.CaptionHeight = Height - frame.ResizeBorderThickness.Top + inset.Top;
    }

    private Button AddButton(Panel actions, string label, string icon, Action click, bool closing = false)
    {
        var style = new Style(typeof(Button), window.TryFindResource(typeof(Button)) as Style);
        style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, Brushes.Transparent));
        if (closing)
        {
            var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Control.BackgroundProperty, new DynamicResourceExtension("CloseHover")));
            hover.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("CloseInk")));
            style.Triggers.Add(hover);
        }
        var button = new Button { Style = style, Width = 42, Height = 34, Padding = new Thickness(0), Margin = new Thickness(1, 0, 0, 0) };
        Describe(button, label, icon);
        Icons.SetOnly(button, true);
        WindowChrome.SetIsHitTestVisibleInChrome(button, true);
        button.Click += (_, _) => click();
        actions.Children.Add(button);
        return button;
    }

    private static void Describe(Button button, string label, string icon)
    {
        button.Content = label;
        button.ToolTip = label;
        AutomationProperties.SetName(button, label);
        Icons.SetName(button, icon);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PixelPoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct PixelRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public PixelRect Monitor, Work; public int Flags; }

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint handle, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint handle, out PixelRect rect);
    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint handle, ref PixelPoint point);
}
