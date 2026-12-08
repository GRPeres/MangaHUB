namespace MangaHub.Core.Services;

public sealed record ReaderTasteSignal(Guid Reader, IReadOnlyCollection<string> Genres, string Status, int? Score);

public static class SharedCatalogTaste
{
    public const int MinimumReaders = 3;

    public static string[] Interests(IEnumerable<ReaderTasteSignal> signals, int limit = 3) =>
        signals.SelectMany(signal => signal.Genres.Select(genre => (signal.Reader, Genre: genre.Trim(), Weight: signal.Score switch
            {
                5 => 1d, 4 => .7d, null or 3 when signal.Status == "done" => .4d, _ => 0d
            })))
            .Where(signal => signal.Weight > 0 && signal.Genre.Length > 0)
            .GroupBy(signal => signal.Genre, StringComparer.OrdinalIgnoreCase)
            .Select(genre => (Name: genre.Key, Readers: genre.GroupBy(signal => signal.Reader)
                .Select(reader => reader.Max(signal => signal.Weight)).ToArray()))
            .Where(genre => genre.Readers.Length >= MinimumReaders)
            .OrderByDescending(genre => genre.Readers.Sum()).ThenBy(genre => genre.Name, StringComparer.OrdinalIgnoreCase)
            .Take(limit).Select(genre => genre.Name).ToArray();

    public static string[] Languages(IEnumerable<string> accounts) =>
        accounts.SelectMany(value => LanguagePreferences.Parse(value))
            .GroupBy(language => language, StringComparer.OrdinalIgnoreCase)
            .Where(language => language.Count() >= MinimumReaders)
            .OrderByDescending(language => language.Count()).ThenBy(language => language.Key, StringComparer.Ordinal)
            .Take(8).Select(language => language.Key).ToArray();

    public static IReadOnlyList<T> Interleave<T>(IEnumerable<IReadOnlyList<T>> groups, Func<T, string> key, int limit)
    {
        var pool = groups.ToArray();
        var positions = new int[pool.Length];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<T>();
        while (results.Count < limit)
        {
            var before = results.Count;
            for (var i = 0; i < pool.Length && results.Count < limit; i++)
                while (positions[i] < pool[i].Count)
                {
                    var item = pool[i][positions[i]++];
                    if (!seen.Add(key(item))) continue;
                    results.Add(item);
                    break;
                }
            if (before == results.Count) break;
        }
        return results;
    }
}
