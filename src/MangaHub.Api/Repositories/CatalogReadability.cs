using MangaHub.Core.Models;
using MangaHub.Infrastructure.Data;

namespace MangaHub.Api.Repositories;

internal static class CatalogReadability
{
    internal static IQueryable<MangaDexLanguageLatestChapter> PreferredChapters(MangaHubDbContext db, string[] languages) =>
        db.MangaDexLanguageLatestChapters.Where(row => languages.Contains(row.Language));

    internal static IQueryable<Guid> ExternalReaders(MangaHubDbContext db) =>
        db.MangaEntries.Where(manga => manga.FallbackReaderUrl.StartsWith("https://")
            || manga.FallbackReaderUrl.StartsWith("http://")).Select(manga => manga.Id);
}
