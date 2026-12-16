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
    [Fact]
    public void TranslationTargetsKeepSupportedAccountOrder()
    {
        Assert.Equal(["pt-BR","en","es"], ReaderTranslations.Targets("zh, PT-br, en, es, EN"));
        Assert.Empty(ReaderTranslations.Targets("ko,zh"));
    }

    [Fact]
    public void ReviewRequiresFourScoresAndAnExistingPage()
    {
        var review = new TranslationReview(1,2,4,5,"",null);
        Assert.True(ReaderTranslations.Valid(review,10));
        Assert.True(ReaderTranslations.Valid(review with { ProblemPage=10 },10));
        Assert.False(ReaderTranslations.Valid(review with { ProblemPage=11 },10));
        Assert.False(ReaderTranslations.Valid(review with { ProblemPage=0 },10));
        Assert.False(ReaderTranslations.Valid(review with { Naturalness=0 },10));
        Assert.False(ReaderTranslations.Valid(review with { Placement=6 },10));
        Assert.False(ReaderTranslations.Valid(review with { Comment=new string('a',1001) },10));
    }

    [Fact]
    public void MixedResponseRequiresExplicitSkips()
    {
        var lines = LabTranslator.Parse("""[{"page":0,"id":1,"translation":"Oi!"},{"page":0,"id":2,"skip":"unreadable"}]""", [(0,1),(0,2)]);
        Assert.Equal("Oi!", lines[0].Translation);
        Assert.Equal("unreadable", lines[1].SkipReason);
        Assert.Throws<ArgumentException>(() => LabTranslator.Parse("""[{"page":0,"id":2,"skip":"unknown"}]""", [(0,2)]));
        Assert.Throws<ArgumentException>(() => LabTranslator.Parse("""[{"page":0,"id":2,"skip":"credits","translation":"x"}]""", [(0,2)]));
        foreach (var type in new[]{"credits","watermark","page-number","effect"})
            Assert.Empty(LabTranslator.TranslationRegions([Line(1,.1,"text") with { Type=type }]));
    }

    [Fact]
    public async Task MissingIdRetriesOnceWithTextOnly()
    {
        int calls = 0;
        var batch = await LabTranslator.Send([], [(0,1)], "test", ["text"], ["text","image"], 1, true, (parts, _) =>
        {
            Assert.Equal(++calls == 1 ? 2 : 1, parts.Count);
            Assert.Equal("text", parts[0]);
            return Task.FromResult(new ChatGptProposalProvider.Completion(
                calls == 1 ? "[]" : """[{"page":0,"id":1,"translation":"Oi!"}]""", 5, 3));
        }, default);
        Assert.True(batch.TextFallback);
        Assert.Equal(10, batch.InputTokens);
        Assert.Equal(6, batch.OutputTokens);
        Assert.Equal("Oi!", Assert.Single(batch.Lines).Translation);
    }

    [Theory]
    [InlineData(0,true,1)]
    [InlineData(1,false,1)]
    [InlineData(1,true,2)]
    public async Task InvalidResponseHasBoundedAttempts(int images, bool allow, int limit)
    {
        int calls = 0;
        await Assert.ThrowsAsync<ArgumentException>(() => LabTranslator.Send([], [(0,1)], "test", [], [], images, allow, (_, _) =>
        {
            calls++;
            return Task.FromResult(new ChatGptProposalProvider.Completion("[]", 1, 1));
        }, default));
        Assert.Equal(limit, calls);
    }

    [Fact]
    public async Task AuthFailureAndCallerCancellationDoNotRetry()
    {
        int calls = 0;
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAsync<ChatGptRequestException>(() => LabTranslator.Send([], [], "test", [], [], 1, true,
            (_, _) => { calls++; throw new ChatGptRequestException("Auth", null, false); }, default));
        await Assert.ThrowsAsync<OperationCanceledException>(() => LabTranslator.Send([], [], "test", [], [], 1, true,
            (_, _) => { calls++; stop.Cancel(); throw new OperationCanceledException(); }, stop.Token));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void TranslationRequiresExactPageAndRegionPairs()
    {
        const string first = """{"page":0,"id":1,"translation":"Bom dia!"}""";
        const string second = """{"page":1,"id":1,"translation":"Oi!"}""";
        HashSet<(int, int)> expected = [(0,1), (1,1)];
        var lines = LabTranslator.Parse($"[{second},{first}]", expected);
        Assert.Equal("Bom dia!", lines.Single(x=>x.Page == 0).Translation);
        Assert.Throws<ArgumentException>(()=>LabTranslator.Parse($"[{first}]", expected));
        Assert.Throws<ArgumentException>(()=>LabTranslator.Parse($"[{first},{first}]", expected));
        Assert.Throws<ArgumentException>(()=>LabTranslator.Parse($"[{second}]", [(0,1)]));
        Assert.Throws<ArgumentException>(()=>LabTranslator.Parse("""[{"id":1,"translation":"x"}]""", [(0,1)]));
    }

    [Fact]
    public void EffectsDoNotReachTranslationOrTriggerHybridImageUpload()
    {
        var effect = Line(1,.1,"5m") with { Type="effect", Confidence=.16 };
        var speech = Line(2,.4,"Awah!") with { Confidence=.95 };
        var lines = LabTranslator.TranslationRegions([effect, speech]);
        Assert.Equal(speech, Assert.Single(lines));
        Assert.False(LabTranslator.IncludeImage("hybrid", lines));
        Assert.Empty(LabTranslator.TranslationRegions([effect]));
    }

    [Fact]
    public void LabTranslationControlsImageDisclosureAndBatchSize()
    {
        var line = Line(1,.1,"Hi");
        Assert.False(LabTranslator.IncludeImage("text", [line]));
        Assert.True(LabTranslator.IncludeImage("hybrid", [line]));
        Assert.False(LabTranslator.IncludeImage("hybrid", [line with { Confidence=.9 }]));
        Assert.True(LabTranslator.IncludeImage("image", [line with { Confidence=.9 }]));
        var request = new TranslationRequest(Guid.NewGuid(),0,3,"small","auto","text","pt-BR");
        Assert.True(LabTranslator.Valid(request));
        Assert.False(LabTranslator.Valid(request with { Count=4 }));
        Assert.False(LabTranslator.Valid(request with { Mode="unexpected" }));
        Assert.False(LabTranslator.Valid(request with { Target="arbitrary prompt" }));
    }

    private sealed class FakeOpenAI : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(await message.Content!.ReadAsStringAsync(ct));
            var payload = doc.RootElement;
            Assert.False(payload.GetProperty("store").GetBoolean());
            Assert.Equal(0, payload.GetProperty("tools").GetArrayLength());
            Assert.Equal("Hello", payload.GetProperty("input")[0].GetProperty("content")[0].GetProperty("text").GetString());
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent("""
                data: {"type":"response.output_text.delta","delta":"Oi"}
                data: {"type":"response.output_text.delta","delta":"!"}
                data: {"type":"response.completed","response":{"usage":{"input_tokens":10,"output_tokens":2}}}
                """) };
        }
    }

    [Fact]
    public async Task TranslationStreamReturnsUsageWithoutWebSearch()
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, """{"access_token":"fake","expires_at":"2099-01-01T00:00:00Z"}""");
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
                ["MangaHub:IssueProposals:ChatGptCredentialFile"] = file
            }).Build();
            using var fake = new FakeOpenAI();
            var provider = new ChatGptProposalProvider(config, fake);
            var reply = await provider.TranslateAsync("test", "Translate", [new { type="input_text", text="Hello" }], default);
            Assert.Equal(new ChatGptProposalProvider.Completion("Oi!",10,2), reply);
        }
        finally { File.Delete(file); }
    }

    static LabRegion Line(int n, double x, string text) => new(n, [x, .2, .2, .2], text, n, "dialogue");
    static LabScore Score(LabRegion[] expected, LabRegion[] actual)
    {
        var page = new LabPage(Guid.NewGuid(), 0, "hash");
        var result = new LabResult(page, "en", "original", "small", "1", new(100, 200, actual, 210, 250, false));
        return ExtractionScoring.Score([(result, new(page, expected))]);
    }

    [Fact]
    public void DetectingSpeechIsNotEnoughIfItGetsFilteredOut()
    {
        var speech = Line(1,.1,"No!");
        var effect = Line(2,.5,"BAM") with { Type="effect" };
        var score = Score([speech, effect], [speech with { Type="effect" }, effect with { Type="dialogue" }]);
        Assert.Equal(1d,score.Recall);
        Assert.Equal(0d,score.SpeechRetained);
        Assert.Equal(1d,score.EffectLeakage);
        Assert.Null(Score([speech],[speech]).EffectLeakage);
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
            { ["MangaHub:Extraction:CachePath"] = root.FullName,
              ["MangaHub:MangaDexCachePath"] = Path.Combine(root.FullName,"reader") }).Build();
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
            await Assert.ThrowsAsync<FileNotFoundException>(()=>repo.Read(chapter.Id,0,default,reader:true));
            var readerPath = Path.Combine(root.CreateSubdirectory("reader/mangadex/data-saver/foo").FullName, "bar.cbz");
            File.Copy(path, readerPath);
            Write(2);
            Assert.Equal(first.Page,(await repo.Read(chapter.Id,0,default,reader:true)).Page);
            var second = await repo.Read(chapter.Id, 0, default);
            Assert.NotEqual(ExtractionRepository.ResultKey(first.Page), ExtractionRepository.ResultKey(second.Page));
            Assert.Null(chapter.LastReaderOpenedAt);
            Assert.True(File.Exists(path));
        }
        finally { root.Delete(true); }
    }
}
