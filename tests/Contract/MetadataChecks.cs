using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Muqi.Application;
using Muqi.Domain;
using Muqi.Infrastructure;

internal static class MetadataChecks
{
    public static async Task RunAsync()
    {
        string dir = Path.Combine(Path.GetTempPath(), "muqi-metadata-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(dir, "library.db");
        var source = new MediaSource("dav", SourceKind.WebDav, LibraryKind.Movie, "测试", "https://storage.example/films/", MetadataEnabled: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            using (var schemaOne = new LibraryStore(path))
            {
                schemaOne.SaveSource(source);
                schemaOne.Index(source, "scan", new("", [new("Film%20Title%20%282024%29.mp4", "Film Title (2024).mp4", 40, 1, null, "\"v1\"")], true));
                var before = schemaOne.Assets().Single();
                schemaOne.BeginPlayback(before, "first");
                schemaOne.SavePlayback(before, new("first", 1, "Paused", 60_000, 200_000, true, false, true));
                Check(before.Parsed.Title == "Film Title", "WebDAV parser uses decoded title");
            }
            using (var sqlite = new Sqlite(path))
            {
                Version012Checks.RemoveSchemaFive(sqlite);
                sqlite.Execute("DROP TABLE AssetMetadata");
                sqlite.Execute("DROP TABLE SeasonMetadata");
                sqlite.Execute("DROP TABLE ExcludedPath");
                sqlite.Execute("ALTER TABLE Asset DROP COLUMN path_key");
                sqlite.Execute("PRAGMA user_version=1");
            }
            using (var store = new LibraryStore(path))
            using (var imageHost = new ImageFixture())
            using (var cache = new ArtworkCache(Path.Combine(dir, "artwork"), imageHost))
            using (var client = new TmdbClient(new ApiFixture(), () => "contract-token"))
            {
                Check(Directory.GetFiles(dir, "library.db.schema1-*.bak").Length == 1, "Schema backup exists");
                var asset = store.Assets("", "联网资料", source.Id).Single();
                Check(store.GetProgress(asset)?.Position == 60_000 && asset.WatchPercent == 30, "Migration preserves progress");
                var candidate = await client.SelectAutomaticAsync(asset, timeout.Token)
                    ?? throw new IOException("Fixture did not match automatically.");
                var details = candidate.Details!;
                Check(candidate.Title == "测试电影" && candidate.Overview == "English overview" &&
                    details.Cast.SequenceEqual(["主演甲"]) && details.Director == "导演乙" &&
                    details.Rating == 7.8 && details.RuntimeMinutes == 114 && details.BackdropPath == "/backdrop.jpg", "Field-level fallback and credits");
                Check(store.SaveScrapedMetadata(asset, candidate), "First matching result saves");
                var pictures = await client.FetchArtworkAsync(details, cache, timeout.Token);
                Check(pictures.PosterKey is { Length: 64 } && pictures.BackdropKey is { Length: 64 } &&
                    Directory.GetFiles(Path.Combine(dir, "artwork"), "*.jpg").Length == 2 && imageHost.Fetched == 2, "Both images cached");
                store.SaveArtwork(asset, candidate.Id, pictures);
                await client.FetchArtworkAsync(details, cache, timeout.Token);
                Check(imageHost.Fetched == 2, "Artwork is deduplicated on disk");
                using (var offline = new LibraryStore(path))
                {
                    var page = offline.Browse("Original Title", "电影", 6, 48);
                    Check(page.Count == 1 && page.Page == 0 && page.Assets.Single().Details?.PosterKey == pictures.PosterKey,
                        "Offline gallery reloads metadata and cached art key through paginated search");
                }
                var found = store.Assets("Original Title").Single();
                store.Correct(found, "锁定标题", "私人备注", candidate.Id);
                Check(store.SaveScrapedMetadata(found, candidate with { Title = "提供方新标题" }), "Locked match can refresh details");
                var updated = store.Assets().Single();
                Check(updated.Title == "锁定标题" && updated.Overview == "私人备注" && updated.HasLocalOverview &&
                    updated.Details?.PosterKey == pictures.PosterKey, "Locked text and cached art are preserved");
                store.Correct(updated, "其他影片", null, 123);
                store.SaveArtwork(updated, candidate.Id, pictures);
                Check(store.Assets().Single().Details == null &&
                    !store.SaveScrapedMetadata(updated, candidate), "A stale result cannot change a corrected identity");
                Check(await cache.FetchAsync(new Uri("https://other.example/t/p/w500/poster.jpg"), timeout.Token) == null &&
                    imageHost.Fetched == 2, "Artwork origin is scoped");
                var damaged = ImageFixture.Sample();
                int sof = Array.IndexOf(damaged, (byte)0xC0, Array.IndexOf(damaged, (byte)0xC4) + 1);
                damaged[sof + 4] = damaged[sof + 6] = 0x7F;
                Check(!ArtworkCache.HasSafeJpegDimensions(damaged), "Oversized artwork is rejected before decode");
            }
            using var reopened = new LibraryStore(path);
            Check(reopened.Assets().Single().Title == "其他影片", "Manual metadata survives restart");
            var movie = reopened.Assets().Single();
            reopened.Correct(movie, movie.Title, null, null);
            Check(reopened.Assets("", "电影").Count == 0 && reopened.Assets("", "待确认").Single().Id == movie.Id,
                "A manually locked title without a TMDB identity remains in review");
            reopened.Correct(movie, movie.Title, null, 72);
            Check(reopened.Assets("", "电影").Single().Id == movie.Id && reopened.Assets("", "待确认").Count == 0,
                "Binding a TMDB movie moves it out of review");
            var series = source with { Id = "tv", Root = "https://storage.example/series/", Library = LibraryKind.Tv };
            reopened.SaveSource(series with { Library = LibraryKind.Movie });
            reopened.SaveSource(series);
            reopened.Index(series, "tv-scan", new("", [
                new("Example%20Show.S01E01.mp4", "Example Show.S01E01.mp4", 41, 2, null, "\"tv1\""),
                new("Example%20Show.S01E02.mp4", "Example Show.S01E02.mp4", 42, 3, null, "\"tv2\"")], true));
            var home = reopened.Browse("", "首页推荐", 0, 48);
            Check(home.Count == 2 && reopened.Assets("", "剧集").Count == 0 && reopened.Assets("", "待确认").Count == 2 &&
                reopened.Sources().Single(x => x.Id == "tv").Library == LibraryKind.Tv,
                "Home shows a series once, and unbound episodes enter review after a source type edit");
            reopened.Index(series, "tv-scan", new("", [
                new("Example%20Show.S02E01.mp4", "Example Show.S02E01.mp4", 43, 4, null, "\"tv3\""),
                new("Same%20Name.S01E01.mp4", "Same Name.S01E01.mp4", 44, 5, null, "\"tv4\""),
                new("Example%20Show%20%282010%29.S01E01.mp4", "Example Show (2010).S01E01.mp4", 45, 6, null, "\"tv5\"")], true));
            var episode = reopened.Assets("", "待确认").Single(x => x.Name == "Example Show.S01E02.mp4");
            var poster = new MediaDetails("Example Show", 2020, null, null, null, null, [], [], null, null,
                "/series.jpg", null, PosterKey: new string('A', 64));
            reopened.Correct(episode, "示例剧集", null, 178, poster);
            Check(reopened.BrowseSeries("S01E01", 0, 10).Count == 0, "Unbound episodes do not match series searches");
            var similar = reopened.Assets("", "待确认").Single(x => x.Name == "Example Show.S01E01.mp4");
            reopened.Correct(similar, "示例剧集", null, 178);
            var shelf = reopened.BrowseSeries("S01E01", 0, 10);
            var cover = shelf.Covers.Single(x => x.Key == "tv:178");
            Check(shelf.Count == 1 && cover.Asset.Id == episode.Id && cover.FileCount == 2 && cover.Asset.Details?.PosterKey == poster.PosterKey,
                "Series cards reuse available covers even if a different episode matches the search");
            Check(reopened.Seasons(cover.Key).SequenceEqual([1]) &&
                reopened.BrowseEpisodes(cover.Key, 1, 0, 8).Assets.Select(x => x.Parsed.Episodes[0]).SequenceEqual([1, 2]) &&
                reopened.BrowseEpisodes(cover.Key, 2, 0, 8).Count == 0,
                "Unbound episodes stay in review and are excluded from the matched series view");
            var batch = reopened.SeriesFiles(cover.Key);
            bool rejected = false;
            try { reopened.EditMetadata([batch[0], batch[1] with { Version = "stale" }], "不应保存", false, null); }
            catch (IOException) { rejected = true; }
            Check(rejected && reopened.SeriesFiles(cover.Key).All(x => x.Title == "示例剧集"),
                "A stale batch member rolls back writes to earlier members");
            reopened.EditMetadata(batch, null, true, "共同简介");
            reopened.SetWatched(batch, true);
            Check(reopened.SeriesFiles(cover.Key).All(x => x.Title == "示例剧集" && x.Overview == "共同简介" &&
                x.ProviderId == 178 && reopened.GetProgress(x)?.Watched == true) &&
                reopened.Assets("", "待确认").All(x => x.Overview != "共同简介"),
                "Batch edits preserve existing titles and identities and affect only the selected series files");
            var adjacent = EpisodeOrder.Adjacent(episode, reopened.SeriesEpisodes(episode));
            Check(adjacent.Previous?.Name == "Example Show.S01E01.mp4" && adjacent.Next?.Name == "Example Show.S02E01.mp4",
                "Episode navigation shares library series identity and crosses consecutive seasons");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    private static void Check(bool passed, string step) { if (!passed) throw new IOException(step); }

    public static async Task SeasonsAsync()
    {
        string dir = Path.Combine(Path.GetTempPath(), "muqi-season-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(dir, "library.db");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            using (var initial = new LibraryStore(path)) { }
            using (var sqlite = new Sqlite(path))
            {
                Version012Checks.RemoveSchemaFive(sqlite);
                sqlite.Execute("DROP TABLE SeasonMetadata");
                sqlite.Execute("PRAGMA user_version=3");
            }

            using var api = new ApiFixture();
            using var client = new TmdbClient(api, () => "contract-token");
            using var imageHost = new ImageFixture();
            using var artwork = new ArtworkCache(Path.Combine(dir, "artwork"), imageHost);
            var ct = timeout.Token;
            using (var store = new LibraryStore(path))
            {
                Check(Directory.GetFiles(dir, "library.db.schema3-*.bak").Length == 1, "Schema 3 backup exists");
                var first = await client.SeasonDetailAsync(42, 1, ct) ?? throw new IOException("Missing season one");
                var second = await client.SeasonDetailAsync(42, 2, ct) ?? throw new IOException("Missing season two");
                Check(first.Overview == "第一季简介" && first.PosterPath == "/poster.jpg", "Localized text and English poster fallback");
                Check(second.Overview == "Season two synopsis" && second.PosterPath == "/season2.jpg", "English text preserves localized poster");
                store.SaveSeason(42, 1, first);
                store.SaveSeason(42, 2, second);
                var key = await client.FetchSeasonPosterAsync(first.PosterPath!, artwork, ct);
                Check(key is { Length: 64 } && imageHost.Fetched == 1, "Season poster uses the shared artwork cache");
                store.SaveSeasonPoster(42, 1, first.PosterPath!, key!);
                store.SaveSeasonPoster(42, 1, second.PosterPath!, "stale");

                Check((await client.SeasonDetailAsync(42, 0, ct))?.Overview == "特别篇", "Season zero resolves");
                int before = api.SeasonRequests;
                Check(await client.SeasonDetailAsync(42, -1, ct) == null && api.SeasonRequests == before, "Unknown season sends no request");
                Check(await client.SeasonDetailAsync(42, 8, ct) == null && await client.SeasonDetailAsync(42, 8, ct) == null &&
                    api.SeasonRequests == before + 1, "Missing season response is cached");
                store.SaveSeason(42, 8, null);
                await client.SeasonDetailAsync(42, 1, ct);
                Check(api.SeasonRequests == before + 1, "Reusing a season sends no new request");
                await client.SeasonDetailAsync(42, 1, ct, force: true);
                Check(api.SeasonRequests == before + 3, "Forced season refresh bypasses both language entries");
            }

            using var reopened = new LibraryStore(path);
            Check(reopened.GetSeason(42, 1)?.Details is { Overview: "第一季简介", PosterKey.Length: 64 }, "Season one survives reopening");
            Check(reopened.GetSeason(42, 2)?.Details is { Overview: "Season two synopsis", PosterKey: null }, "Season two remains separate");
            Check(reopened.GetSeason(42, 8) is { Details: null } && reopened.GetSeason(43, 1) == null, "A negative cache entry differs from a miss");
        }
        finally { Directory.Delete(dir, true); }
    }

    private sealed class ApiFixture : HttpMessageHandler
    {
        public int SeasonRequests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Check(uri.Host == "api.themoviedb.org" && request.Headers.Authorization?.Parameter == "contract-token", "API authorization");
            Check(!uri.Query.Contains("storage", StringComparison.Ordinal), "No source path reaches TMDB");
            string route = uri.AbsolutePath;
            bool zh = uri.Query.Contains("zh-CN", StringComparison.Ordinal);
            if (route.StartsWith("/3/tv/42/season/", StringComparison.Ordinal)) SeasonRequests++;
            if (route == "/3/tv/42/season/8") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            string json = route switch
            {
                "/3/tv/42/season/0" => """{"season_number":0,"overview":"特别篇","poster_path":"/poster.jpg"}""",
                "/3/tv/42/season/1" when zh => """{"season_number":1,"overview":"第一季简介"}""",
                "/3/tv/42/season/1" => """{"season_number":1,"overview":"English season one","poster_path":"/poster.jpg"}""",
                "/3/tv/42/season/2" when zh => """{"season_number":2,"overview":" ","poster_path":"/season2.jpg"}""",
                "/3/tv/42/season/2" => """{"season_number":2,"overview":"Season two synopsis","poster_path":"/alternate.jpg"}""",
                "/3/search/movie" => """{"results":[{"id":42,"title":"测试电影","original_title":"Film Title","release_date":"2024-01-12"}]}""",
                "/3/movie/42" when uri.Query.Contains("zh-CN", StringComparison.Ordinal) => """
                    {"id":42,"title":"测试电影","original_title":"Original Title","release_date":"2024-01-12",
                    "overview":"","poster_path":"/poster.jpg","runtime":114,"vote_average":7.8,"vote_count":400,
                    "genres":[{"name":"剧情"}],"credits":{"cast":[{"name":"主演甲"}],"crew":[{"name":"导演乙","job":"Director"}]}}
                    """,
                "/3/movie/42" => """{"id":42,"title":"Film Title","overview":"English overview","backdrop_path":"/backdrop.jpg"}""",
                "/3/configuration" => """
                    {"images":{"secure_base_url":"https://image.tmdb.org/t/p/",
                    "poster_sizes":["w342","w500","original"],"backdrop_sizes":["w300","w780"]}}
                    """,
                _ => throw new IOException("Unexpected API route.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class ImageFixture : HttpMessageHandler
    {
        public int Fetched { get; private set; }
        public static byte[] Sample() => Convert.FromBase64String(
            "/9j/4AAQSkZJRgABAgAAAQABAAD//gAQTGF2YzYyLjMwLjEwMAD/2wBDAAgEBAQEBAUFBQUFBQYGBgYGBgYGBgYGBgYHBwcICAgHBwcGBgcHCAgICAkJCQgICAgJCQoKCgwMCwsODg4RERT/xABNAAEBAAAAAAAAAAAAAAAAAAAABwEBAQEAAAAAAAAAAAAAAAAAAAUHEAEAAAAAAAAAAAAAAAAAAAAAEQEAAAAAAAAAAAAAAAAAAAAA/8AAEQgAGAAQAwEiAAIRAAMRAP/aAAwDAQACEQMRAD8AjgDf0oAB/9k=");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Check(request.RequestUri!.AbsolutePath is "/t/p/w500/poster.jpg" or "/t/p/w780/backdrop.jpg" &&
                request.Headers.Authorization == null, "CDN uses configured sizes without forwarding credentials");
            Fetched++;
            var content = new ByteArrayContent(Sample());
            content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
