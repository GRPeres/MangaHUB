using MangaHub.Core.Dto;
using System.Text;

namespace MangaHub.Api.Services;

public static class ExtractionScoring
{
    static double IoU(double[] a, double[] b)
    {
        double Overlap(int i) => Math.Max(0, Math.Min(a[i] + a[i + 2], b[i] + b[i + 2]) - Math.Max(a[i], b[i]));
        var intersection = Overlap(0) * Overlap(1);
        return intersection / (a[2] * a[3] + b[2] * b[3] - intersection);
    }

    // Augmenting paths prevent an early match from stealing another region's only candidate.
    static Dictionary<int, int> Match(LabRegion[] expected, LabRegion[] actual, double threshold)
    {
        var candidates = expected.Select(e => actual.Select((a, i) => (i, overlap: IoU(e.Bounds, a.Bounds)))
            .Where(x => x.overlap >= threshold).OrderByDescending(x => x.overlap).ToArray()).ToArray();
        var pairs = new Dictionary<int, int>();
        bool Assign(int index, HashSet<int> seen)
        {
            foreach (var (i, _) in candidates[index])
                if (seen.Add(i) && (!pairs.TryGetValue(i, out var old) || Assign(old, seen)))
                {
                    pairs[i] = index;
                    return true;
                }
            return false;
        }
        for (int i = 0; i < expected.Length; i++) Assign(i, []);
        return pairs;
    }

    static string Clean(string s) => string.Concat(s.Normalize(NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c)));
    static int Distance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        foreach (var c in a)
        {
            var diagonal = row[0]++;
            for (int j = 1; j <= b.Length; j++)
            {
                var previous = row[j];
                row[j] = Math.Min(Math.Min(row[j - 1], previous) + 1, diagonal + (c == b[j - 1] ? 0 : 1));
                diagonal = previous;
            }
        }
        return row[^1];
    }

    public static LabScore Score(IEnumerable<(LabResult Result, LabReference Reference)> samples)
    {
        var first = samples.First().Result;
        int retained = 0, effects = 0, leaked = 0;
        int truth = 0, detected = 0, matches = 0, placed = 0, dialogue = 0, found = 0, chars = 0, errors = 0, ordered = 0, pairs = 0;
        foreach (var (result, reference) in samples)
        {
            var a = reference.Regions;
            var b = result.Output.Regions;
            var map = Match(a, b, .5);
            truth += a.Length;
            detected += b.Length;
            dialogue += a.Count(r => r.Type == "dialogue");
            effects += a.Count(r => r.Type == "effect");
            var included = LabTranslator.TranslationRegions(b).Select(r => r.Id).ToHashSet();
            matches += map.Count;
            placed += Match(a, b, .75).Count;
            foreach (var (i, j) in map)
            {
                if (a[j].Type == "dialogue") found++;
                if (included.Contains(b[i].Id))
                {
                    if (a[j].Type == "dialogue") retained++;
                    if (a[j].Type == "effect") leaked++;
                }
                var text = Clean(a[j].Text);
                chars += text.Length;
                errors += Distance(text, Clean(b[i].Text));
                foreach (var (k, l) in map.Where(x => x.Key < i))
                {
                    pairs++;
                    if ((a[j].ReadingOrder > a[l].ReadingOrder) == (b[i].ReadingOrder > b[k].ReadingOrder)) ordered++;
                }
            }
        }
        static double? Ratio(int n, int d) => d == 0 ? null : Math.Max(0, (double)n / d);
        return new(first.Language, first.Quality, first.Engine, samples.Count(), Ratio(found, dialogue),
            Ratio(matches, detected), Ratio(placed, truth), Ratio(chars - errors, chars), Ratio(ordered, pairs),
            samples.Where(x => !x.Result.Output.Cold).Average(x => (double?)x.Result.Output.ElapsedMs),
            samples.Max(x => x.Result.Output.PeakMiB), Ratio(retained, dialogue), Ratio(leaked, effects), dialogue, effects);
    }
}
