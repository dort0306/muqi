using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Muqi.PlayerHost;

internal sealed class VideoSurface : HwndHost
{
    private const int LeftDown = 0x0201, LeftDoubleClick = 0x0203, RightUp = 0x0205;
    private readonly MouseHook callback;
    private nint hook;
    private uint videoThread;
    private long lastClick;
    private ScreenPoint lastPoint;
    private FrameworkElement[] overlays = [];
    private PixelRect[] cutouts = [];
    private PixelRect regionBounds;

    public VideoSurface() => callback = ObserveVideoMouse;
    public nint VideoHandle { get; private set; }
    public event Action? DoubleClicked;
    public event Action? RightClicked;

    public void ClipAround(params FrameworkElement[] elements)
    {
        overlays = elements;
        LayoutUpdated += (_, _) => UpdateRegion();
        foreach (var overlay in overlays) overlay.IsVisibleChanged += (_, _) => UpdateRegion();
    }

    protected override HandleRef BuildWindowCore(HandleRef parent)
    {
        VideoHandle = CreateWindow(0, "static", "", 0x56000000, 0, 0, 1, 1, parent.Handle, 0, 0, 0);
        if (VideoHandle == 0) throw new InvalidOperationException("无法创建视频窗口。");
        return new HandleRef(this, VideoHandle);
    }

    protected override void OnWindowPositionChanged(Rect bounds)
    {
        base.OnWindowPositionChanged(bounds);
        UpdateRegion();
    }

    protected override nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg != RightUp) return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
        handled = true;
        Dispatcher.BeginInvoke(() => RightClicked?.Invoke());
        return 0;
    }

    private void UpdateRegion()
    {
        if (VideoHandle == 0 || !IsVisible || !GetWindowRect(VideoHandle, out var window)) return;
        var bounds = new PixelRect(0, 0, window.Right - window.Left, window.Bottom - window.Top);
        if (bounds.Right <= 0 || bounds.Bottom <= 0) return;

        // The video HWND keeps its full client size. Reserve only the pixels covered by opaque WPF controls.
        Span<PixelRect> visible = stackalloc PixelRect[overlays.Length];
        int count = 0;
        foreach (var overlay in overlays)
        {
            if (!overlay.IsVisible || overlay.ActualWidth <= 0 || overlay.ActualHeight <= 0 ||
                PresentationSource.FromVisual(overlay) is null) continue;
            Point start = overlay.PointToScreen(new Point());
            Point end = overlay.PointToScreen(new Point(overlay.ActualWidth, overlay.ActualHeight));
            var box = new PixelRect(
                Math.Clamp((int)Math.Round(start.X) - window.Left, 0, bounds.Right),
                Math.Clamp((int)Math.Round(start.Y) - window.Top, 0, bounds.Bottom),
                Math.Clamp((int)Math.Round(end.X) - window.Left, 0, bounds.Right),
                Math.Clamp((int)Math.Round(end.Y) - window.Top, 0, bounds.Bottom));
            if (box.Right > box.Left && box.Bottom > box.Top) visible[count++] = box;
        }
        visible = visible[..count];
        if (visible.SequenceEqual(cutouts) && (count == 0 || bounds == regionBounds)) return;
        if (ApplyRegion(bounds, visible))
        {
            cutouts = visible.ToArray();
            regionBounds = bounds;
        }
    }

    private bool ApplyRegion(PixelRect bounds, ReadOnlySpan<PixelRect> visible)
    {
        if (visible.IsEmpty) return SetWindowRgn(VideoHandle, 0, true) != 0;
        nint region = CreateRectRgn(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
        if (region == 0) return false;
        try
        {
            foreach (var box in visible)
            {
                nint hole = CreateRectRgn(box.Left, box.Top, box.Right, box.Bottom);
                if (hole == 0) return false;
                int result = CombineRgn(region, region, hole, 4); // RGN_DIFF
                DeleteObject(hole);
                if (result == 0) return false;
            }
            if (SetWindowRgn(VideoHandle, region, true) == 0) return false;
            region = 0; // Windows owns the region after a successful call.
            return true;
        }
        finally { if (region != 0) DeleteObject(region); }
    }

    public void ObserveVideoWindow()
    {
        // libmpv owns a child HWND on a separate thread. Limit the mouse hook to that thread.
        var child = GetWindow(VideoHandle, 5); // GW_CHILD
        if (child == 0) return;
        uint thread = GetWindowThreadProcessId(child, out uint process);
        if (thread == 0 || process != Environment.ProcessId || (hook != 0 && thread == videoThread)) return;
        StopObservingVideoWindow();
        videoThread = thread;
        hook = SetWindowsHookEx(7, callback, 0, thread); // WH_MOUSE
    }

    public void StopObservingVideoWindow()
    {
        if (hook != 0) UnhookWindowsHookEx(hook);
        hook = 0;
        lastClick = 0;
    }

    private nint ObserveVideoMouse(int code, nint message, nint data)
    {
        if (code == 0 && message is LeftDown or LeftDoubleClick or RightUp)
        {
            var mouse = Marshal.PtrToStructure<MouseInput>(data);
            if (IsChild(VideoHandle, mouse.Window))
            {
                if (message == RightUp)
                {
                    Dispatcher.BeginInvoke(() => RightClicked?.Invoke());
                    return 1;
                }
                long now = Environment.TickCount64;
                bool doubled = message == LeftDoubleClick || (lastClick != 0 && now - lastClick <= GetDoubleClickTime() &&
                    Math.Abs(mouse.Point.X - lastPoint.X) <= GetSystemMetrics(36) / 2 &&
                    Math.Abs(mouse.Point.Y - lastPoint.Y) <= GetSystemMetrics(37) / 2);
                lastClick = doubled ? 0 : now;
                lastPoint = mouse.Point;
                if (doubled) Dispatcher.BeginInvoke(() => DoubleClicked?.Invoke());
            }
        }
        return CallNextHookEx(0, code, message, data);
    }

    protected override void DestroyWindowCore(HandleRef handle)
    {
        StopObservingVideoWindow();
        VideoHandle = 0;
        cutouts = [];
        DestroyWindow(handle.Handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct ScreenPoint(int X, int Y);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PixelRect(int Left, int Top, int Right, int Bottom);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct MouseInput(ScreenPoint Point, nint Window);

    private delegate nint MouseHook(int code, nint message, nint data);

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindow(int flags, string kind, string title, int style, int x, int y,
        int w, int h, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW")]
    private static extern nint SetWindowsHookEx(int type, MouseHook procedure, nint module, uint thread);
    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("user32.dll")]
    private static extern bool IsChild(nint parent, nint child);
    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out PixelRect bounds);
    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(nint window, nint region, bool redraw);
    [DllImport("gdi32.dll")]
    private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")]
    private static extern int CombineRgn(nint target, nint first, nint second, int mode);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint handle);
}

