using System.Text.Json;
using MangaHub.Core.Services;
using Microsoft.JSInterop;

namespace MangaHub.Web.Pages;

public partial class Rankings
{
    private bool admin, fitting, includeOwned, loading = true, readable = true;
    private bool playing, completedOnly, publishing, confirming;
    private RankingGame? game;
    private RankingRound? round;
    private RankingFit? fit;
    private readonly List<RankingVote> skipped = [];
    private List<RankingVote> votes = [];
    private HashSet<string> completed = [];
    private string? notice;
    private RankingMix Live => snapshot!.Policy.Mix;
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
        notice = null;
        confirming = playing = false;
        fit = null;
        votes = [];
        skipped.Clear();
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
            mix = Live;
            completed = snapshot.Completed.ToHashSet();
            completedOnly = completed.Count >= 3;
            game = new(titles);
            try
            {
                var json = await JS.InvokeAsync<string?>("localStorage.getItem", StorageKey);
                if (json != null) saved = JsonSerializer.Deserialize<Dictionary<string,List<string>>>(json) ?? [];
                var history = await JS.InvokeAsync<string?>("localStorage.getItem", StorageKey + ".votes");
                if (history != null)
                    votes = (JsonSerializer.Deserialize<List<RankingVote>>(history) ?? []).Where(v => v != null
                        && lookup.ContainsKey(v.Reference) && lookup.ContainsKey(v.Winner) && lookup.ContainsKey(v.Other)).ToList();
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
        live = experiment.Rank(Live);
        SetMix(mix);
    }

    private void SetMix(RankingMix value)
    {
        confirming = false;
        notice = null;
        fitMessage = null;
        mix = value;
        if (seed == null) return;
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

    private void StartGame()
    {
        playing = true;
        confirming = false;
        Next();
    }

    private void Next() => round = game!.Next(completedOnly ? completed : null, [..votes, ..skipped], Live);

    private async Task Vote(string? winner)
    {
        if (round == null || fitting) return;
        var (reference, left, right) = round;
        if (winner == null) skipped.Add(new(reference.Key, left.Key, right.Key));
        else votes.Add(new(reference.Key, winner, left.Key == winner ? right.Key : left.Key));
        Next();
        if (winner != null) await StoreVotes();
    }

    private async Task Undo()
    {
        var last = votes[^1];
        votes.RemoveAt(votes.Count - 1);
        round = new(lookup[last.Reference], lookup[last.Winner], lookup[last.Other]);
        await StoreVotes();
    }

    private async Task StoreVotes()
    {
        fit = null;
        try { await JS.InvokeVoidAsync("localStorage.setItem", StorageKey + ".votes", JsonSerializer.Serialize(votes)); }
        catch (JSException) { error = "Votes are only available until you reload this page."; }
    }

    private async Task Preview()
    {
        fitting = true;
        try
        {
            fit = await game!.FitAsync(votes, Live);
            playing = false;
            includeOwned = true;
            readable = false;
            mix = fit.Mix;
            Choose(lookup[votes[^1].Reference]);
        }
        finally { fitting = false; }
    }

    private async Task Publish()
    {
        if (!confirming || publishing || snapshot == null) return;
        publishing = true;
        error = null;
        try
        {
            var policy = await Catalog.PublishRankingAsync(new(snapshot.Policy.Revision, mix));
            if (policy == null) { error = "Rule not saved. Refresh to check for a newer live rule."; return; }
            snapshot = snapshot with { Policy = policy };
            mix = policy.Mix;
            fit = null;
            Rebuild();
            notice = "Shelf rule published. New recommendations will use these weights.";
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            error = "Publication could not be confirmed. Refresh to check the live rule.";
        }
        finally { publishing = confirming = false; }
    }
}
