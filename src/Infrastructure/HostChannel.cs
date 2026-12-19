using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Muqi.Application;

namespace Muqi.Infrastructure;

public sealed class HostChannel(Stream stream) : IAsyncDisposable
{
    private const int Limit = 1_048_576;
    private readonly SemaphoreSlim writes = new(1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task SendAsync<T>(string type, T data, CancellationToken ct)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new { type, data }, Json);
        if (payload.Length > Limit) throw new IOException("宿主消息超过限制。");
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(header, ct).ConfigureAwait(false);
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally { writes.Release(); }
    }

    public async Task<Frame> ReadAsync(CancellationToken ct)
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        int size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size is < 1 or > Limit) throw new IOException("宿主消息长度无效。");
        byte[] bytes = new byte[size];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<Frame>(bytes, Json) ?? throw new IOException("宿主消息无效。");
    }

    public static T Payload<T>(Frame frame) => frame.Data.Deserialize<T>(Json) ?? throw new IOException("宿主数据无效。");
    public async ValueTask DisposeAsync() => await stream.DisposeAsync().ConfigureAwait(false);

    public static async Task<HostChannel> ConnectChildAsync(string role, CancellationToken ct)
    {
        string name = Environment.GetEnvironmentVariable("MUQI_PIPE") ?? throw new IOException("缺少宿主管道。");
        string nonce = Environment.GetEnvironmentVariable("MUQI_NONCE") ?? throw new IOException("缺少宿主会话。");
        Environment.SetEnvironmentVariable("MUQI_PIPE", null);
        Environment.SetEnvironmentVariable("MUQI_NONCE", null);
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var channel = new HostChannel(pipe);
        try
        {
            await pipe.ConnectAsync(ct).ConfigureAwait(false);
            await channel.SendAsync("hello", new HostHello(1, role, nonce), ct).ConfigureAwait(false);
            return channel;
        }
        catch { await channel.DisposeAsync().ConfigureAwait(false); throw; }
    }
}

public sealed class ChildHost : IAsyncDisposable
{
    private readonly Process process;
    private readonly SafeFileHandle job;
    private int disposed;
    public HostChannel Channel { get; }
    public int ProcessId => process.Id;
    public Task WaitForExitAsync(CancellationToken ct) => process.WaitForExitAsync(ct);

    private ChildHost(Process process, SafeFileHandle job, HostChannel channel) =>
        (this.process, this.job, Channel) = (process, job, channel);

    public static async Task<ChildHost> StartAsync(string role, CancellationToken ct)
    {
        string name = "Muqi-" + Guid.NewGuid().ToString("N");
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var channel = new HostChannel(pipe);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        string hostName = role == "SourceHost" ? "媒体源宿主" : "播放宿主";
        Process? child = null;
        SafeFileHandle? job = null;
        try
        {
            var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Muqi." + role + ".exe"))
                { UseShellExecute = false, CreateNoWindow = true };
            if (role == "PlayerHost")
            {
                // Native HTTP readers only access the loopback media lease.
                info.Environment.Remove("HTTP_PROXY");
                info.Environment.Remove("HTTPS_PROXY");
                info.Environment.Remove("ALL_PROXY");
                info.Environment["NO_PROXY"] = "127.0.0.1,localhost,::1";
            }
            info.Environment["MUQI_PIPE"] = name;
            info.Environment["MUQI_NONCE"] = nonce;
            job = CreateJobObject(0, null);
            var limits = new JobLimits { Flags = 0x2000 | 0x8, ActiveProcesses = 1 };
            if (job.IsInvalid || !SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<JobLimits>()))
                throw new IOException("无法创建宿主作业。");
            child = Process.Start(info) ?? throw new IOException("无法启动宿主。");
            if (!AssignProcessToJobObject(job, child.SafeHandle)) throw new IOException("无法绑定宿主生命周期。");
            Task connected = pipe.WaitForConnectionAsync(timeout.Token);
            Task exited = child.WaitForExitAsync(timeout.Token);
            await Task.WhenAny(connected, exited).ConfigureAwait(false);
            if (exited.IsCompletedSuccessfully && !connected.IsCompletedSuccessfully)
            {
                ct.ThrowIfCancellationRequested();
                string runtime = role == "SourceHost" ? ".NET 10 ASP.NET Core Runtime (x64)" : ".NET 10 Desktop Runtime (x64)";
                throw new IOException($"{hostName}在连接前退出（退出码 0x{child.ExitCode:X8}）。请检查程序文件及 {runtime}。");
            }
            await connected.ConfigureAwait(false);
            var frame = await channel.ReadAsync(timeout.Token).ConfigureAwait(false);
            var hello = HostChannel.Payload<HostHello>(frame);
            if (frame.Type != "hello" || hello.Version != 1 || hello.Role != role || hello.Nonce != nonce)
                throw new IOException("宿主身份或协议版本无效。");
            return new(child, job, channel);
        }
        catch (Exception error)
        {
            job?.Dispose();
            if (child != null)
            {
                try { if (!child.HasExited) child.Kill(); } catch (InvalidOperationException) { }
                child.Dispose();
            }
            await channel.DisposeAsync().ConfigureAwait(false);
            if (error is OperationCanceledException && !ct.IsCancellationRequested)
                throw new IOException($"{hostName}启动超时。", error);
            throw;
        }
        finally { await timeout.CancelAsync().ConfigureAwait(false); }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try
        {
            await Channel.DisposeAsync().ConfigureAwait(false);
            using var graceful = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            try
            {
                await process.WaitForExitAsync(graceful.Token).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) { }
            job.Dispose();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        finally
        {
            job.Dispose();
            process.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public long PerProcess, PerJob;
        public uint Flags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority, Scheduling;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcess, PeakJob;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObject(nint attributes, string? name);
    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref JobLimits info, int size);
    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}

