using System.IO;
using Muqi.Application;
using Muqi.Domain;

namespace Muqi.PlayerHost;

internal static class ThumbnailCapture
{
    public const int MaxJpegBytes = 512 * 1024;

    public static byte[]? Take(ThumbnailRequest request, CancellationToken ct, long? position = null)
    {
        if (ct.IsCancellationRequested) return null;
        string address = request.Lease.Address;
        bool network = Uri.TryCreate(address, UriKind.Absolute, out var url) && url.Scheme == "http" &&
            url.Host == "127.0.0.1" && url.AbsolutePath.StartsWith("/media/", StringComparison.Ordinal) &&
            url.UserInfo.Length == 0 && url.Query.Length == 0 && url.Fragment.Length == 0;
        if (!network && (!Path.IsPathFullyQualified(address) || !Names.IsVideo(Path.GetFileName(address)))) return null;

        DirectoryInfo? scratch = null;
        try
        {
            scratch = Directory.CreateTempSubdirectory("muqi-frame-");
            using var engine = new Mpv(request.NativeLibrary, 0, network, scratch.FullName, request.Lease.Seekable, position);
            if (!engine.Command("loadfile", address, "replace")) return null;
            while (!ct.IsCancellationRequested)
            {
                if (engine.NextEvent().Id == 7)
                {
                    var frame = scratch.EnumerateFiles("*.jpg").FirstOrDefault();
                    if (frame is { Length: > 0 and <= MaxJpegBytes }) return File.ReadAllBytes(frame.FullName);
                    return null;
                }
                ct.WaitHandle.WaitOne(20);
            }
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
        finally
        {
            try { scratch?.Delete(recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
