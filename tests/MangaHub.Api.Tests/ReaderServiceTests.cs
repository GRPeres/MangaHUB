using MangaHub.Api.Repositories;
using MangaHub.Api.Services;
using MangaHub.Core.Models;
using MangaHub.Infrastructure;
using MangaHub.Infrastructure.Sources;
using Microsoft.Extensions.Options;

namespace MangaHub.Api.Tests;

public sealed class ReaderServiceTests
{
    [Fact]
    public async Task TranslatedReaderChecksNativeChaptersBeforeContinuingForeignSource()
    {
        await using var db = TestDb.Create();
        var user = Guid.NewGuid();
        var entry = new MangaEntry { Title="Translation", MangaDexId="beta" };
        var series = new MangaSeries { Title="Translation", Source="mangadex-cache", ExternalId="beta" };
        var current = new MangaChapter { Series=series, SourceId="one-es", ChapterNumber="1", Language="es", PageCount=1 };
        db.Chapters.Add(current);
        db.UserMangaEntries.Add(new UserMangaEntry { UserId=user, MangaEntry=entry, CurrentChapter="1", ReadingStatus="reading" });
        await db.SaveChangesAsync();
        var source = new FakeMangaDexSource();
        source.Chapters.AddRange([new("two-es","2","",1,"es"),new("two-pt","2","",1,"pt-br")]);
        source.Pages["two-pt"] = [new(0,"https://example.org/1.jpg")];
        var service = CreateReaderService(db,new FakeArchiveReader(),"library",source,new FakeMangaDexChapterCache());
        var launch = await service.PrepareMangaDexChapterAsync(user,entry.Id,current.Id,null,"en,pt-br",false,false,default,nativeOnly:true);
        Assert.Contains("language=pt-br",launch!.ReaderUrl);
        Assert.Equal("two-pt",db.Chapters.Single(c=>c.Id==launch.CachedChapterId).SourceId);
    }

    [Fact]
    public async Task NewTitleOffersReadableAlternativesStartingWithEarliestChapter()
    {
        await using var db = TestDb.Create();
        var user = Guid.NewGuid();
        var entry = new MangaEntry { Title="Translation", MangaDexId="beta" };
        db.UserMangaEntries.Add(new UserMangaEntry { UserId=user, MangaEntry=entry, CurrentChapter="", ReadingStatus="planned" });
        await db.SaveChangesAsync();
        var source = new FakeMangaDexSource();
        source.Chapters.AddRange([new("four","4","",1,"es"),new("one","1","",1,"ja"),new("ad","0","",0,"de")]);
        var service = CreateReaderService(db,new FakeArchiveReader(),"library",source,new FakeMangaDexChapterCache());
        var missing = await Assert.ThrowsAsync<ReaderService.MangaDexLanguageFallbackRequiredException>(
            ()=>service.PrepareMangaDexChapterAsync(user,entry.Id,null,null,"en",false,false,default));
        Assert.Equal(["ja","es"],missing.Languages);
        Assert.Equal("planned",db.UserMangaEntries.Single().ReadingStatus);
    }

    [Fact]
    public async Task GetReadOptionsAsync_ReturnsMangaDexAndLocalOptionsForShelfEntry()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var series = new MangaSeries { Title = "Local Berserk", Source = "local", ExternalId = "berserk" };
        var chapter = new MangaChapter { Series = series, SourceId = "Berserk/001.cbz", ChapterNumber = "1", PageCount = 24 };
        var entry = new MangaEntry
        {
            Title = "Berserk",
            MangaDexId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
            LocalSeriesId = series.Id
        };
        db.Series.Add(series);
        db.Chapters.Add(chapter);
        db.MangaEntries.Add(entry);
        db.UserMangaEntries.Add(new UserMangaEntry { UserId = userId, MangaEntry = entry });
        await db.SaveChangesAsync();
        var service = CreateReaderService(db, new FakeArchiveReader(), "library");

        var options = await service.GetReadOptionsAsync(userId, entry.Id, CancellationToken.None);

        Assert.NotNull(options);
        Assert.True(options.HasMangaDex);
        Assert.True(options.HasLocal);
        Assert.Equal($"/reader/{chapter.Id}/24?entryId={entry.Id}&chapter=1&source=local", options.LocalReaderUrl);
    }

    [Fact]
    public async Task GetPageAsync_RejectsPathTraversalOutsideLibraryRoot()
    {
        await using var db = TestDb.Create();
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(root);
        var series = new MangaSeries { Title = "Unsafe", Source = "local", ExternalId = "unsafe" };
        var chapter = new MangaChapter { Series = series, SourceId = "../outside.cbz", ChapterNumber = "1", PageCount = 1 };
        db.Series.Add(series);
        db.Chapters.Add(chapter);
        await db.SaveChangesAsync();
        var archive = new FakeArchiveReader();
        var service = CreateReaderService(db, archive, root);

        var page = await service.GetPageAsync(chapter.Id, 0, CancellationToken.None);

        Assert.Null(page);
        Assert.Empty(archive.RequestedPaths);
    }

    [Fact]
    public async Task GetPageAsync_ReadsCachedMangaDexChapterFromCacheRoot()
    {
        await using var db = TestDb.Create();
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var series = new MangaSeries { Title = "Cached Berserk", Source = "mangadex-cache", ExternalId = "manga-id" };
        var chapter = new MangaChapter { Series = series, SourceId = "chapter-id", ChapterNumber = "1", PageCount = 2 };
        db.Series.Add(series);
        db.Chapters.Add(chapter);
        await db.SaveChangesAsync();
        var archive = new FakeArchiveReader();
        var service = CreateReaderService(db, archive, root);

        var page = await service.GetPageAsync(chapter.Id, 0, CancellationToken.None);

        Assert.NotNull(page);
        Assert.Equal(Path.Combine(root, "mangadex", "manga-id", "chapter-id.cbz"), Assert.Single(archive.RequestedPaths));
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_CachesAndOpensTheCurrentChapter()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Berserk", MangaDexId = "berserk-id" };
        db.MangaEntries.Add(entry);
        db.UserMangaEntries.Add(new UserMangaEntry { UserId = userId, MangaEntry = entry, CurrentChapter = "Ch. 1", ReadingStatus = "planned" });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.AddRange([
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-1", "1", "Beginning", 20),
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-2", "2", "The next step", 18)
        ]);
        mangaDex.Pages["chapter-1"] = [
            new MangaHub.Core.Sources.MangaPage(0, "https://uploads.mangadex.org/data/hash/001.jpg"),
            new MangaHub.Core.Sources.MangaPage(1, "https://uploads.mangadex.org/data/hash/002.jpg")
        ];
        var cache = new FakeMangaDexChapterCache();
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, cache);

        var launch = await service.PrepareMangaDexChapterAsync(userId, entry.Id, null, null, CancellationToken.None);

        Assert.NotNull(launch);
        Assert.Equal("1", launch.CurrentChapter);
        Assert.Equal(2, launch.PageCount);
        Assert.Contains(entry.Id.ToString(), launch.ReaderUrl);
        Assert.Contains("chapter=1", launch.ReaderUrl);
        Assert.Equal(["chapter-1"], cache.CachedChapterIds);
        var shelf = await new ShelfRepository(db).GetAsync(userId, entry.Id, CancellationToken.None);
        Assert.Equal("reading", shelf!.ReadingStatus);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_DataSaverUsesCachedOriginalBeforeRequestingMangaDex()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Cached quality", MangaDexId = "cached-quality-id" };
        var cachedSeries = new MangaSeries { Title = entry.Title, Source = "mangadex-cache", ExternalId = entry.MangaDexId };
        cachedSeries.Chapters.Add(new MangaChapter
        {
            SourceId = "chapter-1",
            ChapterNumber = "1",
            Language = "en",
            ImageQuality = "original",
            PageCount = 20
        });
        db.MangaEntries.Add(entry);
        db.Series.Add(cachedSeries);
        db.UserMangaEntries.Add(new UserMangaEntry { UserId = userId, MangaEntry = entry, CurrentChapter = "1", ReadingStatus = "reading" });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.Add(new MangaHub.Core.Sources.MangaSourceChapter("chapter-1", "1", "Beginning", 20));
        var cache = new FakeMangaDexChapterCache();
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, cache);

        var launch = await service.PrepareMangaDexChapterAsync(
            userId,
            entry.Id,
            null,
            null,
            "en",
            allowLanguageFallback: false,
            allowChapterJump: false,
            CancellationToken.None,
            imageQuality: "data-saver");

        Assert.NotNull(launch);
        Assert.Equal(["chapter-1"], cache.DataSaverConversions);
        Assert.Empty(cache.CachedChapterIds);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_WhenMangaDexHasNoChapters_ReportsUnavailable()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Unavailable", MangaDexId = "unavailable-id" };
        db.MangaEntries.Add(entry);
        db.UserMangaEntries.Add(new UserMangaEntry { UserId = userId, MangaEntry = entry, ReadingStatus = "reading" });
        await db.SaveChangesAsync();
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", new FakeMangaDexSource(), new FakeMangaDexChapterCache());

        await Assert.ThrowsAsync<ReaderService.MangaDexUnavailableException>(
            () => service.PrepareMangaDexChapterAsync(userId, entry.Id, null, null, CancellationToken.None));
    }

    [Fact]
    public async Task MarkMangaDexUnavailableAsync_WithExternalReader_PreservesMangaDexIdentityAndLatestChapter()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry
        {
            Title = "Fallback reader",
            MangaDexId = "still-linked-id",
            MangaDexLatestChapter = 42m,
            FallbackReaderUrl = "https://reader.example/manga/fallback"
        };
        db.MangaEntries.Add(entry);
        db.UserMangaEntries.Add(new UserMangaEntry { UserId = userId, MangaEntry = entry, ReadingStatus = "reading" });
        await db.SaveChangesAsync();
        var service = CreateReaderService(db, new FakeArchiveReader(), "library");

        var fallbackUrl = await service.MarkMangaDexUnavailableAsync(userId, entry.Id, CancellationToken.None);

        var saved = await db.MangaEntries.FindAsync(entry.Id);
        Assert.Equal(entry.FallbackReaderUrl, fallbackUrl);
        Assert.NotNull(saved);
        Assert.Equal("still-linked-id", saved.MangaDexId);
        Assert.Equal(42m, saved.MangaDexLatestChapter);
        Assert.NotNull(saved.MangaDexLastSyncedAt);
        Assert.Empty(db.AdminIssues);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_WhenMangaDexHasNoNextChapter_UsesTheIndexedDataSaverArchive()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Archived", MangaDexId = "archived-id" };
        var cachedSeries = new MangaSeries { Title = entry.Title, Source = "mangadex-cache", ExternalId = entry.MangaDexId };
        var cachedChapter = new MangaChapter
        {
            Series = cachedSeries,
            SourceId = "archived-chapter-2",
            ChapterNumber = "2",
            Language = "en",
            ImageQuality = "data-saver",
            PageCount = 18
        };
        db.MangaEntries.Add(entry);
        db.Series.Add(cachedSeries);
        db.Chapters.Add(cachedChapter);
        db.UserMangaEntries.Add(new UserMangaEntry
        {
            UserId = userId,
            MangaEntry = entry,
            CurrentChapter = "1",
            IsRead = true,
            ReadingStatus = "reading"
        });
        await db.SaveChangesAsync();

        var service = CreateReaderService(db, new FakeArchiveReader(), "library", new FakeMangaDexSource());

        var launch = await service.PrepareMangaDexChapterAsync(
            userId,
            entry.Id,
            null,
            null,
            "en",
            allowLanguageFallback: false,
            allowChapterJump: false,
            CancellationToken.None,
            imageQuality: "data-saver");

        Assert.NotNull(launch);
        Assert.Equal("2", launch.CurrentChapter);
        Assert.Contains(cachedChapter.Id.ToString(), launch.ReaderUrl);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_NextChapterDoesNotUseCachedLanguageOutsidePreferences()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Preferred languages", MangaDexId = "preferred-language-id" };
        var cachedSeries = new MangaSeries { Title = entry.Title, Source = "mangadex-cache", ExternalId = entry.MangaDexId };
        var currentChapter = new MangaChapter
        {
            Series = cachedSeries, SourceId = "chapter-1-en", ChapterNumber = "1", Language = "en", PageCount = 20
        };
        var cachedFrenchChapter = new MangaChapter
        {
            Series = cachedSeries, SourceId = "chapter-2-fr", ChapterNumber = "2", Language = "fr", PageCount = 20
        };
        db.MangaEntries.Add(entry);
        db.Series.Add(cachedSeries);
        db.Chapters.AddRange(currentChapter, cachedFrenchChapter);
        db.UserMangaEntries.Add(new UserMangaEntry
        {
            UserId = userId, MangaEntry = entry, CurrentChapter = "1", ReadingStatus = "reading"
        });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.Add(new MangaHub.Core.Sources.MangaSourceChapter("chapter-2-pt", "2", "Capitulo 2", 20, "pt-br"));
        mangaDex.Pages["chapter-2-pt"] = [new MangaHub.Core.Sources.MangaPage(0, "https://uploads.mangadex.org/data/hash/002.jpg")];
        var cache = new FakeMangaDexChapterCache();
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, cache);

        var launch = await service.PrepareMangaDexChapterAsync(
            userId,
            entry.Id,
            currentChapter.Id,
            null,
            "en,pt-br",
            allowLanguageFallback: false,
            allowChapterJump: false,
            CancellationToken.None);

        Assert.NotNull(launch);
        Assert.Equal("2", launch.CurrentChapter);
        Assert.Contains("language=pt-br", launch.ReaderUrl);
        Assert.Equal(["chapter-2-pt"], cache.CachedChapterIds);
        Assert.DoesNotContain(cachedFrenchChapter.Id.ToString(), launch.ReaderUrl);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_UsesChapterZeroAsAValidPlannedSeriesStart()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Zero Start", MangaDexId = "zero-start-id" };
        db.MangaEntries.Add(entry);
        db.UserMangaEntries.Add(new UserMangaEntry { UserId = userId, MangaEntry = entry, ReadingStatus = "planned" });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.AddRange([
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-1", "1", "First numbered chapter", 20),
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-0", "0", "Prologue", 20)
        ]);
        mangaDex.Pages["chapter-0"] = [new MangaHub.Core.Sources.MangaPage(0, "https://uploads.mangadex.org/data/hash/000.jpg")];
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, new FakeMangaDexChapterCache());

        var launch = await service.PrepareMangaDexChapterAsync(userId, entry.Id, null, null, CancellationToken.None);

        Assert.NotNull(launch);
        Assert.Equal("0", launch.CurrentChapter);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_SkipsZeroPageOfficialChapterAndUsesTheNextPreferredLanguage()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Publisher edition", MangaDexId = "publisher-edition-id" };
        db.MangaEntries.Add(entry);
        db.UserMangaEntries.Add(new UserMangaEntry { UserId = userId, MangaEntry = entry, ReadingStatus = "planned" });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.AddRange([
            new MangaHub.Core.Sources.MangaSourceChapter("official-en", "1", "Official publisher entry", 0, "en"),
            new MangaHub.Core.Sources.MangaSourceChapter("scan-pt", "1", "Capitulo 1", 20, "pt-br")
        ]);
        mangaDex.Pages["scan-pt"] = [new MangaHub.Core.Sources.MangaPage(0, "https://uploads.mangadex.org/data/hash/001.jpg")];
        var cache = new FakeMangaDexChapterCache();
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, cache);

        var launch = await service.PrepareMangaDexChapterAsync(
            userId,
            entry.Id,
            null,
            null,
            "en,pt-br",
            allowLanguageFallback: false,
            allowChapterJump: false,
            CancellationToken.None);

        Assert.NotNull(launch);
        Assert.Equal("1", launch.CurrentChapter);
        Assert.Equal(["scan-pt"], cache.CachedChapterIds);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_UsesVerticalReaderForManhwa()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Tower of God", MangaDexId = "tower-of-god-id", MediaType = "manhwa" };
        db.MangaEntries.Add(entry);
        db.UserMangaEntries.Add(new UserMangaEntry { UserId = userId, MangaEntry = entry, ReadingStatus = "planned" });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.Add(new MangaHub.Core.Sources.MangaSourceChapter("chapter-1", "1", "Beginning", 20));
        mangaDex.Pages["chapter-1"] = [new MangaHub.Core.Sources.MangaPage(0, "https://uploads.mangadex.org/data/hash/001.jpg")];
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, new FakeMangaDexChapterCache());

        var launch = await service.PrepareMangaDexChapterAsync(userId, entry.Id, null, null, CancellationToken.None);

        Assert.NotNull(launch);
        Assert.Contains("vertical=true", launch.ReaderUrl);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PreviousRanksTranslatedChaptersBeforeDistantNativeChapters(bool cachedSpanish, bool nativeTie)
    {
        await using var db = TestDb.Create();
        var user = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Series", MangaDexId = "series" };
        var series = new MangaSeries { Title = "Series", Source = "mangadex-cache", ExternalId = "series" };
        MangaChapter Add(string number,string language)
        {
            var chapter = new MangaChapter { Series = series, SourceId = number+language,
                Language = language, ChapterNumber = number, PageCount = 10, ImageQuality = "original" };
            db.Chapters.Add(chapter);
            return chapter;
        }
        var current = Add("58","es");
        Add("40","en");
        if (cachedSpanish) Add("57","es");
        db.UserMangaEntries.Add(new UserMangaEntry { UserId = user, MangaEntry = entry,
            ReadingStatus = "reading", CurrentChapter = "58", CurrentChapterLanguage = "es", IsRead = true });
        await db.SaveChangesAsync();
        var source = new FakeMangaDexSource();
        if (!cachedSpanish) source.Chapters.Add(new("57es","57","",10,"es"));
        if (nativeTie) source.Chapters.Add(new("57en","57","",10,"en"));
        source.Chapters.Add(new("40en","40","",10,"en"));
        source.Chapters.Add(new("publisher","57.5","",0,"en"));
        source.Pages["57en"] = source.Pages["57es"] = [new(0,"https://uploads.mangadex.org/data/hash/page.jpg")];
        var service = CreateReaderService(db,new FakeArchiveReader(),"library",source,new FakeMangaDexChapterCache());
        var preview = false;
        var launch = await service.PrepareMangaDexChapterAsync(user,entry.Id,null,current.Id,"en",false,false,
            CancellationToken.None, nativeOnly:true, translatePrevious:true, onPlayable:_ => preview=true);
        Assert.Equal("57",launch!.CurrentChapter);
        Assert.Equal(!nativeTie,launch.RequiresTranslation);
        Assert.Equal(nativeTie,preview);
        Assert.Contains(nativeTie ? "language=en" : "language=es",launch.ReaderUrl);
        await Assert.ThrowsAsync<ReaderService.MangaDexChapterJumpConfirmationRequiredException>(() =>
            service.PrepareMangaDexChapterAsync(user,entry.Id,null,launch.CachedChapterId,"en",false,false,
                CancellationToken.None,nativeOnly:true,translatePrevious:true));
        var back = await service.PrepareMangaDexChapterAsync(user,entry.Id,launch.CachedChapterId,null,"es",
            true,false,CancellationToken.None);
        Assert.Equal("58",back!.CurrentChapter);
        db.ChangeTracker.Clear();
        var shelf = await new ShelfRepository(db).GetAsync(user,entry.Id,CancellationToken.None);
        Assert.Equal("58",shelf!.CurrentChapter);
        Assert.True(shelf.IsRead);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_NextChapterAdvancesProgress_ButPreviousChapterDoesNotRegressIt()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Berserk", MangaDexId = "berserk-id" };
        db.MangaEntries.Add(entry);
        db.UserMangaEntries.Add(new UserMangaEntry { UserId = userId, MangaEntry = entry, ReadingStatus = "planned" });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.AddRange([
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-1", "1", "Beginning", 20),
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-2", "2", "The next step", 18)
        ]);
        mangaDex.Pages["chapter-1"] = [new MangaHub.Core.Sources.MangaPage(0, "https://uploads.mangadex.org/data/hash/001.jpg")];
        mangaDex.Pages["chapter-2"] = [new MangaHub.Core.Sources.MangaPage(0, "https://uploads.mangadex.org/data/hash/002.jpg")];
        var cache = new FakeMangaDexChapterCache();
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, cache);

        var firstLaunch = await service.PrepareMangaDexChapterAsync(userId, entry.Id, null, null, CancellationToken.None);
        Assert.NotNull(firstLaunch);
        var cachedSeries = await new SeriesRepository(db).GetBySourceAndExternalIdAsync("mangadex-cache", "berserk-id", CancellationToken.None);
        var firstChapter = Assert.Single(cachedSeries!.Chapters);
        var nextLaunch = await service.PrepareMangaDexChapterAsync(userId, entry.Id, firstChapter.Id, null, CancellationToken.None);

        Assert.NotNull(nextLaunch);
        Assert.Equal("2", nextLaunch.CurrentChapter);
        Assert.Equal(["chapter-1", "chapter-2"], cache.CachedChapterIds);
        var shelf = await new ShelfRepository(db).GetAsync(userId, entry.Id, CancellationToken.None);
        Assert.Equal("2", shelf!.CurrentChapter);
        Assert.Equal("reading", shelf.ReadingStatus);

        var secondChapter = cachedSeries.Chapters.Single(chapter => chapter.SourceId == "chapter-2");
        var previousLaunch = await service.PrepareMangaDexChapterAsync(userId, entry.Id, null, secondChapter.Id, CancellationToken.None);

        Assert.NotNull(previousLaunch);
        Assert.Equal("1", previousLaunch.CurrentChapter);
        Assert.Equal(["chapter-1", "chapter-2"], cache.CachedChapterIds);
        shelf = await new ShelfRepository(db).GetAsync(userId, entry.Id, CancellationToken.None);
        Assert.Equal("2", shelf!.CurrentChapter);
    }

    [Fact]
    public async Task PrefetchNextMangaDexChapterAsync_CachesRequestedQualityWithoutChangingReadingProgress()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Berserk", MangaDexId = "berserk-id" };
        db.MangaEntries.Add(entry);
        db.UserMangaEntries.Add(new UserMangaEntry { UserId = userId, MangaEntry = entry, CurrentChapter = "1", ReadingStatus = "reading" });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.AddRange([
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-1", "1", "Beginning", 20),
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-2", "2", "The next step", 18)
        ]);
        mangaDex.Pages["chapter-1"] = [new MangaHub.Core.Sources.MangaPage(0, "https://uploads.mangadex.org/data/hash/001.jpg")];
        mangaDex.Pages["chapter-2"] = [new MangaHub.Core.Sources.MangaPage(0, "https://uploads.mangadex.org/data/hash/002.jpg")];
        var cache = new FakeMangaDexChapterCache();
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, cache);

        var launch = await service.PrepareMangaDexChapterAsync(userId, entry.Id, null, null, CancellationToken.None);
        Assert.NotNull(launch);
        var cachedSeries = await new SeriesRepository(db).GetBySourceAndExternalIdAsync("mangadex-cache", "berserk-id", CancellationToken.None);
        var currentChapter = Assert.Single(cachedSeries!.Chapters);
        Assert.NotNull(currentChapter.LastReaderOpenedAt);
        var progress = new RecordingProgress();

        await service.PrefetchNextMangaDexChapterAsync(
            userId,
            entry.Id,
            currentChapter.Id,
            "en",
            "data-saver",
            CancellationToken.None,
            progress);

        Assert.Equal(["chapter-1", "chapter-2"], cache.CachedChapterIds);
        Assert.Contains(progress.Values, value => value.Stage == "Local chapter is ready");
        var shelf = await new ShelfRepository(db).GetAsync(userId, entry.Id, CancellationToken.None);
        Assert.Equal("1", shelf!.CurrentChapter);
        Assert.Equal("reading", shelf.ReadingStatus);
        cachedSeries = await new SeriesRepository(db).GetBySourceAndExternalIdAsync("mangadex-cache", "berserk-id", CancellationToken.None);
        Assert.Equal(2, cachedSeries!.Chapters.Count);
        var prefetchedChapter = cachedSeries.Chapters.Single(chapter => chapter.SourceId == "chapter-2");
        Assert.Equal("data-saver", prefetchedChapter.ImageQuality);
        Assert.Null(prefetchedChapter.LastReaderOpenedAt);
    }

    [Theory]
    [InlineData("58", "58", true, true)]
    [InlineData("58", "57", true, true)]
    [InlineData("58", "58.1", true, false)]
    [InlineData("58", "", true, false)]
    [InlineData("57", "58", false, false)]
    public async Task MarkCurrentChapterReadAsync_ResetsReminderOnlyWhenCaughtUp(
        string finished, string latest, bool markedExpected, bool reset)
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Berserk", MangaDexId = "berserk-id", FallbackReaderUrl = "https://example.org/read" };
        var series = new MangaSeries { Title = "Berserk", Source = "mangadex-cache", ExternalId = "berserk-id" };
        var chapter = new MangaChapter { Series = series, SourceId = "chapter-1", ChapterNumber = finished, PageCount = 20 };
        db.MangaEntries.Add(entry);
        db.Series.Add(series);
        db.Chapters.Add(chapter);
        var previous = DateTimeOffset.UtcNow.AddDays(-8);
        db.UserMangaEntries.Add(new UserMangaEntry { UserId = userId, MangaEntry = entry, CurrentChapter = "58",
            ReadingStatus = "reading", ExternalReaderLatestChapter = latest, LastExternalReaderVerifiedAt = previous });
        await db.SaveChangesAsync();
        var service = CreateReaderService(db, new FakeArchiveReader(), "library");

        var marked = await service.MarkCurrentChapterReadAsync(userId, entry.Id, chapter.Id, CancellationToken.None);

        Assert.Equal(markedExpected, marked);
        db.ChangeTracker.Clear();
        var shelf = await new ShelfRepository(db).GetAsync(userId, entry.Id, CancellationToken.None);
        Assert.Equal(markedExpected, shelf!.IsRead);
        Assert.Equal(reset ? shelf.UpdatedAt : previous, shelf.LastExternalReaderVerifiedAt);
        Assert.Equal(latest, shelf.ExternalReaderLatestChapter);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_WhenCurrentChapterIsRead_OpensTheNextChapterAndClearsReadFlag()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Berserk", MangaDexId = "berserk-id" };
        db.MangaEntries.Add(entry);
        db.UserMangaEntries.Add(new UserMangaEntry
        {
            UserId = userId,
            MangaEntry = entry,
            CurrentChapter = "1",
            IsRead = true,
            ReadingStatus = "reading"
        });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.AddRange([
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-1", "1", "Beginning", 20),
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-2", "2", "The next step", 18)
        ]);
        mangaDex.Pages["chapter-2"] = [new MangaHub.Core.Sources.MangaPage(0, "https://uploads.mangadex.org/data/hash/002.jpg")];
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, new FakeMangaDexChapterCache());

        var launch = await service.PrepareMangaDexChapterAsync(userId, entry.Id, null, null, CancellationToken.None);

        Assert.NotNull(launch);
        Assert.Equal("2", launch.CurrentChapter);
        var shelf = await new ShelfRepository(db).GetAsync(userId, entry.Id, CancellationToken.None);
        Assert.Equal("2", shelf!.CurrentChapter);
        Assert.False(shelf.IsRead);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_WhenCompletedCurrentChapterHasNoNextChapter_ReportsNoNextChapter()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Berserk", MangaDexId = "berserk-id" };
        db.MangaEntries.Add(entry);
        db.UserMangaEntries.Add(new UserMangaEntry
        {
            UserId = userId,
            MangaEntry = entry,
            CurrentChapter = "2",
            IsRead = true,
            ReadingStatus = "reading"
        });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.AddRange([
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-1", "1", "Beginning", 20),
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-2", "2", "The end", 18)
        ]);
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, new FakeMangaDexChapterCache());

        await Assert.ThrowsAsync<ReaderService.NoNextMangaDexChapterException>(
            () => service.PrepareMangaDexChapterAsync(userId, entry.Id, null, null, CancellationToken.None));
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_WhenNoNextReadableChapter_RepairsStalePreferredLanguageReleaseState()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Stale release", MangaDexId = "stale-release-id" };
        db.MangaEntries.Add(entry);
        db.UserMangaEntries.Add(new UserMangaEntry
        {
            UserId = userId,
            MangaEntry = entry,
            CurrentChapter = "2",
            IsRead = true,
            ReadingStatus = "reading"
        });
        db.MangaDexLanguageLatestChapters.Add(new MangaDexLanguageLatestChapter
        {
            MangaEntryId = entry.Id,
            Language = "en",
            LatestChapter = 3,
            SyncedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.Add(new MangaHub.Core.Sources.MangaSourceChapter("chapter-2", "2", "Last readable", 20, "en"));
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, new FakeMangaDexChapterCache());

        await Assert.ThrowsAsync<ReaderService.NoNextMangaDexChapterException>(
            () => service.PrepareMangaDexChapterAsync(userId, entry.Id, null, null, "en", false, false, CancellationToken.None));

        var latest = db.MangaDexLanguageLatestChapters.Single();
        Assert.Equal(2, latest.LatestChapter);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_WhenOnlyFallbackLanguagesHaveANextChapter_RepairsStalePreferredLanguageReleaseState()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Fallback-only release", MangaDexId = "fallback-only-id" };
        db.MangaEntries.Add(entry);
        db.UserMangaEntries.Add(new UserMangaEntry
        {
            UserId = userId,
            MangaEntry = entry,
            CurrentChapter = "2",
            IsRead = true,
            ReadingStatus = "reading"
        });
        db.MangaDexLanguageLatestChapters.Add(new MangaDexLanguageLatestChapter
        {
            MangaEntryId = entry.Id,
            Language = "en",
            LatestChapter = 3,
            SyncedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.AddRange([
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-2", "2", "Last English chapter", 20, "en"),
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-3-es", "3", "Siguiente", 20, "es")
        ]);
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, new FakeMangaDexChapterCache());

        var fallback = await Assert.ThrowsAsync<ReaderService.MangaDexLanguageFallbackRequiredException>(
            () => service.PrepareMangaDexChapterAsync(userId, entry.Id, null, null, "en", false, false, CancellationToken.None));

        Assert.Equal(["es"], fallback.Languages);
        var latest = db.MangaDexLanguageLatestChapters.Single();
        Assert.Equal(2, latest.LatestChapter);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_WhenUnreadCurrentChapterHasNoRemainingPreferredRelease_RepairsStalePreferredLanguageReleaseState()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Stale unread release", MangaDexId = "stale-unread-release-id" };
        db.MangaEntries.Add(entry);
        db.UserMangaEntries.Add(new UserMangaEntry
        {
            UserId = userId,
            MangaEntry = entry,
            CurrentChapter = "35.1",
            IsRead = false,
            ReadingStatus = "reading"
        });
        db.MangaDexLanguageLatestChapters.Add(new MangaDexLanguageLatestChapter
        {
            MangaEntryId = entry.Id,
            Language = "en",
            LatestChapter = 36,
            SyncedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.Add(new MangaHub.Core.Sources.MangaSourceChapter("chapter-35-en", "35", "Last readable", 20, "en"));
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, new FakeMangaDexChapterCache());

        await Assert.ThrowsAsync<ReaderService.MangaDexClosestChapterConfirmationRequiredException>(
            () => service.PrepareMangaDexChapterAsync(userId, entry.Id, null, null, "en", false, false, CancellationToken.None));

        var latest = db.MangaDexLanguageLatestChapters.Single();
        Assert.Equal(35.1m, latest.LatestChapter);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_WhenFinishedMangaHasNoNextChapter_MarksShelfEntryDone()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry
        {
            Title = "Finished Berserk",
            MangaDexId = "berserk-id",
            PublishingStatus = "finished"
        };
        db.MangaEntries.Add(entry);
        db.UserMangaEntries.Add(new UserMangaEntry
        {
            UserId = userId,
            MangaEntry = entry,
            CurrentChapter = "2",
            IsRead = true,
            ReadingStatus = "reading"
        });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource
        {
            Series = new MangaHub.Core.Sources.MangaSourceSeries("berserk-id", "Finished Berserk", "", "", "completed", "mangadex")
        };
        mangaDex.Chapters.AddRange([
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-1", "1", "Beginning", 20),
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-2", "2", "The end", 18)
        ]);
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, new FakeMangaDexChapterCache());

        await Assert.ThrowsAsync<ReaderService.MangaCompletedException>(
            () => service.PrepareMangaDexChapterAsync(userId, entry.Id, null, null, CancellationToken.None));

        var shelf = await new ShelfRepository(db).GetAsync(userId, entry.Id, CancellationToken.None);
        Assert.NotNull(shelf);
        Assert.Equal("done", shelf!.ReadingStatus);
        Assert.True(shelf.IsRead);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_WhenMangaDexIsOngoing_DoesNotCompleteFromStaleCatalogStatus()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Ongoing Berserk", MangaDexId = "berserk-id", PublishingStatus = "finished" };
        db.MangaEntries.Add(entry);
        db.UserMangaEntries.Add(new UserMangaEntry { UserId = userId, MangaEntry = entry, CurrentChapter = "2", IsRead = true, ReadingStatus = "reading" });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource
        {
            Series = new MangaHub.Core.Sources.MangaSourceSeries("berserk-id", "Ongoing Berserk", "", "", "ongoing", "mangadex")
        };
        mangaDex.Chapters.AddRange([
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-1", "1", "Beginning", 20),
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-2", "2", "Latest", 18)
        ]);
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, new FakeMangaDexChapterCache());

        await Assert.ThrowsAsync<ReaderService.NoNextMangaDexChapterException>(() => service.PrepareMangaDexChapterAsync(userId, entry.Id, null, null, CancellationToken.None));

        var shelf = await new ShelfRepository(db).GetAsync(userId, entry.Id, CancellationToken.None);
        Assert.Equal("reading", shelf!.ReadingStatus);
        Assert.True(shelf.IsRead);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_WhenAdjacentChapterIsUnread_DoesNotMarkSeriesDone()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Finished Berserk", MangaDexId = "berserk-id" };
        var cachedSeries = new MangaSeries { Title = "Finished Berserk", Source = "mangadex-cache", ExternalId = "berserk-id" };
        var cachedChapter = new MangaChapter { Series = cachedSeries, SourceId = "chapter-2", ChapterNumber = "2", PageCount = 18 };
        db.MangaEntries.Add(entry);
        db.Series.Add(cachedSeries);
        db.Chapters.Add(cachedChapter);
        db.UserMangaEntries.Add(new UserMangaEntry { UserId = userId, MangaEntry = entry, CurrentChapter = "2", IsRead = false, ReadingStatus = "reading" });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource
        {
            Series = new MangaHub.Core.Sources.MangaSourceSeries("berserk-id", "Finished Berserk", "", "", "completed", "mangadex")
        };
        mangaDex.Chapters.Add(new MangaHub.Core.Sources.MangaSourceChapter("chapter-2", "2", "The end", 18));
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, new FakeMangaDexChapterCache());

        var launch = await service.PrepareMangaDexChapterAsync(userId, entry.Id, cachedChapter.Id, null, CancellationToken.None);

        Assert.Null(launch);
        var shelf = await new ShelfRepository(db).GetAsync(userId, entry.Id, CancellationToken.None);
        Assert.Equal("reading", shelf!.ReadingStatus);
        Assert.False(shelf.IsRead);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_WhenCurrentChapterCannotBeMatched_DoesNotResetProgress()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Berserk", MangaDexId = "berserk-id" };
        db.MangaEntries.Add(entry);
        db.UserMangaEntries.Add(new UserMangaEntry
        {
            UserId = userId,
            MangaEntry = entry,
            CurrentChapter = "special chapter",
            ReadingStatus = "reading"
        });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.Add(new MangaHub.Core.Sources.MangaSourceChapter("chapter-1", "1", "Beginning", 20));
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, new FakeMangaDexChapterCache());

        var launch = await service.PrepareMangaDexChapterAsync(userId, entry.Id, null, null, CancellationToken.None);

        Assert.Null(launch);
        var shelf = await new ShelfRepository(db).GetAsync(userId, entry.Id, CancellationToken.None);
        Assert.Equal("special chapter", shelf!.CurrentChapter);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_WhenExactChapterOnlyExistsInAnotherLanguage_RequiresChoice()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Berserk", MangaDexId = "berserk-id" };
        db.MangaEntries.Add(entry);
        db.UserMangaEntries.Add(new UserMangaEntry
        {
            UserId = userId,
            MangaEntry = entry,
            CurrentChapter = "32",
            ReadingStatus = "reading"
        });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.AddRange([
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-31-en", "31", "", 20, "en"),
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-33-en", "33", "", 20, "en"),
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-32-pt", "32", "", 20, "pt-br")
        ]);
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, new FakeMangaDexChapterCache());

        var exception = await Assert.ThrowsAsync<ReaderService.MangaDexLanguageFallbackRequiredException>(
            () => service.PrepareMangaDexChapterAsync(userId, entry.Id, null, null, CancellationToken.None));

        Assert.Equal(["pt-br"], exception.Languages);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_WhenOnlyClosestChapterExists_UsesExternalReaderWhenAvailable()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Berserk", MangaDexId = "berserk-id", FallbackReaderUrl = "https://reader.example/berserk" };
        db.MangaEntries.Add(entry);
        db.UserMangaEntries.Add(new UserMangaEntry
        {
            UserId = userId,
            MangaEntry = entry,
            CurrentChapter = "32",
            ReadingStatus = "reading"
        });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.Add(new MangaHub.Core.Sources.MangaSourceChapter("chapter-33-en", "33", "", 20, "en"));
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, new FakeMangaDexChapterCache());

        var exception = await Assert.ThrowsAsync<ReaderService.ExternalReaderRecommendedException>(
            () => service.PrepareMangaDexChapterAsync(userId, entry.Id, null, null, CancellationToken.None));

        Assert.Equal("https://reader.example/berserk", exception.FallbackReaderUrl);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_WhenOnlyClosestChapterExistsWithoutExternalReader_RequiresConfirmation()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Berserk", MangaDexId = "berserk-id" };
        db.MangaEntries.Add(entry);
        db.UserMangaEntries.Add(new UserMangaEntry
        {
            UserId = userId,
            MangaEntry = entry,
            CurrentChapter = "32",
            ReadingStatus = "reading"
        });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.Add(new MangaHub.Core.Sources.MangaSourceChapter("chapter-33-en", "33", "", 20, "en"));
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, new FakeMangaDexChapterCache());

        var exception = await Assert.ThrowsAsync<ReaderService.MangaDexClosestChapterConfirmationRequiredException>(
            () => service.PrepareMangaDexChapterAsync(userId, entry.Id, null, null, CancellationToken.None));

        Assert.Equal("32", exception.ChapterMatch.RequestedChapter);
        Assert.Equal("33", exception.ChapterMatch.MatchedChapter);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_WhenNextChapterHasDecimalSuffix_DoesNotRequireJumpConfirmation()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Decimal Test", MangaDexId = "decimal-test-id" };
        var series = new MangaSeries { Title = "Decimal Test", Source = "mangadex-cache", ExternalId = "decimal-test-id" };
        var cachedChapter = new MangaChapter { Series = series, SourceId = "chapter-1-en", ChapterNumber = "1", Language = "en", PageCount = 20 };
        db.MangaEntries.Add(entry);
        db.Series.Add(series);
        db.Chapters.Add(cachedChapter);
        db.UserMangaEntries.Add(new UserMangaEntry { UserId = userId, MangaEntry = entry, CurrentChapter = "1", ReadingStatus = "reading" });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.Add(new MangaHub.Core.Sources.MangaSourceChapter("chapter-2-1-en", "2.1", "Bonus", 20, "en"));
        mangaDex.Pages["chapter-2-1-en"] = [new MangaHub.Core.Sources.MangaPage(0, "https://uploads.mangadex.org/data/hash/021.jpg")];
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, new FakeMangaDexChapterCache());

        var launch = await service.PrepareMangaDexChapterAsync(userId, entry.Id, cachedChapter.Id, null, CancellationToken.None);

        Assert.NotNull(launch);
        Assert.Equal("2.1", launch.CurrentChapter);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_WhenSubchapterHasTwoDigits_AdvancesToTheNextSubchapter()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Subdivision Test", MangaDexId = "subdivision-test-id" };
        var series = new MangaSeries { Title = entry.Title, Source = "mangadex-cache", ExternalId = entry.MangaDexId };
        var current = new MangaChapter { Series = series, SourceId = "chapter-17-10-en", ChapterNumber = "17.10", Language = "en", ImageQuality = "original", PageCount = 20 };
        var earlier = new MangaChapter { Series = series, SourceId = "chapter-17-2-en", ChapterNumber = "17.2", Language = "en", ImageQuality = "original", PageCount = 20 };
        var next = new MangaChapter { Series = series, SourceId = "chapter-17-11-en", ChapterNumber = "17.11", Language = "en", ImageQuality = "original", PageCount = 20 };
        db.MangaEntries.Add(entry);
        db.Series.Add(series);
        db.Chapters.AddRange(current, earlier, next);
        db.UserMangaEntries.Add(new UserMangaEntry { UserId = userId, MangaEntry = entry, CurrentChapter = "17.10", ReadingStatus = "reading" });
        await db.SaveChangesAsync();

        var service = CreateReaderService(db, new FakeArchiveReader(), "library", new FakeMangaDexSource(), new FakeMangaDexChapterCache());

        var launch = await service.PrepareMangaDexChapterAsync(userId, entry.Id, current.Id, null, CancellationToken.None);

        Assert.NotNull(launch);
        Assert.Equal("17.11", launch.CurrentChapter);
        Assert.Contains(next.Id.ToString(), launch.ReaderUrl);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_WhenReadingFallbackLanguage_PrefersItsContinuousNextSubchapter()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Cross-language subdivisions", MangaDexId = "cross-language-subdivisions-id" };
        var series = new MangaSeries { Title = entry.Title, Source = "mangadex-cache", ExternalId = entry.MangaDexId };
        var current = new MangaChapter { Series = series, SourceId = "chapter-35-1-es", ChapterNumber = "35.1", Language = "es", ImageQuality = "original", PageCount = 20 };
        db.MangaEntries.Add(entry);
        db.Series.Add(series);
        db.Chapters.Add(current);
        db.UserMangaEntries.Add(new UserMangaEntry { UserId = userId, MangaEntry = entry, CurrentChapter = "35.1", ReadingStatus = "reading" });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.AddRange([
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-36-en", "36", "", 20, "en"),
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-36-1-es", "36.1", "", 20, "es")
        ]);
        mangaDex.Pages["chapter-36-1-es"] = [new MangaHub.Core.Sources.MangaPage(0, "https://uploads.mangadex.org/data/hash/361.jpg")];
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, new FakeMangaDexChapterCache());

        var launch = await service.PrepareMangaDexChapterAsync(
            userId,
            entry.Id,
            current.Id,
            null,
            "en,pt-br",
            allowLanguageFallback: false,
            allowChapterJump: false,
            CancellationToken.None);

        Assert.NotNull(launch);
        Assert.Equal("36.1", launch.CurrentChapter);
        Assert.Contains("language=es", launch.ReaderUrl);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_CanSwitchFromFallbackSubchapterToTheNextPreferredChapter()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Cross-language chapter boundary", MangaDexId = "cross-language-boundary-id" };
        var series = new MangaSeries { Title = entry.Title, Source = "mangadex-cache", ExternalId = entry.MangaDexId };
        var current = new MangaChapter { Series = series, SourceId = "chapter-35-1-es", ChapterNumber = "35.1", Language = "es", ImageQuality = "original", PageCount = 20 };
        db.MangaEntries.Add(entry);
        db.Series.Add(series);
        db.Chapters.Add(current);
        db.UserMangaEntries.Add(new UserMangaEntry { UserId = userId, MangaEntry = entry, CurrentChapter = "35.1", ReadingStatus = "reading" });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.Add(new MangaHub.Core.Sources.MangaSourceChapter("chapter-36-en", "36", "", 20, "en"));
        mangaDex.Pages["chapter-36-en"] = [new MangaHub.Core.Sources.MangaPage(0, "https://uploads.mangadex.org/data/hash/360.jpg")];
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, new FakeMangaDexChapterCache());

        var launch = await service.PrepareMangaDexChapterAsync(
            userId,
            entry.Id,
            current.Id,
            null,
            "en,pt-br",
            allowLanguageFallback: false,
            allowChapterJump: false,
            CancellationToken.None);

        Assert.NotNull(launch);
        Assert.Equal("36", launch.CurrentChapter);
        Assert.Contains("language=en", launch.ReaderUrl);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_WhenNextChapterSkipsDecimalSuffix_RequiresJumpConfirmation()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Decimal Gap Test", MangaDexId = "decimal-gap-test-id" };
        var series = new MangaSeries { Title = "Decimal Gap Test", Source = "mangadex-cache", ExternalId = "decimal-gap-test-id" };
        var cachedChapter = new MangaChapter { Series = series, SourceId = "chapter-1-en", ChapterNumber = "1", Language = "en", PageCount = 20 };
        db.MangaEntries.Add(entry);
        db.Series.Add(series);
        db.Chapters.Add(cachedChapter);
        db.UserMangaEntries.Add(new UserMangaEntry { UserId = userId, MangaEntry = entry, CurrentChapter = "1", ReadingStatus = "reading" });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.Add(new MangaHub.Core.Sources.MangaSourceChapter("chapter-2-2-en", "2.2", "Second bonus", 20, "en"));
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, new FakeMangaDexChapterCache());

        var exception = await Assert.ThrowsAsync<ReaderService.MangaDexChapterJumpConfirmationRequiredException>(
            () => service.PrepareMangaDexChapterAsync(userId, entry.Id, cachedChapter.Id, null, CancellationToken.None));

        Assert.Equal("1", exception.ChapterJump.CurrentChapter);
        Assert.Equal("2.2", exception.ChapterJump.NextChapter);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_WhenNextChapterJumps_RequiresConfirmationAndOffersCloserLanguage()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Berserk", MangaDexId = "berserk-id" };
        var series = new MangaSeries { Title = "Berserk", Source = "mangadex-cache", ExternalId = "berserk-id" };
        var cachedChapter = new MangaChapter { Series = series, SourceId = "chapter-1-en", ChapterNumber = "1", Language = "en", PageCount = 20 };
        db.MangaEntries.Add(entry);
        db.Series.Add(series);
        db.Chapters.Add(cachedChapter);
        db.UserMangaEntries.Add(new UserMangaEntry { UserId = userId, MangaEntry = entry, CurrentChapter = "1", ReadingStatus = "reading" });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.AddRange([
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-3-en", "3", "", 20, "en"),
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-2-pt", "2", "", 20, "pt-br")
        ]);
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, new FakeMangaDexChapterCache());

        var exception = await Assert.ThrowsAsync<ReaderService.MangaDexChapterJumpConfirmationRequiredException>(
            () => service.PrepareMangaDexChapterAsync(userId, entry.Id, cachedChapter.Id, null, CancellationToken.None));

        Assert.Equal("1", exception.ChapterJump.CurrentChapter);
        Assert.Equal("3", exception.ChapterJump.NextChapter);
        Assert.Equal(["pt-br"], exception.ChapterJump.AlternativeLanguages);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_WhenPreferredLanguageHasCloserChapter_UsesItBeforeAFurtherPreferredLanguage()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Preferred Language Gap", MangaDexId = "preferred-language-gap-id" };
        var series = new MangaSeries { Title = "Preferred Language Gap", Source = "mangadex-cache", ExternalId = "preferred-language-gap-id" };
        var cachedChapter = new MangaChapter { Series = series, SourceId = "chapter-1-en", ChapterNumber = "1", Language = "en", PageCount = 20 };
        var cachedEnglishJump = new MangaChapter { Series = series, SourceId = "chapter-16-en", ChapterNumber = "16", Language = "en", PageCount = 20 };
        db.MangaEntries.Add(entry);
        db.Series.Add(series);
        db.Chapters.AddRange(cachedChapter, cachedEnglishJump);
        db.UserMangaEntries.Add(new UserMangaEntry { UserId = userId, MangaEntry = entry, CurrentChapter = "1", ReadingStatus = "reading" });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.AddRange([
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-16-en", "16", "", 20, "en"),
            new MangaHub.Core.Sources.MangaSourceChapter("chapter-2-pt", "2", "", 20, "pt-br")
        ]);
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, new FakeMangaDexChapterCache());

        var launch = await service.PrepareMangaDexChapterAsync(
            userId,
            entry.Id,
            cachedChapter.Id,
            null,
            "en,pt-br",
            allowLanguageFallback: false,
            allowChapterJump: false,
            cancellationToken: CancellationToken.None);

        Assert.NotNull(launch);
        Assert.Equal("2", launch.CurrentChapter);
        Assert.Contains("language=pt-br", launch.ReaderUrl);
    }

    [Fact]
    public async Task PrepareMangaDexChapterAsync_AcceptingLanguageFallbackStillRequiresChapterJumpConfirmation()
    {
        await using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var entry = new MangaEntry { Title = "Gap Test", MangaDexId = "gap-test-id" };
        var series = new MangaSeries { Title = "Gap Test", Source = "mangadex-cache", ExternalId = "gap-test-id" };
        var currentChapter = new MangaChapter { Series = series, SourceId = "chapter-63-en", ChapterNumber = "63", Language = "en", PageCount = 20 };
        db.MangaEntries.Add(entry);
        db.Series.Add(series);
        db.Chapters.Add(currentChapter);
        db.UserMangaEntries.Add(new UserMangaEntry { UserId = userId, MangaEntry = entry, CurrentChapter = "63", ReadingStatus = "reading" });
        await db.SaveChangesAsync();

        var mangaDex = new FakeMangaDexSource();
        mangaDex.Chapters.Add(new MangaHub.Core.Sources.MangaSourceChapter("chapter-91-pt", "91", "", 20, "pt-br"));
        mangaDex.Pages["chapter-91-pt"] = [new MangaHub.Core.Sources.MangaPage(0, "https://uploads.mangadex.org/data/hash/091.jpg")];
        var service = CreateReaderService(db, new FakeArchiveReader(), "library", mangaDex, new FakeMangaDexChapterCache());

        var exception = await Assert.ThrowsAsync<ReaderService.MangaDexChapterJumpConfirmationRequiredException>(
            () => service.PrepareMangaDexChapterAsync(
                userId,
                entry.Id,
                currentChapter.Id,
                null,
                "pt-br",
                allowLanguageFallback: true,
                allowChapterJump: false,
                CancellationToken.None));

        Assert.Equal("63", exception.ChapterJump.CurrentChapter);
        Assert.Equal("91", exception.ChapterJump.NextChapter);

        var launch = await service.PrepareMangaDexChapterAsync(
            userId,
            entry.Id,
            currentChapter.Id,
            null,
            "pt-br",
            allowLanguageFallback: true,
            allowChapterJump: true,
            CancellationToken.None);

        Assert.NotNull(launch);
        Assert.Equal("91", launch.CurrentChapter);
    }

    internal static ReaderService CreateReaderService(
        MangaHub.Infrastructure.Data.MangaHubDbContext db,
        FakeArchiveReader archive,
        string libraryPath,
        FakeMangaDexSource? mangaDex = null,
        FakeMangaDexChapterCache? cache = null) =>
        new(
            new ShelfRepository(db),
            new SeriesRepository(db),
            archive,
            null,
            cache ?? new FakeMangaDexChapterCache(),
            Options.Create(new MangaHubOptions { LibraryPath = libraryPath, MangaDexCachePath = libraryPath }),
            new MangaSourceRegistry([mangaDex ?? new FakeMangaDexSource()]));

    private sealed class RecordingProgress : IProgress<MangaHub.Core.Services.ReaderPreparationProgress>
    {
        public List<MangaHub.Core.Services.ReaderPreparationProgress> Values { get; } = [];

        public void Report(MangaHub.Core.Services.ReaderPreparationProgress value) => Values.Add(value);
    }
}
