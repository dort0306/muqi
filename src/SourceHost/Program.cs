using System.Net.Http;
using System.Xml;
using Muqi.Application;
using Muqi.Domain;
using Muqi.Infrastructure;

namespace Muqi.SourceHost;

internal static class Program
{
    private static async Task<int> Main()
    {
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await using var channel = await HostChannel.ConnectChildAsync("SourceHost", startup.Token);
            var frame = await channel.ReadAsync(startup.Token);
            if (frame.Type != "source") return 2;
            var request = HostChannel.Payload<SourceRequest>(frame);
            using var stopped = new CancellationTokenSource();
            Task monitor = ListenAsync(channel, stopped);
            try { await ExecuteAsync(channel, request, stopped.Token); }
            catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
            catch (Exception e)
            {
                await channel.SendAsync("error", Message(e), startup.Token.IsCancellationRequested
                    ? CancellationToken.None : startup.Token);
            }
            finally
            {
                await stopped.CancelAsync();
                await monitor;
            }
            return 0;
        }
        catch { return 1; }
    }

    private static async Task ListenAsync(HostChannel channel, CancellationTokenSource stopped)
    {
        try { await channel.ReadAsync(stopped.Token); }
        catch (IOException) { }
        catch (OperationCanceledException) { }
        finally { await stopped.CancelAsync(); }
    }

    private static async Task ExecuteAsync(HostChannel channel, SourceRequest request, CancellationToken ct)
    {
        var source = request.Source;
        var secret = WindowsCredentials.Read(source.CredentialRef);
        using DavSource? dav = source.Kind == SourceKind.WebDav ? new(source, secret) : null;
        FileSource? files = dav is null ? new(source, secret) : null;
        if (request.Operation == "scan")
        {
            await foreach (var batch in ScanDirectoriesAsync(dav, files, source.Include, request.IncludedDirectories ?? [], ct))
                await channel.SendAsync("batch", batch, ct);
            await channel.SendAsync("done", true, ct);
            return;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        if (request.Operation == "probe")
        {
            if (request.Asset is { } sample && Names.IsVideo(sample.Name))
            {
                bool? seek = await ProbeReadAsync(dav, files, sample.Path, timeout.Token);
                await channel.SendAsync("probe", new ProbeResult(true, seek, sample.Name), timeout.Token);
                return;
            }
            await foreach (var entry in ListAsync(dav, files, "", timeout.Token))
            {
                if (entry.Directory || entry.Placeholder || !Names.IsVideo(entry.Name)) continue;
                bool? seek = await ProbeReadAsync(dav, files, entry.Path, timeout.Token);
                await channel.SendAsync("probe", new ProbeResult(true, seek, entry.Name), timeout.Token);
                return;
            }
            await channel.SendAsync("probe", new ProbeResult(true, null, null), timeout.Token);
            return;
        }
        var asset = request.Asset ?? throw new IOException("缺少媒体文件。");
        if (asset.SourceId != source.Id || !Names.IsVideo(asset.Name)) throw new IOException("媒体文件未经授权。");
        if (request.Operation == "download" && dav != null && request.Destination is { } destination)
        {
            await DownloadAsync(dav, asset, destination, ct);
            await channel.SendAsync("downloaded", true, ct);
            return;
        }
        if (request.Operation == "sidecar" && files != null)
        {
            await channel.SendAsync("sidecar", Sidecar.Read(files, asset), timeout.Token);
            return;
        }
        bool thumbnail = request.Operation == "thumbnail";
        if (!thumbnail && request.Operation != "open") throw new IOException("未知媒体源操作。");
        if (dav != null)
        {
            var (seek, size) = await dav.ProbeAsync(asset.Path, asset, timeout.Token);
            var subtitles = thumbnail ? [] : await dav.SubtitlesAsync(asset, timeout.Token);
            await using var broker = new MediaBroker(dav, asset, seek, size, subtitles);
            await broker.StartAsync(timeout.Token);
            await channel.SendAsync("lease", new MediaLease(broker.Address, size, seek, asset.Version, broker.Subtitles), timeout.Token);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
        else
        {
            string local = files!.Resolve(asset.Path, asset.Placeholder);
            var info = new FileInfo(local);
            if (info.Length != asset.Size || new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds() != asset.Modified)
                throw new IOException("媒体已改变，请重新扫描后播放。");
            await using var handle = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.Asynchronous);
            string version = await FileVersionAsync(handle, asset, timeout.Token);
            await channel.SendAsync("lease", new MediaLease(local, handle.Length, handle.CanSeek, version,
                thumbnail ? null : files.Subtitles(local)), timeout.Token);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
    }

    private static async Task<string> FileVersionAsync(FileStream file, Asset asset, CancellationToken ct)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        int window = (int)Math.Min(1024 * 1024, file.Length);
        byte[] bytes = new byte[window];
        await file.ReadExactlyAsync(bytes, ct);
        hash.AppendData(bytes);
        if (file.Length > window)
        {
            file.Seek(file.Length - window, SeekOrigin.Begin);
            await file.ReadExactlyAsync(bytes, ct);
            hash.AppendData(bytes);
        }
        return FormattableString.Invariant($"sample:{asset.Size}:{asset.Modified}:{Convert.ToHexString(hash.GetHashAndReset())}");
    }

    private static async Task<bool?> ProbeReadAsync(DavSource? dav, FileSource? files, string path, CancellationToken ct)
    {
        if (dav != null) return (await dav.ProbeAsync(path, null, ct)).Seek;
        await using var stream = new FileStream(files!.Resolve(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            4096, FileOptions.Asynchronous);
        if (stream.Length > 0)
        {
            stream.Seek(stream.Length - 1, SeekOrigin.Begin);
            await stream.ReadExactlyAsync(new byte[1], ct);
        }
        return stream.CanSeek;
    }

    private static async Task DownloadAsync(DavSource dav, Asset asset, string destination, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(destination) || destination.StartsWith(@"\\", StringComparison.Ordinal) ||
            !Names.IsVideo(Path.GetFileName(destination)) || File.Exists(destination))
            throw new IOException("请选择本地磁盘上尚不存在的视频文件名。");
        string directory = Path.GetDirectoryName(destination)!;
        string volume = Path.GetPathRoot(directory)!;
        string temporary = Path.Combine(directory, ".muqi-" + Guid.NewGuid().ToString("N") + ".part");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await dav.OpenAsync(asset.Path, null, asset, deadline.Token);
        if (response.StatusCode != System.Net.HttpStatusCode.OK ||
            response.Content.Headers.ContentLength is not long size || size <= 0 || (asset.Size >= 0 && size != asset.Size))
            throw new IOException("无法确认完整长度，请重新扫描该文件。");
        if (new DriveInfo(volume).AvailableFreeSpace < size) throw new IOException("磁盘可用空间不足。");
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var input = await response.Content.ReadAsStreamAsync(deadline.Token))
            {
                byte[] buffer = new byte[65536];
                long copied = 0;
                while (true)
                {
                    deadline.CancelAfter(TimeSpan.FromSeconds(30));
                    int bytes = await input.ReadAsync(buffer, deadline.Token);
                    if (bytes == 0) break;
                    copied += bytes;
                    if (copied > size) throw new IOException("服务器返回了超出预期的数据。");
                    await output.WriteAsync(buffer.AsMemory(0, bytes), deadline.Token);
                }
                if (copied != size) throw new IOException("下载不完整。");
                await output.FlushAsync(deadline.Token);
            }
            File.Move(temporary, destination);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static async IAsyncEnumerable<DirectoryBatch> ScanDirectoriesAsync(DavSource? dav, FileSource? files,
        ScanIncludes includes, string[] overrides, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var comparer = dav is null ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var included = overrides.ToHashSet(comparer);
        HashSet<string> queued = new(comparer) { "" };
        Queue<(string Path, string? Ignore)> pending = new();
        pending.Enqueue(("", null));
        while (pending.TryDequeue(out var directory))
        {
            ct.ThrowIfCancellationRequested();
            var (path, ignore) = directory;
            if (ignore != null)
            {
                yield return new(path, [], false, IgnoreReason: ignore);
                continue;
            }
            List<MediaEntry> entries = [];
            long listingBytes = 0;
            string? error = null;
            try
            {
                // Check the entire listing before publishing entries. A hidden marker can be its last item.
                await foreach (var entry in ListAsync(dav, files, path, ct))
                {
                    if (!entry.Directory && entry.Name.Equals(".nomedia", StringComparison.OrdinalIgnoreCase))
                    {
                        ignore = ".nomedia";
                        break;
                    }
                    if (!entry.Directory && !Names.IsVideo(entry.Name)) continue;
                    listingBytes += 128L + 2L * (entry.Path.Length + entry.Name.Length + (entry.ETag?.Length ?? 0));
                    if (entries.Count == 50_000 || listingBytes > 64 * 1024 * 1024)
                        throw new IOException("目录中的候选文件及子目录过多。");
                    entries.Add(entry);
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or UnauthorizedAccessException or HttpRequestException or XmlException or OperationCanceledException)
            {
                error = Message(e);
            }
            if (error != null || ignore != null)
            {
                yield return new(path, [], false, error, ignore);
                continue;
            }

            List<MediaEntry> batch = [];
            int chars = 0;
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.Directory)
                {
                    if (entry.Name.Equals("sample", StringComparison.OrdinalIgnoreCase) || !queued.Add(entry.Path)) continue;
                    string? reason = null;
                    if (!included.Contains(entry.Path))
                    {
                        if (!includes.HasFlag(ScanIncludes.Extras) && entry.Name.Equals("Extras", StringComparison.OrdinalIgnoreCase))
                            reason = "Extras";
                        if (!includes.HasFlag(ScanIncludes.Specials) && entry.Name.Equals("Specials", StringComparison.OrdinalIgnoreCase))
                            reason = "Specials";
                    }
                    pending.Enqueue((entry.Path, reason));
                    continue;
                }
                int entryChars = entry.Path.Length + entry.Name.Length + (entry.ETag?.Length ?? 0);
                if (batch.Count == 16 || (batch.Count > 0 && chars + entryChars > 100_000))
                {
                    yield return new(path, batch.ToArray(), false);
                    batch.Clear();
                    chars = 0;
                }
                batch.Add(!includes.HasFlag(ScanIncludes.BonusFiles) && Names.IsBonusVideo(entry.Name)
                    ? entry with { IgnoreReason = "原盘附加视频" } : entry);
                chars += entryChars;
            }
            yield return new(path, batch.ToArray(), true);
        }
    }

    private static async IAsyncEnumerable<MediaEntry> ListAsync(DavSource? dav, FileSource? files, string path,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        if (dav != null)
        {
            await foreach (var entry in dav.ListAsync(path, ct)) yield return entry;
        }
        else
        {
            foreach (var entry in files!.List(path))
            {
                ct.ThrowIfCancellationRequested();
                yield return entry;
            }
        }
    }

    private static string Message(Exception e) => e switch
    {
        FileNotFoundException or DirectoryNotFoundException => "目录或文件不可用。",
        UnauthorizedAccessException => "没有权限读取此目录或文件。",
        HttpRequestException network => HttpTransport.Explain(network, " WebDAV"),
        XmlException => "服务器返回的 XML 无法安全读取。",
        OperationCanceledException => "媒体源响应超时。",
        IOException when e.GetType() == typeof(IOException) && e.HResult == unchecked((int)0x80131620) => e.Message,
        _ => "无法访问媒体源，请检查连接和权限。"
    };
}

