using MangaHub.Api.Repositories;
using MangaHub.Api.Services;
using MangaHub.Core.Dto;
using MangaHub.Core.Services;
using MangaHub.Core.Sources;
using MangaHub.Infrastructure;
using MangaHub.Infrastructure.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MangaHub.Api.Tests;

public sealed class CatalogServiceTests
{
    [Fact]
    public async Task CreateWithoutReadableChaptersRequiresConfirmationAndDoesNotCreateAnIssue()
    {
        await using var db = TestDb.Create();
        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.Add(new("external-only", "1", "", 0));
        var service = CreateService(db, new FakeOpenLibrary(null), mangaDex);
        var request = Request(mangaDexId: Guid.NewGuid().ToString());
        var user = Guid.NewGuid();

        await Assert.ThrowsAsync<CatalogReaderConfirmationException>(() =>
            service.CreateAsync(user, request, CancellationToken.None, checkReadability: true));
        Assert.Empty(await db.MangaEntries.ToListAsync());
        Assert.Empty(await db.AdminIssues.ToListAsync());

        await service.CreateAsync(user, request, CancellationToken.None);
        var manga = Assert.Single(await db.MangaEntries.ToListAsync());
        var issue = Assert.Single(await db.AdminIssues.ToListAsync());
        Assert.Equal(AdminIssueTypes.CoverImage, issue.Kind);
        Assert.Equal(manga.Id, issue.SubjectId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateWithAReadableChapterOrExternalLinkNeedsNoConfirmation(bool useMangaDex)
    {
        await using var db = TestDb.Create();
        var mangaDex = new FakeMangaDexSource();
        if (useMangaDex) mangaDex.Chapters.Add(new("readable", "0", "", 12));
        var service = CreateService(db, new FakeOpenLibrary(null), mangaDex);
        var request = Request(mangaDexId: Guid.NewGuid().ToString(),
            fallbackReaderUrl: useMangaDex ? "" : "https://reader.example/series");

        await service.CreateAsync(Guid.NewGuid(), request, CancellationToken.None, checkReadability: true);
        Assert.Single(await db.MangaEntries.ToListAsync());
    }
    [Fact]
    public async Task CreateAsync_UsesOpenLibraryDetailsWhenRequestLeavesFieldsBlank()
    {
        await using var db = TestDb.Create();
        var service = CreateService(db, new FakeOpenLibrary(new OpenLibraryWorkDetails("Manga", "Fetched summary")));

        var created = await service.CreateAsync(Guid.NewGuid(), Request(openLibraryKey: "/works/OL1W"), CancellationToken.None);

        Assert.Equal("Manga", created.Category);
        Assert.Equal("Fetched summary", created.Description);
    }

    [Fact]
    public async Task UpdateAsync_ReplacesMetadataAndExtractsMangaDexId()
    {
        await using var db = TestDb.Create();
        var service = CreateService(db, new FakeOpenLibrary(null));
        var created = await service.CreateAsync(Guid.NewGuid(), Request(title: "Old"), CancellationToken.None);

        var updated = await service.UpdateAsync(Guid.NewGuid(), created.Id, Request(
            title: "New",
            mangaDexId: "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"), CancellationToken.None);

        Assert.NotNull(updated);
        Assert.Equal("New", updated.Title);
        Assert.Equal("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb", updated.MangaDexId);
    }

    [Fact]
    public async Task CreateAsync_QueuesBackgroundIdentityEnrichment()
    {
        await using var db = TestDb.Create();
        var mangaDex = new FakeMangaDexSource();
        mangaDex.CatalogMatches.Add(new MangaDexCatalogMatch("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", "Berserk"));
        var service = CreateService(db, new FakeOpenLibrary(null), mangaDex);

        var created = await service.CreateAsync(
            Guid.NewGuid(),
            Request(metadataSource: "myanimelist", myAnimeListId: "2"),
            CancellationToken.None);

        Assert.Equal("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", created.MangaDexId);
        Assert.Contains(await db.MaintenanceJobs.ToListAsync(), job => job.Type == CatalogIdentityEnrichmentService.JobType && job.Status == "queued");
    }

    [Fact]
    public async Task CreateAsync_CoalescesConcurrentIdentityEnrichmentRequests()
    {
        await using var db = TestDb.Create();
        var service = CreateService(db, new FakeOpenLibrary(null));

        await service.CreateAsync(Guid.NewGuid(), Request(title: "Berserk"), CancellationToken.None);
        await service.CreateAsync(Guid.NewGuid(), Request(title: "Vagabond"), CancellationToken.None);

        Assert.Single(await db.MaintenanceJobs.Where(job => job.Type == CatalogIdentityEnrichmentService.JobType).ToListAsync());
    }

    [Fact]
    public async Task CreateAsync_ManualMangaDexIdTakesPrecedenceOverAutomaticLookup()
    {
        await using var db = TestDb.Create();
        var mangaDex = new FakeMangaDexSource();
        mangaDex.CatalogMatches.Add(new MangaDexCatalogMatch("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", "Berserk"));
        var service = CreateService(db, new FakeOpenLibrary(null), mangaDex);
        const string manualId = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";

        var created = await service.CreateAsync(
            Guid.NewGuid(),
            Request(metadataSource: "myanimelist", myAnimeListId: "2", mangaDexId: manualId),
            CancellationToken.None);

        Assert.Equal(manualId, created.MangaDexId);
    }

    [Fact]
    public async Task CreateAsync_AcceptsALegacyMangaDexUrlInTheIdField()
    {
        await using var db = TestDb.Create();
        var service = CreateService(db, new FakeOpenLibrary(null));

        var created = await service.CreateAsync(
            Guid.NewGuid(),
            Request(mangaDexId: "https://mangadex.org/title/bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb/berserk"),
            CancellationToken.None);

        Assert.Equal("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb", created.MangaDexId);
    }

    [Fact]
    public async Task IdentityEnrichment_FillsMissingIdsWithoutOverwritingManualValues()
    {
        await using var db = TestDb.Create();
        var mangaUpdates = new FakeMangaUpdatesClient();
        mangaUpdates.SearchResults.Add(new MangaUpdatesSearchResult("123", "Berserk", "Manga", 1989, []));
        var mangaDex = new FakeMangaDexSource();
        mangaDex.CatalogMatches.Add(new MangaDexCatalogMatch("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", "Berserk"));
        var service = CreateService(db, new FakeOpenLibrary(null), mangaDex, mangaUpdates);

        var created = await service.CreateAsync(Guid.NewGuid(), Request(metadataSource: "myanimelist", myAnimeListId: "2"), CancellationToken.None);
        var enrichment = CreateEnrichment(db, mangaDex, mangaUpdates);
        await enrichment.RunAsync(CancellationToken.None);

        var enriched = await db.MangaEntries.FindAsync([created.Id]);
        Assert.Equal("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", enriched!.MangaDexId);
        Assert.Equal("123", enriched.MangaUpdatesId);

        enriched.MangaDexId = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
        enriched.MangaUpdatesId = "456";
        enriched.MangaDexLastMatchAttemptAt = null;
        enriched.MangaUpdatesLastMatchAttemptAt = null;
        await db.SaveChangesAsync();

        await enrichment.RunAsync(CancellationToken.None);

        Assert.Equal("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb", enriched.MangaDexId);
        Assert.Equal("456", enriched.MangaUpdatesId);
    }

    [Fact]
    public async Task IdentityEnrichment_UsesAnExactMangaDexTitleWhenMalIdIsMissing()
    {
        await using var db = TestDb.Create();
        var mangaDex = new FakeMangaDexSource();
        mangaDex.SearchResults.Add(new MangaSearchResult(
            "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", "Berserk", "", "", "ongoing", "mangadex"));
        var mangaUpdates = new FakeMangaUpdatesClient();
        var service = CreateService(db, new FakeOpenLibrary(null), mangaDex, mangaUpdates);

        var created = await service.CreateAsync(Guid.NewGuid(), Request(), CancellationToken.None);
        await CreateEnrichment(db, mangaDex, mangaUpdates).RunAsync(CancellationToken.None);

        var enriched = await db.MangaEntries.FindAsync([created.Id]);
        Assert.Equal("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", enriched!.MangaDexId);
    }

    [Fact]
    public async Task CreateAsync_RejectsAnExistingMangaDexId()
    {
        await using var db = TestDb.Create();
        var service = CreateService(db, new FakeOpenLibrary(null));
        await service.CreateAsync(Guid.NewGuid(), Request(title: "First", mangaDexId: "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), CancellationToken.None);

        var exception = await Assert.ThrowsAsync<CatalogDuplicateIdentityException>(() =>
            service.CreateAsync(Guid.NewGuid(), Request(title: "Second", mangaDexId: "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), CancellationToken.None));

        Assert.Contains("MangaDex", exception.Message);
        Assert.Contains("First", exception.Message);
    }

    [Fact]
    public async Task CreateAsync_RejectsAnExistingMyAnimeListIdBeforeMangaDexEnrichment()
    {
        await using var db = TestDb.Create();
        var service = CreateService(db, new FakeOpenLibrary(null));
        await service.CreateAsync(Guid.NewGuid(), Request(title: "First", metadataSource: "myanimelist", myAnimeListId: "12345", mangaDexId: "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), CancellationToken.None);

        var exception = await Assert.ThrowsAsync<CatalogDuplicateIdentityException>(() =>
            service.CreateAsync(Guid.NewGuid(), Request(title: "Second", metadataSource: "myanimelist", myAnimeListId: "12345"), CancellationToken.None));

        Assert.Contains("MyAnimeList", exception.Message);
        Assert.Contains("First", exception.Message);
        Assert.Equal(1, await db.MangaEntries.CountAsync());
    }

    [Fact]
    public async Task CreateAsync_DoesNotPersistMetadataSelectionWhenMangaDexCannotConfirmIt()
    {
        await using var db = TestDb.Create();
        var service = CreateService(db, new FakeOpenLibrary(null));

        var exception = await Assert.ThrowsAsync<CatalogIdentityResolutionException>(() =>
            service.CreateAsync(Guid.NewGuid(), Request(metadataSource: "myanimelist", myAnimeListId: "12345"), CancellationToken.None));

        Assert.Contains("No catalog entry was created", exception.Message);
        Assert.Empty(await db.MangaEntries.ToListAsync());
    }

    [Fact]
    public async Task CreateAsync_AllowsMetadataSelectionWithAnExternalReaderWhenMangaDexCannotConfirmIt()
    {
        await using var db = TestDb.Create();
        var service = CreateService(db, new FakeOpenLibrary(null));

        var created = await service.CreateAsync(
            Guid.NewGuid(),
            Request(
                metadataSource: "myanimelist",
                myAnimeListId: "12345",
                fallbackReaderUrl: "https://reader.example.com/unresolved"),
            CancellationToken.None);

        Assert.Equal("12345", created.MyAnimeListId);
        Assert.Equal("https://reader.example.com/unresolved", created.FallbackReaderUrl);
        Assert.Empty(created.MangaDexId);
    }

    [Fact]
    public async Task CreateAsync_WaitsForMangaDexIdentityBeforeCheckingForDuplicates()
    {
        await using var db = TestDb.Create();
        var mangaDex = new FakeMangaDexSource();
        mangaDex.CatalogMatches.Add(new MangaDexCatalogMatch("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", "Berserk"));
        var service = CreateService(db, new FakeOpenLibrary(null), mangaDex);
        await service.CreateAsync(Guid.NewGuid(), Request(title: "Existing", mangaDexId: "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), CancellationToken.None);

        var exception = await Assert.ThrowsAsync<CatalogDuplicateIdentityException>(() =>
            service.CreateAsync(Guid.NewGuid(), Request(title: "Berserk", metadataSource: "myanimelist", myAnimeListId: "2"), CancellationToken.None));

        Assert.Contains("MangaDex", exception.Message);
        Assert.Equal(1, await db.MangaEntries.CountAsync());
    }

    [Fact]
    public async Task UpdateAsync_RejectsAnotherEntriesMangaUpdatesId()
    {
        await using var db = TestDb.Create();
        var service = CreateService(db, new FakeOpenLibrary(null));
        var first = await service.CreateAsync(Guid.NewGuid(), Request(title: "First", mangaDexId: "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), CancellationToken.None);
        var second = await service.CreateAsync(Guid.NewGuid(), Request(title: "Second", mangaDexId: "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"), CancellationToken.None);
        var firstEntity = await db.MangaEntries.FindAsync([first.Id]);
        firstEntity!.MangaUpdatesId = "123";
        await db.SaveChangesAsync();

        var exception = await Assert.ThrowsAsync<CatalogDuplicateIdentityException>(() =>
            service.UpdateAsync(Guid.NewGuid(), second.Id, Request(title: "Second", mangaDexId: "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb", mangaUpdatesId: "123"), CancellationToken.None));

        Assert.Contains("MangaUpdates", exception.Message);
        Assert.Contains("First", exception.Message);
    }

    [Fact]
    public async Task CreateAsync_StoresTheDedicatedFallbackReaderUrl()
    {
        await using var db = TestDb.Create();
        var service = CreateService(db, new FakeOpenLibrary(null));

        var created = await service.CreateAsync(
            Guid.NewGuid(),
            Request(fallbackReaderUrl: "https://reader.example.com/berserk"),
            CancellationToken.None);

        Assert.Equal("", created.MangaDexId);
        Assert.Equal("https://reader.example.com/berserk", created.FallbackReaderUrl);
    }

    [Fact]
    public async Task CreateAsync_StoresTheChosenReaderPreference()
    {
        await using var db = TestDb.Create();
        var service = CreateService(db, new FakeOpenLibrary(null));

        var created = await service.CreateAsync(
            Guid.NewGuid(),
            Request(
                fallbackReaderUrl: "https://reader.example.com/berserk",
                readerPreference: "hybrid"),
            CancellationToken.None);

        Assert.Equal("hybrid", created.ReaderPreference);
    }

    [Fact]
    public async Task ReportFailedCreateAsync_CreatesAnIssueWithoutCreatingCatalogManga()
    {
        await using var db = TestDb.Create();
        var service = CreateService(db, new FakeOpenLibrary(null));
        var userId = Guid.NewGuid();

        await service.ReportFailedCreateAsync(userId, Request(title: "Unresolved manga", metadataSource: "myanimelist", myAnimeListId: "123"), "MangaDex could not confirm this metadata selection.", CancellationToken.None);

        var issue = Assert.Single(await db.AdminIssues.ToListAsync());
        Assert.Equal(AdminIssueTypes.CatalogRegistrationFailure, issue.Kind);
        Assert.Equal("Unresolved manga", issue.TitleSnapshot);
        Assert.Empty(await db.MangaEntries.ToListAsync());
        var report = Assert.Single(await db.AdminIssueReports.ToListAsync());
        Assert.Equal(userId, report.ReporterUserId);
    }

    private static CatalogService CreateService(
        MangaHub.Infrastructure.Data.MangaHubDbContext db,
        IOpenLibraryClient openLibrary,
        FakeMangaDexSource? mangaDex = null,
        FakeMangaUpdatesClient? mangaUpdates = null)
    {
        var resolvedMangaDex = mangaDex ?? new FakeMangaDexSource();
        var resolvedMangaUpdates = mangaUpdates ?? new FakeMangaUpdatesClient();
        var catalog = new CatalogRepository(db);
        return new CatalogService(
            catalog,
            openLibrary,
            new MangaDexCatalogMatchService(resolvedMangaDex),
            new MangaDexTitleMatchService([resolvedMangaDex]),
            CreateEnrichment(db, resolvedMangaDex, resolvedMangaUpdates),
            new AdminIssueRepository(db),
            sources: new MangaSourceRegistry([resolvedMangaDex]));
    }

    private static CatalogIdentityEnrichmentService CreateEnrichment(
        MangaHub.Infrastructure.Data.MangaHubDbContext db,
        FakeMangaDexSource mangaDex,
        FakeMangaUpdatesClient mangaUpdates) =>
        new(
            db,
            new CatalogRepository(db),
            new MangaDexCatalogMatchService(mangaDex),
            new MangaDexTitleMatchService([mangaDex]),
            new MangaUpdatesCatalogMatchService(mangaUpdates),
            Options.Create(new MangaHubOptions()),
            NullLogger<CatalogIdentityEnrichmentService>.Instance);

    private static MangaEntryRequest Request(
        string title = "Berserk",
        string openLibraryKey = "",
        string mangaDexId = "",
        string fallbackReaderUrl = "",
        string readerPreference = "mangahub",
        string metadataSource = "manual",
        string myAnimeListId = "",
        string mangaUpdatesId = "") =>
        new(
            Title: title,
            Authors: "Kentaro Miura",
            Category: "",
            Description: "",
            CoverUrl: "",
            OpenLibraryKey: openLibraryKey,
            FirstPublishYear: null,
            ReadingStatus: "planned",
            MangaDexId: mangaDexId,
            LocalSeriesId: null,
            Notes: "",
            MetadataSource: metadataSource,
            MyAnimeListId: myAnimeListId,
            MediaType: "",
            PublishingStatus: "",
            ChapterCount: null,
            VolumeCount: null,
            FallbackReaderUrl: fallbackReaderUrl,
            ReaderPreference: readerPreference,
            MangaUpdatesId: mangaUpdatesId);

    private sealed class FakeOpenLibrary(OpenLibraryWorkDetails? details) : IOpenLibraryClient
    {
        public Task<IReadOnlyList<OpenLibrarySearchResult>> SearchAsync(string query, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<OpenLibrarySearchResult>>([]);

        public Task<OpenLibraryWorkDetails?> GetWorkAsync(string key, CancellationToken cancellationToken) =>
            Task.FromResult(details);
    }
}
