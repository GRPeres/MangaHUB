using System.Text.Json;
using MangaHub.Core.Services;
using Microsoft.JSInterop;

namespace MangaHub.Web.Pages;

public partial class Rankings
{
    private bool admin, fitting, includeOwned, loading = true, readable = true;
    private int pickerVersion;
    private string? error, fitMessage;
    private RankingSnapshot? snapshot;
    private RecommendationCandidate? seed;
    private RecommendationCandidate[] titles = [];
    private Dictionary<string, RecommendationCandidate> lookup = [];
    private Dictionary<string, List<string>> saved = [];
    private List<string> picks = [];
    private HashSet<string> eligible = [];
    private RankingExperiment? experiment;
    private RankingMix mix = new();
    private MangaRecommendation[] live = [], trial = [];
    private string StorageKey => $"mh.rankings.{snapshot!.Account}";

    protected override Task OnInitializedAsync() => Load();

    private async Task Load()
    {
        loading = true;
        error = null;
        var previous = seed?.Key;
        snapshot = null;
        saved = [];
        try
        {
            admin = string.Equals((await Auth.GetCurrentUserAsync())?.Role, "admin", StringComparison.OrdinalIgnoreCase);
            if (!admin) return;
            snapshot = await Catalog.GetRankingSnapshotAsync();
            if (snapshot == null) { error = "Could not load the catalog."; return; }
            titles = snapshot.Titles.OrderBy(t => t.Title, StringComparer.OrdinalIgnoreCase).ToArray();
            lookup = titles.ToDictionary(t => t.Key);
            try
            {
                var json = await JS.InvokeAsync<string?>("localStorage.getItem", StorageKey);
                if (json != null) saved = JsonSerializer.Deserialize<Dictionary<string,List<string>>>(json) ?? [];
            }
            catch (Exception ex) when (ex is JSException or JsonException)
            {
                error = "Saved picks could not be loaded on this device.";
            }
            Choose(previous == null ? null : lookup.GetValueOrDefault(previous));
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            error = "Could not load the catalog. Refresh to try again.";
        }
        finally { loading = false; }
    }

    private Task<IEnumerable<RecommendationCandidate>> FindSeed(string? text, CancellationToken _) =>
        Task.FromResult(titles.Where(t => t.Title.Contains(text ?? "", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(t => saved.ContainsKey(t.Key)).ThenByDescending(t => t.OnShelf).Take(30));

    private Task<IEnumerable<RecommendationCandidate>> FindPick(string? text, CancellationToken _) =>
        Task.FromResult(titles.Where(t => (includeOwned || !t.OnShelf) && t.Key != seed?.Key && !picks.Contains(t.Key)
            && t.Title.Contains(text ?? "", StringComparison.OrdinalIgnoreCase)).Take(30));

    private void Choose(RecommendationCandidate? item)
    {
        seed = item;
        pickerVersion++;
        picks = item == null ? [] : (saved.GetValueOrDefault(item.Key) ?? [])
            .Where(k => k != null && k != item.Key && lookup.ContainsKey(k))
            .Distinct().Take(6).ToList();
        Rebuild();
    }

    private void Rebuild()
    {
        if (seed == null) return;
        var pool = includeOwned ? titles.Select(t => t with { OnShelf = false }).ToArray() : titles;
        experiment = new(seed, pool, readable);
        live = experiment.Rank(new());
        SetMix(mix);
    }

    private void SetMix(RankingMix value)
    {
        fitMessage = null;
        mix = value;
        trial = experiment!.Rank(mix);
        eligible = experiment.Eligible(mix.Vector);
    }

    private double Agreement(MangaRecommendation[] rows) =>
        RankingExperiment.Agreement(rows.Select(x => x.Candidate.Key), picks);

    private async Task Fit()
    {
        fitting = true;
        try
        {
            await Task.Yield();
            if (seed == null || picks.Count == 0) return;
            SetMix(experiment!.BestFit(picks, mix));
            fitMessage = $"Best of trial and 726 mixes (10% steps): {Agreement(trial):P1} vs {Agreement(live):P1} live. Based on this title only.";
        }
        finally { fitting = false; }
    }

    private async Task Add(RecommendationCandidate? item)
    {
        if (item == null || picks.Count >= 6 || picks.Contains(item.Key)) return;
        picks.Add(item.Key);
        pickerVersion++;
        await Save();
    }

    private Task Move(int index, int offset)
    {
        (picks[index], picks[index + offset]) = (picks[index + offset], picks[index]);
        return Save();
    }

    private Task Remove(string key)
    {
        picks.Remove(key);
        return Save();
    }

    private async Task Save()
    {
        fitMessage = null;
        if (picks.Count == 0) saved.Remove(seed!.Key);
        else saved[seed!.Key] = picks;
        try { await JS.InvokeVoidAsync("localStorage.setItem", StorageKey, JsonSerializer.Serialize(saved)); }
        catch (JSException) { error = "Could not save picks on this device."; }
    }
}
