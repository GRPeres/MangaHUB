using System.Diagnostics;
using MangaHub.Api.Repositories;
using MangaHub.Core.Dto;

namespace MangaHub.Api.Services;

// One summary per background job or reader request. No dialogue, user IDs or images.
public sealed class TranslationTrace(string path)
{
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

    internal TranslationTiming Finish(string outcome)
    {
        var total = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (calls.Count != 0) stages["Provider"] = calls.Sum(c => c.Ms);
        stages["Other"] = Math.Max(0, total - stages.Values.Sum());
        return new(DateTimeOffset.UtcNow, path, title, chapter, mode, outcome, Pages,
            ocrCalls, total, new(stages), [..calls]);
    }
}

internal sealed class TranslationTimingCleanup(IServiceScopeFactory scopes, ILogger<TranslationTimingCleanup> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                var repo = scope.ServiceProvider.GetRequiredService<ExtractionRepository>();
                if (!repo.Enabled) return;
                await repo.CleanTimings(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(ex, "Translation timing cleanup failed; retrying next hour");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
