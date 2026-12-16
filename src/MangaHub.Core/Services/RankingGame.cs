namespace MangaHub.Core.Services;

public sealed record RankingVote(string Reference, string Winner, string Other)
{
    public bool Matches(string seed, string a, string b) =>
        Reference == seed && ((Winner == a && Other == b) || (Winner == b && Other == a));
}

public sealed record RankingRound(RecommendationCandidate Reference, RecommendationCandidate Left, RecommendationCandidate Right);
public sealed record RankingFit(RankingMix Mix, int LiveMatches, int TrialMatches, int Total);

public sealed class RankingGame(RecommendationCandidate[] titles)
{
    // A completed book must be eligible for this retrospective comparison.
    private readonly RecommendationCandidate[] pool = titles.Select(t => t with { OnShelf = false }).ToArray();

    private MangaRecommendation[] Results(RecommendationCandidate seed, RankingMix mix) =>
        MangaRecommendations.Rank(RecommendationScope.Shelf, pool, [], pool.Length, false,
            new(new(seed.Key, seed.Title, seed.Features)), mix).ToArray();

    public RankingRound? Next(HashSet<string>? completed, IReadOnlyList<RankingVote> seen, RankingMix live)
    {
        bool Allowed(RecommendationCandidate x) => completed == null || completed.Contains(x.Key);
        var seeds = pool.Where(Allowed).ToArray();
        if (seeds.Length < 3) return null;
        Random.Shared.Shuffle(seeds);
        foreach (var seed in seeds.OrderBy(s => seen.Count(x => x.Reference == s.Key)))
        {
            var choices = Results(seed, live).Select(r => r.Candidate).Where(Allowed).Take(12).ToArray();
            Random.Shared.Shuffle(choices);
            for (var i = 0; i < choices.Length; i++)
            foreach (var other in choices.Skip(i + 1))
                if (!seen.Any(v => v.Matches(seed.Key, choices[i].Key, other.Key)))
                    return new(seed, choices[i], other);
        }
        return null;
    }

    public async Task<RankingFit> FitAsync(IReadOnlyList<RankingVote> votes, RankingMix live)
    {
        var options = RankingMix.Grid().Prepend(live).Distinct().ToArray();
        var hits = new int[options.Length];
        foreach (var group in votes.GroupBy(v => v.Reference))
        {
            var seed = pool.Single(x => x.Key == group.Key);
            // Recompute eligibility and popularity per vector setting, not for every weight combination.
            foreach (var chunk in options.Select((mix, i) => (mix, i)).GroupBy(x => x.mix.Vector))
            {
                var rows = Results(seed, new(Vector: chunk.Key)).ToDictionary(x => x.Candidate.Key);
                foreach (var vote in group)
                {
                    if (!rows.TryGetValue(vote.Winner, out var winner)) continue;
                    rows.TryGetValue(vote.Other, out var other);
                    foreach (var (mix, i) in chunk)
                    {
                        if (other == null || Ahead(winner, other, mix)) hits[i]++;
                    }
                }
            }
            await Task.Yield();
        }

        int Distance(RankingMix x) => Math.Abs(x.Taste - live.Taste) + Math.Abs(x.Popularity - live.Popularity)
            + Math.Abs(x.Readability - live.Readability) + Math.Abs(x.Vector - live.Vector);
        var best = Enumerable.Range(0, options.Length).OrderByDescending(i => hits[i])
            .ThenBy(i => Distance(options[i])).First();
        return new(options[best], hits[0], hits[best], votes.Count);
    }

    private static bool Ahead(MangaRecommendation a, MangaRecommendation b, RankingMix mix)
    {
        double Score(MangaRecommendation row) => mix.Score(row.Taste, row.Popularity, row.Readability);
        var diff = Score(a).CompareTo(Score(b));
        if (diff != 0) return diff > 0;
        return MangaRecommendations.Order([a with { Score = 0 }, b with { Score = 0 }]).First().Candidate.Key == a.Candidate.Key;
    }
}
