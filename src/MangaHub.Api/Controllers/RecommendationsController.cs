using System.Text.Json;
using MangaHub.Api.Services;
using MangaHub.Api.Repositories;
using MangaHub.Core.Dto;
using MangaHub.Core.Services;
using MangaHub.Infrastructure.Data;
using MangaHub.Infrastructure.Sources;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MangaHub.Api.Controllers;

[ApiController]
[Route("api/recommendations")]
public sealed class RecommendationsController(CurrentUserService currentUsers, MangaHubDbContext db,
    MangaDexSource mangaDex) : ControllerBase
{
    private sealed record PolicyRow(int Revision, string Mix, string? Previous);

    private async Task<ShelfPolicy> ReadPolicy(CancellationToken ct)
    {
        var row = await db.Database.SqlQueryRaw<PolicyRow>("""
            SELECT revision AS "Revision", mix AS "Mix", previous AS "Previous" FROM shelf_ranking_policy WHERE id = 1
            """).SingleAsync(ct);
        return new(row.Revision, JsonSerializer.Deserialize<RankingMix>(row.Mix)!,
            row.Previous == null ? null : JsonSerializer.Deserialize<RankingMix>(row.Previous));
    }

    [HttpPut("shelf-policy")]
    public async Task<IActionResult> Publish(PublishShelfRule request, CancellationToken ct)
    {
        var user = await currentUsers.GetCurrentUserAsync(Request, ct);
        if (user == null) return Unauthorized();
        if (!CurrentUserService.IsAdmin(user)) return StatusCode(403);
        if (request.Mix is not { Valid: true }) return BadRequest("Invalid ranking weights.");
        var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE shelf_ranking_policy SET previous = mix, mix = {JsonSerializer.Serialize(request.Mix)},
                revision = revision + 1 WHERE id = 1 AND revision = {request.Revision}
            """, ct);
        if (changed == 0) return Conflict("Live weights changed. Refresh before publishing.");
        return Ok(await ReadPolicy(ct));
    }

    [HttpGet]
    public async Task<IActionResult> Get(bool discover = false, bool readableOnly = true, Guid? basedOn = null,
        string? genres = null, bool forReaders = false, bool compareVectors = false, CancellationToken cancellationToken = default,
        bool rankingLab = false)
    {
        var user = await currentUsers.GetCurrentUserAsync(Request, cancellationToken);
        if (user is null) return Unauthorized();
        if ((discover || forReaders || compareVectors || rankingLab) && !CurrentUserService.IsAdmin(user)) return StatusCode(403);
        if (rankingLab && (discover || forReaders || compareVectors)) return BadRequest();
        if (compareVectors && (discover || basedOn is null)) return BadRequest("Select a catalog title to compare Shelf rankings.");
        if (forReaders && (!discover || basedOn is not null)) return BadRequest("Shared reader tastes are a separate discovery mode.");
        if (genres?.Length > 1000) return BadRequest("Genre filter is too long.");
        var selectedGenres = Split(genres ?? "").Take(8).ToArray();
        var languages = LanguagePreferences.Parse(user.PreferredLanguage).ToArray();
        var preferredChapters = CatalogReadability.PreferredChapters(db, languages);
        var externalReaders = CatalogReadability.ExternalReaders(db);
        var catalog = await db.MangaEntries.AsNoTracking().Select(manga => new
        {
            manga.Id, manga.Title, manga.Authors, manga.Category, manga.MediaType, manga.CoverUrl,
            manga.FirstPublishYear, manga.PublishingStatus, manga.ChapterCount,
            HasExternalReader = externalReaders.Contains(manga.Id), manga.MangaDexId, manga.MyAnimeListId, manga.MangaUpdatesId,
            Description = discover ? "" : manga.Description,
            Embedding = discover ? null : manga.RecommendationEmbedding,
            EmbeddingModel = discover ? null : manga.RecommendationEmbeddingModel,
            EmbeddingFingerprint = discover ? null : manga.RecommendationEmbeddingFingerprint,
            Language = preferredChapters.Where(row => manga.MangaDexId != "" && row.MangaEntryId == manga.Id)
                .OrderBy(row => row.Language).Select(row => row.Language).FirstOrDefault()
        }).ToListAsync(cancellationToken);
        var library = catalog.ToDictionary(row => row.Id);
        var genreOptions = catalog.SelectMany(row => Split(row.Category)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (discover)
        {
            try
            {
                var providerGenres = await mangaDex.GetDiscoveryGenresAsync(cancellationToken);
                if (providerGenres.Length > 0) genreOptions = providerGenres;
            }
            catch (HttpRequestException) { /* Catalog genres keep the picker usable if the provider is unavailable. */ }
        }
        var featuresById = catalog.ToDictionary(row => row.Id, row =>
            Features(row.Authors, row.Category, row.MediaType) with
            {
                SynopsisVector = row.Embedding is null ? null : MangaEmbedding.CurrentVector(
                    MangaEmbedding.Input(row.Description, row.Category), row.EmbeddingModel, row.EmbeddingFingerprint, row.Embedding)
            });
        var shelf = forReaders ? [] : await db.UserMangaEntries.AsNoTracking().Where(row => row.UserId == user.Id)
            .Select(row => new { row.MangaEntryId, row.ReadingStatus, row.Score }).ToListAsync(cancellationToken);
        var owned = shelf.Select(row => row.MangaEntryId).ToHashSet();
        var history = shelf.Where(row => library.ContainsKey(row.MangaEntryId)).Select(row =>
        {
            var manga = library[row.MangaEntryId];
            return new RecommendationReading(manga.Title, featuresById[manga.Id],
                row.ReadingStatus, row.Score);
        });
        var seedEntry = basedOn is { } seedId ? library.GetValueOrDefault(seedId) : null;
        if (basedOn is not null && seedEntry is null) return BadRequest("The reference title is no longer in the catalog.");
        var seed = seedEntry is null ? null : new RecommendationSeed(
            discover && Guid.TryParse(seedEntry.MangaDexId, out var remoteId) ? remoteId.ToString() : seedEntry.Id.ToString(),
            seedEntry.Title, featuresById[seedEntry.Id]);
        var filters = new RecommendationFilters(seed, selectedGenres);
        var titles = new Dictionary<string, RecommendationTitle>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<RecommendationCandidate>();
        var existingTitles = catalog.Select(row => row.Title.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (discover)
        {
            var mdIds = catalog.Select(row => Guid.TryParse(row.MangaDexId, out var id) ? id.ToString() : "")
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var malIds = catalog.Select(row => row.MyAnimeListId.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var muIds = catalog.Select(row => row.MangaUpdatesId.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool IsKnown(RecommendationTitle title) => mdIds.Contains(Guid.Parse(title.MangaDexId).ToString())
                || (title.MyAnimeListId.Length > 0 && malIds.Contains(title.MyAnimeListId))
                || (title.MangaUpdatesId.Length > 0 && muIds.Contains(title.MangaUpdatesId));
            if (forReaders)
                return await DiscoverForReadersAsync(selectedGenres, IsKnown, existingTitles, genreOptions, cancellationToken);
            IReadOnlyList<(RecommendationTitle Title, RecommendationFeatures Features)> remote;
            try { remote = await mangaDex.DiscoverAsync(selectedGenres, seed?.Features.Genres ?? [], cancellationToken); }
            catch (HttpRequestException) { return Problem("MangaDex discovery is currently unavailable.", statusCode: 502); }
            for (var index = 0; index < remote.Count; index++)
            {
                var (title, features) = remote[index];
                if (!titles.TryAdd(title.Key, title)) continue;
                candidates.Add(new(title.Key, title.Title, features, IsKnown(title), Popularity: remote.Count - index));
            }
        }
        else
        {
            var popularity = await db.UserMangaEntries.AsNoTracking().Where(row => row.ReadingStatus != "dropped")
                .GroupBy(row => row.MangaEntryId).Select(group => new { Id = group.Key, Count = group.Count() })
                .ToDictionaryAsync(row => row.Id, row => (long)row.Count, cancellationToken);
            foreach (var manga in catalog)
            {
                var availability = manga.Language is not null ? RecommendationAvailability.PreferredLanguage
                    : manga.HasExternalReader
                        ? RecommendationAvailability.ExternalReader : RecommendationAvailability.Unknown;
                var key = manga.Id.ToString();
                titles[key] = new(key, manga.Title, manga.Authors, manga.Category, manga.CoverUrl,
                    Description: manga.Description, Year: manga.FirstPublishYear, Format: manga.MediaType,
                    Status: manga.PublishingStatus, Availability: availability, Language: manga.Language,
                    ChapterCount: manga.ChapterCount);
                candidates.Add(new(key, manga.Title, featuresById[manga.Id],
                    true, owned.Contains(manga.Id), popularity.TryGetValue(manga.Id, out var count) ? count : null,
                    availability, manga.Language));
            }
        }

        var policy = discover ? null : await ReadPolicy(cancellationToken);
        if (rankingLab)
        {
            Response.Headers.CacheControl = "private, no-store";
            return Ok(new RankingSnapshot(user.Id, candidates.ToArray(),
                titles.ToDictionary(pair => pair.Key, pair => pair.Value.CoverUrl),
                shelf.Where(x => x.ReadingStatus == "done").Select(x => x.MangaEntryId.ToString()).ToArray(), policy!));
        }
        var ranked = MangaRecommendations.Rank(discover ? RecommendationScope.CatalogDiscovery : RecommendationScope.Shelf,
            candidates, history, discover ? 12 : 6, readableOnly: !discover && readableOnly, filters: filters,
            weights: policy?.Mix);
        RecommendationPick ToPick(MangaRecommendation result) => new(titles[result.Candidate.Key],
            result.Reason, result.RelatedTitle, discover && existingTitles.Contains(result.Candidate.Title.Trim()));
        var baseline = compareVectors && seed is not null
            ? MangaRecommendations.Rank(RecommendationScope.Shelf,
                candidates.Select(item => item with { Features = item.Features with { SynopsisVector = null } }),
                [], 6, readableOnly, filters with { BasedOn = seed with { Features = seed.Features with { SynopsisVector = null } } },
                policy!.Mix with { Vector = 0 })
                .Select(ToPick).ToArray()
            : null;
        return Ok(new RecommendationResponse(ranked.Select(ToPick).ToArray(),
            catalog.OrderByDescending(row => owned.Contains(row.Id)).ThenBy(row => row.Title)
                .Select(row => new RecommendationSeedOption(row.Id, row.Title)).ToArray(), GenreOptions: genreOptions,
            WithoutVectors: baseline, SeedHasVector: compareVectors ? seed?.Features.SynopsisVector is not null : null));
    }

    [HttpGet("availability/{id:guid}")]
    public async Task<IActionResult> Availability(Guid id, bool forReaders, CancellationToken cancellationToken)
    {
        var user = await currentUsers.GetCurrentUserAsync(Request, cancellationToken);
        if (user is null) return Unauthorized();
        if (!CurrentUserService.IsAdmin(user)) return StatusCode(403);
        if (!mangaDex.DiscoveryEnabled) return Problem("MangaDex availability checks are disabled.", statusCode: 503);
        try
        {
            var languages = forReaders ? await SharedLanguagesAsync(cancellationToken) : LanguagePreferences.Parse(user.PreferredLanguage);
            if (languages.Count == 0) return Ok(new { language = (string?)null, performed = false });
            var language = await mangaDex.CheckDiscoveryLanguageAsync(id, languages, cancellationToken);
            return Ok(new { language, performed = true });
        }
        catch (HttpRequestException) { return Problem("MangaDex availability could not be checked.", statusCode: 502); }
    }

    [HttpGet("taste-preference")]
    public async Task<IActionResult> GetTastePreference(CancellationToken token)
    {
        var user = await currentUsers.GetCurrentUserAsync(Request, token);
        return user is null ? Unauthorized() : Ok(new CatalogTastePreference(user.ShareCatalogRecommendationTaste));
    }

    [HttpPut("taste-preference")]
    public async Task<IActionResult> SetTastePreference(CatalogTastePreference preference, CancellationToken token)
    {
        var user = await currentUsers.GetCurrentUserAsync(Request, token);
        if (user is null) return Unauthorized();
        if (user.Role == "test") return StatusCode(403);
        user.ShareCatalogRecommendationTaste = preference.Enabled;
        await db.SaveChangesAsync(token);
        return Ok(preference);
    }

    private async Task<IActionResult> DiscoverForReadersAsync(string[] genres, Func<RecommendationTitle, bool> isKnown,
        HashSet<string> existingTitles, string[] genreOptions, CancellationToken token)
    {
        var signals = await db.UserMangaEntries.AsNoTracking()
            .Where(row => row.ReadingStatus != "dropped" && (row.Score >= 4 || row.ReadingStatus == "done")
                && db.Users.Any(user => user.Id == row.UserId && user.ShareCatalogRecommendationTaste && user.Role != "test"))
            .Select(row => new { row.UserId, row.ReadingStatus, row.Score, row.MangaEntry!.Category })
            .ToListAsync(token);
        var interests = SharedCatalogTaste.Interests(signals.Select(row =>
            new ReaderTasteSignal(row.UserId, Split(row.Category), row.ReadingStatus, row.Score)));
        if (interests.Length == 0) return Ok(new RecommendationResponse([], [], ReaderTasteAvailable: false, GenreOptions: genreOptions));

        var languages = (await SharedLanguagesAsync(token)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pools = new List<IReadOnlyList<RecommendationPick>>();
        foreach (var interest in interests)
        {
            var requiredGenres = genres.Append(interest).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            IReadOnlyList<(RecommendationTitle Title, RecommendationFeatures Features)> remote;
            try { remote = await mangaDex.DiscoverAsync(requiredGenres, [], token, limit: 40); }
            catch (HttpRequestException) { continue; }
            var titles = remote.GroupBy(item => item.Title.Key, StringComparer.Ordinal).Select(group => group.First()).ToArray();
            var byKey = titles.ToDictionary(item => item.Title.Key, item => item.Title, StringComparer.Ordinal);
            var candidates = titles.Select((item, index) => new RecommendationCandidate(item.Title.Key, item.Title.Title,
                item.Features, isKnown(item.Title), Popularity: titles.Length - index,
                Availability: item.Title.ReportedLanguages?.Any(languages.Contains) == true
                    ? RecommendationAvailability.ReportedPreferredLanguage : RecommendationAvailability.Unknown));
            var seed = new RecommendationSeed("", interest, new RecommendationFeatures([], [interest], []));
            pools.Add(MangaRecommendations.Rank(RecommendationScope.CatalogDiscovery, candidates, [], 12,
                filters: new(seed, requiredGenres)).Select(result => new RecommendationPick(
                    byKey[result.Candidate.Key], result.Reason, null, existingTitles.Contains(result.Candidate.Title.Trim()), interest)).ToArray());
        }
        if (pools.Count == 0) return Problem("MangaDex discovery is currently unavailable.", statusCode: 502);
        return Ok(new RecommendationResponse(SharedCatalogTaste.Interleave(pools, pick => pick.Title.Key, 12), [], GenreOptions: genreOptions));
    }

    private async Task<IReadOnlyList<string>> SharedLanguagesAsync(CancellationToken token) =>
        SharedCatalogTaste.Languages(await db.Users.AsNoTracking().Where(user => user.ShareCatalogRecommendationTaste && user.Role != "test")
            .Select(user => user.PreferredLanguage).ToListAsync(token));

    private static string[] Split(string value) => value.Split([',', ';', '|'],
        StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static RecommendationFeatures Features(string authors, string categories, string format) =>
        new(Split(authors), Split(categories), [], CatalogMediaFormats.Parse(format));
}
