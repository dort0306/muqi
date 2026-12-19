using System.Text.Json;
using Muqi.Application;
using Muqi.Domain;

namespace Muqi.Infrastructure;

public sealed class LibraryStore : IDisposable
{
    private static readonly JsonSerializerOptions StoredJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private readonly Sqlite db;
    private readonly TimeProvider time;
    private (string Asset, string Version, string Session, long Seq)? playback;
    public static string DataDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Muqi");
    public string DatabaseDirectory { get; }

    public LibraryStore(string path, TimeProvider? time = null)
    {
        this.time = time ?? TimeProvider.System;
        DatabaseDirectory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(DatabaseDirectory);
        db = new(path);
        try
        {
            db.Execute("PRAGMA busy_timeout=5000");
            var schema = db.Query("PRAGMA user_version", r => r.Number(0)).Single();
            if (schema > 5) throw new IOException("数据库由更高版本创建。");
            db.Execute("PRAGMA foreign_keys=ON");
            db.Execute("PRAGMA journal_mode=WAL");
            db.Execute("PRAGMA synchronous=FULL");
            if (schema == 0)
                db.Transaction(() => { CreateSchema(); CreateMetadataSchema(); CreateExclusionSchema(); CreateSeasonSchema(); CreateRefreshSchema(); });
            else if (schema < 5)
            {
                string backup = path + $".schema{schema}-" + Guid.NewGuid().ToString("N") + ".bak";
                db.BackupTo(backup);
                db.Transaction(() =>
                {
                    if (schema == 1) CreateMetadataSchema();
                    if (schema < 3) CreateExclusionSchema();
                    if (schema < 4) CreateSeasonSchema();
                    CreateRefreshSchema();
                });
            }
            db.Execute("UPDATE ScanRun SET state='Interrupted',finished=? WHERE state='Enumerating'", Now());
        }
        catch { db.Dispose(); throw; }
    }

    private void CreateRefreshSchema()
    {
        db.Execute("ALTER TABLE Source ADD COLUMN scan_include INTEGER NOT NULL DEFAULT 0");
        db.Execute("""
            CREATE TABLE ScanExclusion(source TEXT NOT NULL REFERENCES Source(id), path_key TEXT NOT NULL,
                path TEXT NOT NULL, directory INTEGER NOT NULL, reason TEXT NOT NULL, parent_key TEXT NOT NULL,
                PRIMARY KEY(source,directory,path_key)) WITHOUT ROWID
            """);
        db.Execute("CREATE INDEX ScanExclusion_parent ON ScanExclusion(source,parent_key)");
        db.Execute("""
            CREATE TABLE IncludedDirectory(source TEXT NOT NULL REFERENCES Source(id), path_key TEXT NOT NULL,
                path TEXT NOT NULL, PRIMARY KEY(source,path_key)) WITHOUT ROWID
            """);
        db.Execute("CREATE TABLE MetadataThrottle(provider TEXT PRIMARY KEY, until_ms INTEGER NOT NULL) WITHOUT ROWID");
        db.Execute("""
            CREATE TABLE MetadataRetry(asset TEXT PRIMARY KEY REFERENCES Asset(id), version TEXT NOT NULL,
                reason TEXT NOT NULL, until_ms INTEGER NOT NULL, artwork_only INTEGER NOT NULL) WITHOUT ROWID
            """);
        db.Execute("PRAGMA user_version=5");
    }

    public DateTimeOffset TmdbRetryAfter() => DateTimeOffset.FromUnixTimeMilliseconds(db.Query("""
        SELECT until_ms FROM MetadataThrottle WHERE provider='tmdb'
        """, r => r.Number(0)).SingleOrDefault());

    public void DeferTmdb(DateTimeOffset until) => db.Execute("""
        INSERT INTO MetadataThrottle(provider,until_ms) VALUES('tmdb',?)
        ON CONFLICT(provider) DO UPDATE SET until_ms=max(until_ms,excluded.until_ms)
        """, until.ToUnixTimeMilliseconds());

    public sealed record PendingMetadata(string AssetId, string Path, string Reason, DateTimeOffset Until, bool ArtworkOnly);

    public List<PendingMetadata> PendingMetadataFor(string source) => db.Query("""
        SELECT r.asset,a.path,r.reason,r.until_ms,r.artwork_only FROM MetadataRetry r JOIN Asset a ON a.id=r.asset
        WHERE a.source=? AND a.version=r.version AND a.missing=0 AND (a.locked=0 OR a.provider_id IS NOT NULL) AND
        """ + " " + VisibleAsset, r => new PendingMetadata(r.Text(0)!, r.Text(1)!, r.Text(2)!,
        DateTimeOffset.FromUnixTimeMilliseconds(r.Number(3)), r.Number(4) != 0), source);

    public void DeferMetadata(Asset asset, string reason, DateTimeOffset until, bool artworkOnly) => db.Execute("""
        INSERT INTO MetadataRetry(asset,version,reason,until_ms,artwork_only)
        SELECT id,version,?,?,? FROM Asset WHERE id=? AND version=?
        ON CONFLICT(asset) DO UPDATE SET version=excluded.version,reason=excluded.reason,
            until_ms=excluded.until_ms,artwork_only=excluded.artwork_only
        """, reason, until.ToUnixTimeMilliseconds(), artworkOnly, asset.Id, asset.Version);

    public void ClearMetadataRetry(Asset asset) =>
        db.Execute("DELETE FROM MetadataRetry WHERE asset=? AND version=?", asset.Id, asset.Version);

    private void CreateSeasonSchema()
    {
        db.Execute("""
            CREATE TABLE SeasonMetadata(provider INTEGER NOT NULL, season INTEGER NOT NULL,
                details TEXT, fetched INTEGER NOT NULL, PRIMARY KEY(provider,season)) WITHOUT ROWID
            """);
        db.Execute("PRAGMA user_version=4");
    }

    public sealed record CachedSeason(SeasonDetails? Details, DateTimeOffset Fetched);

    public CachedSeason? GetSeason(int provider, int season) => db.Query("""
        SELECT details,fetched FROM SeasonMetadata WHERE provider=? AND season=?
        """, r => new CachedSeason(r.Text(0) is { } json ? JsonSerializer.Deserialize<SeasonDetails>(json) : null,
            DateTimeOffset.FromUnixTimeMilliseconds(r.Number(1))), provider, season).SingleOrDefault();

    public void SaveSeason(int provider, int season, SeasonDetails? details) => db.Execute("""
        INSERT INTO SeasonMetadata(provider,season,details,fetched) VALUES(?,?,?,?)
        ON CONFLICT(provider,season) DO UPDATE SET details=excluded.details,fetched=excluded.fetched
        """, provider, season, details == null ? null : JsonSerializer.Serialize(details, StoredJson), Now());

    public void SaveSeasonPoster(int provider, int season, string path, string key) => db.Execute("""
        UPDATE SeasonMetadata SET details=json_set(details,'$.PosterKey',?)
        WHERE provider=? AND season=? AND json_extract(details,'$.PosterPath')=?
        """, key, provider, season, path);

    private void CreateExclusionSchema()
    {
        db.Execute("ALTER TABLE Asset ADD COLUMN path_key TEXT NOT NULL DEFAULT ''");
        foreach (var (row, path, kind) in db.Query("""
            SELECT a.rowid,a.path,s.kind FROM Asset a JOIN Source s ON s.id=a.source
            """, r => (r.Number(0), r.Text(1)!, (SourceKind)r.Number(2))))
            db.Execute("UPDATE Asset SET path_key=? WHERE rowid=?", PathKey(kind, path), row);
        db.Execute("""
            CREATE TABLE ExcludedPath(source TEXT NOT NULL REFERENCES Source(id), path_key TEXT NOT NULL,
                path TEXT NOT NULL, PRIMARY KEY(source,path_key)) WITHOUT ROWID
            """);
        db.Execute("PRAGMA user_version=3");
    }

    private static string PathKey(SourceKind kind, string path) => kind == SourceKind.WebDav
        ? Uri.UnescapeDataString(path) : path.Replace('\\', '/').ToUpperInvariant();

    public sealed record ExcludedFile(string SourceId, string SourceName, SourceKind Kind, string Path);
    public sealed record RuleExclusion(string SourceId, string SourceName, SourceKind Kind, string Path, bool Directory, string Reason);

    public List<RuleExclusion> ScanExclusions() => db.Query("""
        SELECT x.source,s.name,s.kind,x.path,x.directory,x.reason FROM ScanExclusion x
        JOIN Source s ON s.id=x.source WHERE s.disabled=0 ORDER BY s.name,x.path
        """, r => new RuleExclusion(r.Text(0)!, r.Text(1)!, (SourceKind)r.Number(2),
        r.Text(3)!, r.Number(4) != 0, r.Text(5)!));

    public string[] IncludedDirectories(string source) => db.Query("""
        SELECT path FROM IncludedDirectory WHERE source=? ORDER BY path LIMIT 1000
        """, r => r.Text(0)!, source).ToArray();

    public bool IncludeDirectory(MediaSource source, string path) => db.Query("""
        INSERT OR IGNORE INTO IncludedDirectory(source,path_key,path)
        SELECT ?,?,? WHERE (SELECT count(*) FROM IncludedDirectory WHERE source=?)<1000
            AND (SELECT coalesce(sum(length(path)+2),0) FROM IncludedDirectory WHERE source=?) + length(?)+2 <= 75_000
        RETURNING 1
        """, r => r.Number(0), source.Id, PathKey(source.Kind, path), path, source.Id, source.Id, path).Count != 0;

    public void ResetIncludedDirectories(MediaSource source) =>
        db.Execute("DELETE FROM IncludedDirectory WHERE source=?", source.Id);

    public List<ExcludedFile> ExcludedFiles() => db.Query("""
        SELECT x.source,s.name,s.kind,x.path FROM ExcludedPath x JOIN Source s ON s.id=x.source ORDER BY s.name,x.path
        """, r => new ExcludedFile(r.Text(0)!, r.Text(1)!, (SourceKind)r.Number(2), r.Text(3)!));

    public bool ExcludeFile(Asset asset) => db.Query("""
        INSERT INTO ExcludedPath(source,path_key,path)
        SELECT source,path_key,path FROM Asset WHERE id=? AND source=? AND path=?
        ON CONFLICT(source,path_key) DO UPDATE SET path=excluded.path
        RETURNING 1
        """, r => r.Number(0), asset.Id, asset.SourceId, asset.Path).Count > 0;

    public void RestoreFile(ExcludedFile file) => db.Execute("DELETE FROM ExcludedPath WHERE source=? AND path_key=?",
        file.SourceId, PathKey(file.Kind, file.Path));

    public bool IsExcluded(MediaSource source, string path)
    {
        string key = PathKey(source.Kind, path);
        return HasExclusion(source.Id, key) || db.Query(
            "WITH a(source,path_key) AS (VALUES(?,?)) SELECT 1 FROM a WHERE " + RuleExclusionSql,
            r => r.Number(0), source.Id, key).Count > 0;
    }

    private bool HasExclusion(string source, string pathKey) => db.Query("""
        SELECT 1 FROM ExcludedPath WHERE source=? AND path_key=?
        """, r => r.Number(0), source, pathKey).Count > 0;

    private void CreateMetadataSchema()
    {
        db.Execute("""
            CREATE TABLE AssetMetadata(asset TEXT PRIMARY KEY REFERENCES Asset(id), provider INTEGER NOT NULL,
                kind INTEGER NOT NULL, details TEXT NOT NULL, fetched INTEGER NOT NULL, artwork_checked INTEGER NOT NULL DEFAULT 0)
            """);
        db.Execute("PRAGMA user_version=2");
    }

    private void CreateSchema()
    {
        db.Execute("""
            CREATE TABLE Source(id TEXT PRIMARY KEY, kind INTEGER NOT NULL, library INTEGER NOT NULL,
                name TEXT NOT NULL, root TEXT NOT NULL, credential TEXT NOT NULL, health TEXT NOT NULL,
                metadata INTEGER NOT NULL, disabled INTEGER NOT NULL DEFAULT 0, UNIQUE(kind,root,library))
            """);
        db.Execute("""
            CREATE TABLE Asset(id TEXT PRIMARY KEY, source TEXT NOT NULL REFERENCES Source(id),
                stable TEXT NOT NULL, path TEXT NOT NULL, directory TEXT NOT NULL, name TEXT NOT NULL, size INTEGER NOT NULL,
                modified INTEGER NOT NULL, version TEXT NOT NULL, scan_version TEXT NOT NULL, etag TEXT, placeholder INTEGER NOT NULL,
                parsed TEXT NOT NULL, title_override TEXT, overview TEXT, provider_id INTEGER, locked INTEGER NOT NULL DEFAULT 0,
                local_title TEXT, local_overview TEXT, local_version TEXT,
                missing INTEGER NOT NULL DEFAULT 0, first_absent INTEGER, generation TEXT NOT NULL, added INTEGER NOT NULL,
                UNIQUE(source,stable))
            """);
        db.Execute("CREATE INDEX Asset_directory ON Asset(source,directory)");
        db.Execute("CREATE INDEX Asset_path ON Asset(source,path)");
        db.Execute("""
            CREATE TABLE Progress(asset TEXT NOT NULL REFERENCES Asset(id), version TEXT NOT NULL,
                position INTEGER NOT NULL, duration INTEGER NOT NULL, watched INTEGER NOT NULL,
                updated INTEGER NOT NULL, session TEXT NOT NULL, seq INTEGER NOT NULL, revision INTEGER NOT NULL,
                profile TEXT NOT NULL DEFAULT 'default', PRIMARY KEY(profile,asset,version))
            """);
        db.Execute("CREATE INDEX Progress_updated ON Progress(updated DESC)");
        db.Execute("""
            CREATE TABLE Segment(id TEXT PRIMARY KEY,asset TEXT NOT NULL REFERENCES Asset(id),
                version TEXT NOT NULL,kind INTEGER NOT NULL,start INTEGER NOT NULL,end INTEGER NOT NULL,
                confirmed INTEGER NOT NULL,origin TEXT NOT NULL,CHECK(start>=0 AND end>start))
            """);
        db.Execute("CREATE INDEX Segment_asset ON Segment(asset,version)");
        db.Execute("""
            CREATE TABLE ScanRun(id TEXT PRIMARY KEY,source TEXT NOT NULL REFERENCES Source(id),
                state TEXT NOT NULL,started INTEGER NOT NULL,finished INTEGER)
            """);
        db.Execute("PRAGMA user_version=1");
    }

    public List<MediaSource> Sources() => db.Query("""
        SELECT id,kind,library,name,root,credential,health,metadata,scan_include FROM Source WHERE disabled=0 ORDER BY name
        """, r => new MediaSource(r.Text(0)!, (SourceKind)r.Number(1), (LibraryKind)r.Number(2),
            r.Text(3)!, r.Text(4)!, r.Text(5)!, r.Text(6)!, r.Number(7) != 0, (ScanIncludes)r.Number(8)));

    public MediaSource? FindSource(SourceKind kind, LibraryKind library, string root) =>
        Sources().FirstOrDefault(x => x.Kind == kind && x.Library == library &&
            string.Equals(x.Root, root, kind == SourceKind.WebDav ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase));

    public void SaveSource(MediaSource source)
    {
        if (db.Query("SELECT id FROM Source WHERE id=?", r => r.Text(0), source.Id).Count > 0)
        {
            db.Execute("""
                UPDATE Source SET library=?,name=?,credential=?,health=?,metadata=?,scan_include=?,disabled=0 WHERE id=?
                """, (int)source.Library, source.Name, source.CredentialRef, source.Health, source.MetadataEnabled, (int)source.Include, source.Id);
            return;
        }
        db.Execute("""
            INSERT INTO Source(id,kind,library,name,root,credential,health,metadata,scan_include) VALUES(?,?,?,?,?,?,?,?,?)
            ON CONFLICT(kind,root,library) DO UPDATE SET name=excluded.name,credential=excluded.credential,
                health=excluded.health,metadata=excluded.metadata,scan_include=excluded.scan_include,disabled=0
            """, source.Id, (int)source.Kind, (int)source.Library, source.Name, source.Root,
            source.CredentialRef, source.Health, source.MetadataEnabled, (int)source.Include);
    }

    public void Disable(MediaSource source) => db.Execute("UPDATE Source SET disabled=1,credential='' WHERE id=?", source.Id);
    public void Health(string source, string health) => db.Execute("UPDATE Source SET health=? WHERE id=?", health, source);

    public void BeginScan(string source, string generation) => db.Execute("""
        INSERT INTO ScanRun(id,source,state,started) VALUES(?,?,'Enumerating',?)
        """, generation, source, Now());

    public int Index(MediaSource source, string generation, DirectoryBatch batch)
    {
        int visible = 0;
        db.Transaction(() =>
        {
            bool hasRules = db.Query("SELECT 1 FROM ExcludedPath WHERE source=? LIMIT 1", r => r.Number(0), source.Id).Count > 0;
            foreach (var entry in batch.Entries)
            {
                if (entry.Directory || entry.IgnoreReason != null || !Names.IsVideo(entry.Name)) continue;
                string pathKey = PathKey(source.Kind, entry.Path);
                // Keep the exclusion independent of scan coverage and preserve the underlying asset for restoration.
                if (!hasRules || !HasExclusion(source.Id, pathKey)) visible++;
                string? previous = source.Kind == SourceKind.WebDav || entry.StableId != null ? null : db.Query("""
                    SELECT stable FROM Asset WHERE source=? AND path=? LIMIT 1
                    """, r => r.Text(0)!, source.Id, entry.Path).SingleOrDefault();
                string key = entry.StableId ?? previous
                    ?? (source.Kind == SourceKind.WebDav ? entry.Path : entry.Path.ToUpperInvariant());
                db.Execute("""
                    INSERT INTO Asset(id,source,stable,path,path_key,directory,name,size,modified,version,scan_version,etag,placeholder,parsed,generation,added)
                    VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)
                    ON CONFLICT(source,stable) DO UPDATE SET path=excluded.path,directory=excluded.directory,
                    path_key=excluded.path_key,name=excluded.name,size=excluded.size,modified=excluded.modified,
                    version=CASE WHEN Asset.scan_version=excluded.scan_version THEN Asset.version ELSE excluded.version END,
                    scan_version=excluded.scan_version,
                    etag=excluded.etag,placeholder=excluded.placeholder,
                    parsed=CASE WHEN json_extract(Asset.parsed,'$.CoordinatesConfirmed')=1 OR
                        (Asset.provider_id IS NOT NULL AND json_extract(Asset.parsed,'$.Kind')<>json_extract(excluded.parsed,'$.Kind'))
                        THEN Asset.parsed ELSE excluded.parsed END,
                    missing=0,first_absent=NULL,generation=excluded.generation
                    """, Guid.NewGuid().ToString(), source.Id, key, entry.Path, pathKey, batch.Directory, entry.Name, entry.Size,
                    entry.Modified, entry.Version, entry.Version, entry.ETag, entry.Placeholder,
                    JsonSerializer.Serialize(Names.Parse(source.Kind == SourceKind.WebDav ? Uri.UnescapeDataString(entry.Path) : entry.Path, source.Library), StoredJson),
                    generation, Now());
            }
        });
        return visible;
    }

    public void EndScan(string source, string generation, string state, IEnumerable<string> covered,
        IEnumerable<ScanExclusion>? excluded = null)
    {
        db.Transaction(() =>
        {
            db.Execute("UPDATE ScanRun SET state=?,finished=? WHERE id=?", state, Now(), generation);
            if (state is not ("Completed" or "PartialFailed")) return;
            long now = Now();
            var kind = (SourceKind)db.Query("SELECT kind FROM Source WHERE id=?", r => r.Number(0), source).Single();
            var directories = covered.ToArray();
            if (state == "Completed")
                db.Execute("DELETE FROM ScanExclusion WHERE source=?", source);
            else
                foreach (string directory in directories)
                {
                    string key = PathKey(kind, directory);
                    db.Execute("""
                        DELETE FROM ScanExclusion WHERE source=? AND
                            ((directory=0 AND parent_key=?) OR (directory=1 AND path_key=?))
                        """, source, key, key);
                }
            foreach (var rule in excluded ?? [])
                db.Execute("""
                    INSERT OR REPLACE INTO ScanExclusion(source,path_key,path,directory,reason,parent_key)
                    VALUES(?,?,?,?,?,?)
                    """, source, PathKey(kind, rule.Path), rule.Path, rule.Directory, rule.Reason, PathKey(kind, rule.Parent));
            if (excluded != null)
                db.Execute("UPDATE Asset AS a SET first_absent=NULL WHERE a.source=? AND first_absent IS NOT NULL AND " +
                    RuleExclusionSql, source);

            const string absent = """
                UPDATE Asset AS a SET missing=CASE WHEN first_absent<=? THEN 1 ELSE missing END,
                    first_absent=COALESCE(first_absent,?)
                WHERE source=? AND generation<>? AND generation<>'direct' AND NOT
                """;
            if (state == "Completed")
            {
                db.Execute(absent + " " + RuleExclusionSql, now - 86_400_000, now, source, generation);
                return;
            }
            foreach (var directory in directories)
                db.Execute(absent + " " + RuleExclusionSql + " AND directory=?", now - 86_400_000, now, source, generation, directory);
        });
    }

    private const string AssetColumns = """
        SELECT a.id,a.source,a.path,a.name,a.version,a.size,a.modified,a.etag,a.placeholder,a.parsed,
            CASE WHEN a.locked=1 THEN a.title_override
                ELSE coalesce(CASE WHEN a.local_version=a.version THEN a.local_title END,a.title_override) END,
            CASE WHEN a.locked=1 THEN a.overview
                ELSE coalesce(CASE WHEN a.local_version=a.version THEN a.local_overview END,a.overview) END,
            a.provider_id,a.locked,a.missing,m.details,
            CASE WHEN p.watched=1 THEN 100 WHEN p.duration>0 THEN min(100,p.position*100/p.duration) END,
            p.watched=0 AND p.position>=30000,
            CASE WHEN a.locked=1 THEN a.overview IS NOT NULL ELSE a.local_version=a.version AND a.local_overview IS NOT NULL END
        """;

    private const string AssetJoin = """
        FROM Asset a JOIN Source s ON a.source=s.id
        LEFT JOIN AssetMetadata m ON m.asset=a.id AND m.provider=a.provider_id AND m.kind=json_extract(a.parsed,'$.Kind')
        LEFT JOIN Progress p ON p.asset=a.id AND p.version=a.version AND p.profile='default'
        """;

    private const string RuleExclusionSql = """
        (EXISTS (SELECT 1 FROM ScanExclusion x WHERE x.source=a.source AND x.directory=0 AND x.path_key=a.path_key)
        OR EXISTS (SELECT 1 FROM ScanExclusion x WHERE x.source=a.source AND x.directory=1 AND
            (x.path_key='' OR substr(a.path_key,1,length(x.path_key)+1)=x.path_key||'/')))
        """;
    private const string VisibleAsset = "NOT EXISTS (SELECT 1 FROM ExcludedPath x WHERE x.source=a.source AND x.path_key=a.path_key) AND NOT " + RuleExclusionSql;

    private const string AssetFilter = AssetJoin + " WHERE s.disabled=0 AND " + VisibleAsset + " " + """
            AND (? IS NULL OR s.id=?)
                    AND (?='' OR instr(lower(a.name),lower(?))>0 OR instr(lower(a.parsed),lower(?))>0
                      OR instr(lower(a.title_override),lower(?))>0 OR instr(lower(a.local_title),lower(?))>0
                      OR instr(lower(json_extract(m.details,'$.OriginalTitle')),lower(?))>0)
            AND CASE ? WHEN '电影' THEN json_extract(a.parsed,'$.Kind')=0 AND a.provider_id BETWEEN 1 AND 2147483647
                WHEN '剧集' THEN json_extract(a.parsed,'$.Kind')=1 AND a.provider_id BETWEEN 1 AND 2147483647
                WHEN '待确认' THEN NOT coalesce(a.provider_id BETWEEN 1 AND 2147483647, 0)
                WHEN '继续观看' THEN p.watched=0 AND p.position>=30000
                WHEN '首页推荐' THEN s.name<>'@direct' OR (p.watched=0 AND p.position>=30000)
                WHEN '联网资料' THEN s.metadata=1 AND a.missing=0 AND
                    (a.provider_id IS NOT NULL OR a.locked=0) AND (? OR m.asset IS NULL OR m.fetched<?
                        OR ((json_extract(m.details,'$.PosterPath') IS NOT NULL OR json_extract(m.details,'$.BackdropPath') IS NOT NULL)
                            AND m.artwork_checked<?))
                WHEN '文件' THEN 1 ELSE s.name<>'@direct' END
        """;

    private const string SeriesIndex = """
        WITH TvFiles AS (
            SELECT a.id, a.provider_id,
                json_array(a.source,lower(trim(json_extract(a.parsed,'$.Title'))),json_extract(a.parsed,'$.Year')) AS title_key
            FROM Asset a JOIN Source s ON a.source=s.id
            WHERE s.disabled=0 AND json_extract(a.parsed,'$.Kind')=1 AND
        """ + " " + VisibleAsset + " " + """
        ), SeriesAliases AS (
            SELECT title_key, min(provider_id) AS provider_id FROM TvFiles
            WHERE provider_id IS NOT NULL GROUP BY title_key HAVING count(DISTINCT provider_id)=1
        ), SeriesMembers AS (
            SELECT t.id, coalesce('tv:' || t.provider_id, 'tv:' || alias.provider_id, 'local:' || t.title_key) AS series_key
            FROM TvFiles t LEFT JOIN SeriesAliases alias ON alias.title_key=t.title_key
        )
        """;

    public sealed record SeriesCover(string Key, Asset Asset, int FileCount);

    public (List<SeriesCover> Covers, int Count, int Page) BrowseSeries(string search, int page, int pageSize)
    {
        var args = AssetArguments(search, "剧集", null, false);
        string matching = SeriesIndex + """
            , Matching AS (
                SELECT DISTINCT series_key FROM SeriesMembers WHERE id IN (SELECT a.id
            """ + " " + AssetFilter + "))";
        int count = (int)db.Query(matching + " SELECT count(*) FROM Matching", r => r.Number(0), args).Single();
        int current = ClampPage(page, pageSize, count);
        if (count == 0) return ([], 0, 0);
        const string ranking = """
            , Covers AS (
                SELECT member.id, member.series_key, count(*) OVER(PARTITION BY member.series_key) AS file_count,
                    row_number() OVER(PARTITION BY member.series_key ORDER BY
                        json_extract(m.details,'$.PosterKey') IS NULL, a.missing, a.placeholder, a.provider_id IS NULL,
                        CASE WHEN json_extract(a.parsed,'$.Season')>0 THEN json_extract(a.parsed,'$.Season') ELSE 999 END,
                        json_extract(a.parsed,'$.Episodes[0]'), a.id) AS rank
                FROM SeriesMembers member JOIN Matching match ON match.series_key=member.series_key
                JOIN Asset a ON a.id=member.id
                LEFT JOIN AssetMetadata m ON m.asset=a.id AND m.provider=a.provider_id AND m.kind=1
                WHERE a.provider_id BETWEEN 1 AND 2147483647
            )
            """;
        var covers = db.Query(matching + ranking + " " + AssetColumns + ", c.series_key, c.file_count " + AssetJoin + """
             JOIN Covers c ON c.id=a.id AND c.rank=1
            ORDER BY coalesce(a.title_override,json_extract(a.parsed,'$.Title')) COLLATE NOCASE, c.series_key
            LIMIT ? OFFSET ?
            """, r => new SeriesCover(r.Text(19)!, ReadAsset(r), (int)r.Number(20)), [.. args, pageSize, current * pageSize]);
        return (covers, count, current);
    }

    public string? SeriesKey(string assetId) => db.Query(SeriesIndex + " SELECT series_key FROM SeriesMembers WHERE id=?",
        r => r.Text(0), assetId).SingleOrDefault();

    public List<Asset> SeriesEpisodes(Asset current) => db.Query(SeriesIndex + " " + AssetColumns + " " + AssetJoin + """
         JOIN SeriesMembers sm ON sm.id=a.id
        WHERE sm.series_key=(SELECT series_key FROM SeriesMembers WHERE id=?) AND a.source=? AND a.id<>?
        ORDER BY a.name, a.id
        """, ReadAsset, current.Id, current.SourceId, current.Id);

    public List<int> Seasons(string series) => db.Query(SeriesIndex + """
         SELECT DISTINCT coalesce(json_extract(a.parsed,'$.Season'),-1) AS season
        FROM SeriesMembers sm JOIN Asset a ON a.id=sm.id WHERE sm.series_key=? AND a.provider_id BETWEEN 1 AND 2147483647
        ORDER BY CASE WHEN season>0 THEN 0 WHEN season=0 THEN 1 ELSE 2 END, season
        """, r => (int)r.Number(0), series);

    public (List<Asset> Assets, int Count, int Page) BrowseEpisodes(string series, int season, int page, int pageSize)
    {
        const string filter = """
             JOIN SeriesMembers sm ON sm.id=a.id
            WHERE sm.series_key=? AND coalesce(json_extract(a.parsed,'$.Season'),-1)=?
                AND a.provider_id BETWEEN 1 AND 2147483647
            """;
        int count = (int)db.Query(SeriesIndex + " SELECT count(*) " + AssetJoin + filter, r => r.Number(0), series, season).Single();
        int current = ClampPage(page, pageSize, count);
        var episodes = count == 0 ? [] : db.Query(SeriesIndex + " " + AssetColumns + " " + AssetJoin + filter + """
             ORDER BY json_extract(a.parsed,'$.Episodes[0]') IS NULL, json_extract(a.parsed,'$.Episodes[0]'), a.name, a.id
            LIMIT ? OFFSET ?
            """, ReadAsset, series, season, pageSize, current * pageSize);
        return (episodes, count, current);
    }

    public List<Asset> SeriesFiles(string series) => db.Query(SeriesIndex + " " + AssetColumns + " " + AssetJoin + """
         JOIN SeriesMembers sm ON sm.id=a.id
        WHERE sm.series_key=? AND a.provider_id BETWEEN 1 AND 2147483647
        """, ReadAsset, series);

    private const string RankedHome = """
        WITH Home AS (
            SELECT a.id, row_number() OVER (
                PARTITION BY CASE
                    WHEN json_extract(a.parsed,'$.Kind')<>1 THEN 'asset:' || a.id
                    WHEN a.provider_id IS NOT NULL THEN 'tv:' || a.provider_id
                    ELSE 'title:' || json_array(a.source,coalesce(a.title_override,json_extract(a.parsed,'$.Title')),
                        json_extract(a.parsed,'$.Year'))
                END ORDER BY CASE WHEN p.watched=0 AND p.position>=30000 THEN 0 ELSE 1 END,
                    CASE WHEN p.watched=0 AND p.position>=30000 THEN p.updated ELSE a.added END DESC, a.name, a.id
            ) AS priority
            FROM Asset a JOIN Source s ON s.id=a.source
            LEFT JOIN Progress p ON p.asset=a.id AND p.version=a.version AND p.profile='default'
            WHERE s.disabled=0 AND (s.name<>'@direct' OR (p.watched=0 AND p.position>=30000)) AND
        """ + " " + VisibleAsset + " " + """
        )
        """;

    private static string Preamble(string filter) => filter == "首页推荐" ? RankedHome + " " : "";
    private static string FilterSql(string filter) => filter == "首页推荐"
        ? AssetFilter + " AND a.id IN (SELECT id FROM Home WHERE priority=1)" : AssetFilter;

    public List<Asset> Assets(string search = "", string filter = "", string? source = null, bool forceMetadata = false) =>
        QueryAssets(AssetArguments(search, filter, source, forceMetadata), filter, search.Length > 0 ? 500 : 50_000, 0);

    public Asset? VisibleFile(string source, string id) => db.Query(AssetColumns + " " + AssetJoin +
        " WHERE a.source=? AND a.id=? AND s.disabled=0 AND " + VisibleAsset, ReadAsset, source, id).SingleOrDefault();

    public int? FindSeriesProvider(Asset asset)
    {
        var parsed = asset.Parsed;
        if (asset.Matched || asset.ProviderId != null || asset.Missing || parsed.Kind != LibraryKind.Tv ||
            parsed.Season == null || parsed.Episodes.Length == 0 || parsed.NeedsReview ||
            parsed.IdConflict || parsed.Tmdb != null || parsed.Imdb != null) return null;

        var providers = db.Query("""
            SELECT DISTINCT a.provider_id
            FROM Asset target JOIN Asset a ON a.source=target.source AND a.directory=target.directory AND a.id<>target.id
            WHERE target.id=? AND a.missing=0 AND a.provider_id BETWEEN 1 AND 2147483647
                AND json_extract(a.parsed,'$.Kind')=1
                AND json_extract(a.parsed,'$.Title') COLLATE NOCASE=?
                AND json_extract(a.parsed,'$.Year') IS ?
                AND json_extract(a.parsed,'$.Season')=?
                AND json_array_length(a.parsed,'$.Episodes')>0
                AND coalesce(json_extract(a.parsed,'$.NeedsReview'),0)=0 AND
            """ + " " + VisibleAsset + " LIMIT 2", r => (int)r.Number(0), asset.Id, parsed.Title, parsed.Year, parsed.Season);
        return providers.Count == 1 ? providers[0] : null;
    }

    public List<(string Id, string Path)> MetadataQueue(string source, bool force) => db.Query(
        "SELECT a.id,a.path " + AssetFilter + " ORDER BY a.name,a.id",
        r => (Id: r.Text(0)!, Path: r.Text(1)!), AssetArguments("", "联网资料", source, force));

    public void RefreshParsedNames(MediaSource source)
    {
        var rows = db.Query("""
            SELECT id,path FROM Asset WHERE source=? AND provider_id IS NULL AND locked=0
                AND coalesce(json_extract(parsed,'$.CoordinatesConfirmed'),0)=0
                AND coalesce(json_extract(parsed,'$.ParserVersion'),0)<?
            """, r => (Id: r.Text(0)!, Path: r.Text(1)!), source.Id, Names.ParserVersion);
        if (rows.Count == 0) return;
        db.Transaction(() =>
        {
            foreach (var row in rows)
            {
                var parsed = Names.Parse(source.Kind == SourceKind.WebDav ? Uri.UnescapeDataString(row.Path) : row.Path, source.Library);
                db.Execute("UPDATE Asset SET parsed=? WHERE id=?", JsonSerializer.Serialize(parsed, StoredJson), row.Id);
            }
        });
    }

    public (List<Asset> Assets, int Count, int Page) Browse(string search, string filter, int page, int pageSize)
    {
        var args = AssetArguments(search, filter, null, false);
        int count = (int)Math.Min(search.Length == 0 ? 50_000 : 500,
            db.Query(Preamble(filter) + "SELECT count(*) " + FilterSql(filter), r => r.Number(0), args).Single());
        int current = ClampPage(page, pageSize, count);
        return (QueryAssets(args, filter, Math.Min(pageSize, count - current * pageSize), current * pageSize), count, current);
    }

    private static int ClampPage(int page, int pageSize, int count) => Math.Clamp(page, 0, Math.Max(0, (count - 1) / pageSize));

    private object?[] AssetArguments(string search, string filter, string? source, bool force) =>
        [source, source, search, search, search, search, search, search, filter,
            force, Now() - 30L * 86_400_000, Now() - 86_400_000];

    private List<Asset> QueryAssets(object?[] args, string filter, int limit, int offset)
    {
        if (limit <= 0) return [];
        string order = filter switch
        {
            "首页推荐" => """
                CASE WHEN p.watched=0 AND p.position>=30000 THEN 0 ELSE 1 END,
                CASE WHEN p.watched=0 AND p.position>=30000 THEN p.updated ELSE a.added END DESC
                """,
            "继续观看" => "p.updated DESC",
            "剧集" => """
                coalesce(a.title_override,json_extract(a.parsed,'$.Title')) COLLATE NOCASE,
                json_extract(a.parsed,'$.Season'), json_extract(a.parsed,'$.Episodes[0]')
                """,
            _ => "a.added DESC"
        };
        return db.Query(Preamble(filter) + AssetColumns + " " + FilterSql(filter) + " ORDER BY " + order + ", a.name, a.id LIMIT ? OFFSET ?",
            ReadAsset, [.. args, limit, offset]);
    }

    private static Asset ReadAsset(Sqlite.Row r) => new(r.Text(0)!, r.Text(1)!, r.Text(2)!, r.Text(3)!, r.Text(4)!,
        r.Number(5), r.Number(6), r.Text(7), r.Number(8) != 0, JsonSerializer.Deserialize<MediaName>(r.Text(9)!)!,
        r.Text(10), r.Text(11), r.Number(12) is > 0 and <= int.MaxValue ? (int)r.Number(12) : null,
        r.Number(13) != 0 || r.Number(12) > 0, r.Number(14) != 0,
        r.Text(15) is { } details ? JsonSerializer.Deserialize<MediaDetails>(details) : null,
        r.Text(16) == null ? null : r.Number(16), r.Number(17) != 0, r.Number(18) != 0);

    public Progress? GetProgress(Asset asset) => db.Query("""
        SELECT position,duration,watched,updated,revision FROM Progress WHERE asset=? AND version=? AND profile='default'
        """, r => new Progress(r.Number(0), r.Number(1), r.Number(2) != 0, r.Number(3), r.Number(4)), asset.Id, asset.Version).SingleOrDefault();

    public void BeginPlayback(Asset asset, string session) => playback = (asset.Id, asset.Version, session, 0);

    public Asset ConfirmVersion(Asset asset, string version)
    {
        db.Execute("UPDATE Asset SET version=? WHERE id=? AND version=?", version, asset.Id, asset.Version);
        bool confirmed = db.Query("SELECT version FROM Asset WHERE id=?", r => r.Text(0), asset.Id).SingleOrDefault() == version;
        if (!confirmed) throw new IOException("扫描期间媒体版本已变化，请重新选择文件。");
        return asset with { Version = version };
    }

    public bool SavePlayback(Asset asset, PlayerUpdate update)
    {
        if (playback is not { } active || active.Asset != asset.Id || active.Version != asset.Version ||
            active.Session != update.Session || update.Seq <= active.Seq) return false;
        playback = active with { Seq = update.Seq };
        if (update.Segment is { } segment && segment.Start >= 0 && segment.End > segment.Start && segment.End <= update.Duration)
            PutSegment(asset, segment);
        if (!update.Save || !update.Played || update.Position < 0) return true;
        db.Execute("""
            INSERT INTO Progress(asset,version,position,duration,watched,updated,session,seq,revision) VALUES(?,?,?,?,?,?,?,?,1)
            ON CONFLICT(profile,asset,version) DO UPDATE SET position=excluded.position,duration=excluded.duration,
                watched=max(Progress.watched,excluded.watched),updated=excluded.updated,
                session=excluded.session,seq=excluded.seq,revision=Progress.revision+1
            """, asset.Id, asset.Version, update.Position, update.Duration, update.Watched, Now(), update.Session, update.Seq);
        return true;
    }

    public void SetWatched(Asset asset, bool watched) => db.Execute("""
        INSERT INTO Progress(asset,version,position,duration,watched,updated,session,seq,revision)
        VALUES(?,?,0,0,?,0,'manual',0,1)
        ON CONFLICT(profile,asset,version) DO UPDATE SET watched=excluded.watched,revision=Progress.revision+1
        """, asset.Id, asset.Version, watched);

    public void SetWatched(IReadOnlyList<Asset> assets, bool watched) => db.Transaction(() =>
    {
        foreach (var asset in assets) SetWatched(CurrentBatchAsset(asset), watched);
    });

    public void EditMetadata(IReadOnlyList<Asset> assets, string? title, bool editOverview, string? overview) =>
        db.Transaction(() =>
        {
            foreach (var selected in assets)
            {
                var asset = CurrentBatchAsset(selected);
                db.Execute("UPDATE Asset SET title_override=?,overview=?,locked=1 WHERE id=?",
                    title ?? asset.Title, editOverview ? overview : asset.Overview, asset.Id);
            }
        });

    private Asset CurrentBatchAsset(Asset selected) =>
        VisibleFile(selected.SourceId, selected.Id) is { } asset && asset.Version == selected.Version
            ? asset : throw new IOException("所选文件已变化，请重新选择。");

    public List<Segment> Segments(Asset asset) => db.Query("""
        SELECT id,kind,start,end,confirmed,origin FROM Segment WHERE asset=? AND version=? ORDER BY start
        """, r => new Segment(r.Text(0)!, (SegmentKind)r.Number(1), r.Number(2), r.Number(3),
            r.Number(4) != 0, r.Text(5)!), asset.Id, asset.Version);

    public void PutSegment(Asset asset, Segment segment) => db.Execute("""
        INSERT INTO Segment(id,asset,version,kind,start,end,confirmed,origin) VALUES(?,?,?,?,?,?,?,?)
        ON CONFLICT(id) DO UPDATE SET start=excluded.start,end=excluded.end,confirmed=excluded.confirmed,origin=excluded.origin
        WHERE Segment.asset=excluded.asset AND Segment.version=excluded.version
        """, segment.Id, asset.Id, asset.Version, (int)segment.Kind, segment.Start, segment.End, segment.Confirmed, segment.Origin);

    public void ConfirmCoordinates(Asset asset, EpisodeCoordinates coordinates) => db.Transaction(() =>
    {
        SaveCoordinates(asset, coordinates);
        ClearMetadataRetry(asset);
    });

    private void SaveCoordinates(Asset asset, EpisodeCoordinates coordinates)
    {
        var parsed = asset.Parsed;
        if (parsed.ParserVersion < Names.ParserVersion)
        {
            var kind = (SourceKind)db.Query("SELECT kind FROM Source WHERE id=?", r => r.Number(0), asset.SourceId).Single();
            var path = kind == SourceKind.WebDav ? Uri.UnescapeDataString(asset.Path) : asset.Path;
            parsed = Names.Parse(path, parsed.Kind);
        }
        string name = JsonSerializer.Serialize(coordinates.Apply(parsed), StoredJson);
        if (db.Query("""
            UPDATE Asset SET parsed=? WHERE id=? AND version=? AND provider_id IS ?
            RETURNING 1
            """, r => r.Number(0), name, asset.Id, asset.Version, asset.ProviderId).Count != 1)
            throw new IOException("文件或资料绑定已变化，请重新选择。");
    }

    public void Correct(Asset asset, string title, string? overview, int? provider, MediaDetails? details = null,
        EpisodeCoordinates? coordinates = null)
    {
        db.Transaction(() =>
        {
            if (coordinates != null) SaveCoordinates(asset, coordinates);
            db.Execute("DELETE FROM AssetMetadata WHERE asset=? AND provider IS NOT ?", asset.Id, provider);
            db.Execute("UPDATE Asset SET title_override=?,overview=?,provider_id=?,locked=1 WHERE id=?",
                title, overview, provider, asset.Id);
            if (provider is int id && details != null) PutMetadata(asset, id, details);
            if (coordinates != null || provider != asset.ProviderId) ClearMetadataRetry(asset);
        });
    }

    public bool SaveScrapedMetadata(Asset asset, MetadataCandidate candidate, bool reuseSeriesBinding = false)
    {
        if (candidate.Details is not { } details || (asset.ProviderId is int current && current != candidate.Id)) return false;
        bool saved = false;
        db.Transaction(() =>
        {
            if (reuseSeriesBinding && (VisibleFile(asset.SourceId, asset.Id) is not { } target ||
                FindSeriesProvider(target) != candidate.Id)) return;
            var matches = db.Query("""
                SELECT 1 FROM Asset a JOIN Source s ON s.id=a.source WHERE a.id=? AND a.version=? AND a.missing=0
                    AND a.provider_id IS ? AND (a.locked=0 OR a.provider_id IS NOT NULL) AND s.disabled=0 AND s.metadata=1
                    AND json_extract(a.parsed,'$.Season') IS ? AND coalesce(json_extract(a.parsed,'$.Episodes'),'[]')=?
                """ + " AND " + VisibleAsset, r => r.Number(0), asset.Id, asset.Version, asset.ProviderId,
                asset.Parsed.Season, JsonSerializer.Serialize(asset.Parsed.Episodes));
            if (matches.Count != 1) return;
            db.Execute("""
                UPDATE Asset SET title_override=CASE WHEN locked=0 THEN ? ELSE title_override END,
                    overview=CASE WHEN locked=0 THEN ? ELSE overview END,provider_id=? WHERE id=?
                """, candidate.Title, candidate.Overview, candidate.Id, asset.Id);
            PutMetadata(asset, candidate.Id, details);
            saved = true;
        });
        return saved;
    }

    private void PutMetadata(Asset asset, int provider, MediaDetails details)
    {
        if (provider == asset.ProviderId && asset.Details is { } old)
            details = details with
            {
                PosterKey = details.PosterPath == old.PosterPath ? old.PosterKey : null,
                BackdropKey = details.BackdropPath == old.BackdropPath ? old.BackdropKey : null
            };
        db.Execute("""
            INSERT INTO AssetMetadata(asset,provider,kind,details,fetched,artwork_checked) VALUES(?,?,?,?,?,0)
            ON CONFLICT(asset) DO UPDATE SET provider=excluded.provider,kind=excluded.kind,
                details=excluded.details,fetched=excluded.fetched,artwork_checked=0
            """, asset.Id, provider, (int)asset.Parsed.Kind, JsonSerializer.Serialize(details, StoredJson), Now());
    }

    public void SaveArtwork(Asset asset, int provider, MediaDetails details)
    {
        db.Execute("""
            UPDATE AssetMetadata SET details=json_set(details,'$.PosterKey',coalesce(?,json_extract(details,'$.PosterKey')),
                '$.BackdropKey',coalesce(?,json_extract(details,'$.BackdropKey'))), artwork_checked=?
            WHERE asset=? AND provider=? AND kind=?
                AND json_extract(details,'$.PosterPath') IS ? AND json_extract(details,'$.BackdropPath') IS ?
                AND EXISTS (SELECT 1 FROM Asset a JOIN Source s ON s.id=a.source WHERE a.id=AssetMetadata.asset
                    AND a.version=? AND s.disabled=0 AND s.metadata=1 AND
            """ + " " + VisibleAsset + ")",
            details.PosterKey, details.BackdropKey, Now(), asset.Id, provider,
            (int)asset.Parsed.Kind, details.PosterPath, details.BackdropPath, asset.Version);
    }

    public bool SidecarChecked(Asset asset) => db.Query("""
        SELECT 1 FROM Asset WHERE id=? AND local_version=version AND version=?
        """, r => r.Number(0), asset.Id, asset.Version).Count > 0;

    public void AttachSidecar(Asset asset, string? title, string? overview) => db.Execute("""
        UPDATE Asset SET local_title=?,local_overview=?,local_version=? WHERE id=? AND version=?
        """, title, overview, asset.Version, asset.Id, asset.Version);

    public void Backup(string path) => db.BackupTo(path);
    public void Dispose() => db.Dispose();
    private long Now() => time.GetUtcNow().ToUnixTimeMilliseconds();
}

