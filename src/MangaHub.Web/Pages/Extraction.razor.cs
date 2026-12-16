using MangaHub.Core.Dto;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace MangaHub.Web.Pages;

public partial class Extraction
{
    private LabState? state;
    private LabChapter? chapter;
    private LabRun? run;
    private LabPreview? preview;
    private LabPage? delete;
    private string? error;
    private string engine = "";
    private string direction = "auto";
    private IEnumerable<LabResult> Results => preview?.Results.Where(r => r.Direction == direction) ?? [];
    private int index, selected, zoom = 100;
    private bool boxes = true, numbers = true, confidence, bubbles, dirty, loading, referenceView, polling;
    private readonly CancellationTokenSource lifetime = new();
    private List<LabRegion> regions = [];
    private readonly HashSet<int> marked = [];
    private readonly Dictionary<int, string> samples = [];
    private bool translationMode, showOriginal;
    private LabRegion? expanded;
    private ElementReference pageElement;
    private IJSObjectReference? layout;

    private void UpdateSample(int id, ChangeEventArgs e)
    {
        var text = e.Value?.ToString() ?? "";
        if (string.IsNullOrWhiteSpace(text)) samples.Remove(id);
        else samples[id] = text;
    }

    private void Pick(LabRegion region)
    {
        selected = region.Id;
        if (translationMode && !showOriginal && samples.ContainsKey(selected)) expanded = region;
    }

    private void CloseSample() => expanded = null;

    private async Task FitText()
    {
        if (layout != null) zoom = await layout.InvokeAsync<int>("fitZoom", pageElement, zoom);
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (translationMode && !showOriginal && preview != null && samples.Count > 0)
        {
            layout ??= await JS.InvokeAsync<IJSObjectReference>("import", "./extraction-preview.js");
            await layout.InvokeVoidAsync("fit", pageElement);
        }
        else if (layout != null) await layout.InvokeVoidAsync("stop");
    }
    private static readonly string[] Axes = ["Left", "Top", "Width", "Height"];
    private bool Busy => run?.State is "Running" or "Queued" or "Waiting for memory";
    private bool Locked => Busy || dirty || loading || engine == "" || preview == null;
    private static string Label(string name) => name switch { "small" => "PP-OCRv6 Small", "hybrid" => "Manga + multilingual", "manga" => "PP-OCRv6 Manga", _ => "Korean v5" };
    private static string Position(LabRegion r) => FormattableString.Invariant($"left:{100 * r.Bounds[0]}%;top:{100 * r.Bounds[1]}%;width:{100 * r.Bounds[2]}%;height:{100 * r.Bounds[3]}%");

    protected override async Task OnInitializedAsync()
    {
        if (!string.Equals((await Auth.GetCurrentUserAsync())?.Role, "admin", StringComparison.OrdinalIgnoreCase))
        { error = "Administrator access required."; return; }
        await Refresh();
    }

    private async Task Refresh()
    {
        state = await Api.State();
        if (state == null) { error = "Cannot load extraction inventory."; return; }
        run = state.Run;
        chapter = state.Chapters.FirstOrDefault(c => c.Id == (chapter?.Id ?? run?.Request.ChapterId)) ?? state.Chapters.FirstOrDefault();
        if (chapter != null) await Select(chapter, Math.Min(index, Math.Max(0, chapter.Pages - 1)));
        if (Busy) _ = Poll();
    }

    private async Task Start(string mode)
    {
        error = null;
        loading = true;
        try
        {
            var response = await Api.Start(new(chapter!.Id, index, mode, engine, direction));
            if (!response.Success) { error = response.Error; return; }
            run = response.Value;
            _ = Poll();
        }
        finally { loading = false; }
    }

    private async Task Poll()
    {
        if (polling) return;
        polling = true;
        try
        {
            while (Busy)
            {
                await Task.Delay(1200, lifetime.Token);
                run = await Api.Run();
                if (run == null) error = "Lost connection. Refresh to resume monitoring.";
                await InvokeAsync(StateHasChanged);
            }
            if (!dirty && !loading && preview != null) await LoadPage();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
        catch (Exception) { error = "Lost connection. Refresh to resume monitoring."; }
        finally { polling = false; }
        await InvokeAsync(StateHasChanged);
    }

    private async Task Cancel() => await Api.Cancel(run!.Id);
    private Task SeriesChanged(ChangeEventArgs e) => Select(state!.Chapters.First(c => c.Series == e.Value?.ToString()), 0);
    private Task ChapterChanged(ChangeEventArgs e) => Select(state!.Chapters.First(c => c.Id.ToString() == e.Value?.ToString()), 0);
    private Task Select(LabChapter c, int page)
    {
        chapter = c;
        index = page;
        engine = c.Engines.FirstOrDefault() ?? "";
        return LoadPage();
    }

    private async Task LoadPage()
    {
        loading = true;
        preview = null;
        try
        {
            preview = await Api.Page(chapter!.Id, index);
            error = preview == null ? "Page unavailable. Check cache or archive." : null;
            Reset();
        }
        finally { loading = false; }
    }

    private void Show(string name) { engine = name; Reset(); }
    private void Reset() => SetRegions(Results.FirstOrDefault(r => r.Engine == engine)?.Output.Regions ?? [], false);
    private void ReadReference()
    {
        direction = preview!.Reference!.Direction;
        SetRegions(preview.Reference.Regions, true);
    }
    private void SetRegions(LabRegion[] source, bool reference)
    {
        referenceView = reference;
        expanded = null;
        samples.Clear();
        regions = [.. source.OrderBy(r => r.ReadingOrder)];
        marked.Clear();
        selected = 0;
        dirty = false;
    }

    private void Add()
    {
        selected = regions.Count == 0 ? 1 : regions.Max(r => r.Id) + 1;
        regions.Add(new(selected, [.3, .3, .3, .15], "", regions.Count + 1, "dialogue"));
        marked.Add(selected);
        dirty = true;
    }
    private void Change(LabRegion r)
    {
        regions[regions.FindIndex(x => x.Id == r.Id)] = r;
        marked.Add(r.Id);
        dirty = true;
    }
    private void Resize(LabRegion r, int axis, ChangeEventArgs e)
    {
        var current = regions.First(x => x.Id == r.Id);
        var bounds = current.Bounds.ToArray();
        var limit = axis < 2 ? 1 - bounds[axis + 2] : 1 - bounds[axis - 2];
        bounds[axis] = Math.Clamp(Convert.ToDouble(e.Value) / 1000, axis < 2 ? 0 : .001, Math.Max(.001, limit));
        Change(current with { Bounds = bounds, Polygons = null });
    }
    private void Drop(LabRegion r) { regions.Remove(r); samples.Remove(r.Id); selected = 0; Reorder(); }
    private void Move(LabRegion r, int direction)
    {
        var i = regions.IndexOf(r);
        int j = i + direction;
        if (j < 0 || j >= regions.Count) return;
        (regions[i], regions[j]) = (regions[j], regions[i]);
        Reorder();
    }
    private void Reorder()
    {
        for (int i = 0; i < regions.Count; i++) regions[i] = regions[i] with { ReadingOrder = i + 1 };
        dirty = true;
    }

    private async Task Save()
    {
        var reference = new LabReference(preview!.Page, regions.Select(r => r with { Confidence = null, Polygons = null }).ToArray(), direction);
        var response = await Api.Save(reference);
        if (!response.Success) { error = response.Error; return; }
        error = null;
        state = state! with { References = [.. state.References.Append(reference.Page).Distinct()] };
        preview = preview with { Reference = reference };
        ReadReference();
    }

    private async Task Remove(LabPage page)
    {
        if (!await Api.Remove(page)) { error = "Could not delete reference."; return; }
        state = state! with { References = [.. state.References.Where(p => p != page)] };
        if (preview?.Page == page) { preview = preview with { Reference = null }; Reset(); }
        delete = null;
    }
    public async ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        if (layout != null)
        {
            await layout.InvokeVoidAsync("stop");
            await layout.DisposeAsync();
        }
    }
}
