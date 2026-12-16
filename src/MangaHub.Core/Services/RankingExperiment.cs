namespace MangaHub.Core.Services;

public sealed record RankingSnapshot(Guid Account, RecommendationCandidate[] Titles, Dictionary<string, string> Covers);

public sealed record RankingMix(int Taste = 55, int Popularity = 25, int Vector = 30)
{
    public int Readability => 100 - Taste - Popularity;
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
        if (mix.Taste < 0 || mix.Popularity < 0 || mix.Readability < 0 || mix.Vector is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(mix));
        if (!cache.TryGetValue(mix.Vector, out var rows))
        {
            rows = MangaRecommendations.Rank(RecommendationScope.Shelf, titles, [], titles.Length, readableOnly,
                new(new(seed.Key, seed.Title, seed.Features)), mix.Vector / 100d);
            cache.Add(mix.Vector, rows);
        }
        if (mix is { Taste: 55, Popularity: 25 }) return rows.Take(6).ToArray();
        return MangaRecommendations.Order(rows.Select(row => row with {
            Score = mix.Taste / 100d * row.Taste + mix.Popularity / 100d * row.Popularity
                + mix.Readability / 100d * row.Readability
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
        foreach (var v in Enumerable.Range(0, 11).Select(i => i * 10))
        for (int t = 0; t <= 100; t += 10)
        for (int p = 0; p <= 100 - t; p += 10)
        {
            var mix = new RankingMix(t, p, v);
            var next = Quality(mix);
            if (next <= score) continue;
            best = mix;
            score = next;
        }
        return best;
    }
}
