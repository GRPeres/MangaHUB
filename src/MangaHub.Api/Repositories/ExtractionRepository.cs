using System.Text.Json;
using MangaHub.Core.Dto;
using MangaHub.Core.Services;
using MangaHub.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace MangaHub.Api.Repositories;

public sealed class ExtractionRepository(MangaHubDbContext db, IConfiguration config)
{
    private string Root => config["MangaHub:Extraction:CachePath"] ?? config["MangaHub:MangaDexCachePath"]!;
    public const string Version = "ocr-4";
    public bool Enabled => config["MangaHub:Extraction:Token"]?.Length >= 32 &&
        !string.IsNullOrWhiteSpace(Root) && config.GetValue<bool>("MangaHub:Extraction:Enabled");

    public Task Initialize(CancellationToken ct) => db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS extraction_lab (
            kind text NOT NULL, key text NOT NULL, data text NOT NULL,
            updated timestamptz NOT NULL DEFAULT now(), PRIMARY KEY(kind,key));
        """, ct);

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

    private record Source(Guid Id, string Series, string Title, string Number, string Language,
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
        var row = await Sources(id).SingleOrDefaultAsync(ct);
        if (row is null || index < 0 || index >= row.Pages || Find(row,reader) is not { } file)
            throw new FileNotFoundException();
        var image = await MangaHub.Infrastructure.Local.CbzArchiveReader.ReadPageAsync(file.Path, index, 16 * 1024 * 1024, ct)
            ?? throw new FileNotFoundException();
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(image.Bytes));
        return (new(id, index, hash), image);
    }
}
