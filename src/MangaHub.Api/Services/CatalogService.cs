using MangaHub.Api.Common;
using MangaHub.Api.Repositories;
using MangaHub.Core.Dto;
using MangaHub.Core.Models;
using MangaHub.Core.Services;
using MangaHub.Infrastructure.Sources;
using System.Text.Json;

namespace MangaHub.Api.Services;

public sealed class CatalogService(
    CatalogRepository catalog,
    IOpenLibraryClient openLibrary,
    MangaDexCatalogMatchService mangaDexMatches,
    MangaDexTitleMatchService mangaDexTitleMatches,
    CatalogIdentityEnrichmentService identityEnrichment,
    AdminIssueRepository issues,
    UsageTrackingService? usage = null,
    MangaSourceRegistry? sources = null,
    SeriesRepository? series = null)
{
    private static readonly SemaphoreSlim CreateLock = new(1, 1);

    public Task<List<CatalogMangaResponse>> SearchAsync(Guid userId, string? query, string preferredLanguage, int offset, int limit, bool readableOnly, CancellationToken cancellationToken) =>
        catalog.SearchAsync(userId, query, preferredLanguage, offset, limit, readableOnly, cancellationToken);

    public async Task<CatalogMangaResponse> CreateAsync(Guid currentUserId, MangaEntryRequest entry, CancellationToken cancellationToken,
        bool checkReadability = false)
    {
        await CreateLock.WaitAsync(cancellationToken);
        try
        {
            var details = await TryGetOpenLibraryDetailsAsync(entry.OpenLibraryKey, cancellationToken);
            var mangaUpdatesId = entry.MangaUpdatesId.Trim();
            var suppliedReaderLinks = ResolveReaderLinks(entry);
            await EnsureUniqueIdentitiesAsync(suppliedReaderLinks.MangaDexId, mangaUpdatesId, entry.MyAnimeListId.Trim(), null, cancellationToken);

            var readerLinks = await ResolveReaderLinksForCreateAsync(entry, cancellationToken);
            await EnsureUniqueIdentitiesAsync(readerLinks.MangaDexId, mangaUpdatesId, entry.MyAnimeListId.Trim(), null, cancellationToken);
            if (checkReadability)
                await ConfirmReaderAvailabilityAsync(entry, readerLinks, cancellationToken);

            var manga = new MangaEntry
            {
                CreatedByUserId = currentUserId,
                Title = entry.Title.Trim(),
                Authors = entry.Authors.Trim(),
                Category = TextRules.FirstNonEmpty(entry.Category, details?.Category),
                Description = TextRules.FirstNonEmpty(entry.Description, details?.Description),
                CoverUrl = entry.CoverUrl.Trim(),
                MetadataSource = entry.MetadataSource.Trim(),
                MyAnimeListId = entry.MyAnimeListId.Trim(),
                OpenLibraryKey = entry.OpenLibraryKey.Trim(),
                FirstPublishYear = entry.FirstPublishYear,
                MediaType = CatalogMediaFormats.Normalize(entry.MediaType),
                PublishingStatus = entry.PublishingStatus.Trim(),
                ChapterCount = entry.ChapterCount,
                VolumeCount = entry.VolumeCount,
                MangaDexId = readerLinks.MangaDexId,
                FallbackReaderUrl = readerLinks.FallbackReaderUrl,
                ReaderPreference = NormalizeReaderPreference(entry.ReaderPreference),
                MangaUpdatesId = mangaUpdatesId,
                LocalSeriesId = entry.LocalSeriesId
            };

            if (string.IsNullOrWhiteSpace(manga.CoverUrl))
                issues.Add(new AdminIssue
                {
                    Kind = AdminIssueTypes.CoverImage,
                    SubjectType = AdminIssueTypes.CatalogManga,
                    SubjectId = manga.Id,
                    TitleSnapshot = manga.Title,
                    MetadataJson = JsonSerializer.Serialize(new { coverUrl = manga.CoverUrl })
                });
            await catalog.AddAsync(manga, cancellationToken);
            await identityEnrichment.QueueAsync(currentUserId, cancellationToken);
            if (usage is not null) await usage.TrackAsync(currentUserId, UsageEventTypes.CatalogCreated, manga.Id, cancellationToken);
            return ApiMapping.ToCatalogMangaResponse(manga, false);
        }
        finally
        {
            CreateLock.Release();
        }
    }

    public async Task<CatalogMangaResponse?> UpdateAsync(Guid currentUserId, Guid entryId, MangaEntryRequest entry, CancellationToken cancellationToken)
    {
        var manga = await catalog.GetByIdAsync(entryId, cancellationToken);
        if (manga is null)
        {
            return null;
        }

        manga.Title = entry.Title.Trim();
        manga.Authors = entry.Authors.Trim();
        manga.Category = entry.Category.Trim();
        manga.Description = entry.Description.Trim();
        manga.CoverUrl = entry.CoverUrl.Trim();
        manga.MetadataSource = entry.MetadataSource.Trim();
        manga.MyAnimeListId = entry.MyAnimeListId.Trim();
        manga.OpenLibraryKey = entry.OpenLibraryKey.Trim();
        manga.FirstPublishYear = entry.FirstPublishYear;
        manga.MediaType = CatalogMediaFormats.Normalize(entry.MediaType);
        var publishingStatus = entry.PublishingStatus.Trim();
        if (!string.Equals(manga.PublishingStatus, publishingStatus, StringComparison.OrdinalIgnoreCase))
        {
            manga.PublishingHiatusOverride = string.Equals(publishingStatus, "hiatus", StringComparison.OrdinalIgnoreCase);
            manga.PublishingHiatusSource = "";
            manga.PublishingCompletionSource = "";
            manga.MangaDexNonHiatusSince = null;
        }
        manga.PublishingStatus = publishingStatus;
        manga.ChapterCount = entry.ChapterCount;
        manga.VolumeCount = entry.VolumeCount;
        var readerLinks = ResolveReaderLinks(entry);
        var mangaUpdatesId = entry.MangaUpdatesId.Trim();
        await EnsureUniqueIdentitiesAsync(readerLinks.MangaDexId, mangaUpdatesId, entry.MyAnimeListId.Trim(), manga.Id, cancellationToken);

        manga.MangaDexId = readerLinks.MangaDexId;
        manga.FallbackReaderUrl = readerLinks.FallbackReaderUrl;
        manga.ReaderPreference = NormalizeReaderPreference(entry.ReaderPreference);
        manga.MangaUpdatesId = mangaUpdatesId;
        manga.MangaDexLastMatchAttemptAt = string.IsNullOrWhiteSpace(manga.MangaDexId) ? null : manga.MangaDexLastMatchAttemptAt;
        manga.MangaUpdatesLastMatchAttemptAt = string.IsNullOrWhiteSpace(manga.MangaUpdatesId) ? null : manga.MangaUpdatesLastMatchAttemptAt;
        manga.LocalSeriesId = entry.LocalSeriesId;
        manga.UpdatedAt = DateTimeOffset.UtcNow;

        await catalog.SaveChangesAsync(cancellationToken);
        await identityEnrichment.QueueAsync(currentUserId, cancellationToken);
        if (usage is not null) await usage.TrackAsync(currentUserId, UsageEventTypes.CatalogUpdated, manga.Id, cancellationToken);
        var isInShelf = await catalog.IsInUserShelfAsync(currentUserId, manga.Id, cancellationToken);
        return ApiMapping.ToCatalogMangaResponse(manga, isInShelf);
    }

    public async Task ReportFailedCreateAsync(Guid currentUserId, MangaEntryRequest entry, string reason, CancellationToken cancellationToken)
    {
        var title = entry.Title.Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        var issue = new AdminIssue
        {
            Kind = AdminIssueTypes.CatalogRegistrationFailure,
            SubjectType = AdminIssueTypes.CatalogAddition,
            SubjectId = Guid.NewGuid(),
            Priority = "normal",
            TitleSnapshot = title,
            MetadataJson = JsonSerializer.Serialize(new
            {
                entry.MetadataSource,
                entry.MyAnimeListId,
                mangaDexId = NormalizeMangaDexId(entry.MangaDexId),
                entry.MangaUpdatesId,
                failure = reason
            })
        };
        issues.Add(issue);
        issues.AddReport(new AdminIssueReport
        {
            AdminIssueId = issue.Id,
            ReporterUserId = currentUserId,
            Reason = "create-failed",
            Note = reason[..Math.Min(reason.Length, 800)]
        });
        await issues.SaveChangesAsync(cancellationToken);
    }

    private static ReaderLinks ResolveReaderLinks(MangaEntryRequest entry)
    {
        var mangaDexId = NormalizeMangaDexId(entry.MangaDexId);
        var fallbackReaderUrl = entry.FallbackReaderUrl.Trim();
        return new ReaderLinks(mangaDexId, fallbackReaderUrl);
    }

    private async Task ConfirmReaderAvailabilityAsync(MangaEntryRequest entry, ReaderLinks links, CancellationToken cancellationToken)
    {
        if (Uri.TryCreate(links.FallbackReaderUrl, UriKind.Absolute, out var url)
            && (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp)) return;
        if (entry.LocalSeriesId is { } localId && series is not null
            && await series.GetFirstChapterAsync(localId, cancellationToken) is { PageCount: > 0 }) return;

        if (!string.IsNullOrWhiteSpace(links.MangaDexId) && sources is not null)
        {
            try
            {
                var chapters = await sources.Get("mangadex").GetChaptersAsync(links.MangaDexId, null, cancellationToken);
                if (chapters.Any(chapter => chapter.PageCount > 0)) return;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException
                || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                throw new CatalogReaderConfirmationException("MangaDex chapters could not be verified. Retry, add an external reader link, or add the manga without a verified reader.");
            }
        }

        throw new CatalogReaderConfirmationException("No readable chapters were found. Add an external reader link or confirm that you want to add the manga without a reader.");
    }

    private async Task<ReaderLinks> ResolveReaderLinksForCreateAsync(MangaEntryRequest entry, CancellationToken cancellationToken)
    {
        var readerLinks = ResolveReaderLinks(entry);
        if (!string.IsNullOrWhiteSpace(readerLinks.MangaDexId)
            || !string.IsNullOrWhiteSpace(readerLinks.FallbackReaderUrl)
            || IsManualUntrackedEntry(entry))
        {
            return readerLinks;
        }

        // Metadata-selected additions must settle their MangaDex identity before they
        // can be persisted. The provider request runs through the interactive remote
        // queue, so the create request waits without bypassing API limits.
        var match = await mangaDexMatches.FindAsync(entry.MyAnimeListId, entry.Title, cancellationToken)
            ?? await mangaDexTitleMatches.FindAsync(entry.Title, cancellationToken);
        if (match is null || string.IsNullOrWhiteSpace(match.Id))
        {
            throw new CatalogIdentityResolutionException("MangaDex could not confirm this metadata selection. No catalog entry was created; try again, select a different match, or create it as an external-reader entry.");
        }

        return readerLinks with { MangaDexId = NormalizeMangaDexId(match.Id) };
    }

    private static bool IsManualUntrackedEntry(MangaEntryRequest entry) =>
        string.IsNullOrWhiteSpace(entry.MyAnimeListId)
        && (string.IsNullOrWhiteSpace(entry.MetadataSource)
            || string.Equals(entry.MetadataSource, "manual", StringComparison.OrdinalIgnoreCase));

    private async Task<OpenLibraryWorkDetails?> TryGetOpenLibraryDetailsAsync(string key, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        try
        {
            return await openLibrary.GetWorkAsync(key.Trim(), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        {
            // OpenLibrary enriches a save but must not be allowed to block a manual catalog entry.
            return null;
        }
    }

    private async Task EnsureUniqueIdentitiesAsync(
        string mangaDexId,
        string mangaUpdatesId,
        string myAnimeListId,
        Guid? currentEntryId,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(mangaDexId))
        {
            var existing = await catalog.FindByMangaDexIdAsync(mangaDexId, cancellationToken);
            if (existing is not null && existing.Id != currentEntryId)
            {
                throw new CatalogDuplicateIdentityException("MangaDex", mangaDexId, existing.Title);
            }
        }

        if (!string.IsNullOrWhiteSpace(mangaUpdatesId))
        {
            var existing = await catalog.FindByMangaUpdatesIdAsync(mangaUpdatesId, cancellationToken);
            if (existing is not null && existing.Id != currentEntryId)
            {
                throw new CatalogDuplicateIdentityException("MangaUpdates", mangaUpdatesId, existing.Title);
            }
        }

        if (!string.IsNullOrWhiteSpace(myAnimeListId))
        {
            var existing = await catalog.FindByMyAnimeListIdAsync(myAnimeListId, cancellationToken);
            if (existing is not null && existing.Id != currentEntryId)
            {
                throw new CatalogDuplicateIdentityException("MyAnimeList", myAnimeListId, existing.Title);
            }
        }
    }

    private static string NormalizeMangaDexId(string value)
    {
        var trimmed = value.Trim();
        if (Guid.TryParse(trimmed, out var id))
        {
            return id.ToString();
        }

        return TextRules.ExtractMangaDexId(trimmed);
    }

    private static string NormalizeReaderPreference(string value) =>
        ReaderPreference.Normalize(value);

    private sealed record ReaderLinks(string MangaDexId, string FallbackReaderUrl);
}

public sealed class CatalogDuplicateIdentityException(string provider, string id, string existingTitle)
    : InvalidOperationException($"A catalog manga using this {provider} ID already exists: '{existingTitle}' ({id}). Review the existing entry or resolve it from Admin Issues.");

public sealed class CatalogIdentityResolutionException(string message) : InvalidOperationException(message);
public sealed class CatalogReaderConfirmationException(string message) : InvalidOperationException(message);
