using System.Diagnostics;
using MangaHub.Core.Dto;

namespace MangaHub.Api.Services;

// One trace per sequential background job or reader request. Keep only bounded,
// process-local summaries, never provider messages, account IDs or page data.
public sealed class TranslationTrace(string path)
{
    private static readonly Queue<TranslationTiming> History = new();
    private readonly long started = Stopwatch.GetTimestamp();
    private readonly Dictionary<string,double> stages = [];
    private readonly List<TranslationCall> calls = [];
    private string title = "", chapter = "", mode = "";
    private int ocrCalls;
    public int Pages { get; set; }

    internal void Describe(string series, string number, string translationMode) =>
        (title, chapter, mode) = (series, number, translationMode);

    internal async Task<T> MeasureAsync<T>(string stage, Func<Task<T>> run)
    {
        using (Measure(stage)) return await run();
    }

    internal IDisposable Measure(string stage)
    {
        if (stage == "OCR") ocrCalls++;
        return new Interval(this, stage);
    }

    private sealed class Interval(TranslationTrace trace, string stage) : IDisposable
    {
        private readonly long start = Stopwatch.GetTimestamp();
        public void Dispose() => trace.stages[stage] =
            trace.stages.GetValueOrDefault(stage) + Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    internal async Task<ChatGptProposalProvider.Completion> Request(int pages, int imageBytes,
        Func<Task<ChatGptProposalProvider.Completion>> send)
    {
        var start = Stopwatch.GetTimestamp();
        ChatGptProposalProvider.Completion? result = null;
        try { return result = await send(); }
        finally
        {
            calls.Add(new(pages, imageBytes, result?.InputTokens, result?.OutputTokens,
                Stopwatch.GetElapsedTime(start).TotalMilliseconds, result != null));
        }
    }

    internal void Finish(string outcome)
    {
        var total = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (calls.Count != 0) stages["Provider"] = calls.Sum(c => c.Ms);
        stages["Other"] = Math.Max(0, total - stages.Values.Sum());
        lock (History)
        {
            History.Enqueue(new(DateTimeOffset.UtcNow, path, title, chapter, mode, outcome, Pages,
                ocrCalls, total, new(stages), [..calls]));
            while (History.Count > 100) History.Dequeue();
        }
    }

    internal static TranslationTiming[] Recent()
    {
        lock (History) return History.Reverse().ToArray();
    }
}
