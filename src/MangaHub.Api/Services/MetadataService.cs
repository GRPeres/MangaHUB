using MangaHub.Core.Dto;
using MangaHub.Core.Services;
using MangaHub.Core.Sources;
using MangaHub.Api.Common;

namespace MangaHub.Api.Services;

public sealed class MetadataService(
    IMyAnimeListClient myAnimeList,
    IOpenLibraryClient openLibrary,
    IEnumerable<IMangaSource> sources,
    IMangaUpdatesClient mangaUpdates,
    MangaDexCatalogMatchService mangaDexMatches,
    MangaUpdatesCatalogMatchService mangaUpdatesMatches)
{
    public async Task<List<MetadataResult>> SearchAsync(string query, bool includeOpenLibrary, CancellationToken cancellationToken,
        Func<List<MetadataResult>, Task>? publish = null)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(8));
        var mal = SearchProviderAsync(async () => (await myAnimeList.SearchMangaAsync(query, budget.Token)).Take(12).ToList(), cancellationToken);
        var dex = SearchProviderAsync(() => SearchMangaDexAsync(query, budget.Token), cancellationToken);
        var updates = SearchProviderAsync(() => SearchMangaUpdatesAsync(query, budget.Token), cancellationToken);
        var library = SearchProviderAsync(async () => (await openLibrary.SearchAsync(query, budget.Token)).Take(12)
            .Select(item => new MetadataResult("openlibrary", item.Key, item.Title, item.Authors, item.CoverUrl,
                item.FirstPublishYear, item.Category, item.Description, "", "", null, null, item.Key, "", item.AlternateTitles ?? []))
            .ToList(), cancellationToken);

        var pending = new List<Task<List<MetadataResult>>> { mal, dex, updates, library };
        var results = new List<MetadataResult>();
        while (pending.Count > 0)
        {
            var completed = await Task.WhenAny(pending);
            pending.Remove(completed);
            var items = await completed;
            results.AddRange(items.Take(12));
            if (publish is not null && items.Count > 0)
                await publish(RankResults(query, results));
        }
        var alias = results.Where(item => item.Source is "myanimelist" or "mangaupdates")
            .Where(item => TitleScore(query, item.Title) >= 75 && NormalizeTitle(query) != NormalizeTitle(item.Title))
            .OrderByDescending(item => TitleScore(query, item.Title))
            .ThenBy(item => SourcePriority(item.Source))
            .FirstOrDefault();
        if (!budget.IsCancellationRequested && alias is not null
            && !results.Any(item => item.Source == "mangadex" && MatchesTitle(item, alias.Title)))
        {
            using var retry = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
            retry.CancelAfter(TimeSpan.FromMilliseconds(1200));
            var seen = results.Where(item => item.Source == "mangadex").Select(item => item.SourceId).ToHashSet();
            var extra = await SearchProviderAsync(() => SearchMangaDexAsync(alias.Title, retry.Token), cancellationToken);
            results.AddRange(extra.Where(item => MatchesTitle(item, alias.Title) && seen.Add(item.SourceId)).Take(3));
        }

        return RankResults(query, results);
    }

    private static List<MetadataResult> RankResults(string query, List<MetadataResult> results) =>
        CombineLinkedResults(results)
            .OrderByDescending(item => new[] { item.Title }.Concat(item.AlternateTitles ?? []).Max(title => TitleScore(query, title)))
            .ThenBy(item => SourcePriority(item.Source))
            .ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
            .Take(24).ToList();

    private static async Task<List<MetadataResult>> SearchProviderAsync(Func<Task<List<MetadataResult>>> search, CancellationToken token)
    {
        try { return await search(); }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or InvalidOperationException or System.Text.Json.JsonException or OperationCanceledException)
        { return []; }
    }

    private async Task<List<MetadataResult>> SearchMangaDexAsync(string query, CancellationToken cancellationToken)
    {
        try
        {
            var source = sources.FirstOrDefault(item => string.Equals(item.Name, "mangadex", StringComparison.OrdinalIgnoreCase));
            if (source is null) return [];
            var results = await source.SearchAsync(query, cancellationToken);
            return results.Select(item => new MetadataResult(
                "mangadex", item.Id, item.Title, "", "", null, "", item.Description,
                "", item.Status, null, null, "", item.MyAnimeListId, item.AlternateTitles ?? [],
                item.Id, item.MangaUpdatesId)).ToList();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            return [];
        }
    }

    private async Task<List<MetadataResult>> SearchMangaUpdatesAsync(string query, CancellationToken cancellationToken)
    {
        try
        {
            var results = await mangaUpdates.SearchSeriesAsync(query, cancellationToken);
            return results.Select(item => new MetadataResult(
                "mangaupdates", item.Id, item.Title, "", "", item.Year, item.Type, "",
                item.Type, "", null, null, "", "", item.AlternativeTitles.ToList())).ToList();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            return [];
        }
    }

    private static IEnumerable<MetadataResult> CombineLinkedResults(List<MetadataResult> results)
    {
        var dex = results.Where(item => item.Source == "mangadex").ToList();
        var used = new HashSet<MetadataResult>();
        foreach (var anchor in dex)
        {
            var group = new List<MetadataResult> { anchor };
            foreach (var source in new[] { "myanimelist", "mangaupdates" })
            {
                string Link(MetadataResult item) => source == "myanimelist" ? item.MyAnimeListId : item.MangaUpdatesId;
                var id = Link(anchor);
                if (string.IsNullOrWhiteSpace(id) || dex.Count(item => Link(item) == id) != 1) continue;
                var matches = results.Where(item => item.Source == source && item.SourceId == id).Take(2).ToArray();
                if (matches.Length == 1) group.Add(matches[0]);
            }

            used.UnionWith(group);
            var ordered = group.OrderBy(item => SourcePriority(item.Source)).ToList();
            var primary = ordered[0];
            string First(Func<MetadataResult, string> field) =>
                ordered.Select(field).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";
            yield return primary with
            {
                Authors = First(item => item.Authors),
                CoverUrl = First(item => item.CoverUrl),
                Category = First(item => item.Category),
                Description = First(item => item.Description),
                MediaType = First(item => item.MediaType),
                PublishingStatus = First(item => item.PublishingStatus),
                FirstPublishYear = ordered.Select(item => item.FirstPublishYear).FirstOrDefault(value => value is not null),
                MangaDexId = anchor.SourceId,
                MyAnimeListId = dex.Count(item => item.MyAnimeListId == anchor.MyAnimeListId) == 1 ? anchor.MyAnimeListId : "",
                MangaUpdatesId = dex.Count(item => item.MangaUpdatesId == anchor.MangaUpdatesId) == 1 ? anchor.MangaUpdatesId : "",
                LinkedSources = ordered.Select(item => item.Source).ToArray(),
                AlternateTitles = ordered.SelectMany(item => new[] { item.Title }.Concat(item.AlternateTitles ?? []))
                    .Where(title => !string.Equals(title, primary.Title, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            };
        }

        foreach (var item in results.Where(item => !used.Contains(item))) yield return item;
    }

    private static int SourcePriority(string source) => source switch
    {
        "myanimelist" => 0, "mangadex" => 1, "mangaupdates" => 2, _ => 3
    };

    private static int TitleScore(string query, string title)
    {
        var normalizedQuery = NormalizeTitle(query);
        var normalizedTitle = NormalizeTitle(title);
        if (normalizedQuery.Length == 0 || normalizedTitle.Length == 0) return 0;
        if (normalizedTitle == normalizedQuery) return 300;
        if (normalizedTitle.StartsWith(normalizedQuery, StringComparison.Ordinal)) return 200;
        if (normalizedTitle.Contains(normalizedQuery, StringComparison.Ordinal)) return 100;
        var words = Words(query);
        var index = 0;
        foreach (var word in Words(title))
            if (index < words.Length && word == words[index]) index++;
        if (words.Length >= 3 && index == words.Length) return 75;
        return 0;
    }

    private static string[] Words(string value) =>
        new string(value.ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : ' ').ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static bool MatchesTitle(MetadataResult item, string title) =>
        new[] { item.Title }.Concat(item.AlternateTitles ?? []).Any(candidate => TitleScore(title, candidate) == 300);

    public Task<MangaDexCatalogMatch?> FindMangaDexMatchAsync(string myAnimeListId, string title, CancellationToken cancellationToken) =>
        mangaDexMatches.FindAsync(myAnimeListId, title, cancellationToken);

    public Task<MangaUpdatesSearchResult?> FindMangaUpdatesMatchAsync(string title, string mediaType, int? firstPublishYear, CancellationToken cancellationToken) =>
        mangaUpdatesMatches.FindAsync(title, mediaType, firstPublishYear, cancellationToken);

    public async Task<MangaDexCatalogMatch?> FindMangaDexTitleMatchAsync(string title, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var exactMatch = (await SearchMangaDexAsync(title, cancellationToken))
            .FirstOrDefault(result => string.Equals(NormalizeTitle(result.Title), NormalizeTitle(title), StringComparison.OrdinalIgnoreCase));
        return exactMatch is null ? null : new MangaDexCatalogMatch(exactMatch.SourceId, exactMatch.Title);
    }

    public async Task<MetadataResult?> GetMangaDexMetadataAsync(string mangaDexId, CancellationToken cancellationToken)
    {
        var source = sources.FirstOrDefault(item => string.Equals(item.Name, "mangadex", StringComparison.OrdinalIgnoreCase));
        var normalizedId = TextRules.ExtractMangaDexId(mangaDexId);
        if (source is null || string.IsNullOrWhiteSpace(normalizedId)) return null;

        try
        {
            var series = await source.GetSeriesAsync(normalizedId, cancellationToken);
            if (series is null) return null;
            var fallbackCover = await FindFallbackCoverAsync(series.Title, cancellationToken);
            return new MetadataResult(
                "mangadex", series.Id, series.Title, "", fallbackCover, series.FirstPublishYear, series.Category, series.Description,
                "", series.Status, null, null, "", "", series.AlternateTitles ?? []);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            return null;
        }
    }

    public async Task<MetadataResult?> GetMangaUpdatesMetadataAsync(string mangaUpdatesId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(mangaUpdatesId)) return null;

        try
        {
            var details = await mangaUpdates.GetSeriesAsync(mangaUpdatesId.Trim(), cancellationToken);
            if (details is null) return null;
            var match = (await mangaUpdates.SearchSeriesAsync(details.Title, cancellationToken))
                .FirstOrDefault(item => string.Equals(item.Id, details.Id, StringComparison.OrdinalIgnoreCase));
            return new MetadataResult(
                "mangaupdates", details.Id, details.Title, "", "", match?.Year, match?.Type ?? "", "",
                match?.Type ?? "", details.Status, null, null, "", "", match?.AlternativeTitles?.ToList() ?? []);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string NormalizeTitle(string title)
    {
        var chars = title.Trim().ToLowerInvariant()
            .Where(char.IsLetterOrDigit)
            .ToArray();
        return new string(chars);
    }

    private async Task<string> FindFallbackCoverAsync(string title, CancellationToken cancellationToken)
    {
        try
        {
            var normalizedTitle = NormalizeTitle(title);
            var malCover = (await myAnimeList.SearchMangaAsync(title, cancellationToken))
                .OrderBy(item => string.Equals(NormalizeTitle(item.Title), normalizedTitle, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .Select(item => item.CoverUrl)
                .FirstOrDefault(IsUsableCoverUrl);
            if (!string.IsNullOrWhiteSpace(malCover)) return malCover;

            return (await openLibrary.SearchAsync(title, cancellationToken))
                .OrderBy(item => string.Equals(NormalizeTitle(item.Title), normalizedTitle, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .Select(item => item.CoverUrl)
                .FirstOrDefault(IsUsableCoverUrl) ?? "";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            return "";
        }
    }

    private static bool IsUsableCoverUrl(string url) => !string.IsNullOrWhiteSpace(url)
        && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && !uri.Host.EndsWith("mangadex.org", StringComparison.OrdinalIgnoreCase);
}
