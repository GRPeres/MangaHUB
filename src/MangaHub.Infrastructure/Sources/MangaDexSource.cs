using System.Text.Json;
using MangaHub.Core.Dto;
using MangaHub.Core.Services;
using MangaHub.Core.Sources;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace MangaHub.Infrastructure.Sources;

public sealed class MangaDexSource(HttpClient httpClient, IOptions<MangaHubOptions> options, IMemoryCache cache) : IMangaSource, IMangaDexCatalogLookup
{
    public string Name => "mangadex";
    public bool DiscoveryEnabled => options.Value.MangaDexEnabled;

    private sealed record DiscoveryTag(string Id, string Name, string Group);

    private async Task<IReadOnlyList<DiscoveryTag>> GetDiscoveryTagsAsync(CancellationToken token)
    {
        if (!options.Value.MangaDexEnabled) return [];
        return (await cache.GetOrCreateAsync("mangadex:discovery:tag-list", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(1);
            using var list = JsonDocument.Parse(await httpClient.GetStringAsync("/manga/tag", token));
            return list.RootElement.GetProperty("data").EnumerateArray().Select(item =>
            {
                var attributes = item.GetProperty("attributes");
                return new DiscoveryTag(ReadString(item, "id"), ReadLocalized(attributes.GetProperty("name")),
                    ReadString(attributes, "group"));
            }).ToArray();
        })) ?? [];
    }

    public async Task<string[]> GetDiscoveryGenresAsync(CancellationToken token) =>
        (await GetDiscoveryTagsAsync(token)).Where(tag => tag.Group == "genre")
            .Select(tag => tag.Name).Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();

    public async Task<IReadOnlyList<(RecommendationTitle Title, RecommendationFeatures Features)>> DiscoverAsync(
        IReadOnlyCollection<string> genres, IReadOnlyCollection<string> seedTags, CancellationToken token, int limit = 100)
    {
        if (!options.Value.MangaDexEnabled) return [];
        var query = $"/manga?limit={Math.Clamp(limit, 1, 100)}&order[followedCount]=desc&includes[]=cover_art&includes[]=author";
        if (genres.Count > 0 || seedTags.Count > 0)
        {
            var tags = await GetDiscoveryTagsAsync(token);
            var names = genres.Count > 0 ? genres : seedTags;
            var ids = tags.Where(tag => (genres.Count == 0 || tag.Group == "genre")
                    && names.Contains(tag.Name, StringComparer.OrdinalIgnoreCase))
                .Select(tag => tag.Id).Distinct().Order(StringComparer.Ordinal).Take(8);
            query += "&includedTagsMode=" + (genres.Count > 0 ? "AND" : "OR")
                + string.Concat(ids.Select(id => "&includedTags[]=" + Uri.EscapeDataString(id)));
        }

        return (await cache.GetOrCreateAsync("mangadex:discovery:" + query, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(30);
            using var list = JsonDocument.Parse(await httpClient.GetStringAsync(query, token));
            return list.RootElement.GetProperty("data").EnumerateArray().Select(item =>
            {
                var id = ReadString(item, "id");
                var data = item.GetProperty("attributes");
                var tags = data.GetProperty("tags").EnumerateArray().Select(tag => tag.GetProperty("attributes")).ToArray();
                string[] Tags(string group) => tags.Where(tag => ReadString(tag, "group") == group)
                    .Select(tag => ReadLocalized(tag.GetProperty("name"))).ToArray();
                var creators = item.GetProperty("relationships").EnumerateArray()
                    .Where(rel => ReadString(rel, "type") == "author" && rel.TryGetProperty("attributes", out var attr)
                        && attr.ValueKind == JsonValueKind.Object)
                    .Select(rel => ReadString(rel.GetProperty("attributes"), "name")).Where(name => name.Length > 0).ToArray();
                var format = ReadString(data, "originalLanguage") switch
                {
                    "ja" => CatalogMediaFormat.Manga, "ko" => CatalogMediaFormat.Manhwa,
                    "zh" or "zh-hk" => CatalogMediaFormat.Manhua, _ => CatalogMediaFormat.Unspecified
                };
                var features = new RecommendationFeatures(creators, Tags("genre"), Tags("theme"), format);
                var hasLinks = data.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Object;
                return (new RecommendationTitle(id, ReadLocalized(data.GetProperty("title")), string.Join(", ", creators),
                    string.Join(", ", features.Genres), ReadCoverUrl(item, id), id,
                    hasLinks ? ReadString(links, "mal") : "", hasLinks ? ReadString(links, "mu") : "",
                    data.TryGetProperty("description", out var description) ? ReadLocalized(description) : "",
                    ReadInt(data, "year"), CatalogMediaFormats.ToCode(format), ReadString(data, "status"),
                    ReportedLanguages: data.TryGetProperty("availableTranslatedLanguages", out var languages)
                        && languages.ValueKind == JsonValueKind.Array ? languages.EnumerateArray()
                            .Where(language => language.ValueKind == JsonValueKind.String)
                            .Select(language => language.GetString()!).ToArray() : []), features);
            }).Where(result => Guid.TryParse(result.Item1.Key, out _) && !string.IsNullOrWhiteSpace(result.Item1.Title)).ToArray();
        })) ?? [];
    }

    public async Task<string?> CheckDiscoveryLanguageAsync(Guid id, IReadOnlyList<string> languages, CancellationToken token)
    {
        if (!options.Value.MangaDexEnabled) return null;
        foreach (var language in languages.Take(4))
        {
            var query = $"/manga/{id:D}/feed?limit=10&includeExternalUrl=0&includeEmptyPages=0&includeUnavailable=0&includeFuturePublishAt=0"
                + "&translatedLanguage[]=" + Uri.EscapeDataString(language);
            var found = await cache.GetOrCreateAsync("mangadex:discovery:availability:" + query, async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(30);
                using var document = JsonDocument.Parse(await httpClient.GetStringAsync(query, token));
                return document.RootElement.GetProperty("data").EnumerateArray()
                    .Select(item => item.GetProperty("attributes"))
                    .Any(chapter => ReadInt(chapter, "pages") > 0 && ReadString(chapter, "externalUrl").Length == 0
                        && string.Equals(ReadString(chapter, "translatedLanguage"), language, StringComparison.OrdinalIgnoreCase));
            });
            if (found) return language;
        }
        return null;
    }

    public async Task<IReadOnlyList<MangaSearchResult>> SearchAsync(string query, CancellationToken cancellationToken)
    {
        if (!options.Value.MangaDexEnabled)
        {
            return [];
        }

        var response = await httpClient.GetAsync($"/manga?limit=12&title={Uri.EscapeDataString(query)}&includes[]=cover_art", cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var results = new List<MangaSearchResult>();

        foreach (var item in document.RootElement.GetProperty("data").EnumerateArray())
        {
            var id = item.GetProperty("id").GetString() ?? "";
            var attributes = item.GetProperty("attributes");
            var title = ReadLocalized(attributes.GetProperty("title"));
            var description = attributes.TryGetProperty("description", out var descriptions) ? ReadLocalized(descriptions) : "";
            var status = attributes.TryGetProperty("status", out var statusElement) ? statusElement.GetString() ?? "unknown" : "unknown";
            var alternateTitles = attributes.TryGetProperty("altTitles", out var alternatives)
                ? ReadAlternateTitles(alternatives, title)
                : [];
            var hasLinks = attributes.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Object;
            results.Add(new MangaSearchResult(id, title, description, ReadCoverUrl(item, id), status, Name, alternateTitles,
                hasLinks ? ReadString(links, "mal") : "", hasLinks ? ReadString(links, "mu") : ""));
        }

        return results;
    }

    public async Task<MangaSourceSeries?> GetSeriesAsync(string id, CancellationToken cancellationToken)
    {
        if (!options.Value.MangaDexEnabled || string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var cacheKey = $"mangadex:reader:series:{id}";
        if (cache.TryGetValue(cacheKey, out MangaSourceSeries? cached) && cached is not null)
        {
            return cached;
        }

        var response = await httpClient.GetAsync($"/manga/{Uri.EscapeDataString(id)}?includes[]=cover_art", cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (!document.RootElement.TryGetProperty("data", out var item)
            || !item.TryGetProperty("id", out var idElement)
            || !item.TryGetProperty("attributes", out var attributes))
        {
            return null;
        }

        var series = new MangaSourceSeries(
            idElement.GetString() ?? id,
            attributes.TryGetProperty("title", out var titles) ? ReadLocalized(titles) : "",
            attributes.TryGetProperty("description", out var descriptions) ? ReadLocalized(descriptions) : "",
            ReadCoverUrl(item, idElement.GetString() ?? id),
            ReadString(attributes, "status"),
            Name,
            ReadInt(attributes, "year"),
            ReadTags(attributes),
            attributes.TryGetProperty("altTitles", out var alternatives)
                ? ReadAlternateTitles(alternatives, attributes.TryGetProperty("title", out var titleElement) ? ReadLocalized(titleElement) : "")
                : []);
        cache.Set(cacheKey, series, TimeSpan.FromMinutes(Math.Max(1, options.Value.MangaDexReaderCacheMinutes)));
        return series;
    }

    public async Task<MangaDexCatalogMatch?> FindByMyAnimeListIdAsync(string myAnimeListId, string title, CancellationToken cancellationToken)
    {
        if (!options.Value.MangaDexEnabled
            || string.IsNullOrWhiteSpace(myAnimeListId)
            || string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var response = await httpClient.GetAsync($"/manga?limit=20&title={Uri.EscapeDataString(title)}", cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (!document.RootElement.TryGetProperty("data", out var data))
        {
            return null;
        }

        foreach (var item in data.EnumerateArray())
        {
            if (!item.TryGetProperty("id", out var idElement)
                || !item.TryGetProperty("attributes", out var attributes)
                || !attributes.TryGetProperty("links", out var links)
                || !links.TryGetProperty("mal", out var malId)
                || !string.Equals(malId.GetString(), myAnimeListId.Trim(), StringComparison.Ordinal))
            {
                continue;
            }

            var id = idElement.GetString() ?? "";
            var matchedTitle = attributes.TryGetProperty("title", out var titles) ? ReadLocalized(titles) : title.Trim();
            return string.IsNullOrWhiteSpace(id) ? null : new MangaDexCatalogMatch(id, matchedTitle);
        }

        return null;
    }

    public async Task<MangaDexCatalogIdentity?> GetIdentityAsync(string mangaDexId, CancellationToken cancellationToken)
    {
        if (!options.Value.MangaDexEnabled || string.IsNullOrWhiteSpace(mangaDexId))
        {
            return null;
        }

        var normalizedId = mangaDexId.Trim();
        var cacheKey = $"mangadex:catalog:identity:{normalizedId}";
        if (cache.TryGetValue(cacheKey, out MangaDexCatalogIdentity? cached) && cached is not null)
        {
            return cached;
        }

        var response = await httpClient.GetAsync($"/manga/{Uri.EscapeDataString(normalizedId)}", cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (!document.RootElement.TryGetProperty("data", out var item)
            || !item.TryGetProperty("id", out var idElement)
            || !item.TryGetProperty("attributes", out var attributes))
        {
            return null;
        }

        var title = attributes.TryGetProperty("title", out var titles) ? ReadLocalized(titles) : "";
        var alternateTitles = attributes.TryGetProperty("altTitles", out var alternatives)
            ? ReadAlternateTitles(alternatives, title)
            : [];
        var myAnimeListId = attributes.TryGetProperty("links", out var links)
            ? ReadString(links, "mal")
            : "";
        var identity = new MangaDexCatalogIdentity(idElement.GetString() ?? normalizedId, title, myAnimeListId, alternateTitles,
            links.ValueKind == JsonValueKind.Object ? ReadString(links, "mu") : "");
        cache.Set(cacheKey, identity, TimeSpan.FromMinutes(Math.Max(1, options.Value.MangaDexReaderCacheMinutes)));
        return identity;
    }

    public async Task<IReadOnlyList<MangaSourceChapter>> GetChaptersAsync(string seriesId, string? language, CancellationToken cancellationToken)
    {
        if (!options.Value.MangaDexEnabled || string.IsNullOrWhiteSpace(seriesId))
        {
            return [];
        }

        var normalizedLanguage = string.IsNullOrWhiteSpace(language) ? "all" : language.Trim().ToLowerInvariant();
        var cacheKey = $"mangadex:reader:chapters:{seriesId}:{normalizedLanguage}";
        if (cache.TryGetValue(cacheKey, out IReadOnlyList<MangaSourceChapter>? cached) && cached is not null)
        {
            return cached;
        }

        var chapters = new List<MangaSourceChapter>();
        var offset = 0;
        var total = int.MaxValue;
        var maximum = Math.Max(100, options.Value.MangaDexReaderMaxChapters);

        while (offset < total && offset < maximum)
        {
            var limit = Math.Min(100, maximum - offset);
            var languageFilter = normalizedLanguage == "all" ? "" : $"&translatedLanguage[]={Uri.EscapeDataString(normalizedLanguage)}";
            var response = await httpClient.GetAsync(
                $"/manga/{Uri.EscapeDataString(seriesId)}/feed?limit={limit}&offset={offset}{languageFilter}&includeExternalUrl=0&order[chapter]=asc",
                cancellationToken);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var data = document.RootElement.TryGetProperty("data", out var dataElement) ? dataElement : default;
            total = ReadInt(document.RootElement, "total") ?? 0;
            if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0)
            {
                break;
            }

            foreach (var item in data.EnumerateArray())
            {
                var id = ReadString(item, "id");
                if (string.IsNullOrWhiteSpace(id) || !item.TryGetProperty("attributes", out var attributes))
                {
                    continue;
                }

                var pageCount = ReadInt(attributes, "pages") ?? 0;
                if (pageCount <= 0)
                {
                    // Official/external MangaDex feed entries have no image pages to cache.
                    continue;
                }

                var number = ReadString(attributes, "chapter");
                chapters.Add(new MangaSourceChapter(
                    id,
                    string.IsNullOrWhiteSpace(number) ? "Extra" : number,
                    ReadString(attributes, "title"),
                    pageCount,
                    ReadString(attributes, "translatedLanguage")));
            }

            offset += data.GetArrayLength();
        }

        var uniqueChapters = chapters
            .GroupBy(
                chapter => string.Equals(chapter.Number, "Extra", StringComparison.OrdinalIgnoreCase)
                    ? $"{chapter.Number}:{chapter.Title}:{chapter.Id}"
                    : $"{chapter.Number}:{chapter.Language}",
                StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(chapter => chapter.Number, ChapterNumberComparer.Instance)
            .ToList();

        var expiration = TimeSpan.FromMinutes(Math.Max(1, options.Value.MangaDexReaderCacheMinutes));
        cache.Set(cacheKey, (IReadOnlyList<MangaSourceChapter>)uniqueChapters, expiration);
        return uniqueChapters;
    }

    public async Task<IReadOnlyList<MangaPage>> GetPagesAsync(string chapterId, CancellationToken cancellationToken, string imageQuality = "original")
    {
        if (!options.Value.MangaDexEnabled || string.IsNullOrWhiteSpace(chapterId))
        {
            return [];
        }

        var dataSaver = string.Equals(imageQuality, "data-saver", StringComparison.OrdinalIgnoreCase);
        var cacheKey = $"mangadex:reader:pages:{chapterId}:{(dataSaver ? "data-saver" : "data")}";
        if (cache.TryGetValue(cacheKey, out IReadOnlyList<MangaPage>? cached) && cached is not null)
        {
            return cached;
        }

        var response = await httpClient.GetAsync($"/at-home/server/{Uri.EscapeDataString(chapterId)}", cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var baseUrl = ReadString(document.RootElement, "baseUrl").TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl)
            || !document.RootElement.TryGetProperty("chapter", out var chapter)
            || string.IsNullOrWhiteSpace(ReadString(chapter, "hash"))
            || !chapter.TryGetProperty(dataSaver ? "dataSaver" : "data", out var files)
            || files.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var hash = ReadString(chapter, "hash");
        var pages = files.EnumerateArray()
            .Select((file, index) => new MangaPage(index, $"{baseUrl}/{(dataSaver ? "data-saver" : "data")}/{Uri.EscapeDataString(hash)}/{Uri.EscapeDataString(file.GetString() ?? string.Empty)}"))
            .Where(page => !page.Url.EndsWith("/", StringComparison.Ordinal))
            .ToList();

        var expiration = TimeSpan.FromMinutes(Math.Max(1, options.Value.MangaDexReaderCacheMinutes));
        cache.Set(cacheKey, (IReadOnlyList<MangaPage>)pages, expiration);
        return pages;
    }

    private static string ReadLocalized(JsonElement element)
    {
        if (element.TryGetProperty("en", out var en))
        {
            return en.GetString() ?? "";
        }

        var first = element.EnumerateObject().FirstOrDefault();
        return first.Value.ValueKind == JsonValueKind.String ? first.Value.GetString() ?? "" : "";
    }

    private static List<string> ReadAlternateTitles(JsonElement element, string title) => element.ValueKind != JsonValueKind.Array
        ? []
        : element.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.Object)
            .SelectMany(item => item.EnumerateObject())
            .Where(property => property.Value.ValueKind == JsonValueKind.String)
            .Select(property => property.Value.GetString()?.Trim() ?? "")
            .Where(value => !string.IsNullOrWhiteSpace(value) && !string.Equals(value, title, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToList();

    private static string ReadCoverUrl(JsonElement item, string mangaId)
    {
        if (!item.TryGetProperty("relationships", out var relationships) || relationships.ValueKind != JsonValueKind.Array)
        {
            return "";
        }

        string? fileName = null;
        foreach (var relationship in relationships.EnumerateArray())
        {
            if (!relationship.TryGetProperty("type", out var type)
                || !string.Equals(type.GetString(), "cover_art", StringComparison.OrdinalIgnoreCase)
                || !relationship.TryGetProperty("attributes", out var attributes)
                || !attributes.TryGetProperty("fileName", out var fileNameElement))
            {
                continue;
            }

            fileName = fileNameElement.GetString();
            break;
        }
        return string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(mangaId)
            ? ""
            : $"https://uploads.mangadex.org/covers/{mangaId}/{fileName}.256.jpg";
    }

    private static string ReadTags(JsonElement attributes)
    {
        if (!attributes.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Array)
        {
            return "";
        }

        return string.Join(", ", tags.EnumerateArray()
            .Where(tag => tag.TryGetProperty("attributes", out _))
            .Select(tag => tag.GetProperty("attributes"))
            .Where(tag => tag.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.Object)
            .Select(tag => ReadLocalized(tag.GetProperty("name")))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4));
    }

    private static string ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static int? ReadInt(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : element.TryGetProperty(property, out value) && value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out number)
                ? number
                : null;

}
