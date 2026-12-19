namespace MangaHub.Core.Dto;

public sealed record AuthRequest(string Username, string Password, string Email = "");
public sealed record UserResponse(Guid Id, string Username, string Role, string PreferredLanguage, string SessionToken, string Email = "", bool HasPassword = true, bool HasGoogleSignIn = false, bool IsEmailVerified = false, string PendingEmail = "", bool UsageAnalyticsEnabled = false, bool AutoDeleteReadNotifications = true);
public sealed record ForgotPasswordRequest(string Email);
public sealed record ResetPasswordRequest(string Token, string NewPassword);
public sealed record UpdateAccountRequest(string Email, string CurrentPassword = "", string NewPassword = "");
public sealed record UserAdminResponse(Guid Id, string Username, string Role, DateTimeOffset CreatedAt);
public sealed record UpdateUserRoleRequest(string Role);
public sealed record OneTimeTestAccountCredentialsResponse(string Username, string Password, string Role, DateTimeOffset ExpiresAt);
public sealed record UpdatePreferredLanguageRequest(string PreferredLanguage);
public sealed record UpdateUsageAnalyticsRequest(bool Enabled);
public sealed record UpdateNotificationPreferencesRequest(bool AutoDeleteReadNotifications);
public sealed record UsageTelemetryRequest(string EventType, Guid? MangaEntryId = null, Guid? ChapterId = null, string SessionId = "", string IdempotencyKey = "", int? DurationSeconds = null);
public sealed record UsageDailySummaryResponse(DateOnly Date, int ReaderSeconds, int ChaptersCompleted, int MangaStarted, int MangaCompleted, int ShelfChanges, int CatalogChanges, int Searches, int NotificationOpens, int SignIns);
public sealed record UsageDashboardResponse(List<UsageDailySummaryResponse> Days, int ActiveDays, int CurrentStreak, List<string> TopMangaIds);
public sealed record MangaNotificationResponse(Guid Id, Guid MangaEntryId, string Type, decimal ChapterNumber, string Language, string Title, string Body, DateTimeOffset CreatedAt, DateTimeOffset? ReadAt);
public sealed record WebPushSubscriptionRequest(string Endpoint, string P256dh, string Auth, string DeviceLabel = "");
public sealed record WebPushSubscriptionResponse(Guid Id, string DeviceLabel, DateTimeOffset UpdatedAt);
public sealed record DiagnosticResult(bool Success, string Message);
public sealed record ArchiveRecoveryTestResponse(bool Success, string Message, string Title = "", string ChapterNumber = "");
public sealed record CreateAdminIssueReportRequest(string Kind, string SubjectType, Guid SubjectId, string Reason, string Note = "");
public sealed record AdminIssueReportStateResponse(Guid IssueId, bool HasMyOpenReport, int ReportCount, string Status);
public sealed record AdminIssueListItemResponse(Guid Id, string Kind, string SubjectType, Guid SubjectId, string Status, string Priority, string Title, string CoverUrl, int ReportCount, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, string ReviewState = "action_required", DateTimeOffset? SnoozedUntil = null, DateTimeOffset? LastCheckedAt = null, string Diagnosis = "");
public sealed record AdminIssueReportResponse(Guid Id, string Reason, string Note, string SnapshotValue, DateTimeOffset CreatedAt);
public sealed record DuplicateCatalogMangaResponse(Guid Id, string Title, string CoverUrl, string MyAnimeListId, string MangaDexId, string MangaUpdatesId, string OpenLibraryKey, DateTimeOffset CreatedAt);
public sealed record AdminIssueDetailsResponse(Guid Id, string Kind, string SubjectType, Guid SubjectId, string Status, string Priority, string Title, string CoverUrl, string MetadataJson, string FallbackReaderUrl, string MyAnimeListId, string MangaDexId, string MangaUpdatesId, string ResolutionNote, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, List<AdminIssueReportResponse> Reports, List<DuplicateCatalogMangaResponse>? DuplicateCatalogEntries = null);
public sealed record ResolveAdminIssueRequest(string FallbackReaderUrl, string ResolutionNote = "");
public sealed record RecordExternalReaderCoverageRequest(decimal LatestChapter, string ResolutionNote = "");
public sealed record ResolveCoverImageIssueRequest(string CoverUrl, string ResolutionNote = "");
public sealed record DismissAdminIssueRequest(string ResolutionNote = "");
public sealed record BatchIssueReviewRequest(Guid[] IssueIds, string Action, int Days = 30);
public sealed record IssueHealthResponse(int Actionable, int InReview, int AutoResolvedLastSevenDays, DateTimeOffset? OldestOpenAt);
public sealed record MergeDuplicateCatalogIssueRequest(Guid KeepMangaEntryId);
public sealed record ReintegrateIssueWithMetadataRequest(
    string MyAnimeListId,
    string Title,
    string Authors,
    string CoverUrl,
    int? FirstPublishYear,
    string Category,
    string Description,
    string MediaType,
    string PublishingStatus,
    int? ChapterCount,
    int? VolumeCount);
public sealed record IssueMetadataReintegrationResponse(bool MetadataAssigned, bool ReaderRestored, string Message, string MangaDexId = "", string MangaDexTitle = "");
public sealed record OperationsOverviewResponse(int CatalogCount, int MangaDexLinkedCount, int MangaUpdatesLinkedCount, int CachedChapterCount, long CacheBytes, int ActiveCachedChapterCount, long ActiveCacheBytes, int ArchivedChapterCount, long ArchivedCacheBytes, DateTimeOffset? LastMangaDexSyncAt, DateTimeOffset? LastMangaUpdatesSyncAt, DateTimeOffset? LastLibraryScanAt, int StaleMangaDexCount, int StaleMangaUpdatesCount, List<MaintenanceJobResponse> RecentJobs, int OriginalCachedChapterCount, long OriginalCacheBytes, int DataSaverCachedChapterCount, long DataSaverCacheBytes, int ReclaimableActiveChapterCount, long ReclaimableActiveBytes, int ArchiveRestoreCountLast30Days, int ArchiveRedownloadCountLast30Days);
public sealed record ArchiveOverviewResponse(
    int ActiveChapterCount,
    long ActiveBytes,
    int ArchivedChapterCount,
    long ArchivedBytes,
    int ReadingProtectedMangaCount,
    int ReadingProtectedChapterCount,
    long ReadingProtectedBytes,
    int GracePeriodMangaCount,
    int GracePeriodChapterCount,
    long GracePeriodBytes,
    int ReadyToArchiveMangaCount,
    int ReadyToArchiveChapterCount,
    long ReadyToArchiveBytes,
    int UnmanagedActiveChapterCount,
    long UnmanagedActiveBytes,
    int GraceDays,
    int ArchiveRestoreCountLast30Days,
    int ArchiveRedownloadCountLast30Days,
    List<ArchiveMangaRetentionResponse> Manga);
public sealed record ArchiveMangaRetentionResponse(
    string MangaDexId,
    string Title,
    int ActiveChapterCount,
    long ActiveBytes,
    int ReadingProtectedChapterCount,
    int GracePeriodChapterCount,
    int ReadyToArchiveChapterCount,
    int UnmanagedActiveChapterCount,
    string? ReaderProtectionDetail,
    int ArchivedChapterCount,
    long ArchivedBytes);
public sealed record MaintenanceJobResponse(Guid Id, string Type, string Trigger, string Status, DateTimeOffset RequestedAt, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt, string Error);
public sealed record QueueMaintenanceJobRequest(string Type);
public sealed record SeriesResponse(Guid Id, string Title, string Description, string CoverUrl, string Status, string Source, string ExternalId);
public sealed record ChapterResponse(Guid Id, Guid SeriesId, string ChapterNumber, string Title, int PageCount);
public sealed record ProgressRequest(Guid SeriesId, Guid ChapterId, int Page);
public sealed record ProgressResponse(Guid SeriesId, Guid ChapterId, int Page);
public sealed record OpenLibraryResult(string Key, string Title, string Authors, string CoverUrl, int? FirstPublishYear, string Category, string Description, List<string>? AlternateTitles = null);
public sealed record MetadataResult(
    string Source,
    string SourceId,
    string Title,
    string Authors,
    string CoverUrl,
    int? FirstPublishYear,
    string Category,
    string Description,
    string MediaType,
    string PublishingStatus,
    int? ChapterCount,
    int? VolumeCount,
    string OpenLibraryKey,
    string MyAnimeListId,
    List<string>? AlternateTitles = null,
    string MangaDexId = "",
    string MangaUpdatesId = "",
    string[]? LinkedSources = null);
public sealed record MangaEntryRequest(
    string Title,
    string Authors,
    string Category,
    string Description,
    string CoverUrl,
    string OpenLibraryKey,
    int? FirstPublishYear,
    string ReadingStatus,
    string MangaDexId,
    Guid? LocalSeriesId,
    string Notes,
    string MetadataSource = "",
    string MyAnimeListId = "",
    string MediaType = "",
    string PublishingStatus = "",
    int? ChapterCount = null,
    int? VolumeCount = null,
    string MangaUpdatesId = "",
    string FallbackReaderUrl = "",
    string ReaderPreference = "mangahub",
    decimal? MangaDexPreferredLanguageLatestChapter = null);
public sealed record MangaEntryResponse(
    Guid Id,
    string Title,
    string Authors,
    string CatalogCategory,
    string Description,
    string CoverUrl,
    string OpenLibraryKey,
    int? FirstPublishYear,
    string MetadataSource,
    string MyAnimeListId,
    string MediaType,
    string PublishingStatus,
    int? ChapterCount,
    int? VolumeCount,
    string ReadingStatus,
    string MangaDexId,
    decimal? MangaDexLatestChapter,
    DateTimeOffset? MangaDexLastSyncedAt,
    string MangaUpdatesId,
    decimal? MangaUpdatesLatestChapter,
    string MangaUpdatesStatus,
    bool? MangaUpdatesCompleted,
    DateTimeOffset? MangaUpdatesLastSyncedAt,
    Guid? LocalSeriesId,
    string CurrentChapter,
    int? Score,
    string Category,
    string Summary,
    string Notes,
    string FallbackReaderUrl,
    string ReaderPreference = "mangahub",
    decimal? MangaDexPreferredLanguageLatestChapter = null,
    bool IsRead = false,
    bool IsManualReleaseCheckDue = false,
    DateTimeOffset? LastExternalReaderVerifiedAt = null,
    string ExternalReaderLatestChapter = "",
    string CurrentChapterLanguage = "",
    bool CurrentChapterIsPreferredLanguage = false)
{
    public int? TranslatableBacklog { get; init; }
}

public sealed record ExternalReaderCheckInResponse(
    Guid MangaEntryId,
    string Title,
    string CurrentChapter,
    string ExternalReaderLatestChapter,
    string FallbackReaderUrl,
    DateTimeOffset OpenedAt,
    bool CanReportExternalReaderLink = false);

public sealed record ExternalReaderProgressRequest(string CurrentChapter, string? LatestChapter = null);

public sealed record ShelfSectionSummaryResponse(
    int Updates,
    int NewReleases,
    int Untracked,
    int Planned,
    int Reading,
    int Paused,
    int Done,
    int Dropped,
    int All);

public sealed record HomeDashboardMangaResponse(
    Guid Id,
    string Title,
    string CoverUrl,
    string ReadingStatus,
    string CurrentChapter,
    int? Score,
    string Category,
    string Summary,
    string Notes,
    string MediaType,
    int? FirstPublishYear,
    decimal? MangaDexPreferredLanguageLatestChapter,
    bool IsRead,
    string MangaDexId = "",
    string ExternalReaderLatestChapter = "",
    DateTimeOffset? LastExternalReaderVerifiedAt = null,
    bool CurrentChapterIsPreferredLanguage = false);

public sealed record HomeDashboardResponse(
    HomeDashboardMangaResponse? ContinueReading,
    int NewReleaseCount,
    List<HomeDashboardMangaResponse> NewReleases,
    int PlannedCount,
    List<HomeDashboardMangaResponse> Recommendations,
    List<HomeDashboardMangaResponse> PendingRatings);

public sealed record CatalogMangaResponse(
    Guid Id,
    string Title,
    string Authors,
    string Category,
    string Description,
    string CoverUrl,
    string OpenLibraryKey,
    int? FirstPublishYear,
    string MetadataSource,
    string MyAnimeListId,
    string MediaType,
    string PublishingStatus,
    int? ChapterCount,
    int? VolumeCount,
    string MangaDexId,
    decimal? MangaDexLatestChapter,
    DateTimeOffset? MangaDexLastSyncedAt,
    string MangaUpdatesId,
    decimal? MangaUpdatesLatestChapter,
    string MangaUpdatesStatus,
    bool? MangaUpdatesCompleted,
    DateTimeOffset? MangaUpdatesLastSyncedAt,
    Guid? LocalSeriesId,
    int CachedChapterCount,
    bool IsInMyShelf,
    string FallbackReaderUrl,
    string ReaderPreference = "mangahub",
    decimal? MangaDexPreferredLanguageLatestChapter = null);
public sealed record AddToShelfRequest(
    Guid MangaEntryId,
    string ReadingStatus,
    string CurrentChapter,
    int? Score,
    string Category,
    string Summary,
    string Notes);
public sealed record ShelfImportRequest(string CsvText, bool CreateMissingCatalogEntries, Dictionary<string, string>? ColumnMappings = null);
public sealed record ShelfImportResponse(int Imported, int CreatedCatalogEntries, int UpdatedShelfEntries, int Skipped, List<string> Messages);
public sealed record ReaderLaunchResponse(string ReaderUrl, string CurrentChapter, int PageCount)
{
    [System.Text.Json.Serialization.JsonIgnore] public Guid CachedChapterId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool RequiresTranslation { get; init; }
}
public sealed record ReaderChapterMatch(string RequestedChapter, string MatchedChapter, string Language);
public sealed record ReaderChapterJump(string CurrentChapter, string NextChapter, string Language, List<string> AlternativeLanguages);
public sealed record ReaderPreparationStatus(
    Guid JobId,
    string Stage,
    int Progress,
    int CompletedPages,
    int TotalPages,
    bool IsComplete,
    bool IsFailed,
    string Error,
    ReaderLaunchResponse? Launch,
    List<string>? AvailableLanguages = null,
    bool IsSeriesComplete = false,
    ReaderChapterMatch? ChapterMatch = null,
    ReaderChapterJump? ChapterJump = null,
    bool IsMangaDexUnavailable = false,
    string FallbackReaderUrl = "",
    bool OpenExternalReader = false,
    string? TranslationOffer = null,
    bool TranslationPending = false);
public sealed record CachedMangaDexChapterResponse(Guid Id, string ChapterNumber, string Language, string Title, int PageCount, DateTimeOffset CachedAt, bool IsManual);
public sealed record MangaDexCacheResponse(string MangaDexId, List<CachedMangaDexChapterResponse> Chapters);
public sealed record MangaDexLanguagesResponse(string MangaDexId, List<string> Languages);
public sealed record CacheMangaDexChapterRequest(string ChapterNumber, string Language = "en");
public sealed record UpdateCachedMangaDexChapterRequest(string ChapterNumber, string Language, string Title);
