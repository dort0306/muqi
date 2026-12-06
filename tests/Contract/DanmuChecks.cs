using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml;
using Muqi.Application;
using Muqi.Domain;
using Muqi.Infrastructure;
using Muqi.PlayerHost;

internal static class DanmuChecks
{
    private static void Check(bool condition, string detail)
    {
        if (!condition) throw new IOException(detail);
    }

    public static async Task RunAsync()
    {
        var parsed = Names.Parse("剧名 (2024) S02E03.mkv", LibraryKind.Tv);
        var asset = new Asset("asset", "source", @"\\nas\private\file.mkv", "file.mkv", "v1", 1, 0, null, false, parsed);
        Check(DanmuMatch.For(asset) == new DanmuMatch("剧名", 2024, 2, 3), "Lookup should use title and actual season/episode only");
        Check(DanmuMatch.For(asset with { Parsed = parsed with { Season = 0 }, TitleOverride = "更正剧名" }) ==
            new DanmuMatch("更正剧名", 2024, 0, 3), "Corrected title and specials");
        Check(DanmuMatch.For(asset with { Parsed = parsed with { Episodes = [3, 4] } }) == null, "Combined episodes are ambiguous");
        Check(DanmuMatch.For(asset with { Parsed = Names.Parse("剧名 - 012.mkv", LibraryKind.Tv) }) ==
            new DanmuMatch("剧名", null, null, 12), "Absolute anime number without inventing a season");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var service = new DanmuService($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/base/token");
        var search = service.SearchAsync("剧 & A", ct);
        await ReplyAsync("search/episodes?anime=" + Uri.EscapeDataString("剧 & A"),
            """{"animes":[{"animeTitle":"剧","episodes":[{"episodeId":"12","episodeTitle":"第2集"}]}]}""");
        var choice = (await search).Single();
        Check(choice.Id == 12 && choice.Label == "剧 · 第2集", "Search result mismatch");
        var load = service.LoadAsync(choice.Id, ct);
        await ReplyAsync("comment/12?format=xml", """
            <i><d p="3,1,25,255">滚动</d><d p="1.250,5,25,16711680">{\pos(0,0)}顶部</d><d p="2,4,25,255">底部</d><d p="NaN,5,25,0">坏时间</d></i>
            """);
        var comments = await load;
        Check(comments.Count == 3 && comments[1].StartMs == 1250, "Time or XML row handling mismatch");
        var overlay = new DanmuOverlay(comments);
        var start = overlay.Frame(1250, 1280);
        Check(start.Contains(@"\pos(640,12)") && start.Contains("0000FF") && start.Contains("\\{\\\u200bpos"), "Top position, color or escaping");
        Check(overlay.Frame(2000, 1280).Contains("底部"), "Bottom comment missing");
        var rolling = overlay.Frame(3000, 1280);
        Check(rolling.Contains("滚动") && rolling != overlay.Frame(3500, 1280), "Scroll position did not advance");
        Check(overlay.Frame(9000, 1280) == "" && overlay.Frame(1249, 1280) == "" && overlay.Frame(1250, 1280) == start,
            "Expiry or backward seek mismatch");
        using var invalid = new MemoryStream("<!DOCTYPE i [<!ENTITY x 'text'>]><i/>"u8.ToArray());
        try { DanmuXml.Read(invalid, ct); throw new IOException("DTD accepted"); }
        catch (XmlException) { }
        try { _ = new DanmuService("http://danmu.example/"); throw new IOException("Plain HTTP accepted"); }
        catch (ArgumentException) { }
        var dense = new DanmuOverlay(Enumerable.Repeat(new DanmuComment(0, 1, 255, "同一时刻"), 5000));
        Check(dense.Frame(500, 1280).Split('\n').Length == 12, "Overlapping scrolling lanes");
        var empty = service.SearchAsync("空", ct);
        await ReplyAsync("search/episodes?anime=" + Uri.EscapeDataString("空"), """{"animes":[]}""");
        Check((await empty).Count == 0, "Expected empty search");
        var missing = service.LoadAsync(99, ct);
        await ReplyAsync("comment/99?format=xml", "", "404 Not Found");
        try { await missing; throw new IOException("Missing episode accepted"); }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound) { }
        var automatic = service.MatchAndLoadAsync(DanmuMatch.For(asset)!, ct);
        await ReplyAsync("match", """{"success":true,"isMatched":true,"matches":[{"episodeId":24,"url":"https://ignored.invalid/"}]}""",
            method: "POST", matchQuery: "剧名 (2024) S02E03");
        await ReplyAsync("comment/24?format=xml", """<i><d p="0,1,25,255">自动加载</d></i>""");
        Check((await automatic)?.Single().Text == "自动加载", "Matched episode was not loaded");
        foreach (var response in new[] {
            """{"success":true,"isMatched":false,"matches":[]}""",
            """{"success":true,"isMatched":true,"matches":[{"episodeId":24},{"episodeId":25}]}""" })
        {
            var unmatched = service.MatchAndLoadAsync(new("剧名", null, null, null), ct);
            await ReplyAsync("match", response, method: "POST", matchQuery: "剧名");
            Check(await unmatched == null, "Unconfirmed or ambiguous match was accepted");
        }
        var absolute = service.MatchAndLoadAsync(new("剧名", null, null, 12), ct);
        await ReplyAsync("search/episodes?anime=" + Uri.EscapeDataString("剧名") + "&episode=12",
            """{"animes":[{"animeTitle":"剧名续作","episodes":[{"episodeId":99}]},{"animeTitle":"剧名","episodes":[{"episodeId":12}]}]}""");
        await ReplyAsync("comment/12?format=xml", """<i><d p="0,1,25,255">第12集</d></i>""");
        Check((await absolute)?.Single().Text == "第12集", "Unseasoned search did not load the exact title and episode");

        Task ReplyAsync(string route, string content, string status = "200 OK", string method = "GET", string? matchQuery = null) =>
            ReplyToServiceAsync(listener, ct, route, content, status, method, matchQuery);
    }

    private static async Task ReplyToServiceAsync(TcpListener listener, CancellationToken ct, string route, string content,
        string status = "200 OK", string method = "GET", string? matchQuery = null)
    {
        using var client = await listener.AcceptTcpClientAsync(ct);
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        Check(await reader.ReadLineAsync(ct) == $"{method} /base/token/api/v2/{route} HTTP/1.1", "Unexpected danmu request");
        int length = 0;
        while (await reader.ReadLineAsync(ct) is { Length: > 0 } header)
            if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                length = int.Parse(header["Content-Length:".Length..]);
        if (matchQuery != null)
        {
            var body = new char[length];
            Check(await reader.ReadBlockAsync(body, ct) == length, "Missing request body");
            using var json = System.Text.Json.JsonDocument.Parse(body.AsMemory());
            var fields = json.RootElement.EnumerateObject().ToArray();
            Check(fields.Length == 1 && fields[0].Name == "fileName" && fields[0].Value.GetString() == matchQuery,
                "Automatic match leaked extra fields or sent incorrect season/episode");
        }
        var bytes = Encoding.UTF8.GetBytes(content);
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"), ct);
        await stream.WriteAsync(bytes, ct);
    }

    public static async Task NativeAsync(string library, string video)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        string dir = Directory.CreateTempSubdirectory("muqi-danmu-").FullName;
        try
        {
            using var mpv = new Mpv(library, -1, false);
            Check(mpv.Set("pause", "yes") && mpv.Command("loadfile", video), "Failed to open paused sample");
            while (mpv.NextEvent().Id != 21) await Task.Delay(10, ct);
            string track = Path.Combine(dir, "sample.srt");
            await File.WriteAllTextAsync(track, "1\n00:00:00,000 --> 00:00:06,000\nSubtitle\n", ct);
            Check(mpv.Command("sub-add", track, "select"), "Failed to select subtitle");
            var sid = mpv.Get("sid");
            Check(int.TryParse(sid, out _), "No subtitle selected");
            var overlay = new DanmuOverlay([new(0, 5, 0xff0000, "弹幕 Muqi")]);
            var before = await CaptureAsync("before");
            Check(mpv.ShowDanmu(overlay.Frame(0, 1280), 1280), "Overlay command rejected");
            var shown = await CaptureAsync("shown");
            Check(mpv.HideDanmu(), "Overlay removal rejected");
            var hidden = await CaptureAsync("hidden");
            Check(!shown.SequenceEqual(before) && before.SequenceEqual(hidden) && mpv.Get("sid") == sid,
                "Paused frame did not change and restore with the same subtitle selected");

            async Task<byte[]> CaptureAsync(string name)
            {
                await Task.Delay(250, ct);
                string path = Path.Combine(dir, name + ".png");
                Check(mpv.Command("screenshot-to-file", path, "window"), "Window screenshot failed");
                return await File.ReadAllBytesAsync(path, ct);
            }
        }
        finally { Directory.Delete(dir, true); }
        await CheckAutomaticPlaybackAsync(library, video, ct);
    }

    private static async Task CheckAutomaticPlaybackAsync(string library, string video, CancellationToken ct)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        string address = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/base/token";
        await using var player = await ChildHost.StartAsync("PlayerHost", ct);
        var media = new MediaLease(video, new FileInfo(video).Length, true, "test");
        await player.Channel.SendAsync("play", new PlayerRequest("danmu", media, "剧名", 0, [], false, false, library,
            Danmu: new("剧名", new("剧名", null, 2, 3), address)), ct);
        await ReplyToServiceAsync(listener, ct, "match", """{"success":true,"isMatched":true,"matches":[{"episodeId":24}]}""",
            method: "POST", matchQuery: "剧名 S02E03");
        await ReplyToServiceAsync(listener, ct, "comment/24?format=xml", """<i><d p="0,5,25,16777215">自动弹幕</d></i>""");
        while (true)
        {
            var frame = await player.Channel.ReadAsync(ct);
            var update = HostChannel.Payload<PlayerUpdate>(frame);
            if (update.State == "Error") throw new IOException(update.Detail);
            if (update is { State: "Playing", Position: > 0, Played: true }) break;
        }
        await player.Channel.SendAsync("stop", true, ct);
    }
}
