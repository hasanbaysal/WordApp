using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WordApp.Data;
using WordApp.Models;

namespace WordApp.Services
{
    public interface IAiBatchQueue
    {
        void EnqueueJob(int jobId);
        bool CancelJob(int jobId);
        bool IsJobRunning(int jobId);
    }

    public class AiBatchWorkerService : BackgroundService, IAiBatchQueue
    {
        private readonly Channel<int> _channel = Channel.CreateUnbounded<int>();
        private readonly ConcurrentDictionary<int, CancellationTokenSource> _activeJobTokens = new();
        private readonly IServiceProvider _serviceProvider;
        private readonly ILogger<AiBatchWorkerService> _logger;

        private const int MaxParallelRequests = 2;

        public AiBatchWorkerService(
            IServiceProvider serviceProvider,
            ILogger<AiBatchWorkerService> logger)
        {
            _serviceProvider = serviceProvider;
            _logger = logger;
        }

        public void EnqueueJob(int jobId)
        {
            _channel.Writer.TryWrite(jobId);
        }

        public bool CancelJob(int jobId)
        {
            if (_activeJobTokens.TryGetValue(jobId, out var cts))
            {
                try
                {
                    cts.Cancel();
                    return true;
                }
                catch (ObjectDisposedException)
                {
                    return false;
                }
            }
            return false;
        }

        public bool IsJobRunning(int jobId) => _activeJobTokens.ContainsKey(jobId);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("AI Batch Worker Service started.");

            // Resume any Pending / Running jobs after restart
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                using var scope = _serviceProvider.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var incompleteJobIds = await db.AiBatchJobs
                    .Where(j => j.Status == AiBatchJobStatus.Pending || j.Status == AiBatchJobStatus.Running)
                    .OrderBy(j => j.CreatedAt)
                    .Select(j => j.Id)
                    .ToListAsync(stoppingToken);

                foreach (var jobId in incompleteJobIds)
                {
                    _logger.LogInformation("Re-enqueuing incomplete AI batch job #{JobId} after startup.", jobId);
                    _channel.Writer.TryWrite(jobId);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not inspect pending AI batch jobs on startup.");
            }

            await foreach (var jobId in _channel.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await ProcessJobAsync(jobId, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Unhandled exception while processing AI batch job #{JobId}.", jobId);
                    await MarkJobFailedAsync(jobId, ex.Message);
                }
            }

            _logger.LogInformation("AI Batch Worker Service stopped.");
        }

        private async Task ProcessJobAsync(int jobId, CancellationToken appStoppingToken)
        {
            using var jobCts = CancellationTokenSource.CreateLinkedTokenSource(appStoppingToken);
            if (!_activeJobTokens.TryAdd(jobId, jobCts))
            {
                return; // Already running
            }

            try
            {
                AiRuntimeSettings runtimeSettings;
                List<int> pendingItemIds;
                bool overwriteExisting;
                string modelToUse;

                using (var initScope = _serviceProvider.CreateScope())
                {
                    var db = initScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                    var settingsService = initScope.ServiceProvider.GetRequiredService<IAiSettingsService>();

                    var job = await db.AiBatchJobs
                        .Include(j => j.Items)
                        .FirstOrDefaultAsync(j => j.Id == jobId, appStoppingToken);

                    if (job == null || job.Status == AiBatchJobStatus.Cancelled || job.Status == AiBatchJobStatus.Completed)
                    {
                        return;
                    }

                    runtimeSettings = await settingsService.GetSettingsAsync(appStoppingToken);
                    if (!runtimeSettings.HasApiKey)
                    {
                        job.Status = AiBatchJobStatus.Failed;
                        job.ErrorMessage = "DeepSeek API anahtarı bulunamadı. AI Stüdyo sayfasından API anahtarınızı ekleyin.";
                        job.CompletedAt = DateTime.UtcNow;
                        await db.SaveChangesAsync(appStoppingToken);
                        return;
                    }

                    // Reset any items stuck in Processing from a previous crash back to Pending
                    foreach (var stuck in job.Items.Where(i => i.Status == AiBatchItemStatus.Processing))
                    {
                        stuck.Status = AiBatchItemStatus.Pending;
                    }

                    job.Status = AiBatchJobStatus.Running;
                    job.StartedAt ??= DateTime.UtcNow;
                    job.ErrorMessage = null;
                    await db.SaveChangesAsync(appStoppingToken);

                    overwriteExisting = job.OverwriteExisting;
                    modelToUse = string.IsNullOrWhiteSpace(job.Model) ? runtimeSettings.NoteModel : job.Model;
                    pendingItemIds = job.Items
                        .Where(i => i.Status == AiBatchItemStatus.Pending)
                        .OrderBy(i => i.Id)
                        .Select(i => i.Id)
                        .ToList();
                }

                var semaphore = new SemaphoreSlim(MaxParallelRequests);
                var dbLock = new SemaphoreSlim(1, 1);
                var tasks = new List<Task>();

                foreach (var itemId in pendingItemIds)
                {
                    if (jobCts.Token.IsCancellationRequested)
                        break;

                    try
                    {
                        await semaphore.WaitAsync(jobCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    tasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            await ProcessSingleItemAsync(
                                jobId,
                                itemId,
                                runtimeSettings.ApiKey,
                                modelToUse,
                                runtimeSettings.SystemPrompt,
                                overwriteExisting,
                                dbLock,
                                jobCts.Token);
                        }
                        catch (OperationCanceledException) when (jobCts.Token.IsCancellationRequested)
                        {
                            // Normal cancellation
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Unexpected error in AI batch item #{ItemId} (job #{JobId}).", itemId, jobId);
                        }
                        finally
                        {
                            semaphore.Release();
                        }
                    }, CancellationToken.None));
                }

                try
                {
                    await Task.WhenAll(tasks);
                }
                catch (OperationCanceledException)
                {
                    // Expected on user cancel or app shutdown
                }

                // Finalize job status
                using var finalScope = _serviceProvider.CreateScope();
                var finalDb = finalScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var finalJob = await finalDb.AiBatchJobs
                    .Include(j => j.Items)
                    .FirstOrDefaultAsync(j => j.Id == jobId, CancellationToken.None);

                if (finalJob != null)
                {
                    RecalculateCounters(finalJob);
                    finalJob.CurrentWord = null;

                    if (jobCts.Token.IsCancellationRequested && !appStoppingToken.IsCancellationRequested)
                    {
                        finalJob.Status = AiBatchJobStatus.Cancelled;
                        finalJob.CompletedAt = DateTime.UtcNow;
                    }
                    else if (!appStoppingToken.IsCancellationRequested)
                    {
                        finalJob.Status = finalJob.FailedCount > 0
                            ? AiBatchJobStatus.CompletedWithErrors
                            : AiBatchJobStatus.Completed;
                        finalJob.CompletedAt = DateTime.UtcNow;
                    }

                    await finalDb.SaveChangesAsync(CancellationToken.None);
                    _logger.LogInformation(
                        "AI batch job #{JobId} finished with status {Status} (Succeeded: {Ok}, Failed: {Fail}, Skipped: {Skip}).",
                        jobId, finalJob.Status, finalJob.SucceededCount, finalJob.FailedCount, finalJob.SkippedCount);
                }
            }
            finally
            {
                _activeJobTokens.TryRemove(jobId, out _);
            }
        }

        private async Task ProcessSingleItemAsync(
            int jobId,
            int itemId,
            string apiKey,
            string model,
            string systemPrompt,
            bool overwriteExisting,
            SemaphoreSlim dbLock,
            CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
                return;

            string wordText;
            int wordId;
            bool shouldSkip = false;

            await dbLock.WaitAsync(cancellationToken);
            try
            {
                using var scope = _serviceProvider.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var item = await db.AiBatchJobItems.FindAsync(new object[] { itemId }, cancellationToken);
                var job = await db.AiBatchJobs.FindAsync(new object[] { jobId }, cancellationToken);

                if (item == null || job == null || item.Status != AiBatchItemStatus.Pending)
                    return;

                var word = await db.Words.FindAsync(new object[] { item.WordId }, cancellationToken);
                if (word == null)
                {
                    item.Status = AiBatchItemStatus.Skipped;
                    item.ErrorMessage = "Kelime veritabanında bulunamadı (silinmiş olabilir).";
                    item.ProcessedAt = DateTime.UtcNow;
                    await db.SaveChangesAsync(cancellationToken);
                    await UpdateJobCountersLockedAsync(db, jobId, null, cancellationToken);
                    return;
                }

                wordId = word.Id;
                wordText = word.Word;

                if (!overwriteExisting && !string.IsNullOrWhiteSpace(word.Notes))
                {
                    shouldSkip = true;
                    item.Status = AiBatchItemStatus.Skipped;
                    item.ProcessedAt = DateTime.UtcNow;
                    await db.SaveChangesAsync(cancellationToken);
                    await UpdateJobCountersLockedAsync(db, jobId, null, cancellationToken);
                }
                else
                {
                    item.Status = AiBatchItemStatus.Processing;
                    job.CurrentWord = wordText;
                    await db.SaveChangesAsync(cancellationToken);
                }
            }
            finally
            {
                dbLock.Release();
            }

            if (shouldSkip) return;

            DeepSeekChatResult aiResult;
            try
            {
                using var itemTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                itemTimeoutCts.CancelAfter(TimeSpan.FromMinutes(4));

                using var aiScope = _serviceProvider.CreateScope();
                var deepSeek = aiScope.ServiceProvider.GetRequiredService<IDeepSeekService>();
                aiResult = await deepSeek.GenerateWordNoteAsync(wordText, systemPrompt, apiKey, model, itemTimeoutCts.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Revert item to Pending on explicit cancel / shutdown
                await dbLock.WaitAsync(CancellationToken.None);
                try
                {
                    using var revertScope = _serviceProvider.CreateScope();
                    var db = revertScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                    var item = await db.AiBatchJobItems.FindAsync(new object[] { itemId }, CancellationToken.None);
                    if (item != null && item.Status == AiBatchItemStatus.Processing)
                    {
                        item.Status = AiBatchItemStatus.Pending;
                        await db.SaveChangesAsync(CancellationToken.None);
                    }
                }
                finally
                {
                    dbLock.Release();
                }
                throw;
            }
            catch (OperationCanceledException)
            {
                aiResult = new DeepSeekChatResult
                {
                    Success = false,
                    ErrorMessage = "Kelime işlemi 4 dakikalık zaman aşımına uğradı (tekrar denenebilir)."
                };
            }
            catch (Exception ex)
            {
                aiResult = new DeepSeekChatResult
                {
                    Success = false,
                    ErrorMessage = $"Beklenmeyen hata: {ex.Message}"
                };
            }

            await dbLock.WaitAsync(CancellationToken.None);
            try
            {
                using var saveScope = _serviceProvider.CreateScope();
                var db = saveScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var item = await db.AiBatchJobItems.FindAsync(new object[] { itemId }, CancellationToken.None);

                if (item != null)
                {
                    if (aiResult.Success)
                    {
                        var word = await db.Words.FindAsync(new object[] { wordId }, CancellationToken.None);
                        if (word != null)
                        {
                            word.Notes = aiResult.Content;
                            item.Status = AiBatchItemStatus.Completed;
                            item.ErrorMessage = null;
                        }
                        else
                        {
                            item.Status = AiBatchItemStatus.Skipped;
                            item.ErrorMessage = "Kelime kaydedilirken bulunamadı.";
                        }
                    }
                    else
                    {
                        item.Status = AiBatchItemStatus.Failed;
                        item.ErrorMessage = aiResult.ErrorMessage ?? "Bilinmeyen hata.";
                    }

                    item.ProcessedAt = DateTime.UtcNow;
                    await db.SaveChangesAsync(CancellationToken.None);
                    await UpdateJobCountersLockedAsync(db, jobId, wordText, CancellationToken.None);
                }
            }
            finally
            {
                dbLock.Release();
            }
        }

        private static async Task UpdateJobCountersLockedAsync(
            ApplicationDbContext db,
            int jobId,
            string? lastWord,
            CancellationToken cancellationToken)
        {
            var job = await db.AiBatchJobs
                .Include(j => j.Items)
                .FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken);

            if (job == null) return;
            RecalculateCounters(job);
            if (!string.IsNullOrEmpty(lastWord))
            {
                var stillProcessing = job.Items.FirstOrDefault(i => i.Status == AiBatchItemStatus.Processing);
                job.CurrentWord = stillProcessing?.WordText ?? lastWord;
            }
            await db.SaveChangesAsync(cancellationToken);
        }

        private static void RecalculateCounters(AiBatchJob job)
        {
            job.TotalCount = job.Items.Count;
            job.SucceededCount = job.Items.Count(i => i.Status == AiBatchItemStatus.Completed);
            job.FailedCount = job.Items.Count(i => i.Status == AiBatchItemStatus.Failed);
            job.SkippedCount = job.Items.Count(i => i.Status == AiBatchItemStatus.Skipped);
            job.ProcessedCount = job.SucceededCount + job.FailedCount + job.SkippedCount;
        }

        private async Task MarkJobFailedAsync(int jobId, string errorMessage)
        {
            try
            {
                using var scope = _serviceProvider.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var job = await db.AiBatchJobs
                    .Include(j => j.Items)
                    .FirstOrDefaultAsync(j => j.Id == jobId);
                if (job != null)
                {
                    foreach (var stuck in job.Items.Where(i => i.Status == AiBatchItemStatus.Processing))
                    {
                        stuck.Status = AiBatchItemStatus.Pending;
                    }
                    RecalculateCounters(job);
                    job.Status = AiBatchJobStatus.Failed;
                    job.CurrentWord = null;
                    job.ErrorMessage = errorMessage;
                    job.CompletedAt = DateTime.UtcNow;
                    await db.SaveChangesAsync();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to mark job #{JobId} as failed.", jobId);
            }
        }
    }
}
