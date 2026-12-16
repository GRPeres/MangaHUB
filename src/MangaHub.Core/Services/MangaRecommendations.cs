namespace MangaHub.Core.Services;

public enum RecommendationScope { Shelf, CatalogDiscovery }
public enum RecommendationAvailability { Unknown, Unavailable, ExternalReader, PreferredLanguage, ReportedPreferredLanguage }
public enum RecommendationReason { SimilarReading, Popular, PreferredLanguage, ExternalReader, Explore }

public sealed record RecommendationFeatures(
    IReadOnlyCollection<string> Creators,
    IReadOnlyCollection<string> Genres,
    IReadOnlyCollection<string> Themes,
    CatalogMediaFormat Format = CatalogMediaFormat.Unspecified,
    float[]? SynopsisVector = null);

public sealed record RecommendationReading(string Title, RecommendationFeatures Features, string Status, int? Score);

public sealed record RecommendationSeed(string Key, string Title, RecommendationFeatures Features);

public sealed record RecommendationFilters(
    RecommendationSeed? BasedOn = null, IReadOnlyCollection<string>? Genres = null);

public sealed record RecommendationCandidate(
    string Key, string Title, RecommendationFeatures Features, bool InCatalog,
    bool OnShelf = false, long? Popularity = null,
    RecommendationAvailability Availability = RecommendationAvailability.Unknown,
    string? PreferredLanguage = null);

public sealed record MangaRecommendation(
    RecommendationCandidate Candidate, double Score, double Taste, double Popularity, double Readability,
    RecommendationReason Reason, string? RelatedTitle = null);

public static class MangaRecommendations
{
    public static IReadOnlyList<MangaRecommendation> Rank(
        RecommendationScope scope,
        IEnumerable<RecommendationCandidate> candidates,
        IEnumerable<RecommendationReading> reading,
        int limit,
        bool readableOnly = false,
        RecommendationFilters? filters = null,
        RankingMix? weights = null)
    {
        if (limit <= 0) return [];
        var mix = weights ?? new RankingMix();
        if (!mix.Valid) throw new ArgumentOutOfRangeException(nameof(weights));
        var vectorWeight = mix.Vector / 100d;

        var seed = filters?.BasedOn;
        var seedFeatures = seed is null ? null : Normalize(seed.Features);
        var genres = NormalizeSet(filters?.Genres ?? []);

        // Adapters identify exact catalog matches; similar titles alone are not exclusions.
        var eligible = candidates.Where(candidate => !candidate.OnShelf
                && candidate.InCatalog == (scope == RecommendationScope.Shelf)
                && (seed is null || !string.Equals(candidate.Key, seed.Key, StringComparison.Ordinal))
                && (!readableOnly || candidate.Availability is RecommendationAvailability.PreferredLanguage
                    or RecommendationAvailability.ExternalReader))
            .Select(candidate => (Candidate: candidate, Features: Normalize(candidate.Features)))
            .Where(item => genres.IsSubsetOf(item.Features.Genres)
                && (seedFeatures is null || item.Features.Creators.Overlaps(seedFeatures.Creators)
                    || item.Features.Genres.Overlaps(seedFeatures.Genres) || item.Features.Themes.Overlaps(seedFeatures.Themes)
                    || (vectorWeight > 0 && SemanticSimilarity(item.Features, seedFeatures) >= .70)))
            .DistinctBy(item => item.Candidate.Key, StringComparer.Ordinal).ToArray();
        if (seed is not null)
            reading = [new(seed.Title, seed.Features, "done", 5)];
        var history = reading.Select(entry => (Entry: entry, Weight: ReadingWeight(entry)))
            .Where(item => item.Weight != 0)
            .Select(item => (item.Entry.Title, Features: Normalize(item.Entry.Features), item.Weight))
            .OrderBy(item => item.Title, StringComparer.Ordinal).ToArray();
        var hasPositiveHistory = history.Any(item => item.Weight > 0);
        var population = eligible.Select(item => item.Candidate).Where(candidate => candidate.Popularity is >= 0)
            .Select(candidate => candidate.Popularity!.Value).Order().ToArray();
        var percentiles = new Dictionary<long, double>();
        var before = 0;
        foreach (var group in population.GroupBy(value => value))
        {
            var count = group.Count();
            percentiles[group.Key] = population.Length < 2 ? .5
                : (before + (count - 1) / 2d) / (population.Length - 1);
            before += count;
        }

        var ranked = eligible.Select(item =>
        {
            var (candidate, features) = item;
            string? relatedTitle = null;
            double positive = 0, negative = 0;
            foreach (var entry in history)
            {
                var strength = Similarity(features, entry.Features, vectorWeight) * entry.Weight;
                if (strength > positive)
                {
                    positive = strength;
                    relatedTitle = entry.Title;
                }
                negative = Math.Min(negative, strength);
            }
            var taste = Math.Clamp(.5 + .5 * (positive + negative), 0, 1);
            var popularity = candidate.Popularity is { } raw && percentiles.TryGetValue(raw, out var percentile) ? percentile : .5;
            var readability = candidate.Availability switch
            {
                RecommendationAvailability.PreferredLanguage => 1,
                RecommendationAvailability.ExternalReader => .85,
                RecommendationAvailability.ReportedPreferredLanguage => .65,
                RecommendationAvailability.Unavailable => 0,
                _ => .5
            };
            var score = hasPositiveHistory ? mix.Score(taste, popularity, readability)
                : .25 * taste + .45 * popularity + .30 * readability;
            var reason = seed is not null || (positive >= .2 && positive + negative > 0) ? RecommendationReason.SimilarReading
                : popularity >= .75 ? RecommendationReason.Popular
                : candidate.Availability == RecommendationAvailability.PreferredLanguage ? RecommendationReason.PreferredLanguage
                : candidate.Availability == RecommendationAvailability.ExternalReader ? RecommendationReason.ExternalReader
                : RecommendationReason.Explore;
            return new MangaRecommendation(candidate, score, taste, popularity, readability, reason,
                reason == RecommendationReason.SimilarReading ? relatedTitle : null);
        });
        var ordered = Order(ranked).ToArray();

        var result = ordered.Take(limit).ToArray();
        if (seed is null && hasPositiveHistory && result.Length >= 5 && !result.Any(IsDiscoveryPick)
            && ordered.Skip(result.Length).FirstOrDefault(IsDiscoveryPick) is { } discovery)
            result[^1] = discovery with { Reason = RecommendationReason.Explore };
        return result;
    }

    internal static IOrderedEnumerable<MangaRecommendation> Order(IEnumerable<MangaRecommendation> items) =>
        items.OrderByDescending(item => item.Score).ThenByDescending(item => item.Readability)
            .ThenBy(item => item.Candidate.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Candidate.Key, StringComparer.Ordinal);

    private static bool IsDiscoveryPick(MangaRecommendation item) =>
        item.Popularity >= .75 && item.Taste is >= .5 and < .6
        && item.Candidate.Availability != RecommendationAvailability.Unavailable;

    private static double ReadingWeight(RecommendationReading entry) => entry.Score switch
    {
        5 => 1, 4 => .7, 3 => 0, 2 => -.25, 1 => -.45,
        _ => entry.Status.Trim().ToLowerInvariant() switch { "done" => .4, "dropped" => -.2, _ => 0 }
    };

    private sealed record Features(HashSet<string> Creators, HashSet<string> Genres, HashSet<string> Themes,
        CatalogMediaFormat Format, float[]? SynopsisVector);

    private static Features Normalize(RecommendationFeatures features) => new(
        NormalizeSet(features.Creators), NormalizeSet(features.Genres), NormalizeSet(features.Themes), features.Format, features.SynopsisVector);

    private static HashSet<string> NormalizeSet(IEnumerable<string> values) =>
        values.Select(value => value.Trim()).Where(value => value.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static double Similarity(Features first, Features second, double vectorWeight)
    {
        var metadata = (first.Creators.Overlaps(second.Creators) ? .35 : 0)
            + .30 * Overlap(first.Genres, second.Genres)
            + .25 * Overlap(first.Themes, second.Themes)
            + (first.Format == second.Format && first.Format is not (CatalogMediaFormat.Unspecified
                or CatalogMediaFormat.Other or CatalogMediaFormat.Imported) ? .10 : 0);
        return vectorWeight > 0 && SemanticSimilarity(first, second) is { } similarity
            ? (1 - vectorWeight) * metadata + vectorWeight * Math.Clamp((similarity - .40) / .60, 0, 1) : metadata;
    }

    private static double? SemanticSimilarity(Features first, Features second)
    {
        // The import path validates and normalizes these vectors, so the dot product is cosine similarity.
        if (first.SynopsisVector is not { Length: MangaEmbedding.Dimensions } left
            || second.SynopsisVector is not { Length: MangaEmbedding.Dimensions } right) return null;
        double dot = 0;
        for (var i = 0; i < left.Length; i++) dot += (double)left[i] * right[i];
        return double.IsFinite(dot) ? Math.Clamp(dot, -1, 1) : null;
    }

    private static double Overlap(HashSet<string> first, HashSet<string> second)
    {
        var common = first.Count(second.Contains);
        return common == 0 ? 0 : (double)common / (first.Count + second.Count - common);
    }
}
