using MangaHub.Core.Services;
using MangaHub.Web.API.DTOs;
using MangaHub.Web.API.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using MudBlazor;
using RecommendationTitle = MangaHub.Core.Dto.RecommendationTitle;

namespace MangaHub.Web.Components.Catalog;

public partial class CatalogAddModal
{
    [Inject] private CatalogApiService CatalogApi { get; set; } = default!;
    [Inject] private MetadataApiService MetadataApi { get; set; } = default!;

    [Parameter] public bool Open { get; set; }
    [Parameter] public EventCallback<bool> OpenChanged { get; set; }
    [Parameter] public CatalogMangaResponse? Entry { get; set; }
    [Parameter] public RecommendationTitle? DiscoveryTitle { get; set; }
    [Parameter] public List<SeriesResponse> LocalSeries { get; set; } = [];
    [Parameter] public EventCallback<CatalogMangaResponse> OnSaved { get; set; }
    [Parameter] public EventCallback<CatalogMangaResponse> OnCreatedInBackground { get; set; }

    private string title = "";
    private string authors = "";
    private string category = "";
    private string description = "";
    private string coverUrl = "";
    private string metadataSource = "";
    private string myAnimeListId = "";
    private string openLibraryKey = "";
    private int? firstPublishYear;
    private string mediaType = "";
    private CatalogMediaFormat SelectedMediaFormat
    {
        get => CatalogMediaFormats.Parse(mediaType);
        set
        {
            if (value != CatalogMediaFormat.Imported) mediaType = CatalogMediaFormats.ToCode(value);
        }
    }

    private static string MediaFormatLabel(CatalogMediaFormat format) => format switch
    {
        CatalogMediaFormat.Unspecified => "Unspecified",
        CatalogMediaFormat.LightNovel => "Light novel",
        CatalogMediaFormat.OneShot => "One-shot",
        _ => format.ToString()
    };
    private string publishingStatus = "";
    private int? chapterCount;
    private int? volumeCount;
    private string mangaDexId = "";
    private string fallbackReaderUrl = "";
    private string readerPreference = "mangahub";
    private string mangaUpdatesId = "";
    private string localSeriesIdText = "";
    private string message = "";
    private Severity messageSeverity = Severity.Info;
    private string metadataMessage = "";
    private Severity metadataSeverity = Severity.Info;
    private bool isSearchingMetadata;
    private bool isMatchingMangaDex;
    private bool isLoadingMangaDexMetadata;
    private bool isLoadingMangaUpdatesMetadata;
    private bool isSaving;
    private MangaEntryRequest? readerConfirmationRequest;
    private int metadataSearchVersion;
    private CancellationTokenSource? metadataSearch;
    private int metadataSelectionVersion;
    private List<MetadataResult> metadataResults = [];
    private Guid? loadedEntryId;
    private bool wasOpen;
    private bool IsEditMode => Entry is not null;

    protected override void OnParametersSet()
    {
        if (!Open)
        {
            wasOpen = false;
            return;
        }

        if (Entry is { } entry && (!wasOpen || loadedEntryId != entry.Id))
        {
            LoadEntry(entry);
        }
        else if (Entry is null && (!wasOpen || loadedEntryId is not null))
        {
            Reset();
            if (DiscoveryTitle is { } found)
            {
                title = found.Title;
                authors = found.Authors;
                category = found.Category;
                description = found.Description;
                coverUrl = found.CoverUrl;
                metadataSource = "mangadex";
                firstPublishYear = found.Year;
                publishingStatus = found.Status;
                mediaType = found.Format;
                mangaDexId = found.MangaDexId;
                myAnimeListId = found.MyAnimeListId;
                mangaUpdatesId = found.MangaUpdatesId;
            }
        }

        wasOpen = true;
    }

    private async Task SearchMetadata(string query)
    {
        var searchVersion = ++metadataSearchVersion;
        metadataSearch?.Cancel();
        if (string.IsNullOrWhiteSpace(query))
        {
            isSearchingMetadata = false;
            metadataResults = [];
            metadataSeverity = Severity.Info;
            metadataMessage = "Start typing a title to search metadata.";
            return;
        }

        using var search = new CancellationTokenSource();
        metadataSearch = search;
        isSearchingMetadata = true;
        metadataResults = [];
        try
        {
            await MetadataApi.StreamSearchAsync(query, results =>
            {
                if (searchVersion != metadataSearchVersion || search.IsCancellationRequested) return;
                metadataResults = results;
                _ = InvokeAsync(StateHasChanged);
            }, search.Token);
            if (searchVersion != metadataSearchVersion)
            {
                return;
            }

            metadataSeverity = metadataResults.Count == 0 ? Severity.Warning : Severity.Success;
            metadataMessage = metadataResults.Count == 0
                ? "No metadata matches found."
                : $"Found {metadataResults.Count} metadata matches.";
        }
        catch (OperationCanceledException) when (search.IsCancellationRequested) { }
        catch
        {
            if (searchVersion != metadataSearchVersion)
            {
                return;
            }

            metadataSeverity = Severity.Error;
            metadataMessage = "Metadata search failed.";
        }
        finally
        {
            if (ReferenceEquals(metadataSearch, search)) metadataSearch = null;
            if (searchVersion == metadataSearchVersion)
            {
                isSearchingMetadata = false;
            }
        }
    }

    private async Task ApplyMetadata(MetadataResult item)
    {
        metadataSearch?.Cancel();
        var selectionVersion = metadataSelectionVersion + 1;
        await ApplyMetadataAndMatchAsync(item);
        if (selectionVersion != metadataSelectionVersion) return;

        var dexId = mangaDexId;
        var updatesId = mangaUpdatesId;
        try
        {
            if (!string.IsNullOrWhiteSpace(dexId)
                && (string.IsNullOrWhiteSpace(description) || string.IsNullOrWhiteSpace(category) || firstPublishYear is null))
            {
                var details = await MetadataApi.GetMangaDexMetadataAsync(dexId);
                if (selectionVersion != metadataSelectionVersion) return;
                if (details is not null && mangaDexId == dexId) FillBlankMetadata(details with { CoverUrl = "" });
            }

            if (!string.IsNullOrWhiteSpace(updatesId)
                && (string.IsNullOrWhiteSpace(mediaType) || string.IsNullOrWhiteSpace(publishingStatus) || firstPublishYear is null))
            {
                var details = await MetadataApi.GetMangaUpdatesMetadataAsync(updatesId);
                if (selectionVersion != metadataSelectionVersion) return;
                if (details is not null && mangaUpdatesId == updatesId) FillBlankMetadata(details);
            }
        }
        catch (HttpRequestException)
        {
            // The selected metadata remains usable if optional enrichment fails.
        }
    }

    private async Task ApplyMetadataAndMatchAsync(MetadataResult item)
    {
        var selectionVersion = ++metadataSelectionVersion;
        title = item.Title;
        authors = item.Authors;
        category = item.Category;
        description = item.Description;
        coverUrl = item.CoverUrl;
        metadataSource = item.Source;
        myAnimeListId = item.MyAnimeListId;
        openLibraryKey = item.OpenLibraryKey;
        firstPublishYear = item.FirstPublishYear;
        mediaType = item.MediaType;
        publishingStatus = item.PublishingStatus;
        chapterCount = item.ChapterCount;
        volumeCount = item.VolumeCount;
        // A selected suggestion represents a different catalog candidate. Do not retain
        // source IDs from the previous candidate while its follow-up lookups complete.
        mangaDexId = FirstNonEmpty(item.MangaDexId, item.Source == "mangadex" ? item.SourceId : "");
        mangaUpdatesId = FirstNonEmpty(item.MangaUpdatesId, item.Source == "mangaupdates" ? item.SourceId : "");
        metadataResults = [];
        metadataMessage = "";
        if (string.IsNullOrWhiteSpace(mangaUpdatesId))
        {
            await MatchMangaUpdatesAsync(selectionVersion);
        }

        if (!string.IsNullOrWhiteSpace(mangaDexId) || selectionVersion != metadataSelectionVersion)
        {
            messageSeverity = Severity.Success;
            message = $"Filled the form from {item.Title}.";
            return;
        }

        isMatchingMangaDex = true;
        messageSeverity = Severity.Info;
        message = "Looking for the matching MangaDex title...";
        try
        {
            var match = string.Equals(item.Source, "myanimelist", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(item.MyAnimeListId)
                ? await MetadataApi.FindMangaDexMatchAsync(item.MyAnimeListId, item.Title)
                : await MetadataApi.FindMangaDexTitleMatchAsync(item.Title);
            if (selectionVersion != metadataSelectionVersion)
            {
                return;
            }

            if (match is null)
            {
                messageSeverity = Severity.Success;
                message = $"Filled the form from {item.Title}. No MangaDex match was found.";
                return;
            }

            mangaDexId = match.Id;
            messageSeverity = Severity.Success;
            message = $"Filled the form from {item.Title} and linked MangaDex: {match.Title}.";
        }
        catch
        {
            messageSeverity = Severity.Warning;
            message = $"Filled the form from {item.Title}, but MangaDex could not be checked.";
        }
        finally
        {
            if (selectionVersion == metadataSelectionVersion)
            {
                isMatchingMangaDex = false;
            }
        }
    }

    private Task Save() => SaveAsync(allowUnverifiedReader: false);

    private Task ConfirmAddWithoutReader() =>
        SaveAsync(allowUnverifiedReader: readerConfirmationRequest == BuildRequest());

    private async Task SaveAsync(bool allowUnverifiedReader)
    {
        if (isSaving)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            messageSeverity = Severity.Warning;
            message = "Title is required.";
            return;
        }

        if ((readerPreference == "external" || readerPreference == "hybrid")
            && !IsHttpUrl(fallbackReaderUrl))
        {
            messageSeverity = Severity.Warning;
            message = "External and hybrid reading modes need a valid fallback reader URL.";
            return;
        }

        var request = BuildRequest();
        readerConfirmationRequest = null;
        if (!IsEditMode)
        {
            if (IsHttpUrl(request.FallbackReaderUrl) || allowUnverifiedReader)
            {
                await OpenChanged.InvokeAsync(false);
                _ = CompleteBackgroundCreateAsync(request, allowUnverifiedReader);
                return;
            }

            isSaving = true;
            messageSeverity = Severity.Info;
            message = "Checking chapter availability...";
            try
            {
                var result = await CatalogApi.CreateCatalogMangaAsync(request);
                if (result.Value is { } saved)
                {
                    await OpenChanged.InvokeAsync(false);
                    await OnCreatedInBackground.InvokeAsync(saved);
                }
                else
                {
                    if (result.StatusCode == 412) readerConfirmationRequest = request;
                    messageSeverity = result.StatusCode == 412 ? Severity.Warning : Severity.Error;
                    message = result.Error;
                }
            }
            catch (HttpRequestException)
            {
                messageSeverity = Severity.Error;
                message = "Could not reach MangaHub to verify this title. Try again.";
            }
            finally { isSaving = false; }
            return;
        }

        isSaving = true;
        messageSeverity = Severity.Info;
        message = "Saving catalog manga...";
        try
        {
            var result = await CatalogApi.UpdateCatalogMangaAsync(Entry!.Id, request);
            var saved = result.Value;
            if (saved is null)
            {
                messageSeverity = Severity.Error;
                message = $"Catalog save failed ({result.StatusCode}): {result.Error}";
                return;
            }

            messageSeverity = Severity.Success;
            message = $"Saved {saved.Title}.";
            await OnSaved.InvokeAsync(saved);
            Reset();
            await OpenChanged.InvokeAsync(false);
        }
        finally
        {
            isSaving = false;
        }
    }

    private async Task CompleteBackgroundCreateAsync(MangaEntryRequest request, bool allowUnverifiedReader)
    {
        try
        {
            var result = await CatalogApi.CreateCatalogMangaAsync(request, allowUnverifiedReader);
            if (result.Value is { } saved)
            {
                await OnCreatedInBackground.InvokeAsync(saved);
                return;
            }
        }
        catch
        {
            // Expected registration failures are recorded by the API in Admin Issues.
        }
    }

    private MangaEntryRequest BuildRequest()
    {
        var localSeriesId = Guid.TryParse(localSeriesIdText, out var parsed) ? parsed : (Guid?)null;
        return new MangaEntryRequest(
            title,
            authors,
            category,
            description,
            coverUrl,
            openLibraryKey,
            firstPublishYear,
            "",
            mangaDexId,
            localSeriesId,
            "",
            metadataSource,
            myAnimeListId,
            mediaType,
            publishingStatus,
            chapterCount,
            volumeCount,
            mangaUpdatesId,
            fallbackReaderUrl,
            readerPreference);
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
        readerConfirmationRequest = null;
        title = "";
        authors = "";
        category = "";
        description = "";
        coverUrl = "";
        metadataSource = "";
        myAnimeListId = "";
        openLibraryKey = "";
        firstPublishYear = null;
        mediaType = "";
        publishingStatus = "";
        chapterCount = null;
        volumeCount = null;
        mangaDexId = "";
        fallbackReaderUrl = "";
        readerPreference = "mangahub";
        mangaUpdatesId = "";
        localSeriesIdText = "";
        message = "";
        metadataMessage = "";
        metadataSearchVersion++;
        metadataSelectionVersion++;
        isMatchingMangaDex = false;
        isSaving = false;
        metadataResults = [];
        loadedEntryId = null;
    }

    private void LoadEntry(CatalogMangaResponse entry)
    {
        loadedEntryId = entry.Id;
        title = entry.Title;
        authors = entry.Authors;
        category = entry.Category;
        description = entry.Description;
        coverUrl = entry.CoverUrl;
        metadataSource = entry.MetadataSource;
        myAnimeListId = entry.MyAnimeListId;
        openLibraryKey = entry.OpenLibraryKey;
        firstPublishYear = entry.FirstPublishYear;
        mediaType = entry.MediaType;
        publishingStatus = entry.PublishingStatus;
        chapterCount = entry.ChapterCount;
        volumeCount = entry.VolumeCount;
        mangaDexId = entry.MangaDexId;
        fallbackReaderUrl = entry.FallbackReaderUrl;
        readerPreference = entry.ReaderPreference;
        mangaUpdatesId = entry.MangaUpdatesId;
        localSeriesIdText = entry.LocalSeriesId?.ToString() ?? "";
        message = "";
        metadataMessage = "";
        metadataResults = [];
        metadataSearchVersion++;
        metadataSelectionVersion++;
    }

    private async Task MatchMangaUpdatesAsync(int? selectionVersion = null)
    {
        try
        {
            var match = await MetadataApi.FindMangaUpdatesMatchAsync(title, mediaType, firstPublishYear);
            if (match is not null && (!selectionVersion.HasValue || selectionVersion == metadataSelectionVersion))
            {
                mangaUpdatesId = match.Id;
                messageSeverity = Severity.Success;
                message = $"Filled the form from {title} and linked MangaUpdates: {match.Title}.";
            }
        }
        catch
        {
            // The server repeats this lookup when saving, so a transient preview failure is harmless.
        }
    }

    private async Task LoadMangaDexMetadata(FocusEventArgs _)
    {
        var input = mangaDexId.Trim();
        if (string.IsNullOrWhiteSpace(input) || isLoadingMangaDexMetadata)
        {
            return;
        }

        if (!Guid.TryParse(input, out var id))
        {
            if (!Uri.TryCreate(input, UriKind.Absolute, out var url)
                || url.Scheme is not ("https" or "http")
                || url.Host is not ("mangadex.org" or "www.mangadex.org")
                || url.Segments.Length < 3
                || url.Segments[1] != "title/"
                || !Guid.TryParse(url.Segments[2].TrimEnd('/'), out id))
            {
                messageSeverity = Severity.Warning;
                message = "Enter a MangaDex title URL or UUID.";
                return;
            }
        }

        var requestedId = id.ToString();
        mangaDexId = requestedId;
        isLoadingMangaDexMetadata = true;
        messageSeverity = Severity.Info;
        message = "Loading metadata from MangaDex...";
        try
        {
            var metadata = await MetadataApi.GetMangaDexMetadataAsync(requestedId);
            if (metadata is null)
            {
                messageSeverity = Severity.Warning;
                message = "MangaDex could not find that ID. Your form values were not changed.";
                return;
            }

            FillBlankMetadata(metadata);
            mangaDexId = metadata.SourceId;
            if (string.IsNullOrWhiteSpace(mangaUpdatesId))
            {
                await MatchMangaUpdatesAsync();
            }

            messageSeverity = Severity.Success;
            message = $"Filled available fields from MangaDex: {metadata.Title}.";
        }
        catch
        {
            messageSeverity = Severity.Warning;
            message = "MangaDex metadata could not be loaded. Your form values were not changed.";
        }
        finally
        {
            isLoadingMangaDexMetadata = false;
        }
    }

    private async Task LoadMangaUpdatesMetadata(FocusEventArgs _)
    {
        var requestedId = mangaUpdatesId.Trim();
        if (string.IsNullOrWhiteSpace(requestedId) || isLoadingMangaUpdatesMetadata)
        {
            return;
        }

        isLoadingMangaUpdatesMetadata = true;
        messageSeverity = Severity.Info;
        message = "Loading metadata from MangaUpdates...";
        try
        {
            var metadata = await MetadataApi.GetMangaUpdatesMetadataAsync(requestedId);
            if (metadata is null)
            {
                messageSeverity = Severity.Warning;
                message = "MangaUpdates could not find that ID. Your form values were not changed.";
                return;
            }

            FillBlankMetadata(metadata);
            mangaUpdatesId = metadata.SourceId;
            if (string.IsNullOrWhiteSpace(mangaDexId))
            {
                await MatchMangaDexByTitleAsync();
            }

            messageSeverity = Severity.Success;
            message = $"Filled available fields from MangaUpdates: {metadata.Title}.";
        }
        catch
        {
            messageSeverity = Severity.Warning;
            message = "MangaUpdates metadata could not be loaded. Your form values were not changed.";
        }
        finally
        {
            isLoadingMangaUpdatesMetadata = false;
        }
    }

    private void FillBlankMetadata(MetadataResult item)
    {
        title = FirstNonEmpty(title, item.Title);
        authors = FirstNonEmpty(authors, item.Authors);
        category = FirstNonEmpty(category, item.Category);
        description = FirstNonEmpty(description, item.Description);
        coverUrl = FirstNonEmpty(coverUrl, item.CoverUrl);
        metadataSource = FirstNonEmpty(metadataSource, item.Source);
        myAnimeListId = FirstNonEmpty(myAnimeListId, item.MyAnimeListId);
        openLibraryKey = FirstNonEmpty(openLibraryKey, item.OpenLibraryKey);
        mediaType = FirstNonEmpty(mediaType, item.MediaType);
        publishingStatus = FirstNonEmpty(publishingStatus, item.PublishingStatus);
        firstPublishYear ??= item.FirstPublishYear;
        chapterCount ??= item.ChapterCount;
        volumeCount ??= item.VolumeCount;
    }

    private async Task MatchMangaDexByTitleAsync(int? selectionVersion = null)
    {
        if (string.IsNullOrWhiteSpace(title)) return;

        try
        {
            var match = await MetadataApi.FindMangaDexTitleMatchAsync(title);
            if (match is not null && (!selectionVersion.HasValue || selectionVersion == metadataSelectionVersion))
            {
                mangaDexId = match.Id;
            }
        }
        catch
        {
            // A later save can still use a manually entered MangaDex ID.
        }
    }

    private static string FirstNonEmpty(string currentValue, string sourceValue) =>
        string.IsNullOrWhiteSpace(currentValue) ? sourceValue.Trim() : currentValue;


    private static List<string> GetAlternateTitles(MetadataResult item) => (item.AlternateTitles ?? [])
        .Where(title => !string.IsNullOrWhiteSpace(title) && !string.Equals(title, item.Title, StringComparison.OrdinalIgnoreCase))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Take(4)
        .ToList();

    private static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
