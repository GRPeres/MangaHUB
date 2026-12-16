using MangaHub.Core.Services;

namespace MangaHub.Core.Tests;

public sealed class MangaRecommendationsTests
{
    private static readonly RecommendationFeatures Empty = new([], [], []);
    private static readonly RecommendationFeatures Favorite = new(["Creator"], ["Fantasy"], ["Adventure"], CatalogMediaFormat.Manga);

    [Fact]
    public async Task MatchupsUseFinishedTitlesAndFitTheSameOrderingAsShelf()
    {
        var seed = new RecommendationCandidate("seed", "Seed", Favorite, true, OnShelf: true);
        RecommendationCandidate[] pool = [
            seed,
            new("a", "Popular", Favorite, true, OnShelf: true, Popularity: 8),
            new("b", "Readable", Favorite, true, OnShelf: true, Popularity: 1, Availability: RecommendationAvailability.PreferredLanguage),
            new("c", "Unfinished", Favorite, true)
        ];
        var game = new RankingGame(pool);
        Assert.Null(game.Next(["a", "b"], [], new()));
        var round = Assert.IsType<RankingRound>(game.Next(["a", "b", "seed"], [], new()));
        Assert.DoesNotContain("c", new[] { round.Reference.Key, round.Left.Key, round.Right.Key });
        RankingVote[] votes = [new("seed", "b", "a")];
        var fit = await game.FitAsync(votes, new());
        Assert.Equal(0, fit.LiveMatches);
        Assert.Equal(1, fit.TrialMatches);
        var shelf = MangaRecommendations.Rank(RecommendationScope.Shelf,
            pool.Select(c => c with { OnShelf = false }), [], 6,
            filters: new(new(seed.Key, seed.Title, Favorite)), weights: fit.Mix);
        Assert.Equal("b", shelf.First().Candidate.Key);
        Assert.Equal(fit.Mix, (await game.FitAsync(votes, fit.Mix)).Mix);
    }

    [Fact]
    public void RankingTrialStartsAtLiveAndCanFitAnOrderedReferenceWithoutChangingIt()
    {
        var seed = new RecommendationCandidate("seed", "Seed", Favorite, true);
        RecommendationCandidate[] pool = [
            seed, new("a", "A", Favorite, true, Popularity: 10),
            new("b", "B", Favorite, true, Popularity: 1, Availability: RecommendationAvailability.PreferredLanguage),
            new("c", "C", Favorite, true, OnShelf: true)
        ];
        var lab = new RankingExperiment(seed, pool, false);
        var live = MangaRecommendations.Rank(RecommendationScope.Shelf, pool, [], 6,
            filters: new(new(seed.Key, seed.Title, Favorite)));
        Assert.Equal(live.ToArray(), lab.Rank(new()));
        string[] expected = ["b", "a"];
        Assert.True(RankingExperiment.Agreement(live.Select(r => r.Candidate.Key), expected) < 1);
        var best = lab.BestFit(expected, new());
        Assert.Equal(1, RankingExperiment.Agreement(lab.Rank(best).Select(r => r.Candidate.Key), expected));
        Assert.Equal(live.ToArray(), lab.Rank(new()));
        Assert.Equal("b", Assert.Single(new RankingExperiment(seed, pool, true).Rank(new())).Candidate.Key);
        Assert.Throws<ArgumentOutOfRangeException>(() => lab.Rank(new(90, 20)));
    }

    [Fact]
    public void SemanticSeedMatchCanCrossGenresButCannotBypassExplicitGenreFilter()
    {
        var vector = new float[MangaEmbedding.Dimensions];
        vector[0] = 1;
        var seed = new RecommendationSeed("seed", "Seed", Favorite with { SynopsisVector = vector });
        RecommendationCandidate[] candidates =
        [
            new("semantic", "Different tags", new([], ["Comedy"], [], SynopsisVector: vector), true),
            new("remote", "Not in catalog", new([], ["Comedy"], [], SynopsisVector: vector), false),
            new("unknown", "Missing vector", new([], ["Comedy"], []), true)
        ];
        var matches = MangaRecommendations.Rank(RecommendationScope.Shelf, candidates, [], 6, filters: new(seed));
        Assert.Equal("semantic", Assert.Single(matches).Candidate.Key);
        var lab = new RankingExperiment(new(seed.Key, seed.Title, seed.Features, true), candidates, false);
        Assert.Empty(lab.Rank(new(Vector: 0)));
        Assert.Equal("semantic", Assert.Single(lab.Rank(new())).Candidate.Key);
        Assert.Empty(MangaRecommendations.Rank(RecommendationScope.Shelf, candidates, [], 6,
            filters: new(seed, ["Fantasy"])));
    }

    [Fact]
    public void StoredEmbeddingIsNormalizedAndInvalidatedByMetadataOrModelChanges()
    {
        var vector = new float[MangaEmbedding.Dimensions];
        vector[0] = 3;
        vector[1] = 4;
        var input = MangaEmbedding.Input("Synopsis", "Fantasy")!;
        var fingerprint = MangaEmbedding.Fingerprint(input);
        var bytes = MangaEmbedding.Pack(vector);
        var restored = MangaEmbedding.CurrentVector(input, MangaEmbedding.Model, fingerprint, bytes);
        Assert.NotNull(restored);
        Assert.Equal(.6f, restored[0]);
        Assert.Equal(.8f, restored[1]);
        Assert.Null(MangaEmbedding.CurrentVector(input, "other-model", fingerprint, bytes));
        Assert.Null(MangaEmbedding.CurrentVector(MangaEmbedding.Input("Edited", "Fantasy"), MangaEmbedding.Model, fingerprint, bytes));
        vector[0] = float.NaN;
        Assert.Null(MangaEmbedding.Pack(vector));
        Assert.Null(MangaEmbedding.Pack([1f]));
        Assert.Null(MangaEmbedding.Pack(new float[MangaEmbedding.Dimensions]));
    }

    [Theory]
    [InlineData(RecommendationScope.Shelf)]
    [InlineData(RecommendationScope.CatalogDiscovery)]
    public void SeedAndGenreFiltersCombineWithoutChangingScope(RecommendationScope scope)
    {
        var inCatalog = scope == RecommendationScope.Shelf;
        var seed = new RecommendationSeed("seed", "Chosen title", Favorite);
        RecommendationCandidate[] candidates =
        [
            new("seed", "Chosen title", Favorite, inCatalog),
            new("match", "Match", Favorite with { Genres = ["Fantasy", "Action"] }, inCatalog),
            new("genre-only", "Missing Action", Favorite, inCatalog),
            new("format-only", "Same format", new([], ["Comedy"], [], CatalogMediaFormat.Manga), inCatalog),
            new("wrong-pool", "Wrong pool", Favorite with { Genres = ["Fantasy", "Action"] }, !inCatalog)
        ];
        var seedResults = MangaRecommendations.Rank(scope, candidates, [], 10, filters: new(seed));
        Assert.Equal(2, seedResults.Count);
        Assert.All(seedResults, result => Assert.Equal("Chosen title", result.RelatedTitle));
        var filtered = MangaRecommendations.Rank(scope, candidates, [new("Unrelated favorite", Empty, "done", 5)],
            10, filters: new(seed, [" fantasy ", "ACTION"]));
        Assert.Equal("match", Assert.Single(filtered).Candidate.Key);
        Assert.Equal("Chosen title", Assert.Single(filtered).RelatedTitle);
    }

    [Fact]
    public void GenreFilterAloneKeepsPersonalizedRanking()
    {
        RecommendationCandidate[] candidates =
        [
            new("favorite-match", "Favorite match", Favorite, true),
            new("other-genre", "Other genre", Empty, true, Popularity: 500)
        ];
        var filtered = MangaRecommendations.Rank(RecommendationScope.Shelf, candidates,
            [new("My favorite", Favorite, "done", 5)], 5, filters: new(Genres: ["Fantasy"]));
        Assert.Equal("My favorite", Assert.Single(filtered).RelatedTitle);
    }

    [Fact]
    public void ScopesFilterBeforeRankingAndReadableOnlyRequiresKnownAvailability()
    {
        RecommendationCandidate[] candidates =
        [
            new("shelf", "Already added", Empty, true, OnShelf: true),
            new("catalog", "In catalog", Empty, true, Availability: RecommendationAvailability.ExternalReader),
            new("unknown", "Unknown availability", Empty, true),
            new("remote", "In catalog", Empty, false, Availability: RecommendationAvailability.PreferredLanguage)
        ];
        Assert.Equal("catalog", Assert.Single(MangaRecommendations.Rank(RecommendationScope.Shelf, candidates, [], 10, true)).Candidate.Key);
        Assert.Equal("remote", Assert.Single(MangaRecommendations.Rank(RecommendationScope.CatalogDiscovery, candidates, [], 10)).Candidate.Key);
        Assert.Equal(2, MangaRecommendations.Rank(RecommendationScope.Shelf, candidates, [], 10).Count);
    }

    [Fact]
    public void FavoriteExplainsAMatchAndDroppedTitleIsAWeakNegative()
    {
        var dropped = new RecommendationFeatures(["Other creator"], ["Horror"], []);
        RecommendationCandidate[] candidates =
        [
            new("match", "Match", new([" creator "], ["fantasy"], ["ADVENTURE"], CatalogMediaFormat.Manga), true),
            new("neutral", "Neutral", Empty, true),
            new("dropped", "Like dropped", dropped, true)
        ];
        var results = MangaRecommendations.Rank(RecommendationScope.Shelf, candidates,
            [new("Favorite", Favorite, "done", 5), new("Dropped", dropped, "dropped", null)], 10);
        Assert.Equal(new[] { "match", "neutral", "dropped" }, results.Select(result => result.Candidate.Key));
        Assert.Equal(RecommendationReason.SimilarReading, results[0].Reason);
        Assert.Equal("Favorite", results[0].RelatedTitle);
        Assert.Equal(1, results[0].Taste);
        Assert.Equal(.5, results[1].Taste);
    }

    [Fact]
    public void PopularityUsesWithinPoolPercentileWithNeutralUnknownAndTies()
    {
        RecommendationCandidate[] candidates =
        [
            new("a", "A", Empty, false, Popularity: 50),
            new("b", "B", Empty, false, Popularity: 50),
            new("c", "C", Empty, false, Popularity: 1000),
            new("d", "D", Empty, false),
            new("existing", "Existing", Empty, true, Popularity: 9000)
        ];
        var results = MangaRecommendations.Rank(RecommendationScope.CatalogDiscovery, candidates, [], 10);
        Assert.Equal(new[] { "c", "d", "a", "b" }, results.Select(result => result.Candidate.Key));
        Assert.Equal(new[] { 1, .5, .25, .25 }, results.Select(result => result.Popularity));
    }

    [Fact]
    public void ColdStartPrefersKnownReaderAndDoesNotTreatUnknownAsUnavailable()
    {
        var candidates = Enum.GetValues<RecommendationAvailability>()
            .Select(value => new RecommendationCandidate(value.ToString(), value.ToString(), Empty, true, Availability: value));
        var results = MangaRecommendations.Rank(RecommendationScope.Shelf, candidates, [], 10);
        Assert.Equal(new[] { 1, .85, .65, .5, 0 }, results.Select(result => result.Readability));
    }

    [Fact]
    public void AddsOnePopularDiscoveryPickOnlyToLargerPersonalizedLists()
    {
        var matches = Enumerable.Range(0, 5).Select(i =>
            new RecommendationCandidate($"match-{i}", $"Match {i}", Favorite, true, Popularity: 10,
                Availability: RecommendationAvailability.PreferredLanguage));
        var candidates = matches.Append(new("wildcard", "Different", Empty, true, Popularity: 100));
        RecommendationReading[] reading = [new("Favorite", Favorite, "done", 5)];
        var large = MangaRecommendations.Rank(RecommendationScope.Shelf, candidates, reading, 5);
        Assert.Equal("wildcard", large[^1].Candidate.Key);
        Assert.Equal(RecommendationReason.Explore, large[^1].Reason);
        Assert.DoesNotContain(MangaRecommendations.Rank(RecommendationScope.Shelf, candidates, reading, 4),
            result => result.Candidate.Key == "wildcard");
    }
}
