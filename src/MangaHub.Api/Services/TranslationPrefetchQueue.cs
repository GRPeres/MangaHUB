using MangaHub.Api.Repositories;
using MangaHub.Core.Dto;
using MangaHub.Core.Services;
using MangaHub.Core.Sources;
using Microsoft.EntityFrameworkCore;

namespace MangaHub.Api.Services;

public enum TranslationPriority { Reading, Update, Planned }
public sealed record TranslationTask(Guid User, Guid Entry, Guid Chapter, TranslationPriority Priority)
{
    internal (string Version, string FileHash, int Pages)? StartedWith { get; set; }
    internal (string Number, string Target)? Published { get; set; }
    internal Guid? Session { get; init; }
    internal int[]? UpgradePages { get; set; }
    internal TranslationTrace? Trace { get; set; }
    internal IDisposable? QueueWait { get; set; }
    internal List<ReaderTranslations.PendingPage> Pending { get; } = [];
    internal SortedDictionary<int,string> Previous { get; } = [];
    internal void Remember(int index, ReaderTranslation translation)
    {
        var dialogue = string.Join(" ", translation.Bubbles.Select(b => b.Text));
        if (dialogue.Length == 0) return;
        Previous[index] = dialogue[..Math.Min(1200, dialogue.Length)];
        while (Previous.Count > 32) Previous.Remove(Previous.Keys.First());
    }
    public static TranslationTask Refresh(Guid user, Guid chapter, Guid session, IEnumerable<int> stale, int start) =>
        new(user, Guid.Empty, chapter, TranslationPriority.Reading)
        {
            Session = session,
            UpgradePages = stale.OrderBy(i => i < start).ThenBy(i => i).ToArray()
        };
}

// Deduplicate repeated sweeps. Requeue after each page so a reader can jump ahead of Planned.
public sealed class TranslationPrefetchQueue(IServiceScopeFactory scopes, ILogger<TranslationPrefetchQueue> log) : BackgroundService
{
    private readonly PriorityQueue<(TranslationTask Job, int Index), (TranslationPriority, long)> queue = new();
    private readonly HashSet<(Guid, Guid, bool)> pending = [];
    private readonly SemaphoreSlim signal = new(0);
    private long sequence;
    private readonly HashSet<(Guid User, Guid Chapter)> translating = [];

    internal Guid[] InProgress(Guid user)
    {
        lock (queue) return translating.Where(t => t.User == user).Select(t => t.Chapter).ToArray();
    }

    public bool Enqueue(TranslationTask job)
    {
        lock (queue)
        {
            if (pending.Count >= 128 || !pending.Add((job.User, job.Chapter, job.Session != null))) return false;
            job.Trace = new(job.Session != null ? "Refresh" : job.Priority.ToString());
            Schedule(job, 0, sequence++);
            return true;
        }
    }

    private void Schedule(TranslationTask job, int index, long order)
    {
        // Finish one chapter before spending the remaining budget on equal-priority titles.
        job.QueueWait = job.Trace?.Measure("Queue");
        queue.Enqueue((job, index), (job.Priority, order));
        signal.Release();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await signal.WaitAsync(stoppingToken);
            (TranslationTask job, int index) work;
            (TranslationPriority Priority, long Order) priority;
            lock (queue) queue.TryDequeue(out work, out priority);
            work.job.QueueWait?.Dispose();
            var again = false;
            try
            {
                using var scope = scopes.CreateScope();
                again = await scope.ServiceProvider.GetRequiredService<ReaderTranslations>()
                    .WarmPage(work.job, work.index, stoppingToken);
                if (!again && work.job.Trace is { } trace)
                {
                    if (trace.Pages > 0 || work.index > 0)
                        await scope.ServiceProvider.GetRequiredService<ExtractionRepository>().SaveTiming(
                            trace.Finish(work.job.Published != null || work.job.UpgradePages?.Length == work.index+1
                                ? "Completed" : "Stopped"));
                    work.job.Trace = null;
                }
                if (work.job.Published != null)
                {
                    try
                    {
                        await scope.ServiceProvider.GetRequiredService<RemoteMaintenanceService>()
                            .NotifyTranslatedReleaseAsync(work.job, stoppingToken);
                    }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        log.LogWarning(ex, "Could not notify reader of translated chapter {Chapter}", work.job.Chapter);
                    }
                    await scope.ServiceProvider.GetRequiredService<MangaDexTranslationCoverageService>()
                        .RefreshOpenAsync(work.job.Entry, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                if (work.job.Trace is { } failed)
                {
                    using var scope = scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<ExtractionRepository>().SaveTiming(failed.Finish("Failed"));
                }
                log.LogWarning(ex, "Translation prefetch stopped at chapter {Chapter}, page {Page}", work.job.Chapter, work.index + 1);
            }
            lock (queue)
            {
                var job = work.job;
                if (again)
                {
                    if (job.Session == null && job.UpgradePages == null && job.Priority != TranslationPriority.Planned)
                        translating.Add((job.User, job.Chapter));
                    Schedule(job, work.index + 1, priority.Order);
                }
                else
                {
                    if (job.Session == null) translating.Remove((job.User, job.Chapter));
                    pending.Remove((job.User, job.Chapter, job.Session != null));
                }
            }
        }
    }
}

public sealed partial class ReaderTranslations
{
    private sealed record Ready(Guid Entry, string SourceId, string MangaDexId, string Number, string Source,
        string Target, string Version, int Pages, string Quality, string FileHash);

    private Task<int> Used(string prefix, CancellationToken ct) => db.Database.SqlQuery<int>($"""
        SELECT count(*)::integer AS "Value" FROM extraction_lab WHERE kind='beta-usage' AND starts_with(key,{prefix})
        """).SingleAsync(ct);

    public async Task<bool> CanWarm(CancellationToken ct) =>
        Configured && await Policy(ct) is { Enabled: true } policy && await Used(Day + "/", ct) < policy.DailyPages;

    public static MangaSourceChapter? Alternative(IEnumerable<MangaSourceChapter> chapters, string current, bool read)
    {
        var next = chapters.Where(c => c.PageCount > 0 && ExtractionRepository.Engines(c.Language.ToLowerInvariant()).Length > 0)
            .OrderBy(c => c.Number, ChapterNumberComparer.Instance)
            .FirstOrDefault(c => current.Length == 0 || (read
                ? ChapterNumberComparer.Instance.Compare(c.Number, current) > 0
                : ChapterNumberComparer.HasSameNumericParts(c.Number, current)));
        return next != null && current.Length > 0 && ReaderService.IsChapterJump(current, next.Number) ? null : next;
    }

    public async Task<bool> WarmPage(TranslationTask job, int index, CancellationToken ct)
    {
        job.Published = null;
        if (index == 0)
        {
            job.Pending.Clear();
            job.Previous.Clear();
        }
        if (!await CanWarm(ct)) return false;
        // An explicit reader visit can refresh an already-read chapter, but never
        // publish a new release or create missing pages on behalf of that visit.
        if (job.Session is Guid session)
        {
            if (job.UpgradePages is not { } pages || index < 0 || index >= pages.Length) return false;
            var active = await ActiveVisit(job.User, session, job.Chapter, ct);
            if (active == null || pages[index] < 0 || pages[index] >= active.Pages) return false;
            if (!await CollectPage(job, active, pages[index], index+1 == pages.Length, true, ct)) return false;
            return index + 1 < pages.Length;
        }
        var settings = await Settings(job.User, ct);
        if (!settings.Available || !settings.Enabled) return false;
        var row = await (from s in db.UserMangaEntries
                         join c in db.Chapters on s.MangaEntry!.MangaDexId equals c.Series!.ExternalId
                         where s.UserId == job.User && s.MangaEntryId == job.Entry && c.Id == job.Chapter
                         select new { s.CurrentChapter, s.IsRead, s.ReadingStatus, c.FileHash, c.ChapterNumber,
                             c.PageCount, c.Series!.ExternalId, c.SourceId, c.ImageQuality }).SingleOrDefaultAsync(ct);
        if (row == null || index < 0 || index >= row.PageCount || row.ReadingStatus is not ("reading" or "paused" or "planned")
            || (job.Priority == TranslationPriority.Planned && (row.ReadingStatus != "planned" || row.CurrentChapter != ""))
            || (row.CurrentChapter != "" && (ChapterNumberComparer.Instance.Compare(row.CurrentChapter, row.ChapterNumber) > 0
                || row.IsRead && ChapterNumberComparer.HasSameNumericParts(row.CurrentChapter, row.ChapterNumber)))) return false;
        var visit = await Describe(job.Chapter, "", settings.Targets, ct);
        if (visit == null) return false;
        // A changed target, model or replacement CBZ must restart from page zero on the next sweep.
        var identity = (visit.Version, row.FileHash, visit.Pages);
        if (index == 0) job.StartedWith = identity;
        if (job.StartedWith != identity) return false;
        var key = $"{job.User}/{job.Entry}/" + SourceKey(row.ExternalId, row.SourceId, row.PageCount) + visit.Version;
        var ready = new Ready(job.Entry, row.SourceId, row.ExternalId, visit.Number, visit.Source, visit.Target,
            visit.Version, row.PageCount, row.ImageQuality, row.FileHash);
        if (index == 0)
        {
            job.UpgradePages = null;
            if (row.FileHash.Length > 0 && await One<Ready>("source-ready", key, ct) == ready
                && (await CompleteVersions([ready], ct)).Count != 0)
                job.UpgradePages = await repo.OutdatedPages(PagePrefix(ready), ready.Pages, ct);
        }
        if (job.UpgradePages is { } outdated)
        {
            if (index >= outdated.Length) return false;
            if (!await CollectPage(job, visit, outdated[index], index+1 == outdated.Length, true, ct)) return false;
            return index + 1 < outdated.Length;
        }
        if (!await CollectPage(job, visit, index, index+1 == visit.Pages, false, ct)) return false;
        if (index + 1 < visit.Pages) return true;
        await Put("source-ready", key, ready, ct);
        job.Published = (visit.Number, visit.Target);
        return false;
    }

    private static string PagePrefix(Ready item) =>
        SourceKey(item.MangaDexId, item.SourceId, item.Pages) + item.Version + "/";

    private Task<HashSet<string>> CompleteVersions(IEnumerable<Ready> items, CancellationToken ct) =>
        repo.CompleteSources(items.DistinctBy(PagePrefix).ToDictionary(PagePrefix, item => item.Pages), ct);

    // Only the shelf may include work in progress. Release notifications and coverage
    // checks must continue to require a complete, validated translation.
    public async Task<Dictionary<Guid, decimal>> ShelfChapters(Guid user, CancellationToken ct)
    {
        if (!Configured) return [];
        var settings = await Settings(user, ct);
        if (!settings.Available || !settings.Enabled) return [];
        var result = await ReadyChapters(user, settings, ct);
        var active = prefetch?.InProgress(user) ?? [];
        var visits = db.Database.SqlQuery<Guid>($"""
            SELECT (data::json->>'Chapter')::uuid AS "Value" FROM extraction_lab
            WHERE kind='beta-visit' AND starts_with(key,{user + "/"})
            """);
        var rows = await (from s in db.UserMangaEntries
                          join c in db.Chapters on s.MangaEntry!.MangaDexId equals c.Series!.ExternalId
                          where s.UserId == user && (s.ReadingStatus == "reading" || s.ReadingStatus == "paused")
                              && c.Series!.Source == "mangadex-cache" && c.PageCount > 0
                              && (active.Contains(c.Id) || (!s.IsRead && s.CurrentChapter == c.ChapterNumber
                                  && s.CurrentChapterLanguage == c.Language && visits.Contains(c.Id)))
                          select new { s.MangaEntryId, s.CurrentChapter, s.IsRead, c.ChapterNumber, c.Language })
                          .ToListAsync(ct);
        foreach (var row in rows)
        {
            if (ExtractionRepository.Engines(row.Language.ToLowerInvariant()).Length == 0 ||
                RemoteMaintenanceService.ParseChapterNumber(row.ChapterNumber) is not { } number ||
                !ChapterNumberComparer.TryCompareNumericParts(row.ChapterNumber,row.CurrentChapter,out var comparison) ||
                comparison < 0 || comparison == 0 && row.IsRead ||
                ReaderService.IsChapterJump(row.CurrentChapter,row.ChapterNumber)) continue;
            result[row.MangaEntryId] = Math.Max(result.GetValueOrDefault(row.MangaEntryId), number);
        }
        return result;
    }

    public async Task<Dictionary<Guid, decimal>> ReadyChapters(Guid user, CancellationToken ct)
    {
        if (!Configured) return [];
        var settings = await Settings(user, ct);
        return settings.Available && settings.Enabled ? await ReadyChapters(user, settings, ct) : [];
    }

    private async Task<Dictionary<Guid, decimal>> ReadyChapters(Guid user, BetaSettings settings, CancellationToken ct)
    {
        var policy = await Policy(ct);
        var ready = (await All<Ready>("source-ready", user + "/", ct))
            .Where(x => settings.Targets.Contains(x.Target) && ExtractionRepository.Engines(x.Source).FirstOrDefault() is { } engine
                && x.Version == Version(x.Source, x.Target, engine, policy.Mode)).ToArray();
        if (ready.Length == 0) return [];
        var complete = await CompleteVersions(ready, ct);
        ready = ready.Where(item => complete.Contains(PagePrefix(item))).ToArray();
        if (ready.Length == 0) return [];
        var ids = ready.Select(x => x.SourceId).Distinct().ToArray();
        var variants = await db.Chapters.Where(c => ids.Contains(c.SourceId) && c.Series!.Source == "mangadex-cache")
            .Select(c => new { c.SourceId, c.FileHash, c.ImageQuality, c.PageCount, c.Series!.ExternalId }).ToListAsync(ct);
        var chapters = variants.ToLookup(c => (c.ExternalId, c.SourceId));
        var entries = ready.Select(x => x.Entry).ToArray();
        var latest = await (from l in db.MangaDexLanguageLatestChapters
                            join m in db.MangaEntries on l.MangaEntryId equals m.Id
                            where entries.Contains(l.MangaEntryId)
                            select new { l.MangaEntryId, l.Language, l.LatestChapter, m.MangaDexId }).ToListAsync(ct);
        var result = new Dictionary<Guid, decimal>();
        foreach (var item in ready)
        {
            if (chapters[(item.MangaDexId, item.SourceId)].Any(c => c.PageCount == item.Pages
                    && (c.ImageQuality != item.Quality || c.FileHash == item.FileHash))
                && RemoteMaintenanceService.ParseChapterNumber(item.Number) is { } number
                && latest.Any(l => l.MangaEntryId == item.Entry && l.MangaDexId == item.MangaDexId
                    && l.Language == item.Source && l.LatestChapter >= number))
                result[item.Entry] = Math.Max(result.GetValueOrDefault(item.Entry), number);
        }
        return result;
    }
}
