using System.Net;
using System.Net.Sockets;
using System.Text;
using Muqi.Domain;
using Muqi.Infrastructure;
using Muqi.SourceHost;

internal static class ProxyChecks
{
    public static async Task RunAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        var previous = HttpClient.DefaultProxy;
        HttpClient.DefaultProxy = new WebProxy($"http://127.0.0.1:{((IPEndPoint)proxy.LocalEndpoint).Port}");
        try
        {
            using var tmdb = new TmdbClient(() => "test-token");
            using var artwork = new ArtworkCache(Path.Combine(Path.GetTempPath(), "muqi-proxy-" + Guid.NewGuid().ToString("N")));
            var source = new MediaSource("proxy", SourceKind.WebDav, LibraryKind.Movie, "WebDAV fixture", "https://proxy-contract.invalid/media/");
            using var dav = new DavSource(source, new Secret("test-user", "test-password"));

            var api = tmdb.SearchAsync(Names.Parse("Example (2024).mp4", LibraryKind.Movie), "Example", timeout.Token);
            await ReceiveConnectAsync(proxy, "api.themoviedb.org:443", timeout.Token);
            try { await api; throw new InvalidOperationException("Expected proxy refusal."); }
            catch (IOException error) when (error.InnerException is HttpRequestException && error.Message.Contains("代理", StringComparison.Ordinal)) { }

            var art = artwork.FetchAsync(new Uri("https://image.tmdb.org/t/p/w500/fixture.jpg"), timeout.Token);
            await ReceiveConnectAsync(proxy, "image.tmdb.org:443", timeout.Token);
            if (await art != null) throw new IOException("Artwork should fall back after proxy refusal.");

            await using var listing = dav.ListAsync("", timeout.Token).GetAsyncEnumerator(timeout.Token);
            var enumerate = listing.MoveNextAsync().AsTask();
            await ReceiveConnectAsync(proxy, "proxy-contract.invalid:443", timeout.Token);
            try { await enumerate; throw new InvalidOperationException("Expected proxy refusal."); }
            catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.ProxyTunnelError) { }
        }
        finally { HttpClient.DefaultProxy = previous; }
    }

    private static async Task ReceiveConnectAsync(TcpListener proxy, string destination, CancellationToken ct)
    {
        using var connection = await proxy.AcceptTcpClientAsync(ct);
        await using var stream = connection.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        var method = await reader.ReadLineAsync(ct);
        if (method != $"CONNECT {destination} HTTP/1.1") throw new IOException("Unexpected proxy route.");
        while (await reader.ReadLineAsync(ct) is { Length: > 0 } header)
            if (header.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Source credentials appeared in the CONNECT headers.");
        await stream.WriteAsync("HTTP/1.1 407 Proxy Authentication Required\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), ct);
    }
}
