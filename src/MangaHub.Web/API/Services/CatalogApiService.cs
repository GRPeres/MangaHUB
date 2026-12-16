using MangaHub.Core.Services;
using MangaHub.Web.Services;
using RecommendationResponse = MangaHub.Core.Dto.RecommendationResponse;
using CatalogTastePreference = MangaHub.Core.Dto.CatalogTastePreference;

namespace MangaHub.Web.API.Services;

public sealed class CatalogApiService(ApiHttpClient api, AppRefreshService refreshes)
{
    public Task<RecommendationResponse?> GetRecommendationsAsync(bool discover, bool readableOnly,
        Guid? basedOn, string genres, bool forReaders, CancellationToken cancellationToken, bool compareVectors = false) =>
        api.GetAsync<RecommendationResponse>($"/api/recommendations?discover={discover}&readableOnly={readableOnly}&forReaders={forReaders}&compareVectors={compareVectors}&genres={Uri.EscapeDataString(genres)}"
            + (basedOn.HasValue ? $"&basedOn={basedOn:D}" : ""), cancellationToken);

    public Task<MangaHub.Core.Services.RankingSnapshot?> GetRankingSnapshotAsync() =>
        api.GetAsync<MangaHub.Core.Services.RankingSnapshot>("/api/recommendations?rankingLab=true");

    public Task<ShelfPolicy?> PublishRankingAsync(PublishShelfRule rule) =>
        api.SendAsync<PublishShelfRule, ShelfPolicy>(HttpMethod.Put, "/api/recommendations/shelf-policy", rule);

    public sealed record DiscoveryAvailability(string? Language, bool Performed);

    public Task<DiscoveryAvailability?> CheckDiscoveryAvailabilityAsync(Guid id, bool forReaders, CancellationToken cancellationToken) =>
        api.GetAsync<DiscoveryAvailability>($"/api/recommendations/availability/{id:D}?forReaders={forReaders}", cancellationToken);

    public Task<CatalogTastePreference?> GetTastePreferenceAsync() =>
        api.GetAsync<CatalogTastePreference>("/api/recommendations/taste-preference");

    public Task<CatalogTastePreference?> SetTastePreferenceAsync(bool enabled) =>
        api.SendAsync<CatalogTastePreference, CatalogTastePreference>(
            HttpMethod.Put, "/api/recommendations/taste-preference", new(enabled));

    public async Task<List<CatalogMangaResponse>> GetCatalogAsync(string? queryText = null, string? language = null, int offset = 0, int limit = 500, bool readableOnly = false)
    {
        var queryParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(queryText)) queryParts.Add($"q={Uri.EscapeDataString(queryText)}");
        if (!string.IsNullOrWhiteSpace(language)) queryParts.Add($"language={Uri.EscapeDataString(language)}");
        queryParts.Add($"offset={Math.Max(offset, 0)}");
        queryParts.Add($"limit={Math.Clamp(limit, 1, 500)}");
        if (readableOnly) queryParts.Add("readableOnly=true");
        var query = queryParts.Count == 0 ? "" : $"?{string.Join('&', queryParts)}";
        return await api.GetAsync<List<CatalogMangaResponse>>($"/api/catalog{query}") ?? [];
    }

    public async Task<ApiCallResult<CatalogMangaResponse>> CreateCatalogMangaAsync(MangaEntryRequest request, bool allowUnverifiedReader = false)
    {
        var path = allowUnverifiedReader ? "/api/catalog?allowUnverifiedReader=true" : "/api/catalog";
        var result = await api.SendWithResultAsync<MangaEntryRequest, CatalogMangaResponse>(HttpMethod.Post, path, request);
        NotifyCatalogMutation(result.Value is not null);
        return result;
    }

    public async Task<ApiCallResult<CatalogMangaResponse>> UpdateCatalogMangaAsync(Guid entryId, MangaEntryRequest request)
    {
        var result = await api.SendWithResultAsync<MangaEntryRequest, CatalogMangaResponse>(HttpMethod.Put, $"/api/catalog/{entryId}", request);
        NotifyCatalogMutation(result.Value is not null);
        return result;
    }

    public async Task<MangaDexCacheResponse?> GetMangaDexCacheAsync(Guid entryId, string language) =>
        await api.GetAsync<MangaDexCacheResponse>($"/api/catalog/{entryId}/mangadex-cache?language={Uri.EscapeDataString(language)}");

    public async Task<MangaDexCacheResponse?> DownloadMangaDexChapterAsync(Guid entryId, string chapterNumber, string language)
    {
        var result = await api.SendAsync<CacheMangaDexChapterRequest, MangaDexCacheResponse>(
            HttpMethod.Post,
            $"/api/catalog/{entryId}/mangadex-cache/download",
            new CacheMangaDexChapterRequest(chapterNumber, language));
        NotifyCatalogMutation(result is not null);
        return result;
    }

    public async Task<MangaDexCacheResponse?> UpdateMangaDexChapterAsync(Guid entryId, Guid chapterId, UpdateCachedMangaDexChapterRequest request)
    {
        var result = await api.SendAsync<UpdateCachedMangaDexChapterRequest, MangaDexCacheResponse>(HttpMethod.Put, $"/api/catalog/{entryId}/mangadex-cache/{chapterId}", request);
        NotifyCatalogMutation(result is not null);
        return result;
    }

    public async Task<bool> DeleteMangaDexChapterAsync(Guid entryId, Guid chapterId)
    {
        var deleted = await api.DeleteAsync($"/api/catalog/{entryId}/mangadex-cache/{chapterId}");
        NotifyCatalogMutation(deleted);
        return deleted;
    }

    private void NotifyCatalogMutation(bool succeeded)
    {
        if (succeeded)
        {
            refreshes.Notify(AppRefreshScope.Catalog | AppRefreshScope.Shelf);
        }
    }
}

