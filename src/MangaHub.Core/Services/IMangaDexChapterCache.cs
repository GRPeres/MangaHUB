using MangaHub.Core.Sources;

namespace MangaHub.Core.Services;

public interface IMangaDexChapterCache
{
    void EnsureArchiveAvailable() { }

    bool IsStaging(string mangaDexId, string chapterId, string imageQuality) => false;

    bool OwnsStaging(string mangaDexId, string chapterId, string imageQuality,
        IProgress<ReaderPreparationProgress>? progress) => false;

    Task<ArchivePage?> ReadStagedPageAsync(string mangaDexId, string chapterId, int index,
        CancellationToken cancellationToken, string imageQuality = "original") =>
        Task.FromResult<ArchivePage?>(null);

    Task<MangaDexCachedChapter> EnsureCachedAsync(
        string mangaDexId,
        string chapterId,
        IReadOnlyList<MangaPage> pages,
        CancellationToken cancellationToken,
        IProgress<ReaderPreparationProgress>? progress = null,
        string imageQuality = "original");

    Task DeleteAsync(string mangaDexId, string chapterId, CancellationToken cancellationToken, string imageQuality = "original");

    Task<bool> ArchiveAsync(string mangaDexId, string chapterId, CancellationToken cancellationToken, string imageQuality = "original");

    Task<MangaDexCachedChapter> CreateDataSaverFromOriginalAsync(string mangaDexId, string chapterId, CancellationToken cancellationToken);

    Task<bool> RestoreArchivedAsync(string mangaDexId, string chapterId, CancellationToken cancellationToken, string imageQuality = "original");
}

public sealed record MangaDexCachedChapter(string RelativePath, int PageCount, string FileHash, bool WasCached);
public sealed record ReaderPreparationProgress(string Stage, int Progress, int CompletedPages = 0, int TotalPages = 0);
