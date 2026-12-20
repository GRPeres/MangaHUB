using System.Collections.Concurrent;
using MangaHub.Core.Dto;
using MangaHub.Core.Services;
using MangaHub.Infrastructure.RemoteJobs;

namespace MangaHub.Api.Services;

public sealed class ReaderPreparationService(
    IServiceScopeFactory scopeFactory,
    RemoteJobPriorityContext priorityContext,
    ILogger<ReaderPreparationService> logger)
{
    private readonly ConcurrentDictionary<Guid, ReaderPreparationJob> jobs = new();
    private readonly ConcurrentDictionary<ReaderPrefetchKey, ReaderPrefetchOperation> activePrefetches = new();

    public ReaderPreparationStatus Start(
        Guid userId,
        Guid entryId,
        Guid? afterCachedChapterId,
        Guid? beforeCachedChapterId,
        string language,
        bool allowLanguageFallback,
        bool allowChapterJump,
        string? requestedChapter = null,
        string imageQuality = "original")
    {
        RemoveExpiredJobs();

        var jobId = Guid.NewGuid();
        var status = new ReaderPreparationStatus(jobId, "Waiting to prepare the chapter", 0, 0, 0, false, false, "", null);
        jobs[jobId] = new ReaderPreparationJob(userId, DateTimeOffset.UtcNow, status);

        if (afterCachedChapterId is not null
            && activePrefetches.TryGetValue(CreatePrefetchKey(userId, entryId, afterCachedChapterId.Value, language, imageQuality), out var prefetch))
        {
            _ = Task.Run(() => ContinueFromPrefetchAsync(
                jobId,
                userId,
                entryId,
                afterCachedChapterId,
                beforeCachedChapterId,
                language,
                allowLanguageFallback,
                allowChapterJump,
                requestedChapter,
                imageQuality,
                prefetch));
        }
        else
        {
            _ = Task.Run(() => PrepareAsync(
                jobId,
                userId,
                entryId,
                afterCachedChapterId,
                beforeCachedChapterId,
                language,
                allowLanguageFallback,
                allowChapterJump,
                requestedChapter,
                imageQuality,
                RemoteJobPriority.UserBlocking));
        }
        return status;
    }

    public ReaderPreparationStatus? Get(Guid jobId, Guid userId) =>
        jobs.TryGetValue(jobId, out var job) && job.UserId == userId ? job.Status : null;

    public void PrefetchNext(Guid userId, Guid entryId, Guid afterCachedChapterId, string language, string imageQuality = "original")
    {
        var key = CreatePrefetchKey(userId, entryId, afterCachedChapterId, language, imageQuality);
        var prefetch = new ReaderPrefetchOperation();
        if (!activePrefetches.TryAdd(key, prefetch))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            using var priorityScope = priorityContext.Push(RemoteJobPriority.ReaderAhead);
            try
            {
                using var scope = scopeFactory.CreateScope();
                var reader = scope.ServiceProvider.GetRequiredService<ReaderService>();
                var progress = new CallbackProgress(prefetch.Report);
                var beta = scope.ServiceProvider.GetService<ReaderTranslations>();
                BetaSettings? settings = null;
                if (beta?.Configured == true)
                {
                    try { settings = await beta.Settings(userId, CancellationToken.None); }
                    catch (Exception ex) { logger.LogWarning(ex, "Translation settings unavailable during prefetch."); }
                }
                if (settings is not { Enabled: true, Available: true, PreferredLanguages: { } preferred })
                {
                    await reader.PrefetchNextMangaDexChapterAsync(userId, entryId, afterCachedChapterId,
                        language, imageQuality, CancellationToken.None, progress, _ => prefetch.MarkPlayable());
                    return;
                }
                Task<ReaderLaunchResponse?> Prepare(string languages, bool fallback) =>
                    reader.PrepareMangaDexChapterAsync(userId, entryId, afterCachedChapterId, null, languages,
                        fallback, false, CancellationToken.None, progress, updateReadingProgress: false,
                        imageQuality: imageQuality, onPlayable: _ => prefetch.MarkPlayable(), nativeOnly: true);
                try { await Prepare(preferred, false); }
                catch (ReaderService.MangaDexLanguageFallbackRequiredException missing)
                {
                    var source = missing.Languages.FirstOrDefault(l => Repositories.ExtractionRepository.Engines(l).Length > 0);
                    if (source != null && await beta!.CanWarm(CancellationToken.None)
                        && await Prepare(source, true) is { } launch)
                        scope.ServiceProvider.GetRequiredService<TranslationPrefetchQueue>()
                            .Enqueue(new(userId, entryId, launch.CachedChapterId, TranslationPriority.Reading));
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Background prefetch failed for MangaDex entry {EntryId} after chapter {ChapterId}.", entryId, afterCachedChapterId);
            }
            finally
            {
                activePrefetches.TryRemove(key, out _);
                prefetch.Complete();
            }
        });
    }

    private async Task ContinueFromPrefetchAsync(
        Guid jobId,
        Guid userId,
        Guid entryId,
        Guid? afterCachedChapterId,
        Guid? beforeCachedChapterId,
        string language,
        bool allowLanguageFallback,
        bool allowChapterJump,
        string? requestedChapter,
        string imageQuality,
        ReaderPrefetchOperation prefetch)
    {
        while (!prefetch.Playable.IsCompleted)
        {
            var progress = prefetch.Progress;
            Update(jobId, status => status with
            {
                Stage = $"Preparing next chapter: {progress.Stage}",
                Progress = progress.Progress,
                CompletedPages = progress.CompletedPages,
                TotalPages = progress.TotalPages
            });
            await Task.WhenAny(prefetch.Playable, Task.Delay(200));
        }

        await prefetch.Playable;
        Update(jobId, status => status with
        {
            Stage = "Finalizing the prefetched chapter",
            Progress = Math.Max(status.Progress, 96)
        });
        await PrepareAsync(
            jobId,
            userId,
            entryId,
            afterCachedChapterId,
            beforeCachedChapterId,
            language,
            allowLanguageFallback,
            allowChapterJump,
            requestedChapter,
            imageQuality,
            RemoteJobPriority.UserBlocking);
    }

    private async Task PrepareAsync(
        Guid jobId,
        Guid userId,
        Guid entryId,
        Guid? afterCachedChapterId,
        Guid? beforeCachedChapterId,
        string language,
        bool allowLanguageFallback,
        bool allowChapterJump,
        string? requestedChapter,
        string imageQuality,
        RemoteJobPriority priority)
    {
        using var priorityScope = priorityContext.Push(priority);
        try
        {
            using var scope = scopeFactory.CreateScope();
            var reader = scope.ServiceProvider.GetRequiredService<ReaderService>();
            var progress = new CallbackProgress(value =>
                Update(jobId, status => status with
                {
                    Stage = value.Stage,
                    Progress = value.Progress,
                    CompletedPages = value.CompletedPages,
                    TotalPages = value.TotalPages
                }));

            Update(jobId, status => status with { Stage = "Finding a readable MangaDex chapter", Progress = 4 });
            var beta = scope.ServiceProvider.GetService<ReaderTranslations>();
            BetaSettings? settings = null;
            if (!allowLanguageFallback && beta?.Configured == true)
            {
                try { settings = await beta.Settings(userId, CancellationToken.None); }
                catch (Exception ex) { logger.LogWarning(ex,"Translation settings unavailable"); }
            }
            // A translated chapter's source is not a new account language preference.
            if (settings is { Available:true, Enabled:true, PreferredLanguages: { } preferred } && requestedChapter == null)
                language = preferred;
            ReaderLaunchResponse? launch;
            try
            {
                launch = await reader.PrepareMangaDexChapterAsync(
                    userId, entryId, afterCachedChapterId, beforeCachedChapterId, language,
                    allowLanguageFallback, allowChapterJump, CancellationToken.None, progress,
                    requestedChapter: requestedChapter, imageQuality: imageQuality,
                    onPlayable: playable => Update(jobId, status => status with { Launch = playable }),
                    nativeOnly: settings is { Available:true, Enabled:true },
                    translatePrevious: beforeCachedChapterId.HasValue && settings is { Available:true, Enabled:true });
                if (launch?.RequiresTranslation == true)
                {
                    Update(jobId,status=>status with { Stage="Preparing machine translation", TranslationPending=true });
                    launch = await beta!.Attach(userId,launch,settings!.Targets,CancellationToken.None);
                }
            }
            catch (ReaderService.MangaDexLanguageFallbackRequiredException missing) when (settings is { Available:true })
            {
                var source = missing.Languages.FirstOrDefault(l => Repositories.ExtractionRepository.Engines(l).Length > 0);
                if (source == null) throw;
                if (!settings.Enabled)
                {
                    if (await beta!.Offer(userId,CancellationToken.None))
                        Update(jobId, status => status with { TranslationOffer = settings.Targets[0] });
                    throw;
                }
                Update(jobId,status=>status with { Stage="Preparing machine translation", TranslationPending=true });
                launch = await reader.PrepareMangaDexChapterAsync(userId,entryId,afterCachedChapterId,beforeCachedChapterId,
                    source,true,allowChapterJump,CancellationToken.None,progress,requestedChapter:requestedChapter,
                    imageQuality:imageQuality,nativeOnly:true);
                if (launch == null) throw;
                launch = await beta!.Attach(userId,launch,settings.Targets,CancellationToken.None,
                    beforeCachedChapterId == null ? entryId : null);
            }

            if (launch is null)
            {
                var unavailableMessage = afterCachedChapterId is not null
                    ? "No later readable MangaDex chapter is available."
                    : beforeCachedChapterId is not null
                        ? "No earlier readable MangaDex chapter is available."
                        : "No readable MangaDex chapter is available.";
                Update(jobId, status => status with
                {
                    Stage = "No readable MangaDex chapter was found",
                    IsComplete = true,
                    IsFailed = true,
                    Error = unavailableMessage
                });
                return;
            }

            Update(jobId, status => status with
            {
                Stage = "Opening the local reader",
                Progress = 100,
                IsComplete = true,
                Launch = launch
            });
        }
        catch (ReaderService.MangaCompletedException)
        {
            Update(jobId, status => status with
            {
                Stage = "You have finished the manga",
                Progress = 100,
                IsComplete = true,
                Error = "You have read every chapter in this completed series.",
                IsSeriesComplete = true
            });
        }
        catch (ReaderService.NoNextMangaDexChapterException)
        {
            Update(jobId, status => status with
            {
                Stage = "No later readable MangaDex chapter was found",
                IsComplete = true,
                IsFailed = true,
                Error = "No later readable MangaDex chapter is available."
            });
        }
        catch (ReaderService.MangaDexUnavailableException)
        {
            using var unavailableScope = scopeFactory.CreateScope();
            var unavailableReader = unavailableScope.ServiceProvider.GetRequiredService<ReaderService>();
            var fallbackReaderUrl = await unavailableReader.MarkMangaDexUnavailableAsync(userId, entryId, CancellationToken.None);
            Update(jobId, status => status with
            {
                Stage = "MangaDex has no readable chapters",
                IsComplete = true,
                IsFailed = true,
                Error = "MangaDex has no readable chapters for this manga right now.",
                IsMangaDexUnavailable = true,
                FallbackReaderUrl = fallbackReaderUrl
            });
        }
        catch (ReaderService.MangaDexLanguageFallbackRequiredException ex)
        {
            using var languageScope = scopeFactory.CreateScope();
            var languageReader = languageScope.ServiceProvider.GetRequiredService<ReaderService>();
            var fallbackReaderUrl = await languageReader.ReportMangaDexLanguageCoverageAsync(userId, entryId, language, ex.Languages, CancellationToken.None);
            Update(jobId, status => status with
            {
                Stage = "A newer chapter is available in another language",
                IsComplete = true,
                IsFailed = true,
                Error = "No newer chapter is available in the selected language.",
                AvailableLanguages = ex.Languages,
                FallbackReaderUrl = fallbackReaderUrl
            });
        }
        catch (ReaderService.MangaDexClosestChapterConfirmationRequiredException ex)
        {
            Update(jobId, status => status with
            {
                Stage = "The closest MangaDex chapter needs confirmation",
                IsComplete = true,
                IsFailed = true,
                Error = "The recorded chapter could not be matched exactly.",
                ChapterMatch = ex.ChapterMatch
            });
        }
        catch (ReaderService.ExternalReaderRecommendedException ex)
        {
            Update(jobId, status => status with
            {
                Stage = "Opening the external reader",
                IsComplete = true,
                FallbackReaderUrl = ex.FallbackReaderUrl,
                OpenExternalReader = true
            });
        }
        catch (ReaderService.MangaDexChapterJumpConfirmationRequiredException ex)
        {
            Update(jobId, status => status with
            {
                Stage = "The available MangaDex chapter has a gap",
                IsComplete = true,
                IsFailed = true,
                Error = "There is a gap between these chapters.",
                ChapterJump = ex.ChapterJump
            });
        }
        catch (Exception)
        {
            Update(jobId, status => status with
            {
                Stage = "Chapter preparation failed",
                IsComplete = true,
                IsFailed = true,
                Error = "MangaHub could not prepare this chapter. Check the server log for details."
            });
        }
    }

    private void Update(Guid jobId, Func<ReaderPreparationStatus, ReaderPreparationStatus> update)
    {
        if (jobs.TryGetValue(jobId, out var job))
        {
            jobs[jobId] = job with { Status = update(job.Status) };
        }
    }

    private void RemoveExpiredJobs()
    {
        var expiration = DateTimeOffset.UtcNow.AddHours(-1);
        foreach (var item in jobs.Where(item => item.Value.CreatedAt < expiration))
        {
            jobs.TryRemove(item.Key, out _);
        }
    }

    private sealed record ReaderPreparationJob(Guid UserId, DateTimeOffset CreatedAt, ReaderPreparationStatus Status);
    private sealed record ReaderPrefetchKey(Guid UserId, Guid EntryId, Guid ChapterId, string Language, string ImageQuality);

    private sealed class ReaderPrefetchOperation
    {
        private ReaderPreparationProgress progress = new("Waiting to prepare the next chapter", 0);
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Playable => completion.Task;
        public ReaderPreparationProgress Progress => Volatile.Read(ref progress);

        public void Report(ReaderPreparationProgress value) => Volatile.Write(ref progress, value);
        public void MarkPlayable() => completion.TrySetResult();
        public void Complete() => MarkPlayable();
    }

    private static ReaderPrefetchKey CreatePrefetchKey(Guid userId, Guid entryId, Guid chapterId, string language, string imageQuality) =>
        new(userId, entryId, chapterId, NormalizeLanguage(language), NormalizeImageQuality(imageQuality));

    private static string NormalizeLanguage(string language) =>
        string.IsNullOrWhiteSpace(language) ? "en" : language.Trim().ToLowerInvariant();

    private static string NormalizeImageQuality(string imageQuality) =>
        string.Equals(imageQuality, "data-saver", StringComparison.OrdinalIgnoreCase) ? "data-saver" : "original";

    private sealed class CallbackProgress(Action<ReaderPreparationProgress> report) : IProgress<ReaderPreparationProgress>
    {
        public void Report(ReaderPreparationProgress value) => report(value);
    }
}
