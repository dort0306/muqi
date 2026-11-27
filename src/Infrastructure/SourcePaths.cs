namespace Muqi.Infrastructure;

public static class SourcePaths
{
    public static Uri DavRoot(string value)
    {
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new ArgumentException("请输入不含账号、查询参数或片段的 HTTPS WebDAV 目录。");
        ValidateParts(RawPath(uri.OriginalString));
        return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
    }

    public static Uri DavChild(Uri root, Uri directory, string href)
    {
        if (href.IndexOfAny(['\\', '?', '#']) >= 0 || href.StartsWith("//", StringComparison.Ordinal))
            throw new IOException("WebDAV 返回了无效路径。");
        ValidateParts(RawPath(href));
        if (!Uri.TryCreate(directory, href, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length > 0 || uri.Port != root.Port ||
            !string.Equals(uri.IdnHost, root.IdnHost, StringComparison.OrdinalIgnoreCase))
            throw new IOException("WebDAV 返回了授权域之外的地址。");
        var rootPath = Uri.UnescapeDataString(root.AbsolutePath);
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        if (!path.StartsWith(rootPath, StringComparison.Ordinal) && path != rootPath.TrimEnd('/'))
            throw new IOException("WebDAV 返回了授权目录之外的地址。");
        return uri;
    }

    private static string RawPath(string value)
    {
        int scheme = value.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0) return value;
        int start = value.IndexOf('/', scheme + 3);
        return start < 0 ? "/" : value[start..];
    }

    private static void ValidateParts(string path)
    {
        foreach (string segment in path.Split('/'))
        {
            string decoded = Uri.UnescapeDataString(segment);
            if (decoded is "." or ".." || decoded.IndexOfAny(['/', '\\', '\0']) >= 0)
                throw new IOException("目录路径包含无效的转义或相对段。");
        }
    }

    public static string FileRoot(string raw, bool smb)
    {
        string path = raw.Trim();
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal) && path.Length >= 7 &&
            char.IsAsciiLetter(path[4]) && path[5] == ':' && path[6] == '\\') path = path[4..];
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.AsSpan(2).Contains(':'))
            throw new ArgumentException("请输入绝对盘符路径或 UNC 路径。");
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (smb && (!path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.Split('\\', StringSplitOptions.RemoveEmptyEntries).Length < 2))
            throw new ArgumentException("请输入包含服务器名和共享名的 UNC 路径。");
        return path;
    }

    public static string FileChild(string root, string relative)
    {
        if (relative.Length == 0) return root;
        if (Path.IsPathRooted(relative) || relative.Split('/', '\\').Any(x => x is "" or "." or ".." || x.Contains(':')))
            throw new IOException("媒体路径超出授权目录。");
        string path = Path.GetFullPath(Path.Combine(root, relative));
        string prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new IOException("媒体路径超出授权目录。");
        return path;
    }
}

