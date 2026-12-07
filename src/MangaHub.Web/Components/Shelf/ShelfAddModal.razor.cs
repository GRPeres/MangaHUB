using MangaHub.Web.API.DTOs;
using MangaHub.Web.API.Services;
using Microsoft.AspNetCore.Components;
using MudBlazor;
using RecommendationTitle = MangaHub.Core.Dto.RecommendationTitle;

namespace MangaHub.Web.Components.Shelf;

public partial class ShelfAddModal
{
    [Inject] private CatalogApiService CatalogApi { get; set; } = default!;
    [Inject] private ShelfApiService ShelfApi { get; set; } = default!;

    [Parameter] public bool Open { get; set; }
    [Parameter] public EventCallback<bool> OpenChanged { get; set; }
    [Parameter] public EventCallback OnSaved { get; set; }
    [Parameter] public string InitialReadingStatus { get; set; } = "planned";

    private string catalogQuery = "";
    private string catalogMessage = "";
    private Severity catalogSeverity = Severity.Info;
    private List<CatalogMangaResponse> catalogResults = [];
    private RecommendationTitle? selectedCatalogManga;
    private bool browseAll;
    private bool ShowRecommendations => !browseAll && string.IsNullOrWhiteSpace(catalogQuery);
    private int shelfWizardStep = 1;
    private bool IsDoneStatus => string.Equals(readingStatus, "done", StringComparison.OrdinalIgnoreCase);
    private string SuggestedStatusLabel => NormalizeReadingStatus(InitialReadingStatus) switch
    {
        "reading" => "Reading",
        "done" => "Done",
        "paused" => "On hiatus",
        "dropped" => "Dropped",
        _ => "Planned"
    };
    private string readingStatus = "planned";
    private string currentChapter = "";
    private int? score;
    private string category = "";
    private string summary = "";
    private string notes = "";
    private bool isSearchingCatalog;
    private bool isSaving;
    private bool readableOnly = true;
    private bool wasOpen;
    private int catalogSearchVersion;
    private List<CatalogMangaResponse> AvailableCatalogResults => catalogResults
        .Where(item => !item.IsInMyShelf)
        .ToList();

    protected override void OnParametersSet()
    {
        if (Open && !wasOpen)
        {
            Reset();
            readingStatus = NormalizeReadingStatus(InitialReadingStatus);
        }
        wasOpen = Open;

    }

    private async Task SearchCatalog(string query)
    {
        var searchVersion = ++catalogSearchVersion;
        if (!Open || (!browseAll && string.IsNullOrWhiteSpace(query)))
        {
            catalogMessage = "";
            isSearchingCatalog = false;
            return;
        }
        isSearchingCatalog = true;
        catalogSeverity = Severity.Info;
        catalogMessage = string.IsNullOrWhiteSpace(query) ? "Showing all catalog manga..." : "Searching catalog...";
        try
        {
            var results = await CatalogApi.GetCatalogAsync(query, readableOnly: readableOnly);
            if (searchVersion != catalogSearchVersion)
            {
                return;
            }

            catalogResults = results;
            var availableCount = AvailableCatalogResults.Count;
            catalogSeverity = availableCount == 0 ? Severity.Info : Severity.Success;
            catalogMessage = availableCount == 0
                ? catalogResults.Count == 0
                    ? "No catalog manga matched your search."
                    : "All matching catalog manga are already in your shelf."
                : $"Found {availableCount} manga you can add.";
        }
        finally
        {
            if (searchVersion == catalogSearchVersion)
            {
                isSearchingCatalog = false;
            }
        }
    }

    private void SelectCatalogManga(CatalogMangaResponse item) =>
        SelectRecommendation(new(item.Id.ToString(), item.Title, item.Authors, item.Category, item.CoverUrl));

    private void SelectRecommendation(RecommendationTitle item)
    {
        selectedCatalogManga = item;
        shelfWizardStep = 2;
        catalogMessage = "";
        readingStatus = NormalizeReadingStatus(InitialReadingStatus);
        currentChapter = "";
        score = null;
        category = "";
        summary = "";
        notes = "";
    }

    private void BackToCatalog()
    {
        shelfWizardStep = 1;
        selectedCatalogManga = null;
        catalogMessage = "";
    }

    private async Task AddSelectedToShelf()
    {
        if (isSaving)
        {
            return;
        }

        if (selectedCatalogManga is null)
        {
            catalogSeverity = Severity.Warning;
            catalogMessage = "Choose a manga first.";
            shelfWizardStep = 1;
            return;
        }

        var request = new AddToShelfRequest(
            Guid.Parse(selectedCatalogManga.Key),
            readingStatus,
            readingStatus == "planned" ? "" : currentChapter,
            IsDoneStatus ? score : null,
            IsDoneStatus ? category : "",
            IsDoneStatus ? summary : "",
            notes);

        isSaving = true;
        catalogSeverity = Severity.Info;
        catalogMessage = "Adding manga to your shelf...";
        try
        {
            var created = await ShelfApi.AddToShelfAsync(request);
            catalogSeverity = created is null ? Severity.Error : Severity.Success;
            catalogMessage = created is null ? "Could not add manga to your shelf." : $"Added {created.Title} to your shelf.";
            if (created is not null)
            {
                Reset();
                await OnSaved.InvokeAsync();
                await Close();
            }
        }
        finally
        {
            isSaving = false;
        }
    }

    private async Task ChangeReadableFilter(bool value)
    {
        readableOnly = value;
        await SearchCatalog(catalogQuery);
    }

    private async Task ToggleBrowseAsync()
    {
        browseAll = !browseAll;
        await SearchCatalog(catalogQuery);
    }

    private async Task Close()
    {
        if (isSaving)
        {
            return;
        }

        Reset();
        await OpenChanged.InvokeAsync(false);
    }

    private void Reset()
    {
        catalogQuery = "";
        catalogResults = [];
        browseAll = false;
        shelfWizardStep = 1;
        selectedCatalogManga = null;
        catalogMessage = "";
        readingStatus = NormalizeReadingStatus(InitialReadingStatus);
        currentChapter = "";
        score = null;
        category = "";
        summary = "";
        notes = "";
        isSaving = false;
        isSearchingCatalog = false;
        catalogSearchVersion++;
    }

    private static string NormalizeReadingStatus(string? status) => status?.Trim().ToLowerInvariant() switch
    {
        "reading" or "done" or "paused" or "planned" or "dropped" => status.Trim().ToLowerInvariant(),
        _ => "planned"
    };
}
