using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Muqi.Application;
using Muqi.Domain;
using Muqi.Infrastructure;
using Muqi.SourceHost;

var tests = new List<(string Name, Func<Task> Run)>
{
    ("MAT-01/02 AC05 filename parsing", () => { Naming(); return Task.CompletedTask; }),
    ("RES-04/06 AC06/10 watch tracking", () => { Watch(); return Task.CompletedTask; }),
    ("DAT-03 SCN-04 RES-03 SKP-01 AC04/06/07/09 SQLite", () => { Persistence(); return Task.CompletedTask; }),
    ("SRC-07 SEC-05 AC03/13 paths", () => { Paths(); return Task.CompletedTask; }),
    ("SRC-06/08 AC03 WebDAV statuses and probe", DavParsing),
    ("API-05 SEC-01 AC03/13 100 broker byte ranges", Broker),
    ("API-01/02/08 AC01 source host process", SourceProcess),
    ("MET-01/03/05/06 DAT-06 AC11/16 metadata, artwork and migration", MetadataChecks.RunAsync),
    ("SEC-03 AC03/11 system proxy routing", ProxyChecks.RunAsync),
    ("PLY-05/07 SKP-04/06 AC08/09 subtitle discovery and timed prompt", SubtitleChecks.RunAsync)
};
string? native = Environment.GetEnvironmentVariable("MUQI_TEST_MPV_DLL");
string? video = Environment.GetEnvironmentVariable("MUQI_TEST_VIDEO");
if (native is { Length: > 0 } && video is { Length: > 0 })
    tests.Add(("PLY-01/08 AC01/03/06 actual libmpv local and broker playback", () => NativePlayer(native, video)));

int failed = 0;
foreach (var (name, run) in tests)
{
    try { await run(); Console.WriteLine("PASS " + name); }
    catch (Exception error) { failed++; Console.Error.WriteLine($"FAIL {name}: {error}"); }
}
Console.WriteLine($"{tests.Count - failed}/{tests.Count} passed");
return failed == 0 ? 0 : 1;

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"Expected {expected}, received {actual}.");
}

static void Reject<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
}

static void Naming()
{
    var movie = Names.Parse("1917 (2019) 1080p.mkv", LibraryKind.Movie);
    Equal("1917", movie.Title);
    Equal(2019, movie.Year);
    Equal("1080p", movie.Quality);
    Equal(123, Names.Parse("Example (2024) {tmdb-123}.mkv", LibraryKind.Movie).Tmdb);
    Equal("2,3,4", string.Join(',', Names.Parse("Show.S01E02-E04.mkv", LibraryKind.Tv).Episodes));
    Equal("2,4", string.Join(',', Names.Parse("Show.S01E02E04.mkv", LibraryKind.Tv).Episodes));
    Equal(2, Names.Parse("Show.1x02.mkv", LibraryKind.Tv).Episodes.Single());
    Equal(0, Names.Parse("Show.S00E01.mkv", LibraryKind.Tv).Season);
    Equal("剧集", Names.Parse("剧集/Season 01/S01E01.mkv", LibraryKind.Tv).Title);
    Equal(true, Names.Parse("Show.S01E02-E22.mkv", LibraryKind.Tv).NeedsReview);
    Equal(true, Names.Parse("Anime - 012 [1080p].mkv", LibraryKind.Tv).NeedsReview);
    Equal(true, Names.Parse("2024-01-03 News.mkv", LibraryKind.Movie).NeedsReview);
    Equal("Film", Names.Parse("Film.Directors.Cut.2020.mkv", LibraryKind.Movie).Title);
    Equal(false, Names.IsVideo("Film.sample.mp4"));
    Equal(1d, Matching.Similarity("Ｍｙ Ｆｉｌｍ", "my.film"));
}

static void Watch()
{
    Equal(1_197_000L, new Progress(1_200_000, 2_000_000, false, 0).Resume);
    Equal(0L, new Progress(29_999, 2_000_000, false, 0).Resume);
    Equal(0L, new Progress(110_000, 120_000, false, 0).Resume);
    WatchTracker skip = new();
    skip.Sample(5_000, 50_000, 0, 1);
    skip.Interrupt();
    skip.Sample(49_500, 50_000, 250, 1);
    Equal(false, skip.FinishNaturally());
    WatchTracker played = new();
    for (int n = 46_000; n < 50_000; n += 250) played.Sample(n, 50_000, n, 1);
    Equal(true, played.FinishNaturally());
    WatchTracker longWatch = new();
    for (int n = 30_000; n <= 116_000; n += 250) longWatch.Sample(n, 120_000, n, 1);
    Equal(true, longWatch.Completed);
}

static string Scratch()
{
    var path = Path.Combine(Path.GetTempPath(), "muqi-contract-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(path);
    return path;
}

static void Persistence()
{
    string dir = Scratch();
    try
    {
        string dbPath = Path.Combine(dir, "library.db");
        var clock = new AdjustableClock();
        var source = new MediaSource(Guid.NewGuid().ToString(), SourceKind.Local, LibraryKind.Movie, "测试", dir);
        var entry = new MediaEntry("电影 (2020).mkv", "电影 (2020).mkv", 100, 1, "stable", null);
        using (var db = new LibraryStore(dbPath, clock))
        {
            db.SaveSource(source);
            foreach (string run in new[] { "one", "two", "three" })
            {
                db.BeginScan(source.Id, run);
                db.Index(source, run, new DirectoryBatch("", [entry], true));
                db.EndScan(source.Id, run, "Completed", [""]);
            }
            var asset = db.ConfirmVersion(db.Assets("电影").Single(), "sample:original");
            db.BeginPlayback(asset, "current");
            Equal(false, db.SavePlayback(asset, new("older", 10, "Playing", 0, 2_000_000, true, false, true)));
            Equal(true, db.SavePlayback(asset, new("current", 1, "Playing", 1_200_000, 2_000_000, true, false, true)));
            Equal(false, db.SavePlayback(asset, new("current", 1, "Playing", 1, 2_000_000, true, false, true)));
            Equal(true, db.SavePlayback(asset, new("current", 2, "Paused", 300_000, 2_000_000, true, false, true)));
            Equal(300_000L, db.GetProgress(asset)!.Position);
            Equal(true, db.SavePlayback(asset, new("current", 3, "Opening", 0, 0, false, false, true)));
            Equal(300_000L, db.GetProgress(asset)!.Position);
            db.PutSegment(asset, new("marker", SegmentKind.Intro, 60_000, 150_000, true, "Manual"));
            db.PutSegment(asset, new("marker", SegmentKind.Intro, 60_000, 150_000, false, "Disabled"));
            Equal("Disabled", db.Segments(asset).Single().Origin);
            db.AttachSidecar(asset, "旁车标题", "本地简介");
            Equal("旁车标题", db.Assets().Single().Title);
            db.Correct(asset, "锁定标题", "简介", null);
            Equal(false, db.SaveScrapedMetadata(asset, new(42, "覆盖", "覆盖", null, "无法覆盖")));
            db.Index(source, "move", new DirectoryBatch("", [entry with { Path = "移动.mkv", Name = "移动.mkv" }], true));
            var moved = db.Assets().Single();
            Equal(asset.Id, moved.Id);
            Equal(asset.Version, moved.Version);
            Equal("锁定标题", moved.Title);
            Equal(1, db.Segments(moved).Count);
            db.Index(source, "replace", new DirectoryBatch("", [entry with { Modified = 2 }], true));
            var replaced = db.Assets().Single();
            Equal(null, db.GetProgress(replaced));
            Equal(0, db.Segments(replaced).Count);
            foreach (string state in new[] { "Cancelled", "PartialFailed", "Completed" })
            {
                db.BeginScan(source.Id, state);
                db.EndScan(source.Id, state, state, state == "Completed" ? [""] : []);
                Equal(false, db.Assets().Single().Missing);
            }
            clock.Advance(TimeSpan.FromHours(23));
            db.BeginScan(source.Id, "too-soon");
            db.EndScan(source.Id, "too-soon", "Completed", [""]);
            Equal(false, db.Assets().Single().Missing);
            clock.Advance(TimeSpan.FromHours(1));
            db.BeginScan(source.Id, "after-one-day");
            db.EndScan(source.Id, "after-one-day", "Completed", [""]);
            Equal(true, db.Assets().Single().Missing);
            db.Backup(Path.Combine(dir, "backup.db"));
        }
        using var backup = new LibraryStore(Path.Combine(dir, "backup.db"));
        Equal("锁定标题", backup.Assets().Single().Title);
    }
    finally { Directory.Delete(dir, true); }
}

static void Paths()
{
    var root = SourcePaths.DavRoot("https://storage.example/媒体/");
    Equal("/%E5%AA%92%E4%BD%93/film%20x.mkv", SourcePaths.DavChild(root, root, "film%20x.mkv").AbsolutePath);
    Reject<IOException>(() => SourcePaths.DavChild(root, root, "../private.mkv"));
    Reject<IOException>(() => SourcePaths.DavChild(root, root, "%2e%2e/private.mkv"));
    Reject<IOException>(() => SourcePaths.DavChild(root, root, "dir%2ffile.mkv"));
    Reject<IOException>(() => SourcePaths.DavChild(root, root, "https://outside.example/媒体/file.mkv"));
    Reject<IOException>(() => SourcePaths.DavChild(root, root, "https://storage.example/%E5%AA%92%E4%BD%93x/file.mkv"));
    Reject<ArgumentException>(() => SourcePaths.DavRoot("http://storage.example/media"));
    Reject<ArgumentException>(() => SourcePaths.DavRoot("https://user:pw@storage.example/media"));
    Reject<IOException>(() => SourcePaths.FileChild(@"C:\video", @"..\video-private\film.mkv"));
}

static MediaSource Dav() => new("remote", SourceKind.WebDav, LibraryKind.Movie, "WebDAV", "https://test.example/media/");
static Asset RemoteAsset(long size) => new("video", "remote", "film.mkv", "film.mkv", "etag:\"v1\"",
    size, 0, "\"v1\"", false, Names.Parse("film.mkv", LibraryKind.Movie));

static async Task DavParsing()
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    using var fixture = new WebDavFixture();
    using var source = new DavSource(Dav(), new Secret("test", "test"), fixture);
    List<MediaEntry> entries = [];
    await foreach (var entry in source.ListAsync("", timeout.Token)) entries.Add(entry);
    Equal(2, entries.Count);
    Equal("片 名.mkv", entries[0].Name);
    Equal("%E7%89%87%20%E5%90%8D.mkv", entries[0].Path);
    Equal(true, entries[1].Directory);
    Equal((true, (long)fixture.Bytes.Length), await source.ProbeAsync("film.mkv", RemoteAsset(fixture.Bytes.Length), timeout.Token));
    fixture.SequentialOnly = true;
    Equal((false, (long)fixture.Bytes.Length), await source.ProbeAsync("film.mkv", null, timeout.Token));
    fixture.Partial = true;
    try
    {
        await foreach (var entry in source.ListAsync("", timeout.Token)) { }
        throw new InvalidOperationException("Expected an incomplete directory failure.");
    }
    catch (IOException) { }
}

static async Task Broker()
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    using var fixture = new WebDavFixture();
    using var source = new DavSource(Dav(), null, fixture);
    await using var broker = new MediaBroker(source, RemoteAsset(fixture.Bytes.Length), true, fixture.Bytes.Length);
    await broker.StartAsync(timeout.Token);
    using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
    var random = new Random(13);
    for (int i = 0; i < 100; i++)
    {
        int start = random.Next(fixture.Bytes.Length);
        int end = random.Next(start, fixture.Bytes.Length);
        string header = (i % 3) switch
        {
            0 => $"bytes={start}-{end}",
            1 => $"bytes={start}-",
            _ => $"bytes=-{fixture.Bytes.Length - start}"
        };
        if (i % 3 != 0) end = fixture.Bytes.Length - 1;
        using var request = new HttpRequestMessage(HttpMethod.Get, broker.Address);
        request.Headers.Range = RangeHeaderValue.Parse(header);
        using var result = await client.SendAsync(request, timeout.Token);
        Equal(HttpStatusCode.PartialContent, result.StatusCode);
        Equal($"bytes {start}-{end}/{fixture.Bytes.Length}", result.Content.Headers.ContentRange?.ToString());
        Equal((long)end - start + 1, result.Content.Headers.ContentLength);
        byte[] body = await result.Content.ReadAsByteArrayAsync(timeout.Token);
        Equal(true, body.SequenceEqual(fixture.Bytes[start..(end + 1)]));
    }
    using (var head = new HttpRequestMessage(HttpMethod.Head, broker.Address))
    {
        head.Headers.Range = new RangeHeaderValue(0, 1);
        using var result = await client.SendAsync(head, timeout.Token);
        Equal(HttpStatusCode.OK, result.StatusCode);
        Equal((long)fixture.Bytes.Length, result.Content.Headers.ContentLength);
        Equal(0, (await result.Content.ReadAsByteArrayAsync(timeout.Token)).Length);
    }
    using (var wrong = new HttpRequestMessage(HttpMethod.Get, broker.Address))
    {
        wrong.Headers.Host = "localhost";
        using var result = await client.SendAsync(wrong, timeout.Token);
        Equal(HttpStatusCode.NotFound, result.StatusCode);
    }
    using (var wrong = await client.GetAsync(new Uri(new Uri(broker.Address), "/media/wrong"), timeout.Token))
        Equal(HttpStatusCode.NotFound, wrong.StatusCode);
    using (var bad = new HttpRequestMessage(HttpMethod.Get, broker.Address))
    {
        bad.Headers.Range = new RangeHeaderValue(99_999, null);
        using var result = await client.SendAsync(bad, timeout.Token);
        Equal(HttpStatusCode.RequestedRangeNotSatisfiable, result.StatusCode);
        Equal($"bytes */{fixture.Bytes.Length}", result.Content.Headers.ContentRange?.ToString());
    }
    fixture.WrongRange = true;
    using (var wrong = new HttpRequestMessage(HttpMethod.Get, broker.Address))
    {
        wrong.Headers.Range = new RangeHeaderValue(0, 25);
        using var result = await client.SendAsync(wrong, timeout.Token);
        Equal(HttpStatusCode.BadGateway, result.StatusCode);
    }
    fixture.WrongRange = false;
    fixture.ShortRead = true;
    using (var wrong = new HttpRequestMessage(HttpMethod.Get, broker.Address))
    {
        wrong.Headers.Range = new RangeHeaderValue(0, 25);
        try
        {
            using var result = await client.SendAsync(wrong, timeout.Token);
            Equal(HttpStatusCode.BadGateway, result.StatusCode);
        }
        catch (HttpRequestException error) when (error.InnerException is IOException) { }
    }
}

static async Task SourceProcess()
{
    string dir = Scratch();
    try
    {
        File.WriteAllBytes(Path.Combine(dir, "电影 (2020).mp4"), [1, 2, 3, 4]);
        File.WriteAllText(Path.Combine(dir, "电影 (2020).zh-Hans.srt"), "1\n00:00:00,000 --> 00:00:01,000\n中文字幕\n");
        File.WriteAllText(Path.Combine(dir, "电影 (2020).other.srt"), "unrelated");
        File.WriteAllText(Path.Combine(dir, "电影 (2020).nfo"), "<movie><title>旁车标题</title><plot>简介</plot></movie>");
        File.WriteAllBytes(Path.Combine(dir, "sample.mp4"), [1]);
        var source = new MediaSource("local", SourceKind.Local, LibraryKind.Movie, "测试", dir);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var child = await ChildHost.StartAsync("SourceHost", stop.Token);
        await child.Channel.SendAsync("source", new SourceRequest(source, "scan"), stop.Token);
        var frame = await child.Channel.ReadAsync(stop.Token);
        if (frame.Type == "error") throw new IOException(HostChannel.Payload<string>(frame));
        Equal("batch", frame.Type);
        var batch = HostChannel.Payload<DirectoryBatch>(frame);
        Equal(true, batch.Complete);
        var entry = batch.Entries.Single();
        Equal("电影 (2020).mp4", entry.Name);
        Equal(4L, entry.Size);
        Equal("done", (await child.Channel.ReadAsync(stop.Token)).Type);
        var asset = new Asset("asset", "local", entry.Path, entry.Name, entry.Version, entry.Size,
            entry.Modified, entry.ETag, entry.Placeholder, Names.Parse(entry.Name, LibraryKind.Movie));
        await using (var leaseHost = await ChildHost.StartAsync("SourceHost", stop.Token))
        {
            await leaseHost.Channel.SendAsync("source", new SourceRequest(source, "open", asset), stop.Token);
            var leaseFrame = await leaseHost.Channel.ReadAsync(stop.Token);
            if (leaseFrame.Type == "error") throw new IOException(HostChannel.Payload<string>(leaseFrame));
            var lease = HostChannel.Payload<MediaLease>(leaseFrame);
            Equal(true, lease.Seekable);
            Equal(4L, lease.Length);
            Equal(Path.Combine(dir, entry.Path), lease.Address);
            Equal(true, lease.Version.StartsWith("sample:4:", StringComparison.Ordinal));
            Equal("zh-Hans", lease.SubtitleFiles!.Single().Match.Language);
        }
        using (var exclusive = File.Open(Path.Combine(dir, entry.Path), FileMode.Open, FileAccess.Read, FileShare.None))
            Equal(4L, exclusive.Length);
        await using var metadataHost = await ChildHost.StartAsync("SourceHost", stop.Token);
        await metadataHost.Channel.SendAsync("source", new SourceRequest(source, "sidecar", asset), stop.Token);
        var sidecar = HostChannel.Payload<Dictionary<string, string>>(await metadataHost.Channel.ReadAsync(stop.Token));
        Equal("旁车标题", sidecar["title"]);
    }
    finally { Directory.Delete(dir, true); }
}

static async Task NativePlayer(string native, string video)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    byte[] fixtureBytes = await File.ReadAllBytesAsync(video, timeout.Token);
    await CheckFrame(new MediaLease(video, fixtureBytes.Length, true, "local"));
    await Play(new MediaLease(video, fixtureBytes.Length, true, "local"), 0, "local");
    using var dav = new DavSource(Dav(), null, new WebDavFixture(fixtureBytes));
    await using var broker = new MediaBroker(dav, RemoteAsset(fixtureBytes.Length), true, fixtureBytes.Length);
    await broker.StartAsync(timeout.Token);
    await CheckFrame(new MediaLease(broker.Address, fixtureBytes.Length, true, "remote"));
    string? oldProxy = Environment.GetEnvironmentVariable("HTTP_PROXY");
    string? oldBypass = Environment.GetEnvironmentVariable("NO_PROXY");
    try
    {
        Environment.SetEnvironmentVariable("HTTP_PROXY", "http://127.0.0.1:1");
        Environment.SetEnvironmentVariable("NO_PROXY", null);
        await Play(new MediaLease(broker.Address, fixtureBytes.Length, true, "remote"), 3000, "remote");
    }
    finally
    {
        Environment.SetEnvironmentVariable("HTTP_PROXY", oldProxy);
        Environment.SetEnvironmentVariable("NO_PROXY", oldBypass);
    }

    async Task CheckFrame(MediaLease lease)
    {
        await using var extractor = await ChildHost.StartAsync("PlayerHost", timeout.Token);
        await extractor.Channel.SendAsync("thumbnail", new ThumbnailRequest(lease, native), timeout.Token);
        var result = await extractor.Channel.ReadAsync(timeout.Token);
        Equal("thumbnail", result.Type);
        var frame = HostChannel.Payload<byte[]>(result);
        Equal(true, ArtworkCache.HasSafeJpegDimensions(frame));
        Equal(true, frame.Length is > 1000 and <= 512 * 1024);
    }

    async Task Play(MediaLease lease, long start, string kind)
    {
        await using var player = await ChildHost.StartAsync("PlayerHost", timeout.Token);
        string session = Guid.NewGuid().ToString();
        await player.Channel.SendAsync("play", new PlayerRequest(session, lease, "Muqi contract test",
            start, [], false, false, native), timeout.Token);
        bool playing = false;
        while (true)
        {
            var frame = await player.Channel.ReadAsync(timeout.Token);
            var update = HostChannel.Payload<PlayerUpdate>(frame);
            Equal(session, update.Session);
            if (update.State == "Error") throw new IOException(kind + ": " + update.Detail);
            if (update.State == "Playing" && update.Played)
            {
                if (!playing && update.Position < start - 250) throw new IOException("Resume seek did not apply.");
                playing = true;
            }
            if (update.State != "Ended") continue;
            Equal(true, playing);
            Equal(true, update.Watched);
            Equal(true, update.Duration > 5000);
            break;
        }
    }
}

sealed class AdjustableClock : TimeProvider
{
    private DateTimeOffset now = DateTimeOffset.UnixEpoch;
    public override DateTimeOffset GetUtcNow() => now;
    public void Advance(TimeSpan duration) => now += duration;
}

sealed class WebDavFixture(byte[]? media = null) : HttpMessageHandler
{
    public byte[] Bytes { get; } = media ?? Enumerable.Range(0, 8192).Select(i => (byte)(i * 17 + i / 256)).ToArray();
    public bool SequentialOnly { get; set; }
    public bool Partial { get; set; }
    public bool WrongRange { get; set; }
    public bool ShortRead { get; set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method.Method == "PROPFIND")
        {
            if (request.Headers.GetValues("Depth").Single() != "1") throw new IOException("Invalid Depth.");
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)207) { Content = new StringContent(
                """
                <d:multistatus xmlns:d="DAV:">
                  <d:response><d:href>/media/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
                  <d:response><d:href>/media/%E7%89%87%20%E5%90%8D.mkv</d:href><d:propstat><d:prop><d:resourcetype/><d:getcontentlength>8192</d:getcontentlength><d:getetag>"v1"</d:getetag></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
                  <d:response><d:href>TV/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
                """ + (Partial ? "<d:response><d:href>forbidden/</d:href><d:status>HTTP/1.1 403 Forbidden</d:status></d:response>" : "") +
                "</d:multistatus>", Encoding.UTF8, "application/xml") });
        }
        var range = request.Headers.Range?.Ranges.SingleOrDefault();
        if (SequentialOnly || range?.From is not long from || range.To is not long end)
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Bytes) });
        var content = new ByteArrayContent(Bytes[(int)from..((int)end + (ShortRead ? 0 : 1))]);
        if (ShortRead) content.Headers.ContentLength = end - from + 1;
        content.Headers.ContentRange = new ContentRangeHeaderValue(WrongRange ? from + 1 : from, end, Bytes.Length);
        var partial = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
        partial.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
        return Task.FromResult(partial);
    }
}

