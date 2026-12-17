using MangaHub.Core.Models;
using MangaHub.Core.Services;
using MangaHub.Core.Sources;
using MangaHub.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace MangaHub.Api.Services;

public static class PlannedChapterPrefetch
{
    public static MangaSourceChapter? SelectOpeningChapter(
        IEnumerable<MangaSourceChapter> chapters, IReadOnlyList<string> languages) =>
        SelectOpeningChapter(chapters.Where(chapter => chapter.PageCount > 0), languages,
            chapter => chapter.Language, chapter => chapter.Number);

    public static async Task<Dictionary<string, string[]>> ReadPreferencesAsync(MangaHubDbContext db, CancellationToken token,
        ReaderTranslations? translations = null)
    {
        var planned = await (
            from shelf in db.UserMangaEntries
            join user in db.Users on shelf.UserId equals user.Id
            where shelf.ReadingStatus == "planned" && shelf.CurrentChapter == "" && shelf.MangaEntry!.MangaDexId != ""
            select new { shelf.MangaEntry!.MangaDexId, user.PreferredLanguage, user.Id, user.Role }).Distinct().ToListAsync(token);
        var preferences = planned.GroupBy(row => row.MangaDexId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(row => row.PreferredLanguage).ToArray(),
                StringComparer.OrdinalIgnoreCase);
        if (translations?.Configured != true) return preferences;
        foreach (var reader in planned.Where(row => row.Role == "admin").GroupBy(row => row.Id))
        {
            if (await translations.Settings(reader.Key, token) is not { Available: true, Enabled: true }) continue;
            var ids = reader.Select(row => row.MangaDexId).ToArray();
            var openings = await db.Chapters.AsNoTracking()
                .Where(c => c.Series!.Source == "mangadex-cache" && ids.Contains(c.Series.ExternalId) && c.PageCount > 0)
                .Select(c => new { c.Series!.ExternalId, c.Language, c.ChapterNumber }).ToListAsync(token);
            var languages = LanguagePreferences.Parse(reader.First().PreferredLanguage);
            foreach (var group in openings.GroupBy(c => c.ExternalId))
            {
                if (group.Any(c => LanguagePreferences.Contains(languages, c.Language))) continue;
                var first = group.Where(c => Repositories.ExtractionRepository.Engines(c.Language).Length > 0)
                    .OrderBy(c => c.ChapterNumber, ChapterNumberComparer.Instance).FirstOrDefault();
                if (first != null) preferences[group.Key] = [..preferences[group.Key], first.Language];
            }
        }
        return preferences;
    }

    public static HashSet<string> ProtectedChapterIds(MangaSeries series, IReadOnlyDictionary<string, string[]> preferences)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (!preferences.TryGetValue(series.ExternalId, out var languageLists)) return result;
        foreach (var list in languageLists)
        {
            var chapter = SelectOpeningChapter(series.Chapters.Where(chapter => chapter.PageCount > 0),
                LanguagePreferences.Parse(list), chapter => chapter.Language, chapter => chapter.ChapterNumber);
            if (chapter is not null) result.Add(chapter.SourceId);
        }
        return result;
    }

    private static T? SelectOpeningChapter<T>(IEnumerable<T> chapters, IReadOnlyList<string> languages,
        Func<T, string> language, Func<T, string> number) where T : class =>
        chapters.Where(chapter => LanguagePreferences.Contains(languages, language(chapter)))
            .OrderBy(chapter => LanguagePreferences.IndexOf(languages, language(chapter)))
            .ThenBy(number, ChapterNumberComparer.Instance)
            .FirstOrDefault();
}
