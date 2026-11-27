using System.Net;
using System.Text;
using Muqi.Domain;
using Muqi.SourceHost;

internal static class SubtitleChecks
{
    public static async Task RunAsync()
    {
        Check(SubtitleNames.Match("Movie.mkv", "Movie.zh-Hans.forced.sdh.ass") == new SubtitleMatch("zh-Hans", true, true));
        Check(SubtitleNames.Match("Movie.mkv", "Movie.SRT") == new SubtitleMatch(null, false, false));
        Check(SubtitleNames.Match("Movie.mkv", "Movie 2.en.srt") == null);
        Check(SubtitleNames.Match("Movie.mkv", "Movie.en.backup.srt") == null);
        Check(SubtitleNames.Match("Movie.mkv", "Movie.en.mp4") == null);

        var prompt = new SegmentPrompt();
        Check(!prompt.Observe(null, 0, true));
        Check(prompt.Observe("intro", 500, true));
        Check(prompt.Observe("intro", 8499, true));
        Check(!prompt.Observe("intro", 8500, true));
        Check(!prompt.Observe("intro", 9500, true));
        Check(!prompt.Observe(null, 10_000, true));
        Check(prompt.Observe("credits", 12_000, true));
        Check(!prompt.Observe("credits", 12_100, false));
        Check(!prompt.Observe(null, 12_200, true));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var origin = new MediaSource("demo", SourceKind.WebDav, LibraryKind.Movie, "WebDAV fixture", "https://example.invalid/media/");
        var video = new Asset("video", origin.Id, "Movie.mkv", "Movie.mkv", "stat:42:0", 42, 0, null, false,
            Names.Parse("Movie.mkv", LibraryKind.Movie));
        using var remote = new DavSource(origin, null, new Fixture());
        var found = await remote.SubtitlesAsync(video, timeout.Token);
        Check(found.Length == 1 && found[0].Match.Language == "en");
        await using var broker = new MediaBroker(remote, video, true, video.Size, found);
        await broker.StartAsync(timeout.Token);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var subtitle = broker.Subtitles.Single();
        Check(subtitle.Address.EndsWith(".srt", StringComparison.Ordinal));
        Check(await http.GetStringAsync(subtitle.Address, timeout.Token) == Fixture.Content);
        using var unknown = await http.GetAsync(broker.Address + "/sub/9.srt", timeout.Token);
        Check(unknown.StatusCode == HttpStatusCode.NotFound);
        using var invalidToken = await http.GetAsync(new Uri(new Uri(subtitle.Address), "/media/invalid/sub/0.srt"), timeout.Token);
        Check(invalidToken.StatusCode == HttpStatusCode.NotFound);
    }

    private static void Check(bool success)
    {
        if (!success) throw new IOException("Subtitle or segment prompt contract failed.");
    }

    private sealed class Fixture : HttpMessageHandler
    {
        public const string Content = "1\n00:00:00,000 --> 00:00:05,000\nHello\n";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method.Method == "PROPFIND")
            {
                string Entry(string name, long length) => $"""
                    <d:response><d:href>/media/{name}</d:href><d:propstat><d:prop><d:resourcetype/>
                    <d:getcontentlength>{length}</d:getcontentlength></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
                    """;
                var xml = "<d:multistatus xmlns:d=\"DAV:\">" + Entry("Movie.en.srt", Encoding.UTF8.GetByteCount(Content)) +
                    Entry("Movie.en.ass", SubtitleNames.MaxBytes + 1) + Entry("Other.en.srt", 24) + "</d:multistatus>";
                return Task.FromResult(new HttpResponseMessage((HttpStatusCode)207)
                    { Content = new StringContent(xml, Encoding.UTF8, "application/xml") });
            }

            Check(request.RequestUri?.AbsolutePath == "/media/Movie.en.srt");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(Content, Encoding.UTF8, "text/plain") });
        }
    }
}
