using MangaHub.Api.Services;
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
    [HttpGet]
    public async Task<IActionResult> Get(bool discover = false, bool readableOnly = true, Guid? basedOn = null,
        string? genres = null, CancellationToken cancellationToken = default)
    {
        var user = await currentUsers.GetCurrentUserAsync(Request, cancellationToken);
        if (user is null) return Unauthorized();
        if (discover && !CurrentUserService.IsAdmin(user)) return StatusCode(403);
        if (genres?.Length > 240) return BadRequest("Genre filter is too long.");
        var selectedGenres = Split(genres ?? "").Take(8).ToArray();
        var languages = LanguagePreferences.Parse(user.PreferredLanguage).ToArray();
        var catalog = await db.MangaEntries.AsNoTracking().Select(manga => new
        {
            manga.Id, manga.Title, manga.Authors, manga.Category, manga.MediaType, manga.CoverUrl,
            manga.FallbackReaderUrl, manga.MangaDexId, manga.MyAnimeListId, manga.MangaUpdatesId,
            Description = discover ? "" : manga.Description,
            Embedding = discover ? null : manga.RecommendationEmbedding,
            EmbeddingModel = discover ? null : manga.RecommendationEmbeddingModel,
            EmbeddingFingerprint = discover ? null : manga.RecommendationEmbeddingFingerprint,
            Language = db.MangaDexLanguageLatestChapters.Where(row => row.MangaEntryId == manga.Id
                && languages.Contains(row.Language)).OrderBy(row => row.Language).Select(row => row.Language).FirstOrDefault()
        }).ToListAsync(cancellationToken);
        var library = catalog.ToDictionary(row => row.Id);
        var featuresById = catalog.ToDictionary(row => row.Id, row =>
            Features(row.Authors, row.Category, row.MediaType) with
            {
                SynopsisVector = row.Embedding is null ? null : MangaEmbedding.CurrentVector(
                    MangaEmbedding.Input(row.Description, row.Category), row.EmbeddingModel, row.EmbeddingFingerprint, row.Embedding)
            });
        var shelf = await db.UserMangaEntries.AsNoTracking().Where(row => row.UserId == user.Id)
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
            IReadOnlyList<(RecommendationTitle Title, RecommendationFeatures Features)> remote;
            try { remote = await mangaDex.DiscoverAsync(selectedGenres, seed?.Features.Genres ?? [], cancellationToken); }
            catch (HttpRequestException) { return Problem("MangaDex discovery is currently unavailable.", statusCode: 502); }
            for (var index = 0; index < remote.Count; index++)
            {
                var (title, features) = remote[index];
                if (!titles.TryAdd(title.Key, title)) continue;
                var exists = mdIds.Contains(Guid.Parse(title.MangaDexId).ToString())
                    || (title.MyAnimeListId.Length > 0 && malIds.Contains(title.MyAnimeListId))
                    || (title.MangaUpdatesId.Length > 0 && muIds.Contains(title.MangaUpdatesId));
                candidates.Add(new(title.Key, title.Title, features, exists, Popularity: remote.Count - index));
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
                    : Uri.TryCreate(manga.FallbackReaderUrl, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
                        ? RecommendationAvailability.ExternalReader : RecommendationAvailability.Unknown;
                var key = manga.Id.ToString();
                titles[key] = new(key, manga.Title, manga.Authors, manga.Category, manga.CoverUrl,
                    Availability: availability, Language: manga.Language);
                candidates.Add(new(key, manga.Title, featuresById[manga.Id],
                    true, owned.Contains(manga.Id), popularity.TryGetValue(manga.Id, out var count) ? count : null,
                    availability, manga.Language));
            }
        }

        var ranked = MangaRecommendations.Rank(discover ? RecommendationScope.CatalogDiscovery : RecommendationScope.Shelf,
            candidates, history, discover ? 12 : 6, readableOnly: !discover && readableOnly, filters: filters);
        return Ok(new RecommendationResponse(ranked.Select(result => new RecommendationPick(titles[result.Candidate.Key],
            result.Reason, result.RelatedTitle, discover && existingTitles.Contains(result.Candidate.Title.Trim()))).ToArray(),
            catalog.OrderByDescending(row => owned.Contains(row.Id)).ThenBy(row => row.Title)
                .Select(row => new RecommendationSeedOption(row.Id, row.Title)).ToArray()));
    }

    [HttpGet("availability/{id:guid}")]
    public async Task<IActionResult> Availability(Guid id, CancellationToken cancellationToken)
    {
        var user = await currentUsers.GetCurrentUserAsync(Request, cancellationToken);
        if (user is null) return Unauthorized();
        if (!CurrentUserService.IsAdmin(user)) return StatusCode(403);
        try
        {
            var language = await mangaDex.CheckDiscoveryLanguageAsync(id, LanguagePreferences.Parse(user.PreferredLanguage), cancellationToken);
            return Ok(new { language });
        }
        catch (HttpRequestException) { return Problem("MangaDex availability could not be checked.", statusCode: 502); }
    }

    private static string[] Split(string value) => value.Split([',', ';', '|'],
        StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static RecommendationFeatures Features(string authors, string categories, string format) =>
        new(Split(authors), Split(categories), [], CatalogMediaFormats.Parse(format));
}
