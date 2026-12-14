using MangaHub.Core.Services;

namespace MangaHub.Core.Dto;

public sealed record RecommendationTitle(string Key, string Title, string Authors, string Category,
    string CoverUrl, string MangaDexId = "", string MyAnimeListId = "", string MangaUpdatesId = "",
    string Description = "", int? Year = null, string Format = "", string Status = "",
    RecommendationAvailability Availability = RecommendationAvailability.Unknown, string? Language = null,
    string[]? ReportedLanguages = null, int? ChapterCount = null);

public sealed record RecommendationPick(RecommendationTitle Title, RecommendationReason Reason,
    string? RelatedTitle, bool PossibleDuplicate, string? SharedInterest = null);

public sealed record RecommendationResponse(IReadOnlyList<RecommendationPick> Picks,
    IReadOnlyList<RecommendationSeedOption> Seeds, bool ReaderTasteAvailable = true,
    IReadOnlyList<string>? GenreOptions = null, IReadOnlyList<RecommendationPick>? WithoutVectors = null,
    bool? SeedHasVector = null);

public sealed record RecommendationSeedOption(Guid Id, string Title);
public sealed record CatalogTastePreference(bool Enabled);
