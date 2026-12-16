namespace MangaHub.Core.Services;

public sealed record RankingSnapshot(Guid Account, RecommendationCandidate[] Titles, Dictionary<string, string> Covers,
    string[] Completed, ShelfPolicy Policy);

public sealed record ShelfPolicy(int Revision, RankingMix Mix, RankingMix? Previous = null);
public sealed record PublishShelfRule(int Revision, RankingMix Mix);

public sealed record RankingMix(int Taste = 55, int Popularity = 25, int Vector = 30)
{
    public int Readability => 100 - Taste - Popularity;
    public bool Valid => Taste is >= 0 and <= 100 && Popularity is >= 0 and <= 100
        && Readability >= 0 && Vector is >= 0 and <= 100;

    internal double Score(double taste, double popularity, double readability) =>
        Taste / 100d * taste + Popularity / 100d * popularity + Readability / 100d * readability;

    internal static IEnumerable<RankingMix> Grid()
    {
        for (int v = 0; v <= 100; v += 10)
        for (int t = 0; t <= 100; t += 10)
        for (int p = 0; p <= 100 - t; p += 10)
            yield return new(t, p, v);
    }
}

public sealed class RankingExperiment(RecommendationCandidate seed, RecommendationCandidate[] titles, bool readableOnly)
{
    private readonly Dictionary<int, IReadOnlyList<MangaRecommendation>> cache = [];

    public HashSet<string> Eligible(int vector)
    {
        if (!cache.ContainsKey(vector)) Rank(new(Vector: vector));
        return cache[vector].Select(x => x.Candidate.Key).ToHashSet();
    }

    public MangaRecommendation[] Rank(RankingMix mix)
    {
        if (!mix.Valid)
            throw new ArgumentOutOfRangeException(nameof(mix));
        if (!cache.TryGetValue(mix.Vector, out var rows))
        {
            rows = MangaRecommendations.Rank(RecommendationScope.Shelf, titles, [], titles.Length, readableOnly,
                new(new(seed.Key, seed.Title, seed.Features)), new(Vector: mix.Vector));
            cache.Add(mix.Vector, rows);
        }
        if (mix is { Taste: 55, Popularity: 25 }) return rows.Take(6).ToArray();
        return MangaRecommendations.Order(rows.Select(row => row with {
            Score = mix.Score(row.Taste, row.Popularity, row.Readability)
        })).Take(6).ToArray();
    }

    // Linear relevance: the first hand pick is worth N points, the last one point.
    public static double Agreement(IEnumerable<string> actual, IReadOnlyList<string> expected)
    {
        var relevance = expected.Select((key, i) => (key, value: expected.Count - i))
            .ToDictionary(x => x.key, x => x.value);
        double Gain(IEnumerable<string> keys) => keys.Take(6)
            .Select((key, i) => relevance.GetValueOrDefault(key) / Math.Log2(i + 2)).Sum();
        return expected.Count == 0 ? 0 : Gain(actual) / Gain(expected);
    }

    public RankingMix BestFit(IReadOnlyList<string> expected, RankingMix current)
    {
        double Quality(RankingMix mix) => Agreement(Rank(mix).Select(x => x.Candidate.Key), expected);
        var best = current;
        var score = Quality(best);
        foreach (var mix in RankingMix.Grid())
        {
            var next = Quality(mix);
            if (next <= score) continue;
            best = mix;
            score = next;
        }
        return best;
    }
}
