using MangaHub.Api.Services;
using MangaHub.Api.Repositories;
using MangaHub.Core.Dto;
using MangaHub.Core.Models;
using MangaHub.Infrastructure.Local;
using Microsoft.Extensions.Configuration;
using System.IO.Compression;

namespace MangaHub.Api.Tests;

public sealed class ExtractionTests
{
    static LabRegion Line(int n, double x, string text) => new(n, [x, .2, .2, .2], text, n, "dialogue");
    static LabScore Score(LabRegion[] expected, LabRegion[] actual)
    {
        var page = new LabPage(Guid.NewGuid(), 0, "hash");
        var result = new LabResult(page, "en", "original", "small", "1", new(100, 200, actual, 210, 250, false));
        return ExtractionScoring.Score([(result, new(page, expected))]);
    }

    [Fact]
    public void DuplicateDetectionDoesNotImproveRecall()
    {
        var score = Score([Line(1, .1, "A"), Line(2, .7, "B")], [Line(1, .1, "A"), Line(2, .1, "A")]);
        Assert.Equal(.5, score.Recall);
        Assert.Equal(.5, score.Precision);
        Assert.Null(score.Order);
    }

    [Fact]
    public void PositionOrderAndTextHaveIndependentScores()
    {
        var score = Score([Line(1, .1, "AB"), Line(2, .7, "CD")], [Line(2, .15, "AX"), Line(1, .7, "C D")]);
        Assert.Equal(1d, score.Recall);
        Assert.Equal(.5, score.Placement);
        Assert.Equal(.75, score.Accuracy);
        Assert.Equal(0d, score.Order);
    }

    [Fact]
    public void NoFalsePerfectScoresOnBlankPages()
    {
        var score = Score([], []);
        Assert.Null(score.Precision);
        Assert.Null(score.Accuracy);
        Assert.Empty(ExtractionRepository.Engines("unknown"));
    }

    [Fact]
    public async Task ArchiveIsReadInPlaceAndContentChangesInvalidateResult()
    {
        await using var db = TestDb.Create();
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var chapter = new MangaChapter
            {
                Series = new MangaSeries { Title = "Sample", Source = "mangadex-cache", ExternalId = "foo" },
                SourceId = "bar",
                ImageQuality = "data-saver",
                PageCount = 1
            };
            db.Chapters.Add(chapter);
            await db.SaveChangesAsync();
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["MangaHub:Extraction:CachePath"] = root.FullName }).Build();
            var repo = new ExtractionRepository(db, config);
            Assert.Empty(await repo.Inventory(default));
            await Assert.ThrowsAsync<FileNotFoundException>(() => repo.Read(chapter.Id, 0, default));
            var path = Path.Combine(root.CreateSubdirectory("archive/mangadex/data-saver/foo").FullName, "bar.cbz");
            void Write(byte value)
            {
                using var stream = File.Create(path);
                using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
                using var entry = zip.CreateEntry("01.jpg").Open();
                entry.WriteByte(value);
            }
            Write(1);
            await Assert.ThrowsAsync<InvalidDataException>(() => CbzArchiveReader.ReadPageAsync(path, 0, 0, default));
            Assert.True(Assert.Single(await repo.Inventory(default)).Archived);
            var first = await repo.Read(chapter.Id, 0, default);
            Write(2);
            var second = await repo.Read(chapter.Id, 0, default);
            Assert.NotEqual(ExtractionRepository.ResultKey(first.Page), ExtractionRepository.ResultKey(second.Page));
            Assert.Null(chapter.LastReaderOpenedAt);
            Assert.True(File.Exists(path));
        }
        finally { root.Delete(true); }
    }
}
