using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Muqi.Application;
using Muqi.Domain;
using Muqi.Infrastructure;
using Muqi.SourceHost;

internal static class Version012Checks
{
    internal static void RemoveSchemaFive(Sqlite db)
    {
        db.Execute("DROP TABLE ScanExclusion");
        db.Execute("DROP TABLE IncludedDirectory");
        db.Execute("DROP TABLE MetadataThrottle");
        db.Execute("DROP TABLE MetadataRetry");
        db.Execute("ALTER TABLE Source DROP COLUMN scan_include");
    }

    public static async Task ScanRulesAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "muqi-scan-rules-" + Guid.NewGuid().ToString("N"));
        string root = Path.Combine(directory, "library");
        Directory.CreateDirectory(root);
        string path = Path.Combine(directory, "library.db");
        try
        {
            string[] paths =
            [
                @"Ignored\Nested\Anime.S01E04.mkv", @"Extras\Anime.S01E03.mkv",
                @"Specials\Anime.S00E01.mkv", @"Extras Stories\Anime.S01E02.mkv",
                "Anime.S00E02.mkv", "[Group] NCOP01 [1080p].mkv", "The Menu (2022).mkv"
            ];
            foreach (string relative in paths)
            {
                string file = Path.Combine(root, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, "fixture");
            }
            var clock = new AdjustableClock();
            var source = new MediaSource("local", SourceKind.Local, LibraryKind.Tv, "本地", root, MetadataEnabled: true);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            string oldId;
            using (var initial = new LibraryStore(path, clock))
            {
                initial.SaveSource(source);
                await ScanAsync(initial, source with { Include = ScanIncludes.Extras | ScanIncludes.Specials | ScanIncludes.BonusFiles }, "before");
                var asset = initial.Assets("S01E04").Single();
                initial.BeginPlayback(asset, "legacy");
                initial.SavePlayback(asset, new("legacy", 1, "Paused", 60_000, 200_000, true, false, true));
                initial.Correct(asset, "手工锁定", "原简介", null);
                oldId = asset.Id;
            }
            using (var sqlite = new Sqlite(path))
            {
                RemoveSchemaFive(sqlite);
                sqlite.Execute("PRAGMA user_version=4");
            }
            using (var store = new LibraryStore(path, clock))
            {
                Check(Directory.GetFiles(directory, "*.schema4-*.bak").Length == 1, "Schema 4 backup");
                string marker = Path.Combine(root, "Ignored", ".nomedia");
                File.WriteAllText(marker, "");
                File.SetAttributes(marker, FileAttributes.Hidden);
                await ScanAsync(store, source, "first");
                clock.Advance(TimeSpan.FromHours(24));
                await ScanAsync(store, source, "second");
                Check(store.Assets("", "文件", source.Id).Count == 3, "Only ordinary video, S00 and exact-name boundary remain");
                Check(store.MetadataQueue(source.Id, true).Count == 3, "Automatic exclusions reach the metadata queue");
                Check(store.ScanExclusions().Select(x => x.Reason).ToHashSet().SetEquals([".nomedia", "Extras", "Specials", "原盘附加视频"]),
                    "All four reasons surfaced");
                Check(store.IsExcluded(source, @"ignored\Nested\Anime.S01E04.mkv"), "Windows subtree matching ignores path case");
                using (var read = new Sqlite(path))
                    Check(read.Query("SELECT first_absent IS NULL FROM Asset WHERE id=? AND missing=0", r => r.Number(0), oldId)
                        .SequenceEqual([1L]), "Two scans with a marker do not count as absence");
                store.BeginScan(source.Id, "cancelled");
                store.EndScan(source.Id, "cancelled", "Cancelled", [""], []);
                Check(store.IsExcluded(source, paths[0]), "Cancelled scan retains previous rules");
                store.BeginScan(source.Id, "fault");
                store.EndScan(source.Id, "fault", "PartialFailed", [""], []);
                Check(store.IsExcluded(source, paths[0]), "Parent coverage alone does not remove denied child marker");

                File.SetAttributes(marker, FileAttributes.Normal);
                File.Delete(marker);
                Check(store.IncludeDirectory(source, "Extras"), "Add a one-directory exception");
                File.WriteAllText(Path.Combine(root, "Anime [05].mkv"), "fixture");
                await ScanAsync(store, source, "restored");
                var restored = store.VisibleFile(source.Id, oldId)!;
                Check(restored.Title == "手工锁定" && store.GetProgress(restored)?.Position == 60_000 && !restored.Missing,
                    "Restoring source permissions preserves ID, metadata lock and progress");
                Check(store.Assets("S01E03").Count == 1 && store.Assets("S00E01").Count == 0, "An exception affects one directory");
                var unresolved = store.Assets("Anime [05]").Single();
                Check(unresolved.Parsed is { Season: null, NeedsReview: true }, "Bare episode stays available without guessing a season");
                store.ConfirmCoordinates(unresolved, new(2, [5]));
                var confirmed = store.VisibleFile(source.Id, unresolved.Id)!;
                Check(confirmed.Parsed is { Season: 2, NeedsReview: false, CoordinatesConfirmed: true } &&
                    !confirmed.Matched && store.MetadataQueue(source.Id, true).Any(x => x.Id == confirmed.Id),
                    "Confirmed coordinates are available to automatic matching without locking the title");

                Directory.Move(Path.Combine(root, "Ignored"), Path.Combine(directory, "removed"));
                await ScanAsync(store, source, "missing1");
                Check(store.VisibleFile(source.Id, unresolved.Id)?.Parsed is { Season: 2, CoordinatesConfirmed: true },
                    "Manual coordinates are retained by rescanning");
                var legacyName = "Conflicting [07] {tmdb-10} {imdb-tt100}.mkv";
                store.Index(source, "legacy", new("", [new(legacyName, legacyName, 100, 1, "legacy", null)], true));
                var legacy = store.Assets("Conflicting").Single();
                using (var sql = new Sqlite(path))
                    sql.Execute("UPDATE Asset SET parsed=json_remove(parsed,'$.ParserVersion','$.IdConflict') WHERE id=?", legacy.Id);
                var fromOldParser = store.VisibleFile(source.Id, legacy.Id)!;
                store.ConfirmCoordinates(fromOldParser, new(2, [7]));
                Check(store.VisibleFile(source.Id, legacy.Id)?.Parsed is { IdConflict: true, NeedsReview: true },
                    "Mapping an old record cannot hide conflicting explicit IDs");
                Check(store.VisibleFile(source.Id, oldId)?.Missing == false, "One scan of a removed tree preserves availability");
                clock.Advance(TimeSpan.FromHours(24));
                await ScanAsync(store, source, "missing2");
                Check(store.VisibleFile(source.Id, oldId)?.Missing == true, "Two scans confirm a physically removed tree");

                var pending = store.Assets("S01E02").Single();
                store.DeferMetadata(pending, "429", clock.GetUtcNow().AddHours(1), true);
                store.DeferTmdb(clock.GetUtcNow().AddHours(1));
                store.DeferTmdb(clock.GetUtcNow().AddMinutes(1));
            }
            using (var reopened = new LibraryStore(path, clock))
            {
                Check(reopened.PendingMetadataFor(source.Id).Single().ArtworkOnly, "Artwork-only retry survives reload");
                Check(reopened.TmdbRetryAfter() == clock.GetUtcNow().AddHours(1), "Latest provider hold survives reload");
            }
            using (var old = new Sqlite(Directory.GetFiles(directory, "*.schema4-*.bak").Single()))
                Check(old.Query("PRAGMA user_version", r => r.Number(0)).Single() == 4, "Backup remains restorable by the old application");

            await DavScanAsync(limit.Token);

            async Task ScanAsync(LibraryStore store, MediaSource active, string run)
            {
                store.BeginScan(active.Id, run);
                List<ScanExclusion> rules = [];
                List<string> covered = [];
                await using var child = await ChildHost.StartAsync("SourceHost", limit.Token);
                await child.Channel.SendAsync("source", new SourceRequest(active, "scan",
                    IncludedDirectories: store.IncludedDirectories(active.Id)), limit.Token);
                while (true)
                {
                    var frame = await child.Channel.ReadAsync(limit.Token);
                    if (frame.Type == "done") break;
                    Check(frame.Type == "batch", "SourceHost scan frame");
                    var batch = HostChannel.Payload<DirectoryBatch>(frame);
                    Check(batch.Error == null, batch.Error ?? "Directory read");
                    if (batch.Complete) covered.Add(batch.Directory);
                    if (batch.IgnoreReason is { } reason) rules.Add(new(batch.Directory, true, reason, ""));
                    foreach (var entry in batch.Entries.Where(x => x.IgnoreReason != null))
                        rules.Add(new(entry.Path, false, entry.IgnoreReason!, batch.Directory));
                    store.Index(active, run, batch);
                }
                store.EndScan(active.Id, run, "Completed", covered, rules);
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    private static async Task DavScanAsync(CancellationToken ct)
    {
        var source = new MediaSource("dav", SourceKind.WebDav, LibraryKind.Tv, "Fixture", "https://dav.example/media/");
        var seen = new List<string>();
        using var http = new Handler((uri, _) =>
        {
            seen.Add(uri.AbsolutePath);
            var listing = uri.AbsolutePath switch
            {
                "/media/" => Entry("/media/Extras/", true) + Entry("/media/extras%20stories/", true) +
                    Entry("/media/Marked/", true) + Entry("/media/Denied/", true),
                "/media/Marked/" => string.Concat(Enumerable.Range(0, 20).Select(n => Entry($"/media/Marked/video-{n}.mkv"))) +
                    Entry("/media/Marked/.nomedia"),
                "/media/extras%20stories/" => Entry("/media/extras%20stories/Show.S00E01.mkv"),
                _ => null
            };
            return Task.FromResult(listing == null ? new HttpResponseMessage(HttpStatusCode.Forbidden) :
                new HttpResponseMessage(HttpStatusCode.MultiStatus)
                {
                    Content = new StringContent($"""<multistatus xmlns="DAV:">{listing}</multistatus>""")
                });
        });
        using var dav = new DavSource(source, null, http);
        var batches = new List<DirectoryBatch>();
        await foreach (var batch in Muqi.SourceHost.Program.ScanDirectoriesAsync(dav, null, ScanIncludes.None, [], ct))
            batches.Add(batch);
        Check(batches.Single(b => b.Directory == "Marked") is { IgnoreReason: ".nomedia", Complete: false, Entries.Length: 0 },
            "A marker at the end of a WebDAV listing prevents earlier batches");
        Check(batches.Single(b => b.Directory == "Denied") is { Error: not null, Complete: false },
            "A denied directory does not report coverage");
        Check(!seen.Contains("/media/Extras/") && batches.SelectMany(b => b.Entries).Single().Name == "Show.S00E01.mkv",
            "Exact Extras directory is skipped before listing, nested S00 remains indexed");

        static string Entry(string href, bool folder = false) => $"""
            <response><href>{href}</href><propstat><prop>
            <resourcetype>{(folder ? "<collection/>" : "")}</resourcetype>
            </prop><status>HTTP/1.1 200 OK</status></propstat></response>
            """;
    }

    public static async Task TmdbAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var clock = new SteppingClock();
        bool sameSeason = false, incomplete = false, brokenSeason = false;
        var recorded = new ConcurrentDictionary<string, int>();
        using var matchingApi = new Handler((uri, _) =>
        {
            recorded.AddOrUpdate(uri.AbsolutePath, 1, (_, count) => count + 1);
            string json = uri.AbsolutePath switch
            {
                "/3/search/movie" => """{"results":[{"id":7,"title":"Exact","release_date":"2024-11-01"},{"id":8,"title":"Exact","release_date":"2019-11-01"}]}""",
                "/3/movie/7" => """{"id":7,"title":"Exact","release_date":"2024-11-01","overview":"Overview","poster_path":"/p.jpg","backdrop_path":"/b.jpg"}""",
                "/3/search/tv" => JsonSerializer.Serialize(new { total_pages = incomplete ? 2 : 1,
                    results = new[] { new { id = 20, name = "Anime" }, new { id = 21, name = "Anime" }, new { id = 22, name = "Anime Film Collection" } } }),
                "/3/tv/20/season/2" => """{"season_number":2,"episodes":[{"episode_number":1},{"episode_number":2}]}""",
                "/3/tv/21/season/2" when brokenSeason => """{"season_number":2}""",
                "/3/tv/21/season/2" when sameSeason => """{"season_number":2,"episodes":[{"episode_number":1}]}""",
                "/3/tv/21/season/2" => """{"season_number":2,"episodes":[{"episode_number":9}]}""",
                "/3/tv/20" => """{"id":20,"name":"Anime","overview":"Overview","poster_path":"/p.jpg","backdrop_path":"/b.jpg"}""",
                _ => throw new InvalidOperationException("Unexpected TMDB path " + uri.AbsolutePath)
            };
            return Task.FromResult(Response(json));
        });
        using (var client = new TmdbClient(matchingApi, () => "fixture", time: clock))
        {
            var year = await client.MatchAutomaticAsync(File(@"仓库\Exact (2024).mkv", LibraryKind.Movie), ct);
            Check(year.Candidate?.Id == 7 && year.Evidence?.Length == 2 && year.Evidence[1].Rejection != null,
                "Exact title and year overcome unrelated directory context and explain the rejected alternate");
            var anime = File(@"Anime\Season 02\[Group] Anime [01] [1080p].mkv", LibraryKind.Tv);
            long refresh = client.BeginRefresh();
            var eligible = await client.MatchAutomaticAsync(anime, ct, refresh);
            Check(eligible.Candidate?.Id == 20 && eligible.Evidence?.Any(x => x.Id == 21 && x.Rejection == "没有对应季集") == true,
                "Two same-name results use episode evidence");
            var second = await client.MatchAutomaticAsync(File(@"Anime\Season 02\Anime [02].mkv", LibraryKind.Tv), ct, refresh);
            Check(second.Candidate?.Id == 20 && recorded["/3/tv/20/season/2"] == 1 && recorded["/3/tv/20"] == 1,
                "Forced refresh still shares the series and season across files");
            sameSeason = true;
            var ambiguous = await client.MatchAutomaticAsync(anime, ct, client.BeginRefresh());
            Check(ambiguous is { Candidate: null, NeedsReview: true }, "Competing same-name series with the same episode need review");
            brokenSeason = true;
            await RejectAsync<TmdbRequestException>(async () => await client.MatchAutomaticAsync(anime, ct, client.BeginRefresh()));
            incomplete = true;
            Check((await client.MatchAutomaticAsync(anime, ct, client.BeginRefresh())).NeedsReview,
                "Truncated search cannot prove a unique no-year match");
        }

        var queries = new ConcurrentDictionary<string, int>();
        using (var api = new Handler((uri, _) =>
        {
            queries.AddOrUpdate(uri.Query, 1, (_, count) => count + 1);
            return Task.FromResult(Response("""{"results":[]}"""));
        }))
        using (var cache = new TmdbClient(api, () => "fixture", time: new SteppingClock()))
        {
            var parsed = Names.Parse("Cache.mkv", LibraryKind.Movie);
            for (int n = 0; n < 200; n++) await cache.SearchAsync(parsed, "cache" + n, ct);
            await cache.SearchAsync(parsed, "cache0", ct);
            await cache.SearchAsync(parsed, "cache200", ct);
            await cache.SearchAsync(parsed, "cache0", ct);
            await cache.SearchAsync(parsed, "cache1", ct);
            Check(queries.Single(x => x.Key.Contains("query=cache0&", StringComparison.Ordinal)).Value == 1 &&
                queries.Single(x => x.Key.Contains("query=cache1&", StringComparison.Ordinal)).Value == 2,
                "The 201st entry evicts the least recently used key while keeping a touched entry");
        }
        await SeriesMetadataAsync(ct);
        await RetryAsync(ct);

        static Asset File(string path, LibraryKind kind) =>
            new("test", "source", path, Path.GetFileName(path), "version", 1, 0, null, false, Names.Parse(path, kind));
    }

    private static async Task SeriesMetadataAsync(CancellationToken ct)
    {
        const int provider = 178;
        string directory = Path.Combine(Path.GetTempPath(), "muqi-series-metadata-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "library.db");
        var source = new MediaSource("tv", SourceKind.Local, LibraryKind.Tv, "Fixture", directory, MetadataEnabled: true);
        const string season = @"D4DJ First Mix (2020)\Season 01";
        bool competingAlias = false;
        var requests = new ConcurrentDictionary<string, int>();
        using var api = new Handler((uri, _) =>
        {
            requests.AddOrUpdate(uri.AbsolutePath, 1, (_, count) => count + 1);
            string json = uri.AbsolutePath switch
            {
                "/3/search/tv" => """
                    {"results":[{"id":178,"name":"电音派对","original_name":"D4DJ","first_air_date":"2020-10-30"},
                        {"id":179,"name":"D4DJ Extra","first_air_date":"2020-12-01"}]}
                    """,
                "/3/tv/178/alternative_titles" => """{"id":178,"results":[{"title":"D4DJ First Mix"}]}""",
                "/3/tv/179/alternative_titles" => competingAlias
                    ? """{"id":179,"results":[{"title":"D4DJ First Mix"}]}""" : """{"id":179,"results":[]}""",
                "/3/tv/178" => """
                    {"id":178,"name":"电音派对","original_name":"D4DJ","first_air_date":"2020-10-30",
                        "overview":"Series overview","poster_path":"/p.jpg","backdrop_path":"/b.jpg"}
                    """,
                "/3/tv/178/season/1" => JsonSerializer.Serialize(new
                {
                    season_number = 1, episodes = Enumerable.Range(1, 12).Select(episode_number =>
                        new { episode_number, name = $"Episode {episode_number}" })
                }),
                _ => throw new InvalidOperationException("Unexpected TMDB path " + uri.AbsolutePath)
            };
            return Task.FromResult(Response(json));
        });
        using var client = new TmdbClient(api, () => "fixture", time: new SteppingClock());
        try
        {
            using (var initial = new LibraryStore(path))
            {
                initial.SaveSource(source);
                Add(initial, source, season, [.. Enumerable.Range(1, 12).Select(n => $"D4DJ First Mix (2020).S01E{n:00}.mkv"),
                    "D4DJ First Mix (2020).S01E13E14.mkv", "D4DJ First Mix (2020).S01E15 {tmdb-179}.mkv",
                    "D4DJ First Mix (2020) - 016.mkv", "D4DJ First Mix (2020).S01E17.mkv",
                    "D4DJ First Mix (2020).S02E02.mkv", "D4DJ First Mix (2021).S01E18.mkv",
                    "Unrelated.S01E19.mkv"]);
                Add(initial, source, @"Other Edition\Season 01", "D4DJ First Mix (2020).S01E20.mkv");
                var anotherSource = source with { Id = "other", Root = Path.Combine(directory, "other") };
                initial.SaveSource(anotherSource);
                Add(initial, anotherSource, season, "D4DJ First Mix (2020).S01E21.mkv");
                var first = initial.Assets("S01E01").Single();
                initial.Correct(first, "手工锁定剧名", "手工简介", provider);
                var locked = initial.Assets("S01E17").Single();
                initial.Correct(locked, "手工锁定分集", null, null);
            }
            using var store = new LibraryStore(path);
            var second = store.Assets("S01E02").Single();
            Check(store.FindSeriesProvider(second) == provider, "A previously corrected episode supplies the series ID after reopening");
            foreach (string search in new[] { "S01E15", "016", "S01E17", "S02E02", "S01E18", "S01E19", "S01E20", "S01E21" })
                Check(store.FindSeriesProvider(store.Assets(search).Single()) == null, "Do not reuse a binding for " + search);
            var unmatched = store.Assets("S01E13E14").Single();
            var firstBound = store.Assets("S01E01").Single();
            long refresh = client.BeginRefresh();
            var fetched = await client.DetailAsync(second.Parsed, provider, ct, refresh);
            var firstDetails = await client.DetailAsync(firstBound.Parsed, provider, ct, refresh);
            Check(firstDetails != null && store.SaveScrapedMetadata(firstBound, firstDetails) &&
                store.Assets("S01E01").Single() is { Title: "手工锁定剧名", Overview: "手工简介" },
                "Refreshing the original ID preserves its manual title and overview");
            store.Correct(firstBound, firstBound.Title, firstBound.Overview, 179);
            Check(fetched != null && !store.SaveScrapedMetadata(second, fetched, reuseSeriesBinding: true),
                "An in-flight refresh cannot save a superseded peer binding");
            store.Correct(store.Assets("S01E01").Single(), firstBound.Title, firstBound.Overview, provider);
            Check(store.ExcludeFile(firstBound) && store.FindSeriesProvider(second) == null, "An excluded peer cannot supply an ID");
            store.RestoreFile(store.ExcludedFiles().Single());
            Check(store.FindSeriesProvider(unmatched) == provider &&
                await client.DetailAsync(unmatched.Parsed, provider, ct, refresh) == null,
                "Every episode in a merged file must exist before reusing an ID");
            for (int episode = 2; episode <= 12; episode++)
            {
                var asset = store.Assets($"S01E{episode:00}").Single();
                Check(store.FindSeriesProvider(asset) == provider &&
                    await client.DetailAsync(asset.Parsed, provider, ct, refresh) is { } candidate &&
                    store.SaveScrapedMetadata(asset, candidate, reuseSeriesBinding: true) &&
                    store.VisibleFile(source.Id, asset.Id) is { ProviderId: provider } updated &&
                    updated.Details?.EpisodeTitle == $"Episode {episode}", "Reuse and persist the verified ID for episode " + episode);
            }
            Check(store.BrowseEpisodes("tv:178", 1, 0, 20).Count == 12 &&
                requests.Count == 2 && requests.Values.All(calls => calls == 1),
                "All twelve episodes appear in the series view after one detail and one season request and no search");
            store.Correct(store.Assets("S01E12").Single(), "另一个作品", null, 179);
            Check(store.FindSeriesProvider(unmatched) == null, "Conflicting bindings cannot be inherited");

            var aliasMatch = await client.MatchAutomaticAsync(second, ct, refresh);
            Check(aliasMatch.Candidate is { Id: provider, Title: "电音派对" } &&
                aliasMatch.Evidence?.First().TitleScore == 1 && requests["/3/tv/178/alternative_titles"] == 1,
                "A verified alias supplies title evidence while the displayed title remains localized");
            competingAlias = true;
            Check(await client.MatchAutomaticAsync(second, ct, client.BeginRefresh()) is { Candidate: null, NeedsReview: true },
                "An alias shared by two same-year candidates still requires review");
        }
        finally { Directory.Delete(directory, true); }

        static void Add(LibraryStore store, MediaSource source, string directory, params string[] names) =>
            store.Index(source, "fixture", new(directory,
                names.Select(name => new MediaEntry(Path.Combine(directory, name), name, 100, 1, null, null)).ToArray(), true));
    }

    private static async Task RetryAsync(CancellationToken ct)
    {
        var parsed = Names.Parse("Provider.mkv", LibraryKind.Movie);
        DateTimeOffset until = DateTimeOffset.UnixEpoch;
        int calls = 0;
        using var throttledApi = new Handler((uri, _) =>
        {
            calls++;
            if (uri.Query.Contains("seconds", StringComparison.Ordinal) && calls == 1)
                return Task.FromResult(RateLimited(new RetryConditionHeaderValue(TimeSpan.FromSeconds(1))));
            if (uri.Query.Contains("date", StringComparison.Ordinal))
                return Task.FromResult(RateLimited(new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddMinutes(10))));
            return Task.FromResult(Response("""{"results":[]}"""));
        });
        using (var client = new TmdbClient(throttledApi, () => "fixture", () => until, value => until = value))
        {
            var watch = Stopwatch.StartNew();
            await client.SearchAsync(parsed, "seconds", ct);
            Check(calls == 2 && watch.Elapsed >= TimeSpan.FromMilliseconds(900), "Retry-After seconds delay and automatic retry");
            await RejectAsync<TmdbDeferredException>(() => client.SearchAsync(parsed, "date", ct));
            Check(calls == 3 && until > DateTimeOffset.UtcNow.AddMinutes(8), "Long Retry-After date exits the request budget and persists");
        }
        using (var client = new TmdbClient(new Handler((_, _) => throw new InvalidOperationException("Request escaped provider pause")),
            () => "fixture", () => until))
            await RejectAsync<TmdbDeferredException>(() => client.SearchAsync(parsed, "after-restart", ct));

        int unhinted = 0, temporary = 0, pauses = 0;
        using (var client = new TmdbClient(new Handler((uri, _) =>
        {
            if (uri.Query.Contains("unhinted", StringComparison.Ordinal) && ++unhinted == 1)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
            if (uri.Query.Contains("temporary", StringComparison.Ordinal) && ++temporary == 1)
                throw new OperationCanceledException("simulated request timeout");
            return Task.FromResult(Response("""{"results":[]}"""));
        }), () => "fixture", saveThrottle: _ => pauses++))
        {
            var watch = Stopwatch.StartNew();
            await client.SearchAsync(parsed, "unhinted", ct);
            Check(unhinted == 2 && pauses == 1 && watch.Elapsed >= TimeSpan.FromMilliseconds(1900),
                "429 without Retry-After backs off before the next attempt");
            await client.SearchAsync(parsed, "temporary", ct);
            Check(temporary == 2, "A request timeout uses a bounded retry");
        }

        int unauth = 0, missing = 0, bad = 0;
        using (var client = new TmdbClient(new Handler((uri, _) =>
        {
            if (uri.Query.Contains("unauth", StringComparison.Ordinal))
            {
                unauth++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }
            if (uri.Query.Contains("missing", StringComparison.Ordinal))
            {
                missing++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            if (uri.Query.Contains("bad", StringComparison.Ordinal))
            {
                bad++;
                return Task.FromResult(Response("{"));
            }
            return Task.FromResult(Response("""{"results":[]}"""));
        }), () => "fixture", time: new SteppingClock()))
        {
            await RejectAsync<TmdbAuthException>(() => client.SearchAsync(parsed, "unauth", ct));
            await client.SearchAsync(parsed, "missing", ct);
            await client.SearchAsync(parsed, "missing", ct);
            await RejectAsync<JsonException>(() => client.SearchAsync(parsed, "bad", ct));
            await RejectAsync<JsonException>(() => client.SearchAsync(parsed, "bad", ct));
            await client.SearchAsync(parsed, "next", ct);
            Check(unauth == 1 && missing == 1 && bad == 2, "No retries on 401/404 and no cache poisoning from malformed data");
        }

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int shared = 0;
        using var slow = new TmdbClient(new Handler(async (_, stop) =>
        {
            Interlocked.Increment(ref shared);
            started.SetResult();
            await release.Task.WaitAsync(stop);
            return Response("""{"results":[]}""");
        }), () => "fixture");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var cancelled = slow.SearchAsync(parsed, "shared", cancel.Token);
        await started.Task.WaitAsync(ct);
        var kept = slow.SearchAsync(parsed, "shared", ct);
        cancel.Cancel();
        await RejectAsync<OperationCanceledException>(() => cancelled);
        release.SetResult();
        await kept;
        Check(shared == 1, "Concurrent callers share a request and one can cancel independently");

        static HttpResponseMessage RateLimited(RetryConditionHeaderValue retry)
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = retry;
            return response;
        }
    }

    private static HttpResponseMessage Response(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private static void Check(bool value, string reason)
    {
        if (!value) throw new InvalidOperationException(reason);
    }

    private static async Task RejectAsync<T>(Func<Task> request) where T : Exception
    {
        try { await request(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    private sealed class Handler(Func<Uri, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request.RequestUri!, ct);
    }

    private sealed class SteppingClock : TimeProvider
    {
        private readonly DateTimeOffset origin = DateTimeOffset.UtcNow;
        private int ticks;
        public override DateTimeOffset GetUtcNow() => origin.AddMilliseconds(300 * Interlocked.Increment(ref ticks));
    }
}
