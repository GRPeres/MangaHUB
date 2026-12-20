using MangaHub.Api.Repositories;
using MangaHub.Core.Dto;
using MangaHub.Core.Services;
using MangaHub.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace MangaHub.Api.Services;

public sealed partial class ReaderTranslations(ExtractionRepository repo, MangaHubDbContext db, LabTranslator translator,
    ExtractionWorker ocr, IConfiguration config, TranslationPrefetchQueue? prefetch = null)
{
    private static readonly SemaphoreSlim PageSlot = new(1);
    private static int waitingReaders;
    private const string Prompt = "prompt-1";
    internal const string BudgetExhausted = "Daily translation limit reached. Original page shown.";
    private const string Root = "MangaHub:Extraction:Beta:";
    private string Model => config["MangaHub:IssueProposals:Model"] ?? "";
    public bool Configured => repo.Enabled && translator.Enabled && config.GetValue<bool>(Root + "Enabled");
    private string Day => DateTime.UtcNow.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
    private record Visit(string Key, Guid Chapter, string Title, string Number, int Pages, string Source, string Engine,
        string Target, string Mode, string Version, DateTimeOffset Started);
    private record Measurement(string Version, string State, long Tokens, int Ms, bool Fallback);
    private record Rating(string Title, string Number, string Version, TranslationReview Review);
    public static string[] Targets(string preferences) => LanguagePreferences.Parse(preferences)
        .Select(l => l == "pt-br" ? "pt-BR" : l).Where(l => l is "pt-BR" or "pt" or "en" or "fr" or "es" or "ja").ToArray();

    public Task Put<T>(string kind, string key, T value, CancellationToken ct) => repo.Put("beta-" + kind, key, value, ct);
    private Task<T[]> All<T>(string kind, string prefix, CancellationToken ct) => repo.List<T>("beta-" + kind, prefix, ct);
    private async Task<T?> One<T>(string kind, string key, CancellationToken ct) where T : class =>
        (await All<T>(kind, key, ct)).FirstOrDefault();
    public async Task<TranslationPolicy> Policy(CancellationToken ct) =>
        await One<TranslationPolicy>("policy", "current", ct) ?? new(true, config.GetValue(Root + "DailyPages", 50), "hybrid");

    public async Task<BetaSettings> Settings(Guid user, CancellationToken ct)
    {
        if (!Configured) return new(false, false, []);
        var account = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == user, ct);
        if (account == null || !CurrentUserService.IsAdmin(account)) return new(false, false, []);
        var allowed = config.GetSection(Root + "Accounts").Get<string[]>() ?? [];
        if (allowed.Length > 0 && !allowed.Contains(user.ToString(), StringComparer.OrdinalIgnoreCase)) return new(false, false, []);
        var targets = Targets(account.PreferredLanguage);
        return new((await Policy(ct)).Enabled && targets.Length > 0,
            (await All<bool>("preference", user.ToString(), ct)).FirstOrDefault(), targets, account.PreferredLanguage);
    }

    public async Task<bool> Offer(Guid user, CancellationToken ct) =>
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO extraction_lab(kind,key,data) VALUES ('beta-preference',{user.ToString()},'false')
            ON CONFLICT DO NOTHING
            """, ct) == 1;

    private string Version(string source, string target, string engine, string mode) =>
        $"{source} > {target} / {Model} / {engine} {ExtractionRepository.TranslationCacheVersion} / {Prompt} / {mode}";
    private sealed record CachedPage(ReaderTranslation Page, string? Original = null, string? Saver = null,
        string? DetectorVersion = null, string? DialogueHash = null, string? RejectedVersion = null)
    {
        internal bool NeedsUpgrade => DetectorVersion != ExtractionRepository.Version && RejectedVersion != ExtractionRepository.Version;
    }
    private static string SourceKey(string manga, string chapter, int pages) =>
        $"{manga.ToLowerInvariant()}/{chapter.ToLowerInvariant()}/{pages}/";
    private static string VisitKey(Guid user, Guid session) => $"{user}/{session}";
    public async Task<ReaderLaunchResponse> Attach(Guid user, ReaderLaunchResponse launch, string[] targets, CancellationToken ct,
        Guid? warmEntry = null)
    {
        var session = Guid.NewGuid();
        var visit = await Describe(launch.CachedChapterId, VisitKey(user, session), targets, ct);
        if (visit == null && launch.RequiresTranslation)
            throw new InvalidOperationException("Translation is unavailable for the previous chapter.");
        if (visit == null) return launch;
        await Put("visit", visit.Key, visit, ct);
        if (warmEntry is Guid entry)
            prefetch?.Enqueue(new(user, entry, visit.Chapter, TranslationPriority.Reading));
        return launch with { ReaderUrl = launch.ReaderUrl + $"&translation={session}&target={visit.Target}" };
    }

    private async Task<Visit?> Describe(Guid chapter, string key, string[] targets, CancellationToken ct)
    {
        var c = await db.Chapters.AsNoTracking().Include(x => x.Series).SingleAsync(x => x.Id == chapter, ct);
        var source = c.Language.ToLowerInvariant();
        if (c.Series?.Source != "mangadex-cache" || string.IsNullOrWhiteSpace(c.Series.ExternalId)
            || string.IsNullOrWhiteSpace(c.SourceId)) return null;
        var sourceKey = SourceKey(c.Series.ExternalId, c.SourceId, c.PageCount);
        var engine = ExtractionRepository.Engines(source).FirstOrDefault();
        if (engine == null || targets.Length == 0 || targets.Contains(source, StringComparer.OrdinalIgnoreCase)) return null;
        var policy = await Policy(ct);
        if (!policy.Enabled) return null;
        var target = targets[0];
        if (targets.Length > 1)
        {
            var prefixes = targets.Distinct().ToDictionary(candidate => candidate,
                candidate => sourceKey + Version(source, candidate, engine, policy.Mode) + "/");
            var complete = await repo.CompleteSources(prefixes.Values.ToDictionary(prefix => prefix, _ => c.PageCount), ct);
            if (complete.Count > 0)
                target = targets.First(candidate => complete.Contains(prefixes[candidate]));
            else
                foreach (var candidate in targets)
                {
                    var prefix = prefixes[candidate];
                    if (await db.Database.SqlQuery<int>($"""
                        SELECT 1 AS "Value" FROM extraction_lab WHERE kind='beta-source-page' AND starts_with(key,{prefix}) LIMIT 1
                        """).AnyAsync(ct)) { target = candidate; break; }
                }
        }
        return new Visit(key, c.Id, c.Series!.Title, c.ChapterNumber, c.PageCount, source,
            engine, target, policy.Mode, Version(source, target, engine, policy.Mode), DateTimeOffset.UtcNow);
    }

    private async Task<Visit?> ActiveVisit(Guid user, Guid session, Guid chapter, CancellationToken ct)
    {
        var key = VisitKey(user, session);
        var visit = await One<Visit>("visit", key, ct);
        if (visit == null || visit.Chapter != chapter ||
            visit.Started < DateTimeOffset.UtcNow.AddDays(-1) ||
            visit.Version != Version(visit.Source, visit.Target, visit.Engine, visit.Mode)) return null;
        return visit;
    }

    public async Task<Dictionary<int, ReaderTranslation>?> Cached(Guid user, Guid session, Guid chapter, CancellationToken ct, int start = 0,
        bool? opening = null)
    {
        var visit = await ActiveVisit(user, session, chapter, ct);
        if (visit == null) return null;
        var settings = await Settings(user, ct);
        if (!settings.Available || !settings.Enabled || !settings.Targets.Contains(visit.Target)
            || (await Policy(ct)).Mode != visit.Mode) return null;
        var trace = new TranslationTrace(opening switch { true => "Opening cache", false => "Remaining cache", _ => "Chapter cache" });
        trace.Describe(visit.Title, visit.Number, visit.Mode);
        var snapshot = await repo.CachedPages(chapter, visit.Version, ct, start, opening, trace);
        if (snapshot is not { } cache || cache.Source.Pages != visit.Pages
            || !cache.Source.Language.Equals(visit.Source, StringComparison.OrdinalIgnoreCase)) return null;
        var pages = new Dictionary<int, ReaderTranslation>();
        var stale = new List<int>();
        var saver = cache.Source.Quality == "data-saver";
        var invalid = false;
        foreach (var row in cache.Pages)
        {
            var cached = System.Text.Json.JsonSerializer.Deserialize<CachedPage>(row.Data);
            if (cached == null || !cache.Hashes.TryGetValue(row.Index, out var hash)) continue;
            var expected = saver ? cached.Saver : cached.Original;
            if (expected != null && expected != hash) { invalid = true; continue; }
            if (expected == null)
            {
                var key = SourceKey(cache.Source.Series, cache.Source.SourceId, visit.Pages) + visit.Version + "/" + row.Index + "/";
                if (!await repo.BindQuality(key, row.Data, saver, hash, ct)) continue;
            }
            pages[row.Index] = cached.Page;
            if (cached.NeedsUpgrade) stale.Add(row.Index);
        }
        if (invalid) await repo.DeleteSourceReady(cache.Source.Series, cache.Source.SourceId, visit.Version, ct);
        if (pages.Count > 0) await repo.RecordHits(visit.Key, visit.Version, pages.Keys.ToArray(), ct);
        if (stale.Count > 0)
            prefetch?.Enqueue(TranslationTask.Refresh(user, chapter, session, stale, start));
        trace.Pages = pages.Count;
        await repo.SaveTiming(trace.Finish(pages.Count == 0 ? "Miss" : "Loaded"));
        return pages;
    }

    public async Task<ReaderTranslation?> Page(Guid user, Guid session, Guid chapter, int index, CancellationToken ct,
        Func<Task>? generating = null)
    {
        var visit = await ActiveVisit(user, session, chapter, ct);
        if (visit == null || index < 0 || index >= visit.Pages) return null;
        var trace = new TranslationTrace("Live page");
        try
        {
            var result = await ProcessPage(user, visit, index, ct, generating, live: trace);
            await repo.SaveTiming(trace.Finish(result == null ? "Stopped" : "Loaded"));
            return result;
        }
        catch
        {
            await repo.SaveTiming(trace.Finish(ct.IsCancellationRequested ? "Cancelled" : "Failed"));
            throw;
        }
    }

    // Yield between background pages; never interrupt a paid request already in flight.
    private static async Task EnterPage(bool background, CancellationToken ct)
    {
        if (!background) Interlocked.Increment(ref waitingReaders);
        try
        {
            while (true)
            {
                await PageSlot.WaitAsync(ct);
                if (!background || Volatile.Read(ref waitingReaders) == 0) return;
                PageSlot.Release();
                await Task.Yield();
            }
        }
        finally { if (!background) Interlocked.Decrement(ref waitingReaders); }
    }

    private static string DialogueHash(LabRegion[] regions) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            regions.Select(r => new { r.Type, Text = string.Join(" ", r.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) }))));

    private static ReaderBubble Bubble(LabRegion region, string text) =>
        new(region.Bounds, text, region.Polygons, region.Text.Count(char.IsUpper) >= 4 && !region.Text.Any(char.IsLower),
            region.VerticalAngle);

    private async Task<ReaderTranslation?> Reposition(CachedPage cached, LabResult result, LabRegion[] regions,
        string dialogueHash, CancellationToken ct)
    {
        var bubbles = cached.Page.Bubbles;
        if (regions.Length != bubbles.Length) return null;
        if (cached.DialogueHash != null)
        {
            if (cached.DialogueHash != dialogueHash) return null;
        }
        else if (regions.Length > 0)
        {
            // Legacy model responses were not necessarily returned in reading order.
            var key = ExtractionRepository.Key(result.Page) + (cached.DetectorVersion ?? "ocr-4") + "/auto/" + result.Engine;
            var previous = (await repo.List<LabResult>("result", key, ct)).FirstOrDefault();
            if (previous == null) return null;
            var old = LabTranslator.TranslationRegions(previous.Output.Regions);
            if (DialogueHash(old) != dialogueHash) return null;
            var remaining = bubbles.ToList();
            bubbles = new ReaderBubble[old.Length];
            for (int i = 0; i < old.Length; i++)
            {
                var matches = remaining.Where(b => b.Bounds.SequenceEqual(old[i].Bounds)).ToArray();
                if (matches.Length != 1) return null;
                bubbles[i] = matches[0];
                remaining.Remove(matches[0]);
            }
        }
        return cached.Page with { Width = result.Output.Width, Height = result.Output.Height,
            Bubbles = regions.Select((r,i) => Bubble(r,bubbles[i].Text)).ToArray() };
    }

    private async Task<ReaderTranslation?> ProcessPage(Guid user, Visit visit, int index, CancellationToken ct,
        Func<Task>? generating = null, bool upgradeOnly = false, TranslationTask? collect = null, TranslationTrace? live = null)
    {
        var trace = live ?? collect?.Trace;
        if (trace != null)
        {
            trace.Describe(visit.Title, visit.Number, visit.Mode);
            trace.Pages++;
        }
        var chapter = visit.Chapter;
        var background = collect != null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(85));
        ct = timeout.Token;
        using (trace?.Measure("Lock wait")) await EnterPage(background, ct);
        try
        {
            var settings = await Settings(user, ct);
            if (!settings.Available || !settings.Enabled || !settings.Targets.Contains(visit.Target)
                || (background && LanguagePreferences.Contains(LanguagePreferences.Parse(settings.PreferredLanguages), visit.Source))) return null;
            var (page, image, identity) = trace == null ? await repo.ReadSource(chapter, index, ct, reader: true)
                : await trace.MeasureAsync("CBZ read", () => repo.ReadSource(chapter, index, ct, reader: true));
            if (visit.Pages != identity.Pages || !identity.Language.Equals(visit.Source, StringComparison.OrdinalIgnoreCase)) return null;
            var cacheKey = SourceKey(identity.Series, identity.SourceId, identity.Pages) + visit.Version + "/" + index + "/";
            var saver = identity.Quality == "data-saver";
            var cached = await One<CachedPage>("source-page", cacheKey, ct);
            var hash = saver ? cached?.Saver : cached?.Original;
            var valid = cached != null && (hash == null || hash == page.Hash);
            if (upgradeOnly && !valid) return null;
            var upgrade = background && valid && cached!.NeedsUpgrade;
            if (cached != null && valid && !upgrade)
            {
                // The first read of another encoding binds its own hash to the shared bubbles.
                if (hash == null)
                    await Put("source-page", cacheKey, saver ? cached with { Saver = page.Hash } : cached with { Original = page.Hash }, ct);
                if (!background) await Put("hit", visit.Key + "/" + index, visit.Version, ct);
                return cached.Page;
            }
            if (cached != null && !valid)
                await repo.DeleteSourceReady(identity.Series, identity.SourceId, visit.Version, ct);
            var resultKey = ExtractionRepository.ResultKey(page) + "auto/" + visit.Engine;
            var result = (await repo.List<LabResult>("result", resultKey, ct)).FirstOrDefault();
            if (result == null || (upgrade && result.Output.DetectorVersion != ExtractionRepository.Version))
            {
                LabOutput output;
                using (trace?.Measure("OCR"))
                    output = await ocr.Infer(image.Bytes, visit.Source, "auto", visit.Engine, ct);
                if (upgrade && output.DetectorVersion != ExtractionRepository.Version)
                    return upgradeOnly ? null : cached!.Page;
                result = new(page, visit.Source, "", visit.Engine, ExtractionRepository.Version, output);
                await repo.Put("result", resultKey, result, ct);
            }
            var policy = await Policy(ct);
            var current = await Settings(user, ct);
            if (!policy.Enabled || !current.Available || !current.Enabled || !current.Targets.Contains(visit.Target)
                || policy.Mode != visit.Mode || (background && LanguagePreferences.Contains(
                    LanguagePreferences.Parse(current.PreferredLanguages), visit.Source))) return null;
            var regions = LabTranslator.TranslationRegions(result.Output.Regions);
            var dialogueHash = DialogueHash(regions);
            async Task<ReaderTranslation> KeepPrevious(CachedPage previous)
            {
                // Don't repeatedly spend the daily quota on a known regression.
                await Put("source-page", cacheKey, previous with { RejectedVersion = ExtractionRepository.Version }, ct);
                return previous.Page;
            }
            async Task<ReaderTranslation> Store(ReaderTranslation value)
            {
                var previous = valid ? cached : null;
                var replacement = new CachedPage(value, saver ? previous?.Original : page.Hash,
                    saver ? page.Hash : previous?.Saver, result.Output.DetectorVersion, dialogueHash);
                await Put("source-page", cacheKey, replacement, ct);
                return value;
            }
            if (upgrade)
            {
                if (regions.Length < cached!.Page.Bubbles.Length) return await KeepPrevious(cached);
                var moved = await Reposition(cached, result, regions, dialogueHash, ct);
                if (moved != null) return await Store(moved);
            }
            if (regions.Length == 0)
                return await Store(new(visit.Target, result.Output.Width, result.Output.Height, [], false));
            if (collect != null)
            {
                collect.Pending.Add(new(new(page, regions), cacheKey, identity.Series, identity.SourceId,
                    result.Output.Width, result.Output.Height, result.Output.DetectorVersion, saver, upgrade));
                return null; // Deferred until the chapter or bounded group is ready.
            }
            string context;
            using (trace?.Measure("Context")) context = await Context(identity.Series, visit, [], ct);
            var today = Day + "/";
            var measureKey = today + Guid.NewGuid();
            // The single API owns PageSlot. Reserve before sending, including interrupted attempts.
            if (await Used(today, ct) >= policy.DailyPages)
                throw new ArgumentException(BudgetExhausted);
            if (generating != null) await generating();
            await Put("usage", measureKey, new Measurement(visit.Version, "failed", -1, 0, false), ct);
            var batch = await translator.Translate(new(chapter, index, 1, visit.Engine, "auto", visit.Mode, visit.Target, page.Hash), ct, reader: true, context: context, trace: trace);
            var lines = batch.Lines.ToDictionary(l => l.Id);
            var bubbles = regions.Where(r => lines[r.Id].SkipReason == null)
                .Select(r => Bubble(r, lines[r.Id].Translation)).ToArray();
            var translation = new ReaderTranslation(visit.Target, result.Output.Width, result.Output.Height, bubbles, batch.TextFallback);
            await Put("usage", measureKey, new Measurement(visit.Version, "ok", batch.InputTokens + batch.OutputTokens ?? -1,
                batch.ElapsedMs, batch.TextFallback), ct);
            return await Store(translation);
        }
        finally { PageSlot.Release(); }
    }

    public static bool Valid(TranslationReview r, int pages) =>
        Ratings(r).All(x => x is >= 1 and <= 5) && r.Comment?.Length is not > 1000 &&
        (r.ProblemPage == null || r.ProblemPage >= 1 && r.ProblemPage <= pages);
    private static int[] Ratings(TranslationReview r) => [r.Naturalness, r.Readability, r.Coherence, r.Placement];

    public async Task<bool> Finish(Guid user, Guid session, TranslationReview? review, CancellationToken ct)
    {
        var key = VisitKey(user, session);
        var v = await One<Visit>("visit", key, ct);
        if (v == null || review != null && !Valid(review, v.Pages)) return false;
        await Put("finish", key, key, ct);
        if (review != null) await Put("rating", key, new Rating(v.Title, v.Number, v.Version, review), ct);
        return true;
    }

    public async Task<TranslationDashboard> Dashboard(CancellationToken ct)
    {
        var finished = (await All<string>("finish", "", ct)).ToHashSet();
        var ratings = await All<Rating>("rating", "", ct);
        var usage = await All<Measurement>("usage", "", ct);
        var hits = await All<string>("hit", "", ct);
        var groups = (await All<Visit>("visit", "", ct))
            .GroupBy(x => x.Version).Select(g =>
            {
                var reviews = ratings.Where(r => r.Version == g.Key).Select(r => Ratings(r.Review)).ToArray();
                var attempts = usage.Where(m => m.Version == g.Key).ToArray();
                var success = attempts.Where(m => m.State == "ok").ToArray();
                return new TranslationGroup(g.Key, g.Count(), g.Count(x => finished.Contains(x.Key)),
                    g.Count(x => !finished.Contains(x.Key) && x.Started < DateTimeOffset.UtcNow.AddHours(-24)),
                    reviews.Length, reviews.Length == 0 ? [] : Enumerable.Range(0, 4).Select(i => reviews.Average(r => r[i])).ToArray(),
                    success.Length, hits.Count(h => h == g.Key), attempts.Length - success.Length, success.Count(m => m.Fallback),
                    success.Length == 0 ? 0 : success.Average(m => m.Ms), success.Sum(m => Math.Max(m.Tokens, 0)), attempts.Count(m => m.Tokens < 0));
            }).ToArray();
        return new(await Policy(ct), (await All<Measurement>("usage", Day + "/", ct)).Length, groups,
            ratings.Where(r => r.Review.ProblemPage != null || !string.IsNullOrWhiteSpace(r.Review.Comment))
                .Select(r => new TranslationReport(r.Title, r.Number, r.Version, r.Review)).Take(100).ToArray(),
            await repo.Timings(ct));
    }
}
