using System.Xml;
using System.Xml.Linq;
using Muqi.Domain;

namespace Muqi.SourceHost;

internal static class Sidecar
{
    public static Dictionary<string, string> Read(FileSource source, Asset asset)
    {
        Dictionary<string, string> fields = [];
        string sidecar = Path.ChangeExtension(asset.Path, ".nfo");
        try
        {
            string path = source.Resolve(sidecar);
            var info = new FileInfo(path);
            if (info.Length > 2 * 1024 * 1024) return fields;
            using var input = info.OpenRead();
            using var reader = XmlReader.Create(input, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 2 * 1024 * 1024
            });
            var doc = XElement.Load(reader);
            foreach (string key in new[] { "title", "originaltitle", "year", "plot" })
                if (doc.Element(key)?.Value.Trim() is { Length: > 0 } value)
                    fields[key] = value[..Math.Min(value.Length, 8192)];
        }
        catch (Exception error) when (error is IOException or XmlException or UnauthorizedAccessException) { }
        return fields;
    }
}

