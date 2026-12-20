using System.Diagnostics;
using System.Text.Json;
using MangaHub.Core.Dto;
using MangaHub.Core.Services;
using Microsoft.EntityFrameworkCore;

namespace MangaHub.Api.Services;

public sealed partial class ReaderTranslations
{
    internal sealed record PendingPage(LabTranslator.ChapterPage Input, string Key, string Series, string SourceId,
        int Width, int Height, string? Detector, bool Saver, bool Upgrade);

    private static string GlossaryKey(string series, Visit visit) =>
        $"{series.ToLowerInvariant()}/{visit.Source}/{visit.Target}/";

    private async Task<string> Context(string series, Visit visit, IEnumerable<KeyValuePair<int,string>> previous, CancellationToken ct)
    {
        var metadata = await db.MangaEntries.AsNoTracking().Where(m => m.MangaDexId == series)
            .Select(m => new { m.Title, m.Category, m.Description }).FirstOrDefaultAsync(ct);
        var terms = await One<LabTranslator.Term[]>("glossary", GlossaryKey(series, visit), ct) ?? [];
        static string Clip(string? value, int max) => value == null ? "" : value[..Math.Min(max,value.Length)];
        return JsonSerializer.Serialize(new {
            title = Clip(metadata?.Title ?? visit.Title, 400), chapter = visit.Number,
            sourceTitle = visit.Title != metadata?.Title ? Clip(visit.Title,400) : null,
            genres = Clip(metadata?.Category, 500), synopsis = Clip(metadata?.Description, 2000),
            glossary = terms.Select(t => new { source = t.Source, target = t.Target, kind = t.Kind }),
            contextOnly = previous.Select(p => new { page = p.Key, translated = p.Value })
        });
    }

    private async Task<bool> CollectPage(TranslationTask job, Visit visit, int index, bool last, bool upgradeOnly, CancellationToken ct)
    {
        var pending = job.Pending;
        var count = pending.Count;
        var page = await ProcessPage(job.User, visit, index, ct, upgradeOnly: upgradeOnly, collect: job);
        if (page == null && pending.Count == count) return false;
        if (page != null) job.Remember(index, page);
        while (pending.Count > 0)
        {
            var remaining = (await Policy(ct)).DailyPages - await Used(Day + "/", ct);
            if (remaining <= 0) return false;
            var length = LabTranslator.VisualBatchLength(pending.Select(p => p.Input), visit.Mode);
            // Keep the first page of the next visual batch queued, even on the final OCR step.
            // Deliver the opening pages quickly, then keep the larger batches for context.
            var opening = !upgradeOnly && job.Priority == TranslationPriority.Reading && pending[0].Input.Page.PageIndex < 4;
            if (!last && length == pending.Count && pending.Count < Math.Min(remaining, opening ? 4 : 48)
                && pending.Sum(p => p.Input.Regions.Length) < 240
                && pending.Sum(p => p.Input.Regions.Sum(r => r.Text.Length)) < 32000) return true;
            var group = pending.Take(Math.Min(length, remaining)).OrderBy(p => p.Input.Page.PageIndex).ToArray();
            pending.RemoveRange(0, group.Length);
            if (!await TranslateGroup(job, visit, group, ct)) return false;
        }
        return true;
    }

    private async Task<bool> StillEligible(TranslationTask job, Visit visit, PendingPage item, CancellationToken ct)
    {
        var settings = await Settings(job.User, ct);
        if (!settings.Available || !settings.Enabled || !settings.Targets.Contains(visit.Target)
            || LanguagePreferences.Contains(LanguagePreferences.Parse(settings.PreferredLanguages), visit.Source)
            || (await Policy(ct)).Mode != visit.Mode) return false;
        var chapter = await db.Chapters.AsNoTracking().Where(c => c.Id == job.Chapter)
            .Select(c => new { c.FileHash, c.SourceId, c.Series!.ExternalId, c.Language, c.PageCount, c.ImageQuality })
            .SingleOrDefaultAsync(ct);
        if (chapter == null || chapter.ExternalId != item.Series || chapter.SourceId != item.SourceId
            || chapter.PageCount != visit.Pages || (chapter.ImageQuality == "data-saver") != item.Saver
            || !chapter.Language.Equals(visit.Source, StringComparison.OrdinalIgnoreCase)
            || (job.StartedWith != null && job.StartedWith.Value.FileHash != chapter.FileHash)) return false;
        if (job.Session is Guid session)
            return await ActiveVisit(job.User, session, job.Chapter, ct) != null;
        var row = await db.UserMangaEntries.AsNoTracking()
            .Where(s => s.UserId == job.User && s.MangaEntryId == job.Entry && s.MangaEntry!.MangaDexId == item.Series)
            .Select(s => new { s.CurrentChapter, s.ReadingStatus, s.IsRead }).SingleOrDefaultAsync(ct);
        return row != null && row.ReadingStatus is "planned" or "reading" or "paused"
            && (job.Priority != TranslationPriority.Planned || (row.ReadingStatus == "planned" && row.CurrentChapter == ""))
            && (row.CurrentChapter == "" || (ChapterNumberComparer.Instance.Compare(row.CurrentChapter, visit.Number) <= 0
                && !(row.IsRead && ChapterNumberComparer.HasSameNumericParts(row.CurrentChapter, visit.Number))));
    }

    private async Task<bool> TranslateGroup(TranslationTask job, Visit visit, PendingPage[] group, CancellationToken ct)
    {
        var series = group[0].Series;
        var keys = new Dictionary<int,string>();
        // Only hold the shared quota lock for reservation, never across the chapter request.
        await EnterPage(true, ct);
        try
        {
            if (!await StillEligible(job, visit, group[0], ct)) return false;
            var today = Day + "/";
            foreach (var item in group)
            {
                var cached = await One<CachedPage>("source-page", item.Key, ct);
                if (cached != null && (!item.Upgrade || !cached.NeedsUpgrade) &&
                    ((item.Saver ? cached.Saver : cached.Original) is not string hash || hash == item.Input.Page.Hash))
                {
                    job.Remember(item.Input.Page.PageIndex, cached.Page);
                    continue;
                }
                keys.Add(item.Input.Page.PageIndex, today + Guid.NewGuid());
            }
            if (await Used(today, ct) + keys.Count > (await Policy(ct)).DailyPages) return false;
            foreach (var key in keys.Values)
                await Put("usage", key, new Measurement(visit.Version, "failed", -1, 0, false), ct);
        }
        finally { PageSlot.Release(); }

        var todo = group.Where(p => keys.ContainsKey(p.Input.Page.PageIndex)).ToArray();
        var retryText = false;
        for (var pass = 0; pass < 2 && todo.Length > 0; pass++)
        {
            if (pass != 0 && !await StillEligible(job, visit, todo[0], ct)) return false;
            var first = todo[0].Input.Page.PageIndex;
            var context = await Context(series, visit, job.Previous.Where(p => p.Key < first).TakeLast(2), ct);
            var timer = Stopwatch.StartNew();
            LabTranslator.Attempt response;
            try
            {
                response = await translator.TranslateChapter(todo.Select(p => p.Input).ToArray(), visit.Source, visit.Target,
                    retryText ? "text" : visit.Mode, context, ct);
            }
            catch (Exception ex) when (pass == 0 && !ct.IsCancellationRequested &&
                (ex is JsonException or ArgumentException || (visit.Mode != "text" &&
                    ex is ChatGptRequestException { CanRetryWithoutImages: true })))
            {
                retryText = true;
                continue;
            }
            if (!await StillEligible(job, visit, todo[0], ct)) return false;
            var valid = response.Reply.Pages;
            var tokens = response.Input + response.Output;
            var ordinal = 0;
            foreach (var item in todo)
            {
                var index = item.Input.Page.PageIndex;
                if (!valid.TryGetValue(index, out var lines)) continue;
                if (!await CommitPage(job, visit, item, lines, response.TextFallback || retryText, ct)) return false;
                var cost = tokens is int total ? total / valid.Count + (ordinal++ < total % valid.Count ? 1 : 0) : -1;
                await Put("usage", keys[index], new Measurement(visit.Version, "ok", cost,
                    (int)(timer.ElapsedMilliseconds / valid.Count), response.TextFallback || retryText), ct);
            }
            if (response.Reply.Glossary.Length > 0)
            {
                var key = GlossaryKey(series, visit);
                var previous = await One<LabTranslator.Term[]>("glossary", key, ct) ?? [];
                var terms = previous.Concat(response.Reply.Glossary).DistinctBy(t => t.Source, StringComparer.OrdinalIgnoreCase)
                    .Take(80).ToArray();
                await Put("glossary", key, terms, ct);
            }
            todo = todo.Where(p => !valid.ContainsKey(p.Input.Page.PageIndex)).ToArray();
            retryText = true;
        }
        if (todo.Length != 0) throw new ArgumentException(LabTranslator.InvalidRegions);
        return true;
    }

    private async Task<bool> CommitPage(TranslationTask job, Visit visit, PendingPage item, TranslatedLine[] lines,
        bool fallback, CancellationToken ct)
    {
        var index = item.Input.Page.PageIndex;
        var (page, _, identity) = await repo.ReadSource(job.Chapter, index, ct, reader: true);
        if (page != item.Input.Page || identity.Series != item.Series || identity.SourceId != item.SourceId
            || identity.Pages != visit.Pages || (identity.Quality == "data-saver") != item.Saver) return false;
        await EnterPage(true, ct);
        try
        {
            var old = await One<CachedPage>("source-page", item.Key, ct);
            var hash = item.Saver ? old?.Saver : old?.Original;
            if (old != null && (hash == null || hash == page.Hash) && (!item.Upgrade || !old.NeedsUpgrade))
            {
                job.Remember(index, old.Page);
                return true;
            }
            if (item.Upgrade && (old == null || (hash != null && hash != page.Hash))) return false;
            var byId = lines.ToDictionary(l => l.Id);
            var regions = item.Input.Regions;
            var bubbles = regions.Where(r => byId[r.Id].SkipReason == null)
                .Select(r => Bubble(r, byId[r.Id].Translation)).ToArray();
            if (item.Upgrade && bubbles.Length < old!.Page.Bubbles.Length)
            {
                await Put("source-page", item.Key, old with { RejectedVersion = item.Detector }, ct);
                return true;
            }
            var translated = new ReaderTranslation(visit.Target, item.Width, item.Height, bubbles, fallback);
            var previous = item.Upgrade ? old : null;
            await Put("source-page", item.Key, new CachedPage(translated, item.Saver ? previous?.Original : page.Hash,
                item.Saver ? page.Hash : previous?.Saver, item.Detector, DialogueHash(regions)), ct);
            job.Remember(index, translated);
            return true;
        }
        finally { PageSlot.Release(); }
    }
}
