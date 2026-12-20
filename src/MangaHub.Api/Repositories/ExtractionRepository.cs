using System.Text.Json;
using MangaHub.Core.Dto;
using MangaHub.Core.Services;
using MangaHub.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace MangaHub.Api.Repositories;

public sealed class ExtractionRepository(MangaHubDbContext db, IConfiguration config, ILogger<ExtractionRepository>? logger = null)
{
    private string Root => config["MangaHub:Extraction:CachePath"] ?? config["MangaHub:MangaDexCachePath"]!;
    public const string Version = "ocr-7";
    // Existing translated pages remain compatible across detector tuning.
    public const string TranslationCacheVersion = "ocr-4";
    public bool Enabled => config["MangaHub:Extraction:Token"]?.Length >= 32 &&
        !string.IsNullOrWhiteSpace(Root) && config.GetValue<bool>("MangaHub:Extraction:Enabled");

    public Task Initialize(CancellationToken ct) => db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS extraction_lab (
            kind text NOT NULL, key text NOT NULL, data text NOT NULL,
            updated timestamptz NOT NULL DEFAULT now(), PRIMARY KEY(kind,key));
        CREATE INDEX IF NOT EXISTS ix_extraction_translation_timings
            ON extraction_lab(updated DESC) WHERE kind='beta-timing';
        -- Legacy keys were local-chapter-uuid/version/page-index/page-hash.
        -- Preserve the newest identifiable copy without parsing slashes inside version.
        INSERT INTO extraction_lab(kind,key,data,updated)
        SELECT 'beta-source-page',
            lower(s."ExternalId") || '/' || lower(c."SourceId") || '/' || c."PageCount" || '/' ||
                regexp_replace(substr(p.key,38), '/[0-9A-Fa-f]+$', '/'),
            json_build_object('Page',p.data::json,
                CASE WHEN c."ImageQuality" = 'data-saver' THEN 'Saver' ELSE 'Original' END,
                right(p.key,64))::text, p.updated
        FROM extraction_lab p
        JOIN chapters c ON c."Id"::text = split_part(p.key,'/',1)
        JOIN series s ON s."Id" = c."SeriesId"
        WHERE p.kind = 'beta-page' AND s."Source" = 'mangadex-cache'
            AND s."ExternalId" <> '' AND c."SourceId" <> ''
            AND p.key ~ '/[0-9]+/[0-9A-Fa-f]+$' AND right(p.key,65) LIKE '/%'
            AND NOT EXISTS (SELECT 1 FROM extraction_lab WHERE kind='migration' AND key='source-pages-1')
        ORDER BY p.updated DESC ON CONFLICT DO NOTHING;
        INSERT INTO extraction_lab(kind,key,data,updated)
        SELECT 'beta-source-ready',
            left(p.key,74) || lower(s."ExternalId") || '/' || lower(c."SourceId") || '/' ||
                c."PageCount" || '/' || (p.data::json->>'Version'),
            (p.data::jsonb - 'Chapter' || jsonb_build_object('SourceId',c."SourceId",
                'Pages',c."PageCount",'Quality',c."ImageQuality"))::text, p.updated
        FROM extraction_lab p
        JOIN chapters c ON c."Id"::text = split_part(p.key,'/',3)
        JOIN series s ON s."Id" = c."SeriesId"
        WHERE p.kind='beta-ready' AND s."Source"='mangadex-cache'
            AND s."ExternalId" = (p.data::json->>'MangaDexId')
            AND NOT EXISTS (SELECT 1 FROM extraction_lab WHERE kind='migration' AND key='source-pages-1')
        ON CONFLICT DO NOTHING;
        INSERT INTO extraction_lab(kind,key,data) VALUES ('migration','source-pages-1','true') ON CONFLICT DO NOTHING;
        """, ct);

    // Check exact page keys in one query without loading bubble payloads into the shelf.
    public async Task<HashSet<string>> CompleteSources(Dictionary<string, int> sources, CancellationToken ct)
    {
        if (sources.Count == 0) return [];
        var prefixes = sources.Keys.ToArray();
        var counts = sources.Values.ToArray();
        var complete = await db.Database.SqlQuery<string>($"""
            SELECT s.prefix AS "Value"
            FROM unnest({prefixes}, {counts}) AS s(prefix, pages)
            WHERE s.pages > 0 AND NOT EXISTS (
                SELECT 1 FROM generate_series(0, s.pages - 1) AS p(idx)
                WHERE NOT EXISTS (
                    SELECT 1 FROM extraction_lab
                    WHERE kind = 'beta-source-page' AND key = s.prefix || p.idx || '/'
                )
            )
            """).ToListAsync(ct);
        return complete.ToHashSet();
    }

    public Task DeleteSourceReady(string manga, string chapter, string version, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM extraction_lab WHERE kind='beta-source-ready'
                AND data::json->>'MangaDexId'={manga} AND data::json->>'SourceId'={chapter}
                AND data::json->>'Version'={version}
            """, ct);

    public Task CleanTimings(CancellationToken ct) => db.Database.ExecuteSqlRawAsync("""
        DELETE FROM extraction_lab WHERE kind='beta-timing' AND updated < now() - interval '336 hours'
        """, ct);

    public async Task SaveTiming(TranslationTiming timing)
    {
        // Never turn a diagnostic write failure into a failed translation.
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO extraction_lab(kind,key,data,updated)
                VALUES ('beta-timing',{Guid.NewGuid().ToString()},{JsonSerializer.Serialize(timing)},{timing.Finished})
                """, timeout.Token);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Could not persist translation timing");
        }
    }

    public async Task<TranslationTiming[]> Timings(CancellationToken ct)
    {
        var rows = await db.Database.SqlQueryRaw<string>("""
            SELECT data AS "Value" FROM extraction_lab
            WHERE kind='beta-timing' AND updated >= now() - interval '336 hours'
            ORDER BY updated DESC
            """).ToListAsync(ct);
        return rows.Select(row => JsonSerializer.Deserialize<TranslationTiming>(row)!).ToArray();
    }

    public Task Clean(CancellationToken ct) => db.Database.ExecuteSqlRawAsync("""
        DELETE FROM extraction_lab WHERE kind IN ('result','run') AND updated < now() - interval '30 days'
        """, ct);

    public async Task<T[]> List<T>(string kind, string prefix, CancellationToken ct)
    {
        var rows = await db.Database.SqlQuery<string>($"""
            SELECT data AS "Value" FROM extraction_lab WHERE kind={kind} AND starts_with(key,{prefix})
            ORDER BY updated DESC
            """).ToListAsync(ct);
        return rows.Select(x => JsonSerializer.Deserialize<T>(x)!).ToArray();
    }

    public Task Put<T>(string kind, string key, T value, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO extraction_lab(kind,key,data) VALUES ({kind},{key},{JsonSerializer.Serialize(value)})
            ON CONFLICT(kind,key) DO UPDATE SET data=excluded.data, updated=now()
            """, ct);

    public Task Delete(LabPage page, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM extraction_lab WHERE kind='reference' AND key={Key(page)}", ct);

    public static string Key(LabPage p) => $"{p.ChapterId}/{p.PageIndex}/{p.Hash}/";
    public static string ResultKey(LabPage p) => Key(p) + Version + "/";

    public static string[] Engines(string language) => language switch
    {
        "ja" or "zh" or "zh-hk" or "zh-cn" or "zh-tw" => ["small", "hybrid", "manga"],
        "ko" => ["korean"],
        "es" or "es-la" or "en" or "pt" or "pt-br" or "fr" or "de" or "it" or "id" or "vi"
            or "pl" or "nl" or "tr" or "ro" or "hu" or "cs" or "sv" or "fi" or "da" => ["small", "hybrid"],
        _ => []
    };

    internal record Source(Guid Id, string Series, string Title, string Number, string Language,
        string Quality, int Pages, string SourceId);
    private IQueryable<Source> Sources(Guid? id = null) => db.Chapters.AsNoTracking().Where(c => id == null || c.Id == id)
        .Where(c => c.Series != null && c.Series.Source == "mangadex-cache")
        .Select(c => new Source(c.Id, c.Series!.ExternalId, c.Series.Title, c.ChapterNumber,
            c.Language, c.ImageQuality, c.PageCount, c.SourceId));

    private static bool Safe(string value) => !string.IsNullOrEmpty(value) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private (string Path, bool Archived)? Find(Source c, bool reader = false)
    {
        if (!Safe(c.Series) || !Safe(c.SourceId)) return null;
        var suffix = Path.Combine("mangadex", c.Quality == "data-saver" ? "data-saver" : "", c.Series, c.SourceId + ".cbz");
        var root = reader ? config["MangaHub:MangaDexCachePath"] : Root;
        if (string.IsNullOrWhiteSpace(root)) return null;
        var active = Path.Combine(root, suffix);
        if (File.Exists(active)) return (active, false);
        var archive = Path.Combine(root, "archive", suffix);
        return File.Exists(archive) ? (archive, true) : null;
    }

    internal record StoredPage(int Index, string Data);

    public async Task<int[]> OutdatedPages(string prefix, int pages, CancellationToken ct) =>
        (await db.Database.SqlQuery<int>($"""
            SELECT p.idx AS "Value" FROM generate_series(0, {pages} - 1) AS p(idx)
            JOIN extraction_lab e ON e.kind='beta-source-page' AND e.key = {prefix} || p.idx || '/'
            WHERE e.data::json->>'DetectorVersion' IS DISTINCT FROM {Version}
              AND e.data::json->>'RejectedVersion' IS DISTINCT FROM {Version}
            ORDER BY p.idx
            """).ToListAsync(ct)).ToArray();

    internal async Task<(Source Source, List<StoredPage> Pages, Dictionary<int, string> Hashes)?> CachedPages(
        Guid chapter, string version, CancellationToken ct, int start = 0, bool? opening = null, Services.TranslationTrace? trace = null)
    {
        var source = await Sources(chapter).SingleOrDefaultAsync(ct);
        if (source == null || Find(source, reader: true) is not { } file) return null;
        var prefix = $"{source.Series.ToLowerInvariant()}/{source.SourceId.ToLowerInvariant()}/{source.Pages}/{version}/";
        var first = Math.Clamp(start, 0, Math.Max(0,source.Pages - 4));
        var segment = opening is null ? 0 : opening.Value ? 1 : 2;
        var rows = await db.Database.SqlQuery<StoredPage>($"""
            SELECT p.idx AS "Index", e.data AS "Data"
            FROM generate_series(0, {source.Pages} - 1) AS p(idx)
            JOIN extraction_lab e ON e.kind='beta-source-page' AND e.key = {prefix} || p.idx || '/'
            WHERE {segment} = 0 OR (p.idx BETWEEN {first} AND {first+3}) = ({segment} = 1)
            """).ToListAsync(ct);
        if (rows.Count == 0) return (source, rows, []);
        using var verification = trace?.Measure("CBZ hashes");
        var hashes = await MangaHub.Infrastructure.Local.CbzArchiveReader.PageHashesAsync(
            file.Path, rows.Select(r => r.Index).ToHashSet(), 16 * 1024 * 1024, ct);
        return (source, rows, hashes);
    }

    internal async Task<bool> BindQuality(string key, string previous, bool saver, string hash, CancellationToken ct) =>
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE extraction_lab SET updated=now(),
                data=(data::jsonb || jsonb_build_object({(saver ? "Saver" : "Original")}::text, {hash}::text))::text
            WHERE kind='beta-source-page' AND key={key} AND data={previous}
            """, ct) == 1;

    internal Task RecordHits(string visit, string version, int[] indices, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO extraction_lab(kind,key,data)
            SELECT 'beta-hit', {visit} || '/' || idx, {JsonSerializer.Serialize(version)}
            FROM unnest({indices}) AS hits(idx) ON CONFLICT DO NOTHING
            """, ct);

    public async Task<LabChapter[]> Inventory(CancellationToken ct)
    {
        var rows = await Sources().ToListAsync(ct);
        var chapters = new List<LabChapter>();
        foreach (var c in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (Find(c) is not { } file) continue;
            var language = c.Language.ToLowerInvariant();
            chapters.Add(new(c.Id, c.Series, c.Title, c.Number, language, c.Quality, c.Pages,
                file.Archived, Engines(language)));
        }
        return chapters.OrderBy(c => c.Title).ThenBy(c => c.Number.Length).ThenBy(c => c.Number).ToArray();
    }

    public async Task<(LabPage Page, ArchivePage Image)> Read(Guid id, int index, CancellationToken ct, bool reader = false)
    {
        var (page, image, _) = await ReadSource(id, index, ct, reader);
        return (page, image);
    }

    internal async Task<(LabPage Page, ArchivePage Image, Source Identity)> ReadSource(Guid id, int index, CancellationToken ct, bool reader)
    {
        var row = await Sources(id).SingleOrDefaultAsync(ct);
        if (row is null || index < 0 || index >= row.Pages || Find(row,reader) is not { } file)
            throw new FileNotFoundException();
        var image = await MangaHub.Infrastructure.Local.CbzArchiveReader.ReadPageAsync(file.Path, index, 16 * 1024 * 1024, ct)
            ?? throw new FileNotFoundException();
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(image.Bytes));
        return (new(id, index, hash), image, row);
    }
}
