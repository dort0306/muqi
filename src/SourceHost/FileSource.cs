using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Muqi.Application;
using Muqi.Domain;
using Muqi.Infrastructure;

namespace Muqi.SourceHost;

internal sealed class FileSource
{
    private readonly string root;
    private const FileAttributes Recall = FileAttributes.Offline | (FileAttributes)0x400000 | (FileAttributes)0x40000;
    public FileSource(MediaSource source, Secret? secret)
    {
        root = SourcePaths.FileRoot(source.Root, source.Kind == SourceKind.Smb);
        if (source.Kind != SourceKind.Smb || secret is null) return;
        string share = @"\\" + string.Join('\\', root.Split('\\', StringSplitOptions.RemoveEmptyEntries).Take(2));
        var resource = new NetworkResource { Type = 1, RemoteName = share };
        int status = AddConnection(ref resource, secret.Password, secret.User, 4);
        if (status == 1219) throw new IOException("Windows 已使用不同身份连接此服务器。请使用相同账号或手动退出冲突的 SMB 会话。");
        if (status != 0) throw new IOException(status is 86 or 1326
            ? "SMB 用户名或密码无效。" : $"无法连接 SMB 共享（Windows 错误 {status}）。");
    }

    public string Resolve(string relative, bool allowPlaceholder = false)
    {
        string path = SourcePaths.FileChild(root, relative);
        for (string? current = path; current != null; current = Path.GetDirectoryName(current))
        {
            var attributes = File.GetAttributes(current);
            if (attributes.HasFlag(FileAttributes.ReparsePoint) &&
                !(allowPlaceholder && current == path && (attributes & Recall) != 0 &&
                  new FileInfo(current).LinkTarget is null))
                throw new IOException("路径包含未授权的重解析点或符号链接。");
        }
        return path;
    }

    public IEnumerable<MediaEntry> List(string relative)
    {
        string path = Resolve(relative);
        foreach (var file in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            var flags = file.Attributes;
            bool folder = flags.HasFlag(FileAttributes.Directory);
            if (!folder && file.Name.Equals(".nomedia", StringComparison.OrdinalIgnoreCase))
            {
                yield return new(Path.GetRelativePath(root, file.FullName), file.Name, 0, 0, null, null);
                continue;
            }
            bool placeholder = (flags & Recall) != 0;
            if ((flags & (FileAttributes.Hidden | FileAttributes.System)) != 0 ||
                (flags.HasFlag(FileAttributes.ReparsePoint) && (folder || !placeholder || file.LinkTarget != null))) continue;
            string name = file.Name;
            if (folder && name.Equals("sample", StringComparison.OrdinalIgnoreCase)) continue;
            var location = Path.GetRelativePath(root, file.FullName);
            string? identity = folder || placeholder || !Names.IsVideo(name) ? null : Identity(file.FullName);
            yield return new(location, name, file is FileInfo info ? info.Length : 0,
                new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeMilliseconds(), identity, null, folder, placeholder);
        }
    }

    public SubtitleFile[] Subtitles(string path)
    {
        try
        {
            return new DirectoryInfo(Path.GetDirectoryName(path)!).EnumerateFiles()
                .Select(file => (File: file, Match: SubtitleNames.Match(Path.GetFileName(path), file.Name)))
                .Where(entry => entry.Match != null &&
                    (entry.File.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System | Recall)) == 0 &&
                    entry.File.Length is > 0 and <= SubtitleNames.MaxBytes)
                .Take(SubtitleNames.MaxTracks)
                .OrderBy(entry => entry.File.Name, StringComparer.OrdinalIgnoreCase)
                .Select(entry => new SubtitleFile(entry.File.FullName, entry.File.Name, entry.Match!)).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }

    private static string? Identity(string path)
    {
        using var handle = CreateFile(path, 0x80, 7, 0, 3, 0x00200000, 0);
        if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, 18, out var id, Marshal.SizeOf<FileId>())) return null;
        return id.High == 0 && id.Low == 0 ? null : $"id:{id.Volume:x16}:{id.High:x16}{id.Low:x16}";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileId { public ulong Volume, Low, High; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetworkResource
    {
        public int Scope, Type, DisplayType, Usage;
        public string? LocalName, RemoteName, Comment, Provider;
    }
    [DllImport("mpr.dll", EntryPoint = "WNetAddConnection2W", CharSet = CharSet.Unicode)]
    private static extern int AddConnection(ref NetworkResource resource, string password, string user, int flags);
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string path, int access, int sharing, nint security, int creation, int flags, nint template);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out FileId id, int size);
}

