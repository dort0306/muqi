using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace Muqi.PlayerHost;

internal sealed class Mpv : IDisposable
{
    private readonly nint library;
    private nint handle;
    private readonly Option setProperty;
    private readonly GetString get;
    private readonly Free free;
    private readonly CommandNative command;
    private readonly AsyncCommand asyncCommand;
    private readonly WaitEvent wait;
    private readonly Destroy destroy;

    public Mpv(string? chosen, nint window, bool network, string? frameDirectory = null, bool seekFrame = false,
        long? framePosition = null)
    {
        string path = chosen ?? Path.Combine(AppContext.BaseDirectory, "libmpv-2.dll");
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
            throw new IOException("找不到 libmpv-2.dll。请在媒体库设置中选择 Windows x64 版 DLL。");
        if (!NativeLibrary.TryLoad(path, typeof(Mpv).Assembly,
                DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32, out library))
            throw new IOException("无法加载 libmpv，请检查 x64 架构及其运行依赖。");
        try
        {
            destroy = Bind<Destroy>("mpv_terminate_destroy");
            var version = Bind<Version>("mpv_client_api_version")();
            if (version >> 16 != 2) throw new IOException("libmpv 客户端 API 主版本必须为 2。");
            handle = Bind<Create>("mpv_create")();
            if (handle == 0) throw new IOException("无法创建 libmpv 上下文。");
            var option = Bind<Option>("mpv_set_option_string");
            setProperty = Bind<Option>("mpv_set_property_string");
            get = Bind<GetString>("mpv_get_property_string");
            free = Bind<Free>("mpv_free");
            command = Bind<CommandNative>("mpv_command");
            asyncCommand = Bind<AsyncCommand>("mpv_command_async");
            wait = Bind<WaitEvent>("mpv_wait_event");

            void SetOption(string key, string value)
            {
                if (option(handle, key, value) < 0) throw new IOException($"libmpv 构建缺少所需选项 {key}。");
            }
            SetOption("config", "no");
            SetOption("load-scripts", "no");
            SetOption("load-auto-profiles", "no");
            SetOption("load-unsafe-playlists", "no");
            SetOption("access-references", "no");
            SetOption("input-default-bindings", "no");
            SetOption("input-vo-keyboard", "no");
            SetOption("osc", "no");
            SetOption("terminal", "no");
            SetOption("idle", "yes");
            SetOption("keep-open", frameDirectory == null ? "yes" : "no");
            SetOption("sub-auto", "no");
            SetOption("audio-file-auto", "no");
            SetOption("audio-spdif", "");
            SetOption("volume-max", "100");
            SetOption("autoload-files", "no");
            SetOption("ytdl", "no");
            string protocol = network ? "protocol_whitelist=%8%http,tcp" : "protocol_whitelist=file";
            SetOption("demuxer-lavf-o", protocol);
            if (network) SetOption("stream-lavf-o", protocol);
            SetOption("vid", "auto");
            if (frameDirectory == null)
            {
                SetOption("hwdec", "d3d11va");
                SetOption("gpu-api", "d3d11");
                SetOption("vo", "gpu");
                SetOption("cache-secs", "20");
                SetOption("demuxer-max-bytes", "100MiB");
                SetOption("demuxer-max-back-bytes", "24MiB");
                SetOption("wid", window.ToInt64().ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                SetOption("hwdec", "no");
                SetOption("aid", "no");
                SetOption("sid", "no");
                SetOption("frames", "1");
                SetOption("vo", "image");
                SetOption("vo-image-format", "jpg");
                SetOption("vo-image-jpeg-quality", "82");
                SetOption("vo-image-outdir", frameDirectory);
                SetOption("vf", "lavfi=[scale=480:270:force_original_aspect_ratio=decrease:force_divisible_by=2]");
                SetOption("cache-secs", "1");
                SetOption("demuxer-max-bytes", "8MiB");
                SetOption("demuxer-max-back-bytes", "0");
                if (seekFrame)
                {
                    SetOption("start", framePosition.HasValue
                        ? (framePosition.Value / 1000.0).ToString(CultureInfo.InvariantCulture) : "15%");
                    SetOption("hr-seek", "yes");
                }
            }
            if (Bind<Initialize>("mpv_initialize")(handle) < 0)
                throw new IOException("libmpv 初始化失败，请检查显卡驱动和 DLL。");
        }
        catch
        {
            if (handle != 0) destroy!(handle);
            NativeLibrary.Free(library);
            throw;
        }
    }

    public bool Set(string name, string value) => setProperty(handle, name, value) >= 0;
    public string? Get(string name)
    {
        nint value = get(handle, name);
        if (value == 0) return null;
        try { return Marshal.PtrToStringUTF8(value); }
        finally { free(value); }
    }
    public bool Flag(string name) => Get(name) == "yes";
    public double Number(string name) =>
        double.TryParse(Get(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value : 0;
    public long Milliseconds(string name) => (long)Math.Clamp(Number(name) * 1000, 0, 1e14);

    public bool Command(params string[] values) => Invoke(values, false);
    public bool ShowDanmu(string frame, int width) =>
        Command("osd-overlay", "1", "ass-events", frame, width.ToString(CultureInfo.InvariantCulture), "720");
    public bool HideDanmu() => Command("osd-overlay", "1", "none", "");
    public bool QueueCommand(params string[] values) => Invoke(values, true);

    private bool Invoke(string[] values, bool queued)
    {
        var args = new nint[values.Length + 1];
        try
        {
            for (int i = 0; i < values.Length; i++) args[i] = Marshal.StringToCoTaskMemUTF8(values[i]);
            return (queued ? asyncCommand(handle, 0, args) : command(handle, args)) >= 0;
        }
        finally { foreach (nint arg in args) Marshal.FreeCoTaskMem(arg); }
    }

    public (int Id, int Reason) NextEvent()
    {
        var next = Marshal.PtrToStructure<NativeEvent>(wait(handle, 0));
        return (next.Id, next.Id == 7 && next.Data != 0 ? Marshal.ReadInt32(next.Data) : -1);
    }

    public void Dispose()
    {
        destroy(handle);
        handle = 0;
        NativeLibrary.Free(library);
    }

    private T Bind<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeEvent { public int Id, Error; public ulong Reply; public nint Data; }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint Version();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint Create();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Initialize(nint mpv);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Option(nint mpv,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string key, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint GetString(nint mpv, [MarshalAs(UnmanagedType.LPUTF8Str)] string key);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Free(nint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CommandNative(nint mpv, [In] nint[] args);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AsyncCommand(nint mpv, ulong reply, [In] nint[] args);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint WaitEvent(nint mpv, double timeout);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Destroy(nint mpv);
}

