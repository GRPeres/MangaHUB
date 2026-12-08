namespace MangaHub.Core.Models;

public sealed class MangaEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? CreatedByUserId { get; set; }
    public required string Title { get; set; }
    public string Authors { get; set; } = "";
    public string Category { get; set; } = "";
    public string Description { get; set; } = "";
    public byte[]? RecommendationEmbedding { get; set; }
    public string? RecommendationEmbeddingModel { get; set; }
    public string? RecommendationEmbeddingFingerprint { get; set; }
    public string CoverUrl { get; set; } = "";
    public string MetadataSource { get; set; } = "";
    public string MyAnimeListId { get; set; } = "";
    public string OpenLibraryKey { get; set; } = "";
    public int? FirstPublishYear { get; set; }
    public string MediaType { get; set; } = "";
    public string? MediaTypeCode { get; private set; }
    public MediaType? CatalogMediaType { get; set; }
    public string PublishingStatus { get; set; } = "";
    public bool PublishingHiatusOverride { get; set; }
    public string PublishingHiatusSource { get; set; } = "";
    public string PublishingCompletionSource { get; set; } = "";
    public decimal? CitedExternalChapter { get; set; }
    public string CitedExternalLanguage { get; set; } = "";
    public string CitedExternalSource { get; set; } = "";
    public DateTimeOffset? CitedExternalCheckedAt { get; set; }
    public int? ChapterCount { get; set; }
    public int? VolumeCount { get; set; }
    public string FallbackReaderUrl { get; set; } = "";
    public decimal? ExternalReaderLatestChapter { get; set; }
    public DateTimeOffset? ExternalReaderLatestChapterObservedAt { get; set; }
    public string ReaderPreference { get; set; } = global::MangaHub.Core.Models.ReaderPreference.MangaHub;
    public string MangaDexId { get; set; } = "";
    public decimal? MangaDexLatestChapter { get; set; }
    public DateTimeOffset? MangaDexLatestChapterPublishedAt { get; set; }
    public double? MangaDexReleaseIntervalDays { get; set; }
    public int MangaDexReleaseIntervalSamples { get; set; }
    public DateTimeOffset? MangaDexLatestChapterObservedAt { get; set; }
    public DateTimeOffset? MangaDexNonHiatusSince { get; set; }
    public DateTimeOffset? MangaDexLastSyncedAt { get; set; }
    public decimal? MangaDexLastPrefetchedChapter { get; set; }
    public DateTimeOffset? MangaDexLastPrefetchedAt { get; set; }
    public DateTimeOffset? MangaDexLastBackfilledAt { get; set; }
    public DateTimeOffset? MangaDexLastMatchAttemptAt { get; set; }
    public string MangaUpdatesId { get; set; } = "";
    public decimal? MangaUpdatesLatestChapter { get; set; }
    public string MangaUpdatesStatus { get; set; } = "";
    public bool? MangaUpdatesCompleted { get; set; }
    public DateTimeOffset? MangaUpdatesLastSyncedAt { get; set; }
    public DateTimeOffset? MangaUpdatesLastMatchAttemptAt { get; set; }
    public Guid? LocalSeriesId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
