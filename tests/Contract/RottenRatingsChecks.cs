using System.Net;
using System.Text.Json;
using Muqi.Domain;
using Muqi.Infrastructure;

internal static class RottenRatingsChecks
{
    public static async Task RunAsync()
    {
        var directory = Directory.CreateTempSubdirectory("muqi-rotten-");
        try
        {
            var fixture = new SearchFixture();
            using (var client = new RottenRatingsClient(directory.FullName, fixture))
            {
                Check(await client.FetchAsync("Example Show", 2022, LibraryKind.Tv, default) == new RottenRatings(0, 85),
                    "Reject wrong-year and wrong-type hits, keep a valid zero score");
                Check(await client.FetchAsync("Example Show", 2022, LibraryKind.Tv, default) == new RottenRatings(0, 85) && fixture.Count == 1,
                    "A fresh cache hit avoids a second request");
                Check(await client.FetchAsync("Example Show", 2022, LibraryKind.Movie, default) == new RottenRatings(99, null),
                    "A missing audience score stays absent, and movie and TV cache keys differ");
                Check(await client.FetchAsync("Same Title", 2022, LibraryKind.Movie, default) == null,
                    "Ambiguous exact hits leave the score empty");
            }
            using var reopened = new RottenRatingsClient(directory.FullName, new SearchFixture());
            Check(reopened.Cached("example show", 2022, LibraryKind.Tv) == new RottenRatings(0, 85),
                "Cached scores survive a restart and use normalized title identity");
        }
        finally { directory.Delete(recursive: true); }
    }

    public static async Task LiveAsync()
    {
        var directory = Directory.CreateTempSubdirectory("muqi-rotten-live-");
        try
        {
            using var client = new RottenRatingsClient(directory.FullName);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(22));
            foreach (var (title, year, kind) in new[]
                { ("The Godfather", 1972, LibraryKind.Movie), ("Severance", 2022, LibraryKind.Tv) })
            {
                var ratings = await client.FetchAsync(title, year, kind, timeout.Token);
                Check(ratings is { Critics: not null, Audience: not null }, $"Live search returns both scores for {title}");
                Console.WriteLine($"  {title} ({year}): {ratings!.Critics}% critics, {ratings.Audience}% audience");
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static void Check(bool ok, string context)
    {
        if (!ok) throw new InvalidOperationException(context);
    }

    private sealed class SearchFixture : HttpMessageHandler
    {
        public int Count { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Count++;
            Check(request.RequestUri?.Host.Equals("79frdp12pn-dsn.algolia.net", StringComparison.OrdinalIgnoreCase) == true,
                "Search uses the fixed public HTTPS host");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            string json = body.RootElement.GetProperty("query").GetString() == "Same Title" ? """
                { "hits": [
                    { "title": "Same Title", "type": "movie", "releaseYear": 2022, "rottenTomatoes": {"criticsScore": 82} },
                    { "title": "Same Title", "type": "movie", "releaseYear": 2022, "rottenTomatoes": {"criticsScore": 91} }
                ] }
                """ : """
                { "hits": [
                    { "title": "Example Show", "type": "movie", "releaseYear": 2022, "rottenTomatoes": {"criticsScore": 99} },
                    { "title": "Example Show", "type": "tv", "releaseYear": 1999, "rottenTomatoes": {"criticsScore": 94} },
                    { "title": "A Different Title", "aka": ["Example Show"], "type": "tv", "releaseYear": 2022, "rottenTomatoes": {"criticsScore": 0, "audienceScore": 85} }
                ] }
                """;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }
}
