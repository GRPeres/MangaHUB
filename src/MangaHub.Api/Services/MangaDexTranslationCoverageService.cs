using System.Text.Json;
using System.Globalization;
using MangaHub.Core.Models;
using MangaHub.Core.Services;
using MangaHub.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace MangaHub.Api.Services;

/// <summary>
/// Finds MangaDex series whose readable translations have fallen materially behind
/// another page-bearing language. The issue is catalog-wide but its evidence is
/// calculated from every affected shelf owner's ordered language list.
/// </summary>
public sealed class MangaDexTranslationCoverageService(
    MangaHubDbContext db,
    AdminIssueNotificationService issueNotifications,
    ILogger<MangaDexTranslationCoverageService> logger,
    ReaderTranslations? translations = null)
{
    private const decimal GapThreshold = 2m;

    public async Task RefreshOpenAsync(Guid entry, CancellationToken ct)
    {
        if (await db.AdminIssues.AnyAsync(i => i.SubjectId == entry && i.Status == "open"
            && i.SubjectType == AdminIssueTypes.CatalogManga
            && (i.Kind == AdminIssueTypes.MangaDexLanguageCoverage || i.Kind == AdminIssueTypes.MangaDexTranslationAbandoned), ct))
            await RunAsync(entry, ct);
    }

    public Task<TranslationCoverageCheckResult> RunAsync(CancellationToken cancellationToken) => RunAsync(null, cancellationToken);

    public async Task<TranslationCoverageCheckResult> RunAsync(Guid? mangaEntryId, CancellationToken cancellationToken)
    {
        var shelves = await (
            from shelf in db.UserMangaEntries.AsNoTracking()
            join user in db.Users.AsNoTracking() on shelf.UserId equals user.Id
            join manga in db.MangaEntries.AsNoTracking() on shelf.MangaEntryId equals manga.Id
            where manga.MangaDexId != ""
                && (mangaEntryId == null || manga.Id == mangaEntryId)
                && (shelf.ReadingStatus == "reading" || shelf.ReadingStatus == "paused")
            select new ShelfLanguageContext(
                user.Id,
                manga.Id,
                manga.Title,
                manga.FallbackReaderUrl,
                manga.ExternalReaderLatestChapter,
                manga.CitedExternalChapter,
                manga.CitedExternalLanguage,
                manga.CitedExternalSource,
                user.PreferredLanguage,
                shelf.CurrentChapter,
                shelf.ExternalReaderLatestChapter))
            .ToListAsync(cancellationToken);

        if (shelves.Count == 0)
        {
            return new TranslationCoverageCheckResult(0, 0, 0);
        }

        var mangaIds = shelves.Select(item => item.MangaEntryId).Distinct().ToArray();
        var latestByManga = (await db.MangaDexLanguageLatestChapters.AsNoTracking()
                .Where(item => mangaIds.Contains(item.MangaEntryId))
                .ToListAsync(cancellationToken))
            .GroupBy(item => item.MangaEntryId)
            .ToDictionary(group => group.Key, group => group.ToList());

        var openIssues = await db.AdminIssues
            .Where(issue => (issue.Kind == AdminIssueTypes.MangaDexLanguageCoverage || issue.Kind == AdminIssueTypes.MangaDexTranslationAbandoned)
                && issue.SubjectType == AdminIssueTypes.CatalogManga
                && (mangaEntryId == null || issue.SubjectId == mangaEntryId)
                && issue.Status == "open")
            .ToListAsync(cancellationToken);

        // Readers with identical preferences may have different beta access.
        var ready = new Dictionary<(Guid User, Guid Entry), decimal?>();
        if (translations is { Configured: true })
            foreach (var user in shelves.Select(s => s.UserId).Distinct())
                foreach (var (entry, chapter) in await translations.ReadyChapters(user, cancellationToken))
                    ready[(user, entry)] = chapter;

        var evaluated = 0;
        var openedOrUpdated = 0;
        var resolved = 0;
        var now = DateTimeOffset.UtcNow;
        var coverageIssues = NormalizeLegacyIssues(openIssues, now);

        foreach (var mangaShelves in shelves.GroupBy(item => item.MangaEntryId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!latestByManga.TryGetValue(mangaShelves.Key, out var latest) || latest.Count == 0)
            {
                continue;
            }

            evaluated++;
            var allLanguageLatest = latest.Max(item => item.LatestChapter);
            // The fallback URL is catalog-wide. A reader's recorded progress proves the
            // external source reaches that chapter, even when they did not enter the
            // optional newest chapter they saw during the check-in.
            var latestExternalReaderChapter = mangaShelves
                .Where(item => !string.IsNullOrWhiteSpace(item.FallbackReaderUrl))
                .SelectMany(item => new[]
                {
                    item.CatalogExternalReaderLatestChapter,
                    ExternalCoverage(item.CurrentChapter, item.ExternalReaderLatestChapter)
                })
                .Where(chapter => chapter is not null)
                .Select(chapter => chapter!.Value)
                .DefaultIfEmpty()
                .Max();
            decimal? externalCoverage = latestExternalReaderChapter > 0m ? latestExternalReaderChapter : null;
            var affected = mangaShelves
                .Select(item => Evaluate(item, latest, allLanguageLatest, externalCoverage,
                    ready.GetValueOrDefault((item.UserId, item.MangaEntryId))))
                .Where(item => item.Gap > GapThreshold)
                .GroupBy(item => string.Join(",", item.PreferredLanguages), StringComparer.OrdinalIgnoreCase)
                .Select(group => group.OrderByDescending(item => item.Gap).First())
                .OrderByDescending(item => item.Gap)
                .ToList();

            if (affected.Count == 0)
            {
                if (coverageIssues.TryGetValue(mangaShelves.Key, out var recovered))
                {
                    recovered.Status = "resolved";
                    recovered.ReviewState = "auto_resolved";
                    recovered.ResolvedAt = now;
                    recovered.UpdatedAt = now;
                    recovered.ResolutionNote = "Readable coverage across preferred languages, external readers and completed MangaHub translations is within two chapters of the latest MangaDex release.";
                    resolved++;
                }
                continue;
            }

            var representative = mangaShelves.First();
            var maximumGap = affected.Max(item => item.Gap);
            var priority = GetPriority(maximumGap);
            var metadata = JsonSerializer.Serialize(new
            {
                latestAnyLanguageChapter = allLanguageLatest,
                threshold = GapThreshold,
                maximumChapterGap = maximumGap,
                priority,
                affectedLanguageSets = affected.Select(item => new
                {
                    preferredLanguages = item.PreferredLanguages,
                    latestPreferredLanguageChapter = item.PreferredLatest,
                    latestExternalReaderChapter = item.ExternalLatest,
                    latestMangaHubTranslationChapter = item.TranslatedLatest,
                    latestReadableChapter = item.ReadableLatest,
                    chaptersBehind = item.Gap
                }),
                availableLanguages = latest
                    .OrderByDescending(item => item.LatestChapter)
                    .Select(item => new { language = item.Language, latestChapter = item.LatestChapter }),
                fallbackReaderUrl = representative.FallbackReaderUrl,
                checkedAt = now
            });

            AdminIssue issue;
            var shouldNotify = true;
            if (coverageIssues.TryGetValue(mangaShelves.Key, out var existing))
            {
                shouldNotify = existing.Priority != priority
                    || IssueEvidence.ReadNumber(existing.MetadataJson, "maximumChapterGap") is { } previousGap
                        && maximumGap >= previousGap + 3;
                existing.MetadataJson = metadata;
                existing.Priority = priority;
                existing.UpdatedAt = now;
                issue = existing;
            }
            else
            {
                if (await IssueEvidence.WasDismissedAsync(db, AdminIssueTypes.MangaDexLanguageCoverage, mangaShelves.Key, metadata,
                    ["latestAnyLanguageChapter", "maximumChapterGap", "fallbackReaderUrl"], cancellationToken)) continue;
                issue = new AdminIssue
                {
                    Kind = AdminIssueTypes.MangaDexLanguageCoverage,
                    SubjectType = AdminIssueTypes.CatalogManga,
                    SubjectId = mangaShelves.Key,
                    Priority = priority,
                    TitleSnapshot = $"MangaDex language coverage: {representative.Title}",
                    MetadataJson = metadata,
                    ResolutionNote = "Add an external fallback reader for the affected languages, or wait for MangaDex translations to catch up."
                };
                db.AdminIssues.Add(issue);
            }
            if (shouldNotify)
                await issueNotifications.NotifyCoverageGapAsync(issue, new MangaEntry { Id = mangaShelves.Key, Title = representative.Title }, maximumGap, priority, cancellationToken);
            openedOrUpdated++;
        }

        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("MangaDex translation coverage checked {MangaCount} manga, opened or refreshed {IssueCount} issues, and resolved {ResolvedCount} recovered issues.", evaluated, openedOrUpdated, resolved);
        return new TranslationCoverageCheckResult(evaluated, openedOrUpdated, resolved);
    }

    public async Task<bool> HasSufficientFallbackCoverageAsync(Guid userId, Guid mangaEntryId, CancellationToken cancellationToken)
    {
        if (translations is { Configured: true }
            && (await translations.ReadyChapters(userId, cancellationToken)).TryGetValue(mangaEntryId, out var translated)
            && await WithinThresholdAsync(mangaEntryId, translated, cancellationToken)) return true;
        return await HasSufficientExternalCoverageAsync(userId, mangaEntryId, cancellationToken);
    }

    public async Task<bool> HasSufficientExternalCoverageAsync(Guid userId, Guid mangaEntryId, CancellationToken cancellationToken)
    {
        var shelf = await db.UserMangaEntries.AsNoTracking()
            .Where(entry => entry.UserId == userId && entry.MangaEntryId == mangaEntryId && entry.MangaEntry != null)
            .Select(entry => new
            {
                entry.CurrentChapter,
                entry.ExternalReaderLatestChapter,
                entry.MangaEntry!.FallbackReaderUrl,
                CatalogExternalReaderLatestChapter = entry.MangaEntry.ExternalReaderLatestChapter,
                entry.MangaEntry.CitedExternalChapter, entry.MangaEntry.CitedExternalLanguage,
                entry.MangaEntry.CitedExternalSource,
                PreferredLanguage = db.Users.Where(user => user.Id == userId).Select(user => user.PreferredLanguage).FirstOrDefault() ?? ""
            })
            .FirstOrDefaultAsync(cancellationToken);
        if (shelf is null || string.IsNullOrWhiteSpace(shelf.FallbackReaderUrl)) return false;

        var externalValues = await db.UserMangaEntries.AsNoTracking()
            .Where(entry => entry.MangaEntryId == mangaEntryId && entry.MangaEntry != null && entry.MangaEntry.FallbackReaderUrl != "")
            .Select(entry => new
            {
                entry.CurrentChapter,
                entry.ExternalReaderLatestChapter,
                CatalogExternalReaderLatestChapter = entry.MangaEntry!.ExternalReaderLatestChapter
            })
            .ToListAsync(cancellationToken);
        var externalLatest = externalValues
            .SelectMany(entry => new[]
            {
                entry.CatalogExternalReaderLatestChapter,
                ExternalCoverage(entry.CurrentChapter, entry.ExternalReaderLatestChapter)
            })
            .Where(chapter => chapter is not null)
            .Select(chapter => chapter!.Value)
            .DefaultIfEmpty(-1m)
            .Max();
        var cited = CitedChapter(shelf.FallbackReaderUrl, shelf.CitedExternalSource, shelf.CitedExternalLanguage,
            shelf.CitedExternalChapter, LanguagePreferences.Parse(shelf.PreferredLanguage));
        if (cited is { } chapter) externalLatest = Math.Max(externalLatest, chapter);
        if (externalLatest < 0m) return false;
        return await WithinThresholdAsync(mangaEntryId, externalLatest, cancellationToken);
    }

    private async Task<bool> WithinThresholdAsync(Guid mangaEntryId, decimal readable, CancellationToken cancellationToken)
    {
        var latest = await db.MangaDexLanguageLatestChapters.AsNoTracking()
            .Where(chapter => chapter.MangaEntryId == mangaEntryId)
            .Select(chapter => (decimal?)chapter.LatestChapter)
            .MaxAsync(cancellationToken);
        return latest is not null && latest.Value - readable <= GapThreshold;
    }

    private static TranslationCoverageEvaluation Evaluate(ShelfLanguageContext shelf, IReadOnlyList<MangaDexLanguageLatestChapter> latest, decimal allLanguageLatest, decimal? externalCoverage, decimal? translatedLatest)
    {
        var preferredLanguages = LanguagePreferences.Parse(shelf.PreferredLanguage);
        var preferredLatest = latest
            .Where(item => LanguagePreferences.Contains(preferredLanguages, item.Language))
            .Select(item => (decimal?)item.LatestChapter)
            .Max();
        var externalLatest = !string.IsNullOrWhiteSpace(shelf.FallbackReaderUrl) ? externalCoverage : null;
        var cited = CitedChapter(shelf.FallbackReaderUrl, shelf.CitedExternalSource, shelf.CitedExternalLanguage,
            shelf.CitedExternalChapter, preferredLanguages);
        if (cited is { } chapter && (externalLatest is null || chapter > externalLatest)) externalLatest = chapter;
        var readableLatest = new[] { preferredLatest, externalLatest, translatedLatest }.Max();
        return new TranslationCoverageEvaluation(preferredLanguages, preferredLatest, externalLatest, translatedLatest, readableLatest, allLanguageLatest - (readableLatest ?? 0m));
    }

    private static decimal? CitedChapter(string fallback, string source, string language, decimal? chapter, IReadOnlyList<string> preferred) =>
        chapter is not null && LanguagePreferences.Contains(preferred, language)
        && Uri.TryCreate(fallback, UriKind.Absolute, out var reader)
        && Uri.TryCreate(source, UriKind.Absolute, out var citation)
        && string.Equals(reader.IdnHost, citation.IdnHost, StringComparison.OrdinalIgnoreCase) ? chapter : null;

    private static decimal? ParseExternalChapter(string? value) =>
        decimal.TryParse(value?.Trim().Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0
            ? parsed
            : null;

    private static decimal? ExternalCoverage(string? currentChapter, string? latestChapter)
    {
        var coverage = new[] { ParseExternalChapter(currentChapter), ParseExternalChapter(latestChapter) }
            .Where(chapter => chapter is not null)
            .Select(chapter => chapter!.Value)
            .DefaultIfEmpty()
            .Max();
        return coverage > 0m ? coverage : null;
    }

    private static string GetPriority(decimal maximumGap) => maximumGap switch
    {
        >= 25m => "critical",
        >= 10m => "high",
        >= 5m => "normal",
        _ => "low"
    };

    private static Dictionary<Guid, AdminIssue> NormalizeLegacyIssues(IEnumerable<AdminIssue> issues, DateTimeOffset now)
    {
        var canonicalIssues = new Dictionary<Guid, AdminIssue>();
        foreach (var group in issues.GroupBy(issue => issue.SubjectId))
        {
            var canonical = group.FirstOrDefault(issue => issue.Kind == AdminIssueTypes.MangaDexLanguageCoverage);
            foreach (var legacy in group.Where(issue => issue.Kind == AdminIssueTypes.MangaDexTranslationAbandoned))
            {
                if (canonical is null)
                {
                    legacy.Kind = AdminIssueTypes.MangaDexLanguageCoverage;
                    canonical = legacy;
                }
                else
                {
                    legacy.Status = "resolved";
                    legacy.ResolvedAt = now;
                    legacy.UpdatedAt = now;
                    legacy.ResolutionNote = "Merged into the MangaDex language coverage issue for this manga.";
                }
            }

            if (canonical is not null)
            {
                canonicalIssues[group.Key] = canonical;
            }
        }

        return canonicalIssues;
    }

    private sealed record ShelfLanguageContext(
        Guid UserId,
        Guid MangaEntryId,
        string Title,
        string FallbackReaderUrl,
        decimal? CatalogExternalReaderLatestChapter,
        decimal? CitedExternalChapter,
        string CitedExternalLanguage,
        string CitedExternalSource,
        string PreferredLanguage,
        string CurrentChapter,
        string ExternalReaderLatestChapter);
    private sealed record TranslationCoverageEvaluation(IReadOnlyList<string> PreferredLanguages, decimal? PreferredLatest, decimal? ExternalLatest, decimal? TranslatedLatest, decimal? ReadableLatest, decimal Gap);
}

public sealed record TranslationCoverageCheckResult(int EvaluatedManga, int OpenedOrUpdatedIssues, int ResolvedIssues);
