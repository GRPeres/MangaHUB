using MangaHub.Api.Repositories;
using MangaHub.Core.Dto;
using System.Threading.Channels;
using System.Net.Http.Headers;

namespace MangaHub.Api.Services;

// A single staging API instance owns the lab. Never enqueue work on the production maintenance queue.
public sealed class ExtractionWorker(IServiceScopeFactory scopes, IHttpClientFactory clients,
    IConfiguration config, ILogger<ExtractionWorker> logger) : BackgroundService
{
    private readonly Channel<LabRun> queue = Channel.CreateBounded<LabRun>(1);
    private readonly Lock gate = new();
    private CancellationTokenSource? cancel;
    public volatile LabRun? Current;

    public LabRun? Start(LabRequest request)
    {
        lock (gate)
        {
            if (cancel != null) return null;
            cancel = new();
            Current = new(Guid.NewGuid(), request, "Queued", 0, 0);
            queue.Writer.TryWrite(Current);
            return Current;
        }
    }

    public void Cancel(Guid id)
    {
        lock (gate)
            if (Current?.Id == id) cancel?.Cancel();
    }

    public override async Task StartAsync(CancellationToken token)
    {
        using var scope = scopes.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<ExtractionRepository>();
        if (!repo.Enabled) return;
        await repo.Initialize(token);
        await repo.Clean(token);
        Current = (await repo.List<LabRun>("run", "", token)).FirstOrDefault();
        if (Current is { State: "Queued" or "Running" or "Waiting for memory" })
        {
            Current = Current with { State = "Interrupted", Error = "API restarted. Rerun to reuse completed pages." };
            await repo.Put("run", Current.Id.ToString(), Current, token);
        }
        await base.StartAsync(token);
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        await foreach (var run in queue.Reader.ReadAllAsync(stopping))
        {
            using var scope = scopes.CreateScope();
            var repo = scope.ServiceProvider.GetRequiredService<ExtractionRepository>();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, cancel!.Token);
            try
            {
                await Process(repo, run, linked.Token);
                Current = Current! with { State = "Completed" };
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                Current = Current! with { State = "Cancelled" };
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Extraction run {Id} stopped", run.Id);
                Current = Current! with
                {
                    State = "Failed",
                    Error = ex switch
                    {
                        IOException or InvalidDataException => "Check chapter storage, CBZ integrity and the 16 MiB page limit.",
                        OperationCanceledException => "Page timed out after 60 seconds.",
                        HttpRequestException => "Cannot reach the OCR container.",
                        LabException e => e.Message,
                        _ => "Extraction failed. Check API logs for run " + run.Id
                    }
                };
            }
            finally
            {
                try { await repo.Put("run", run.Id.ToString(), Current, CancellationToken.None); }
                catch (Exception ex) { logger.LogWarning(ex, "Could not persist extraction run"); }
                lock (gate) { cancel.Dispose(); cancel = null; }
            }
        }
    }

    private sealed class LabException(string message) : Exception(message);

    public async Task<LabOutput> Infer(byte[] image, string language, string direction, string engine,
        CancellationToken ct, Action? waiting = null)
    {
        using var client = clients.CreateClient("extraction");
        client.Timeout = TimeSpan.FromSeconds(60);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", config["MangaHub:Extraction:Token"]);
        while (true)
        {
            using var body = new ByteArrayContent(image);
            body.Headers.Add("Reading-Direction", direction);
            body.Headers.Add("Chapter-Language", language);
            using var response = await client.PostAsync("http://mangahub-ocr:8094/" + engine, body, ct);
            if ((int)response.StatusCode == 429)
            {
                waiting?.Invoke();
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                continue;
            }
            if (!response.IsSuccessStatusCode)
                throw new LabException((int)response.StatusCode switch
                {
                    403 => "OCR token rejected.",
                    422 => "Page malformed or exceeds image limits.",
                    503 => "OCR process stopped. Check memory and model files.",
                    504 => "OCR page timeout.",
                    _ => $"OCR returned HTTP {(int)response.StatusCode}."
                });
            return await response.Content.ReadFromJsonAsync<LabOutput>(ct) ?? throw new InvalidDataException();
        }
    }
    private record Item(LabChapter Chapter, int Index, string Engine, LabReference? Reference);

    private async Task Process(ExtractionRepository repo, LabRun run, CancellationToken ct)
    {
        await repo.Put("run", run.Id.ToString(), run, ct);
        await repo.Clean(ct);
        var chapters = (await repo.Inventory(ct)).ToDictionary(c => c.Id);
        var req = run.Request;
        var jobs = new List<Item>();
        if (req.Mode == "benchmark")
        {
            foreach (var reference in await repo.List<LabReference>("reference", "", ct))
            {
                if (!chapters.TryGetValue(reference.Page.ChapterId, out var chapter))
                    throw new LabException($"Reference chapter {reference.Page.ChapterId} unavailable. Check storage.");
                foreach (var engine in chapter.Engines)
                    jobs.Add(new(chapter, reference.Page.PageIndex, engine, reference));
            }
        }
        else
        {
            if (!chapters.TryGetValue(req.ChapterId, out var chapter)) throw new FileNotFoundException();
            if (!chapter.Engines.Contains(req.Engine)) throw new LabException("Unsupported language or engine.");
            var indexes = req.Mode == "chapter" ? Enumerable.Range(0, chapter.Pages) : [req.PageIndex];
            foreach (var index in indexes)
                foreach (var engine in req.Mode == "compare" ? chapter.Engines : [req.Engine])
                    jobs.Add(new(chapter, index, engine, null));
        }
        if (jobs.Count == 0) throw new LabException("No eligible pages.");
        Current = run with { State = "Running", Total = jobs.Count };
        var samples = new List<(LabResult Result, LabReference Reference)>();
        foreach (var item in jobs.OrderBy(i => i.Engine))
        {
            ct.ThrowIfCancellationRequested();
            var (page, image) = await repo.Read(item.Chapter.Id, item.Index, ct);
            if (item.Reference != null && item.Reference.Page != page)
                throw new LabException($"Reference changed: {item.Chapter.Title}, page {item.Index + 1}. Review again.");
            var direction = item.Reference?.Direction ?? req.Direction;
            var key = ExtractionRepository.ResultKey(page) + direction + "/" + item.Engine;
            var result = (await repo.List<LabResult>("result", key, ct)).FirstOrDefault();
            if (result == null || req.Mode is "benchmark" or "measure")
            {
                var output = await Infer(image.Bytes, item.Chapter.Language, direction, item.Engine, ct,
                    () => Current = Current! with { State = "Waiting for memory" });
                result = new(page, item.Chapter.Language, item.Chapter.Quality, item.Engine, ExtractionRepository.Version, output, direction);
                await repo.Put("result", key, result, ct);
            }
            if (item.Reference != null) samples.Add((result, item.Reference));
            Current = Current! with { State = "Running", Done = Current.Done + 1 };
            await repo.Put("run", run.Id.ToString(), Current, ct);
        }
        Current = Current! with
        {
            Scores = samples.GroupBy(s => (s.Result.Language, s.Result.Quality, s.Result.Engine))
            .Select(g => ExtractionScoring.Score(g)).ToArray()
        };
    }
}
