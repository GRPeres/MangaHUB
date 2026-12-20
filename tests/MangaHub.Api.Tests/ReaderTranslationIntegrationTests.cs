using System.IO.Compression;
using System.Net.Http.Json;
using System.Text.Json;
using MangaHub.Api.Repositories;
using MangaHub.Api.Services;
using MangaHub.Core.Dto;
using MangaHub.Core.Models;
using MangaHub.Core.Services;
using MangaHub.Infrastructure;
using MangaHub.Infrastructure.Sources;
using MangaHub.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaHub.Api.Tests;

public sealed class ReaderTranslationIntegrationTests
{
    [Fact]
    public void HybridIncludesOneReferenceAndCapsAdditionalUncertainPages()
    {
        LabTranslator.ChapterPage Page(int i, double score) =>
            new(new(Guid.NewGuid(), i, "test"), [new(1, [0,0,1,1], "Hello", 1, "dialogue", score)]);
        var clear = new[] { Page(0,.99), Page(1,.88) };
        Assert.Empty(LabTranslator.ImageCandidates(clear,"text"));
        Assert.Equal(1, Assert.Single(LabTranslator.ImageCandidates(clear,"hybrid")).Page.PageIndex);
        var mixed = clear.Concat([Page(2,.6), Page(3,.4), Page(4,.2), Page(5,.5)]).ToArray();
        Assert.Equal([4,3,5], LabTranslator.ImageCandidates(mixed,"hybrid").Select(x => x.Page.PageIndex));
        Assert.Equal(mixed, LabTranslator.ImageCandidates(mixed,"image"));
    }

    [Fact]
    public void HybridSplitsBeforeFourthRequiredImageWithoutDroppingOrReorderingPages()
    {
        LabTranslator.ChapterPage Page(int i, double? score, string kind = "dialogue") =>
            new(new(Guid.NewGuid(), i, "test"), [new(1, [0,0,1,1], "Hello", 1, kind, score)]);
        var difficult = Enumerable.Range(0,24).Select(i => Page(i,.4)).ToArray();
        var mixed = Enumerable.Range(0,24).Select(i => Page(i, i%2 == 0 ? .93 : .5)).ToArray();
        foreach (var chapter in new[] { difficult, mixed })
        {
            var selected = new List<int>();
            var start = 0;
            while (start < chapter.Length)
            {
                var length = LabTranslator.VisualBatchLength(chapter.Skip(start), "hybrid");
                var group = chapter[start..(start+length)];
                var images = LabTranslator.ImageCandidates(group, "hybrid").ToArray();
                Assert.Equal(3, images.Length);
                selected.AddRange(images.Select(p => p.Page.PageIndex));
                start += length;
            }
            Assert.Equal(chapter.Where(p => p.Regions[0].Confidence < .8).Select(p => p.Page.PageIndex), selected);
        }
        var uncertain = new[] { Page(0,.81), Page(1,.98,"uncertain"), Page(2,null), Page(3,.75), Page(4,.9) };
        Assert.Equal(5, LabTranslator.VisualBatchLength(uncertain, "hybrid"));
        Assert.Equal([1,2,3], LabTranslator.ImageCandidates(uncertain,"hybrid").Select(p => p.Page.PageIndex).Order());
        Assert.Equal(24, LabTranslator.VisualBatchLength(difficult, "text"));
        Assert.Equal(3, LabTranslator.VisualBatchLength(difficult, "image"));
    }

    [Fact]
    public void SkipMarkersAreNotDialogue()
    {
        var lines = LabTranslator.Parse("""
            [{"page":0,"id":1,"translation":" skip "},{"page":0,"id":2,"translation":"[SKIP]"},
             {"page":0,"id":3,"translation":"Skip it!"},{"page":0,"id":4,"skip":"effect"}]
            """, [(0,1),(0,2),(0,3),(0,4)]);
        Assert.Equal("unreadable", lines[0].SkipReason);
        Assert.Equal("unreadable", lines[1].SkipReason);
        Assert.Equal("Skip it!", lines[2].Translation);
        Assert.Equal("effect", lines[3].SkipReason);
    }

    [Fact]
    public void ChapterValidatorIsolatesBadPagesAndUnsubstantiatedTerms()
    {
        var pages = Enumerable.Range(0,3).Select(i => new LabTranslator.ChapterPage(
            new(Guid.NewGuid(),i,"test"), [new(1,[0,0,1,1],"Mr. Jones",1,"dialogue")])).ToArray();
        var reply = LabTranslator.ParseChapter("""
            {"lines":[{"page":0,"id":1,"translation":"Sr. Jones"},
                      {"page":1,"id":1,"translation":"Duke"},{"page":1,"id":1,"translation":"Duke"}],
             "glossary":[{"source":"Mr.","target":"Sr.","kind":"address"},
                         {"source":"Mr.","target":"Duke","kind":"name"},
                         {"source":"Other","target":"Jones","kind":"alias"}]}
            """, pages);
        Assert.Equal(0, Assert.Single(reply.Pages).Key);
        Assert.Equal("Sr.", Assert.Single(reply.Glossary).Target);
    }

    [Fact]
    public void AlternativeRequiresReadableSupportedPagesAndDoesNotSkipGaps()
    {
        MangaHub.Core.Sources.MangaSourceChapter[] chapters = [
            new("2", "2", "", 10, "es"), new("0", "0", "", 0, "en"),
            new("unsupported", "0", "", 10, "xx"), new("1", "1", "", 10, "fr")
        ];
        Assert.Equal("1", ReaderTranslations.Alternative(chapters, "", false)?.Id);
        Assert.Equal("1", ReaderTranslations.Alternative(chapters, "1", false)?.Id);
        Assert.Equal("2", ReaderTranslations.Alternative(chapters, "1", true)?.Id);
        Assert.Null(ReaderTranslations.Alternative(chapters.Take(1), "0", true));
        Assert.Null(ReaderTranslations.Alternative(chapters, "2", true));
    }

    private sealed class LocalProvider : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls;
        public int PageIndex;
        public Queue<string> Responses { get; } = new();
        public List<string> Requests { get; } = [];
        public HttpClient CreateClient(string name) => new(this, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.Host == "mangahub-ocr")
                return Task.FromResult(new HttpResponseMessage
                {
                    Content = JsonContent.Create(new LabOutput(100, 100,
                    [new(1, [.1, .1, .2, .2], "Hello", 1, "dialogue", .99,
                        [[[.1,.24], [.24,.1], [.3,.16], [.16,.3]]])], 10, 20, false, ExtractionRepository.Version))
                });
            Calls++;
            if (Responses.TryDequeue(out var reply))
            {
                Requests.Add(request.Content!.ReadAsStringAsync(token).GetAwaiter().GetResult());
                return Task.FromResult(new HttpResponseMessage { Content = new StringContent(
                    "data: " + JsonSerializer.Serialize(new { type = "response.output_text.delta", delta = reply })
                    + "\ndata: {\"type\":\"response.completed\",\"response\":{\"usage\":{\"input_tokens\":10,\"output_tokens\":2}}}\n") });
            }
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent($$$$"""
                data: {"type":"response.output_text.delta","delta":"[{\"page\":{{{{PageIndex}}}},\"id\":1,\"translation\":\"Oi!\"}]"}
                data: {"type":"response.completed","response":{"usage":{"input_tokens":10,"output_tokens":2}}}
                """) });
        }
    }

    private sealed class PostgresFact : FactAttribute
    {
        public PostgresFact()
        {
            if (Environment.GetEnvironmentVariable("MH_BETA_TEST_PASSWORD") == null)
                Skip = "Requires the disposable loopback PostgreSQL fixture.";
        }
    }

    [PostgresFact]
    public async Task ReaderBetaIsOptInReusesBubblesAndHonorsBudgetAndSessionOwnership()
    {
        var connection = new Npgsql.NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Port = 15484,
            Username = "postgres",
            Database = "mh_beta_test",
            Password = Environment.GetEnvironmentVariable("MH_BETA_TEST_PASSWORD")
        };
        await using var db = new MangaHubDbContext(new DbContextOptionsBuilder<MangaHubDbContext>()
            .UseNpgsql(connection.ConnectionString).Options);
        Assert.True(await db.Database.EnsureCreatedAsync());
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var credential = Path.Combine(root.FullName, "fake.json");
            await File.WriteAllTextAsync(credential, """{"access_token":"fake","expires_at":"2099-01-01T00:00:00Z"}""");
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MangaHub:MangaDexCachePath"] = root.FullName,
                ["MangaHub:Extraction:Enabled"] = "true",
                ["MangaHub:Extraction:TranslationEnabled"] = "true",
                ["MangaHub:Extraction:Token"] = new string('a', 32),
                ["MangaHub:Extraction:Beta:Enabled"] = "true",
                ["MangaHub:Extraction:Beta:DailyPages"] = "1",
                ["MangaHub:IssueProposals:ChatGptCredentialFile"] = credential,
                ["MangaHub:IssueProposals:Model"] = "fake"
            }).Build();
            using var local = new LocalProvider();
            var repo = new ExtractionRepository(db, config);
            await repo.Initialize(default);
            using var worker = new ExtractionWorker(null!, local, config, NullLogger<ExtractionWorker>.Instance);
            var service = new ReaderTranslations(repo, db, new(repo, new(config, local), config), worker, config);
            var a = new MangaUser { Username = "first", Role = "admin", PreferredLanguage = "pt-br" };
            var b = new MangaUser { Username = "second", Role = "admin", PreferredLanguage = "fr,pt-br" };
            var test = new MangaUser { Username = "temporary", Role = "test" };
            db.Users.AddRange(a, b, test);
            var c = new MangaChapter
            {
                Series = new MangaSeries { Title = "Test", Source = "mangadex-cache", ExternalId = "foo" },
                ChapterNumber = "1",
                SourceId = "bar",
                FileHash = "original",
                PageCount = 2,
                Language = "en"
            };
            db.Chapters.Add(c);
            await db.SaveChangesAsync();
            using (var zip = ZipFile.Open(Path.Combine(root.CreateSubdirectory("mangadex/foo").FullName, "bar.cbz"), ZipArchiveMode.Create))
                foreach (var name in new[] { "01.jpg", "02.jpg" })
                {
                    using var stream = zip.CreateEntry(name).Open();
                    stream.WriteByte(42);
                }
            Assert.False((await service.Settings(test.Id, default)).Available);
            Assert.False((await service.Settings(a.Id, default)).Enabled);
            db.MediaTypes.Add(new MediaType { Code = "unspecified", Label = "Unspecified" });
            await db.SaveChangesAsync();
            var manga = new MangaEntry { Title = "Test", MangaDexId = "foo" };
            db.UserMangaEntries.Add(new UserMangaEntry { UserId = a.Id, MangaEntry = manga, ReadingStatus = "planned", CurrentChapter = "" });
            await db.SaveChangesAsync();
            var source = new FakeMangaDexSource();
            source.Chapters.Add(new("bar", "1", "", 2, "en"));
            source.Pages["bar"] = [new(0, "https://example.org/1.jpg"), new(1, "https://example.org/2.jpg")];
            var reader = ReaderServiceTests.CreateReaderService(db, new FakeArchiveReader(), root.FullName, source);
            using var services = new ServiceCollection().AddSingleton(service).AddSingleton(reader)
                .AddSingleton(db).AddSingleton(new MangaSourceRegistry([source]))
                .AddSingleton<IMangaDexChapterCache>(new FakeMangaDexChapterCache())
                .AddLogging().AddSingleton<TranslationPrefetchQueue>().BuildServiceProvider();
            var jobs = new ReaderPreparationService(services.GetRequiredService<IServiceScopeFactory>(), new(),
                NullLogger<ReaderPreparationService>.Instance);
            async Task<ReaderPreparationStatus> Prepare()
            {
                var job = jobs.Start(a.Id, manga.Id, null, null, a.PreferredLanguage, false, false);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (!job.IsComplete)
                {
                    await Task.Delay(20, timeout.Token);
                    job = jobs.Get(job.JobId, a.Id)!;
                }
                return job;
            }
            var offered = await Prepare();
            Assert.Equal("pt-BR", offered.TranslationOffer);
            Assert.Equal(["en"], offered.AvailableLanguages);
            var declined = await Prepare();
            Assert.Null(declined.TranslationOffer);
            Assert.Equal(["en"], declined.AvailableLanguages);
            Assert.Equal(0, local.Calls);
            async Task<Guid> Launch(MangaUser reader)
            {
                await service.Put("preference", reader.Id.ToString(), true, default);
                var settings = await service.Settings(reader.Id, default);
                Assert.True(settings.Enabled);
                var result = await service.Attach(reader.Id, new("/reader?test=1", "1", 2) { CachedChapterId = c.Id }, settings.Targets, default);
                Assert.EndsWith("&target=pt-BR", result.ReaderUrl);
                return Guid.Parse(result.ReaderUrl.Split("&translation=")[1].Split('&')[0]);
            }
            var planned = new TranslationTask(a.Id, manga.Id, c.Id, TranslationPriority.Planned);
            Assert.False(await service.WarmPage(planned, 0, default));
            Assert.Equal(0, local.Calls);
            await service.Put("preference", a.Id.ToString(), true, default);
            var maintenance = new RemoteMaintenanceService(services.GetRequiredService<IServiceScopeFactory>(), local,
                Microsoft.Extensions.Options.Options.Create(new MangaHubOptions { MangaDexEnabled = true }),
                new(), NullLogger<RemoteMaintenanceService>.Instance);
            await maintenance.RunRequestedAsync("prefetch", default);
            Assert.False(services.GetRequiredService<TranslationPrefetchQueue>().Enqueue(planned));
            var protectedLanguages = await PlannedChapterPrefetch.ReadPreferencesAsync(db, default, service);
            Assert.Contains(c.SourceId, PlannedChapterPrefetch.ProtectedChapterIds(c.Series!, protectedLanguages));
            Assert.True(await service.WarmPage(planned, 0, default));
            Assert.False(await service.WarmPage(planned, 1, default));
            await maintenance.NotifyTranslatedReleaseAsync(planned, default);
            Assert.Empty(db.Notifications);
            Assert.Empty(await service.ReadyChapters(a.Id, default));
            Assert.Empty(await repo.List<string>("beta-hit", "", default));
            Assert.Equal(1, local.Calls);
            Assert.Null(c.LastReaderOpenedAt);
            Assert.Equal("planned", (await db.UserMangaEntries.SingleAsync()).ReadingStatus);
            var automatic = await Prepare();
            Assert.Null(automatic.AvailableLanguages);
            Assert.NotNull(automatic.Launch);
            Assert.Equal(c.Id, automatic.Launch.CachedChapterId);
            var first = Guid.Parse(automatic.Launch.ReaderUrl.Split("&translation=")[1].Split('&')[0]);
            var resume = await service.ShelfChapters(a.Id, default);
            Assert.Equal(1m, resume[manga.Id]);
            Assert.Empty(await service.ReadyChapters(a.Id, default));
            Assert.Equal(1, (await new ShelfRepository(db).GetSectionSummaryAsync(a.Id, ["pt-br"],
                DateTimeOffset.MinValue, default, resume)).Updates);
            Assert.Null(await service.Page(b.Id, first, c.Id, 0, default));
            Assert.Null(await service.Cached(b.Id, first, c.Id, default));
            var partial = await service.Cached(a.Id, first, c.Id, default);
            Assert.Equal(0, Assert.Single(partial!).Key);
            Assert.Equal([.1, .24], Assert.Single(Assert.Single(partial![0].Bubbles).Polygons!)[0]);
            var page = await service.Page(a.Id, first, c.Id, 0, default, () => throw new Exception("Cache hit reported as generation"));
            Assert.Equal("Oi!", Assert.Single(page!.Bubbles).Text);
            var second = await Launch(b);
            Assert.NotNull(await service.Page(b.Id, second, c.Id, 0, default));
            await Assert.ThrowsAsync<ArgumentException>(() => service.Page(b.Id, second, c.Id, 1, default));
            Assert.Equal(1, local.Calls);
            Assert.False(await service.Finish(b.Id, first, null, default));
            Assert.True(await service.Finish(a.Id, first, new(5, 4, 3, 2, "small", 1), default));
            var dashboard = await service.Dashboard(default);
            Assert.Contains(dashboard.Timings!, t => t.Path == "Chapter cache" && t.Pages == 1 &&
                t.Stages.ContainsKey("CBZ hashes") && t.Calls.Length == 0);
            Assert.Contains(dashboard.Timings!, t => t.Path == "Live page" && t.Outcome == "Loaded" &&
                t.Stages.ContainsKey("CBZ read") && t.Calls.Length == 0 && t.OcrCalls == 0);
            var sample = dashboard.Timings!.First();
            await repo.SaveTiming(sample with { Finished = DateTimeOffset.UtcNow.AddDays(-15), Title = "expired" });
            await repo.SaveTiming(sample with { Finished = DateTimeOffset.UtcNow.AddDays(-13), Title = "retained" });
            await using (var reopened = new MangaHubDbContext(new DbContextOptionsBuilder<MangaHubDbContext>()
                .UseNpgsql(connection.ConnectionString).Options))
            {
                var history = new ExtractionRepository(reopened, new ConfigurationBuilder().Build());
                var visible = await history.Timings(default);
                Assert.Contains(visible, t => t.Title == "retained");
                Assert.DoesNotContain(visible, t => t.Title == "expired");
                await history.CleanTimings(default);
                Assert.Equal(visible.Length, (await history.List<TranslationTiming>("beta-timing", "", default)).Length);
            }
            var group = Assert.Single(dashboard.Groups);
            Assert.Equal((2, 1, 1, 1, 2, 12L), (group.Started, group.Finished, group.Reviews, group.Generated, group.CacheHits, group.Tokens));
            Assert.Equal(1, dashboard.Used);
            await service.Put("policy", "current", new TranslationPolicy(true, 2, "hybrid"), default);
            db.MangaDexLanguageLatestChapters.Add(new() { MangaEntryId = manga.Id, Language = "en", LatestChapter = 1 });
            var progress = await db.UserMangaEntries.SingleAsync();
            progress.CurrentChapter = "0";
            progress.IsRead = true;
            manga.MangaDexLastPrefetchedAt = null;
            await db.SaveChangesAsync();
            await maintenance.RunRequestedAsync("prefetch", default);
            Assert.NotNull(manga.MangaDexLastPrefetchedAt);
            Assert.Equal("0", progress.CurrentChapter);
            Assert.True(progress.IsRead);
            var update = planned with { Priority = TranslationPriority.Update };
            Assert.True(await service.WarmPage(update, 0, default));
            await maintenance.NotifyTranslatedReleaseAsync(update, default);
            Assert.Empty(db.Notifications);
            Assert.Empty(await service.ReadyChapters(a.Id, default));
            local.PageIndex = 1;
            Assert.False(await service.WarmPage(update, 1, default));
            progress.IsRead = false;
            await db.SaveChangesAsync();
            await maintenance.NotifyTranslatedReleaseAsync(update, default);
            Assert.Empty(db.Notifications);
            progress.IsRead = true;
            await db.SaveChangesAsync();
            await maintenance.NotifyTranslatedReleaseAsync(update, default);
            await maintenance.NotifyTranslatedReleaseAsync(update, default);
            var alert = Assert.Single(db.Notifications);
            Assert.Equal(a.Id, alert.UserId);
            Assert.Equal("new-chapter", alert.Type);
            Assert.Equal("pt-br", alert.Language);
            Assert.Equal(1m, alert.ChapterNumber);
            Assert.Equal("Translated Ch. 1 (PT-BR): Test", alert.Title);
            Assert.Contains("auto-translation", alert.Body);
            Assert.Equal(2, (await service.Cached(a.Id, first, c.Id, default))!.Count);
            Assert.Equal(2, local.Calls);
            await service.Put("policy", "current", new TranslationPolicy(true, 3, "hybrid"), default);
            await db.Database.ExecuteSqlRawAsync("""
                UPDATE extraction_lab SET data=(data::jsonb - 'DetectorVersion')::text
                WHERE kind='beta-source-page'
                """);
            Assert.True(await service.WarmPage(update, 0, default));
            Assert.False(await service.WarmPage(update, 1, default));
            Assert.False(await service.WarmPage(update, 0, default));
            Assert.Equal(2, local.Calls);
            await service.Put("policy", "current", new TranslationPolicy(true, 2, "hybrid"), default);
            var ready = await service.ReadyChapters(a.Id, default);
            Assert.Equal(1m, ready[manga.Id]);
            Assert.Empty(await service.ReadyChapters(b.Id, default));
            var shelf = new ShelfRepository(db);
            var summary = await shelf.GetSectionSummaryAsync(a.Id, ["pt-br"], DateTimeOffset.MinValue, default, ready);
            Assert.Equal(1, summary.Updates);
            Assert.Single(await shelf.ListEntriesAsync(a.Id, null, "updates", ["pt-br"], DateTimeOffset.MinValue, 0, 6, default, ready));
            var translationSource = await db.MangaDexLanguageLatestChapters.SingleAsync();
            translationSource.LatestChapter = 5;
            var unsupported = new MangaDexLanguageLatestChapter { MangaEntryId = manga.Id, Language = "ar", LatestChapter = 25 };
            db.MangaDexLanguageLatestChapters.Add(unsupported);
            await db.SaveChangesAsync();
            var badge = Assert.Single(await shelf.ListEntriesAsync(a.Id, null, "updates", ["pt-br"], DateTimeOffset.MinValue, 0, 6, default, ready));
            Assert.Equal(5, badge.TranslatableBacklog);
            Assert.Equal(1m, badge.MangaDexPreferredLanguageLatestChapter);
            Assert.Empty(await shelf.ListEntriesAsync(a.Id, null, "updates", ["pt-br"], DateTimeOffset.MinValue, 0, 6, default));
            progress.CurrentChapter = "1";
            await db.SaveChangesAsync();
            Assert.Empty(await shelf.ListEntriesAsync(a.Id, null, "updates", ["pt-br"], DateTimeOffset.MinValue, 0, 6, default, ready));
            progress.CurrentChapter = "0";
            translationSource.LatestChapter = 1;
            db.MangaDexLanguageLatestChapters.Remove(unsupported);
            await db.SaveChangesAsync();
            await service.Put("preference", a.Id.ToString(), false, default);
            Assert.Null(await service.Cached(a.Id, first, c.Id, default));
            Assert.Empty(await service.ReadyChapters(a.Id, default));
            await service.Put("preference", a.Id.ToString(), true, default);
            await service.Put("preference", b.Id.ToString(), false, default);
            Assert.Null(await service.Page(b.Id, second, c.Id, 0, default));

            // Recreate a pre-upgrade page and exercise the startup migration before archiving.
            var hash = (await repo.Read(c.Id, 0, default, reader: true)).Page.Hash;
            var version = $"en > pt-BR / fake / small {ExtractionRepository.TranslationCacheVersion} / prompt-1 / hybrid";
            await service.Put("page", $"{c.Id}/{version}/0/{hash}", page, default);
            await db.Database.ExecuteSqlRawAsync("DELETE FROM extraction_lab WHERE kind IN ('migration','beta-source-page') AND (kind='migration' OR key LIKE '%/0/')");
            // A surviving ready marker cannot advertise a chapter with a missing page.
            var incomplete = await service.ReadyChapters(a.Id, default);
            Assert.Empty(incomplete);
            Assert.Equal(0, (await shelf.GetSectionSummaryAsync(a.Id, ["pt-br"], DateTimeOffset.MinValue, default, incomplete)).Updates);
            Assert.Empty(await shelf.ListEntriesAsync(a.Id, null, "updates", ["pt-br"], DateTimeOffset.MinValue, 0, 6, default, incomplete));
            await repo.Initialize(default);
            await repo.Initialize(default);
            var saver = new MangaChapter
            {
                Series = c.Series, ChapterNumber = "1", SourceId = c.SourceId, Language = "en",
                ImageQuality = "data-saver", PageCount = 2, FileHash = "different"
            };
            db.Chapters.Add(saver);
            db.Chapters.Remove(c);
            await db.SaveChangesAsync();
            var archived = Path.Combine(root.CreateSubdirectory("archive/mangadex/data-saver/foo").FullName, "bar.cbz");
            using (var zip = ZipFile.Open(archived, ZipArchiveMode.Create))
                foreach (var name in new[] { "01.jpg", "02.jpg" })
                {
                    using var stream = zip.CreateEntry(name).Open();
                    stream.WriteByte(24);
                }
            Assert.Equal(1m, (await service.ReadyChapters(a.Id, default))[manga.Id]);
            var coverage = new MangaDexTranslationCoverageService(db,
                new AdminIssueNotificationService(db, Microsoft.Extensions.Options.Options.Create(new MangaHubOptions()),
                    NullLogger<AdminIssueNotificationService>.Instance),
                NullLogger<MangaDexTranslationCoverageService>.Instance, service);
            progress.ReadingStatus = "reading";
            b.PreferredLanguage = a.PreferredLanguage;
            var other = new UserMangaEntry { UserId = b.Id, MangaEntry = manga, ReadingStatus = "paused" };
            db.UserMangaEntries.Add(other);
            var latest = await db.MangaDexLanguageLatestChapters.SingleAsync();
            latest.LatestChapter = 4;
            await db.SaveChangesAsync();
            Assert.Equal(1, (await coverage.RunAsync(default)).OpenedOrUpdatedIssues);
            Assert.False(await coverage.HasSufficientFallbackCoverageAsync(a.Id, manga.Id, default));
            latest.LatestChapter = 3;
            await db.SaveChangesAsync();
            Assert.True(await coverage.HasSufficientFallbackCoverageAsync(a.Id, manga.Id, default));
            Assert.False(await coverage.HasSufficientFallbackCoverageAsync(b.Id, manga.Id, default));
            await coverage.RefreshOpenAsync(manga.Id, default);
            var gap = await db.AdminIssues.SingleAsync(i => i.Kind == AdminIssueTypes.MangaDexLanguageCoverage);
            Assert.Equal("open", gap.Status);
            other.ReadingStatus = "done";
            await db.SaveChangesAsync();
            await coverage.RefreshOpenAsync(manga.Id, default);
            Assert.Equal("resolved", gap.Status);
            var restored = await service.Attach(a.Id, new("/reader?test=1", "1", 2) { CachedChapterId = saver.Id },
                ["pt-BR"], default);
            var session = Guid.Parse(restored.ReaderUrl.Split("&translation=")[1].Split('&')[0]);
            var restoredPages = await service.Cached(a.Id, session, saver.Id, default);
            Assert.Equal(2, restoredPages!.Count);
            Assert.Equal([.24, .1], Assert.Single(Assert.Single(restoredPages[0].Bubbles).Polygons!)[1]);
            Assert.NotNull(await service.Page(a.Id, session, saver.Id, 0, default));
            var active = Path.Combine(root.CreateSubdirectory("mangadex/data-saver/foo").FullName, "bar.cbz");
            File.Move(archived, active);
            Assert.NotNull(await service.Page(a.Id, session, saver.Id, 1, default));
            using (var zip = ZipFile.Open(active, ZipArchiveMode.Update))
            {
                using var stream = zip.GetEntry("02.jpg")!.Open();
                stream.WriteByte(99);
            }
            Assert.Equal(0, Assert.Single((await service.Cached(a.Id, session, saver.Id, default))!).Key);
            await Assert.ThrowsAsync<ArgumentException>(() => service.Page(a.Id, session, saver.Id, 1, default));
            Assert.Empty(await service.ReadyChapters(a.Id, default));
            Assert.Equal(1, (await coverage.RunAsync(default)).OpenedOrUpdatedIssues);
            Assert.Equal(2, local.Calls);
            // Restore a legacy page with the same dialogue at different coordinates.
            var pageKey = $"foo/bar/2/{version}/0/";
            var saved = await repo.Read(saver.Id, 0, default, reader: true);
            var originalBubble = Assert.Single(restoredPages[0].Bubbles);
            var legacy = new LabResult(saved.Page, "en", "", "small", "ocr-4",
                new(100,100,[new(1,originalBubble.Bounds,"Hello",1,"dialogue")],1,1,false));
            await repo.Put("result", ExtractionRepository.Key(saved.Page) + "ocr-4/auto/small", legacy, default);
            var newer = legacy with { EngineVersion = ExtractionRepository.Version, Output = legacy.Output with {
                DetectorVersion = ExtractionRepository.Version,
                Regions = [legacy.Output.Regions[0] with { Bounds = [.2,.2,.2,.2] }] } };
            await repo.Put("result", ExtractionRepository.ResultKey(saved.Page) + "auto/small", newer, default);
            var refresh = TranslationTask.Refresh(a.Id, saver.Id, session, [1,0], 0);
            Assert.False(await service.WarmPage(refresh, 0, default)); // budget exhausted
            await service.Put("policy", "current", new TranslationPolicy(true, 5, "hybrid"), default);
            Assert.True(await service.WarmPage(refresh, 0, default));
            var moved = Assert.Single((await service.Cached(a.Id,session,saver.Id,default))![0].Bubbles);
            Assert.Equal(.2, moved.Bounds[0]);
            Assert.Equal(originalBubble.Text, moved.Text);
            Assert.Equal(2, local.Calls);

            // Changed dialogue needs one replacement. An invalid response must keep the old page.
            refresh = TranslationTask.Refresh(a.Id, saver.Id, session, [0], 0);
            await service.Put("source-page", pageKey, new { Page = restoredPages[0], Saver = saved.Page.Hash }, default);
            await repo.Put("result", ExtractionRepository.ResultKey(saved.Page) + "auto/small", newer with {
                Output = newer.Output with { Regions = [newer.Output.Regions[0] with { Text = "Good morning" }] } }, default);
            local.PageIndex = 1;
            await Assert.ThrowsAsync<ArgumentException>(() => service.WarmPage(refresh, 0, default));
            Assert.Equal(4, local.Calls); // hybrid image attempt and text-only fallback
            Assert.Equal(.1, Assert.Single((await service.Cached(a.Id,session,saver.Id,default))![0].Bubbles).Bounds[0]);
            local.PageIndex = 0;
            Assert.False(await service.WarmPage(refresh, 0, default));
            Assert.Equal(5, local.Calls);
            Assert.False(await service.WarmPage(refresh, 0, default));
            Assert.Equal(5, local.Calls);
            Assert.Equal(.2, Assert.Single((await service.Cached(a.Id,session,saver.Id,default))![0].Bubbles).Bounds[0]);
            await service.Put("source-page", pageKey, new { Page = restoredPages[0], Saver = saved.Page.Hash }, default);
            await repo.Put("result", ExtractionRepository.ResultKey(saved.Page) + "auto/small",
                newer with { Output = newer.Output with { Regions = [] } }, default);
            Assert.False(await service.WarmPage(refresh, 0, default));
            Assert.Equal(.1, Assert.Single((await service.Cached(a.Id,session,saver.Id,default))![0].Bubbles).Bounds[0]);
            Assert.Empty(await repo.OutdatedPages($"foo/bar/2/{version}/", 2, default));
            Assert.Equal(5, local.Calls);

            // Real two-page CBZ, partial model reply, then only the missing page is retried.
            await service.Put("policy", "current", new TranslationPolicy(true, 10, "hybrid"), default);
            using (var zip = new ZipArchive(File.Create(active), ZipArchiveMode.Create))
            {
                using var picture = new ImageMagick.MagickImage(ImageMagick.MagickColors.White, 1400, 2000);
                foreach (var name in new[] { "01.jpg", "02.jpg" })
                {
                    using var stream = zip.CreateEntry(name).Open();
                    stream.Write(picture.ToByteArray(ImageMagick.MagickFormat.Jpeg));
                }
            }
            await db.Database.ExecuteSqlRawAsync("DELETE FROM extraction_lab WHERE kind IN ('beta-source-page','beta-source-ready')");
            manga.Description = "A story of friends";
            manga.Category = "Adventure";
            await db.SaveChangesAsync();
            var job = new TranslationTask(a.Id,manga.Id,saver.Id,TranslationPriority.Update);
            var used = (await service.Dashboard(default)).Used;
            local.Responses.Enqueue("""
                {"lines":[{"page":0,"id":1,"translation":"Oi!"}],"glossary":[{"source":"Hello","target":"Oi","kind":"term"}]}
                """);
            local.Responses.Enqueue("""{"lines":[{"page":1,"id":1,"translation":"Oi de novo!"}]}""");
            Assert.True(await service.WarmPage(job,0,default));
            Assert.Empty(local.Requests);
            Assert.False(await service.WarmPage(job,1,default));
            Assert.Equal(2, local.Requests.Count);
            static JsonElement Parts(string json) => JsonDocument.Parse(json).RootElement.GetProperty("input")[0].GetProperty("content");
            var sent = Parts(local.Requests[0]);
            Assert.Contains("A story of friends", sent[0].GetProperty("text").GetString());
            Assert.Contains("Adventure", sent[0].GetProperty("text").GetString());
            Assert.Equal(2, JsonDocument.Parse(sent[1].GetProperty("text").GetString()!).RootElement.GetProperty("pages").GetArrayLength());
            var image = Assert.Single(sent.EnumerateArray(), i => i.GetProperty("type").GetString() == "input_image");
            var jpeg = Convert.FromBase64String(image.GetProperty("image_url").GetString()!.Split(',')[1]);
            Assert.True(new ImageMagick.MagickImageInfo(jpeg).Height <= 1800);
            var retry = Parts(local.Requests[1]);
            Assert.Contains("Oi", retry[0].GetProperty("text").GetString());
            var retryPages = JsonDocument.Parse(retry[1].GetProperty("text").GetString()!).RootElement.GetProperty("pages");
            Assert.Equal(1, Assert.Single(retryPages.EnumerateArray()).GetProperty("page").GetInt32());
            Assert.Equal(used+2, (await service.Dashboard(default)).Used);
            Assert.Equal("Oi de novo!", Assert.Single((await service.Cached(a.Id,session,saver.Id,default))![1].Bubbles).Text);
            Assert.Single(await service.ReadyChapters(a.Id,default));
            Assert.Single(await repo.List<LabTranslator.Term[]>("beta-glossary","foo/en/pt-BR/",default));

            // The last page forces a split. Both groups must be saved before publishing.
            using (var zip = ZipFile.Open(active, ZipArchiveMode.Update))
                foreach (var name in new[] { "03.jpg", "04.jpg" })
                {
                    using var stream = zip.CreateEntry(name).Open();
                    stream.Write(jpeg);
                }
            saver.PageCount = 4;
            saver.FileHash = "four-pages";
            await db.SaveChangesAsync();
            await service.Put("policy", "current", new TranslationPolicy(true, used+6, "hybrid"), default);
            for (int i = 0; i < 4; i++)
            {
                var p = (await repo.Read(saver.Id,i,default,reader:true)).Page;
                var faint = newer with { Page = p, Output = newer.Output with {
                    Regions = [newer.Output.Regions[0] with { Confidence = .5 }] } };
                await repo.Put("result", ExtractionRepository.ResultKey(p) + "auto/small", faint, default);
            }
            local.Requests.Clear();
            local.Responses.Enqueue("""
                {"lines":[{"page":0,"id":1,"translation":"First"},{"page":1,"id":1,"translation":"Second"},
                {"page":2,"id":1,"translation":"Third"}]}
                """);
            local.Responses.Enqueue("""{"lines":[{"page":3,"id":1,"translation":"Fourth"}]}""");
            for (var i = 0; i < 4; i++) Assert.Equal(i < 3, await service.WarmPage(job,i,default));
            Assert.Equal(2, local.Requests.Count);
            Assert.Equal([3,1], local.Requests.Select(r => Parts(r).EnumerateArray().Count(
                part => part.GetProperty("type").GetString() == "input_image")));
            Assert.Contains("Third", Parts(local.Requests[1])[0].GetProperty("text").GetString());
            Assert.Equal(used+6, (await service.Dashboard(default)).Used);
            Assert.Single(await service.ReadyChapters(a.Id,default));
            await service.Put("policy", "current", new TranslationPolicy(false, 50, "text"), default);
            Assert.Null(await service.Page(a.Id, first, c.Id, 0, default));
        }
        finally { root.Delete(true); }
    }
}
