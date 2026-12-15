using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using WordApp.Data;
using WordApp.Models;
using WordApp.Services;

namespace WordApp.Controllers
{
    [Authorize]
    public class AiController : Controller
    {
        private readonly ApplicationDbContext _context;
        private readonly IAiSettingsService _settingsService;
        private readonly IDeepSeekService _deepSeekService;
        private readonly IAiBatchQueue _batchQueue;

        public AiController(
            ApplicationDbContext context,
            IAiSettingsService settingsService,
            IDeepSeekService deepSeekService,
            IAiBatchQueue batchQueue)
        {
            _context = context;
            _settingsService = settingsService;
            _deepSeekService = deepSeekService;
            _batchQueue = batchQueue;
        }

        // GET: /Ai
        public async Task<IActionResult> Index(CancellationToken cancellationToken)
        {
            var settings = await _settingsService.GetSettingsAsync(cancellationToken);
            ViewBag.AiSettings = settings;
            ViewBag.TotalWords = await _context.Words.CountAsync(cancellationToken);
            ViewBag.EmptyNotesWords = await _context.Words.CountAsync(w => w.Notes == null || w.Notes == "", cancellationToken);
            return View();
        }

        // POST: /Ai/SaveApiSettings
        [HttpPost]
        public async Task<IActionResult> SaveApiSettings(
            [FromForm] string? apiKey,
            [FromForm] bool clearApiKey,
            [FromForm] string? noteModel,
            [FromForm] string? gameModel,
            CancellationToken cancellationToken)
        {
            await _settingsService.SaveApiConfigAsync(apiKey, clearApiKey, noteModel, gameModel, cancellationToken);
            var updated = await _settingsService.GetSettingsAsync(cancellationToken);
            return Json(new
            {
                success = true,
                hasApiKey = updated.HasApiKey,
                maskedApiKey = updated.MaskedApiKey,
                apiKeySource = updated.ApiKeySource,
                noteModel = updated.NoteModel,
                gameModel = updated.GameModel,
                message = "DeepSeek API ayarları kaydedildi."
            });
        }

        // POST: /Ai/TestConnection
        [HttpPost]
        public async Task<IActionResult> TestConnection([FromForm] string? model, CancellationToken cancellationToken)
        {
            var settings = await _settingsService.GetSettingsAsync(cancellationToken);
            if (!settings.HasApiKey)
            {
                return Json(new { success = false, message = "Önce DeepSeek API anahtarınızı kaydedin." });
            }

            var targetModel = string.IsNullOrWhiteSpace(model) ? settings.GameModel : model.Trim();
            var (success, message) = await _deepSeekService.TestConnectionAsync(settings.ApiKey, targetModel, cancellationToken);
            return Json(new { success, message });
        }

        // POST: /Ai/SavePrompt
        [HttpPost]
        public async Task<IActionResult> SavePrompt([FromForm] string prompt, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(prompt))
            {
                return Json(new { success = false, message = "Prompt metni boş olamaz." });
            }

            await _settingsService.SaveSystemPromptAsync(prompt, cancellationToken);
            var settings = await _settingsService.GetSettingsAsync(cancellationToken);
            return Json(new
            {
                success = true,
                length = settings.SystemPrompt.Length,
                updatedAt = settings.PromptUpdatedAt,
                message = "Sistem promptu başarıyla kaydedildi."
            });
        }

        // POST: /Ai/UploadPromptFile
        [HttpPost]
        public async Task<IActionResult> UploadPromptFile(IFormFile? file, CancellationToken cancellationToken)
        {
            if (file == null || file.Length == 0)
            {
                return Json(new { success = false, message = "Lütfen geçerli bir .md veya .txt dosyası seçin." });
            }

            if (file.Length > 512 * 1024)
            {
                return Json(new { success = false, message = "Prompt dosyası 512 KB'den büyük olamaz." });
            }

            string content;
            using (var reader = new StreamReader(file.OpenReadStream(), Encoding.UTF8))
            {
                content = await reader.ReadToEndAsync(cancellationToken);
            }

            if (string.IsNullOrWhiteSpace(content))
            {
                return Json(new { success = false, message = "Yüklenen dosya boş." });
            }

            await _settingsService.SaveSystemPromptAsync(content, cancellationToken);
            var settings = await _settingsService.GetSettingsAsync(cancellationToken);
            return Json(new
            {
                success = true,
                prompt = settings.SystemPrompt,
                length = settings.SystemPrompt.Length,
                updatedAt = settings.PromptUpdatedAt,
                message = $"\"{file.FileName}\" yüklendi ve sistem promptu olarak kaydedildi."
            });
        }

        // POST: /Ai/ResetPrompt
        [HttpPost]
        public async Task<IActionResult> ResetPrompt(CancellationToken cancellationToken)
        {
            await _settingsService.ResetSystemPromptToDefaultAsync(cancellationToken);
            var settings = await _settingsService.GetSettingsAsync(cancellationToken);
            return Json(new
            {
                success = true,
                prompt = settings.SystemPrompt,
                length = settings.SystemPrompt.Length,
                updatedAt = settings.PromptUpdatedAt,
                message = "Varsayılan sistem promptu (promt.md) geri yüklendi."
            });
        }

        // GET: /Ai/PreviewBatch
        [HttpGet]
        public async Task<IActionResult> PreviewBatch(
            string? search,
            WordType? type,
            WordLevel? level,
            bool? isLearned,
            bool? dueOnly,
            bool? hasNotes = null,
            bool overwriteExisting = false,
            int? limit = null,
            CancellationToken cancellationToken = default)
        {
            var criteria = new WordFilterCriteria
            {
                Search = search,
                Type = type,
                Level = level,
                IsLearned = isLearned,
                DueOnly = dueOnly,
                HasNotes = hasNotes
            };

            var matched = await WordFilterHelper.QueryMatchingWordsAsync(_context, criteria, false, null, cancellationToken);
            var emptyCount = matched.Count(w => string.IsNullOrWhiteSpace(w.Notes));
            var targetList = overwriteExisting
                ? matched
                : matched.Where(w => string.IsNullOrWhiteSpace(w.Notes)).ToList();

            var totalTarget = targetList.Count;
            if (limit.HasValue && limit.Value > 0 && targetList.Count > limit.Value)
            {
                targetList = targetList.Take(limit.Value).ToList();
            }

            var settings = await _settingsService.GetSettingsAsync(cancellationToken);

            return Json(new
            {
                success = true,
                hasApiKey = settings.HasApiKey,
                noteModel = settings.NoteModel,
                filterSummary = WordFilterHelper.DescribeFilter(criteria, !overwriteExisting),
                matchedTotal = matched.Count,
                emptyNotesCount = emptyCount,
                targetTotal = totalTarget,
                willProcessCount = targetList.Count,
                sampleWords = targetList.Take(10).Select(w => w.Word).ToList()
            });
        }

        // POST: /Ai/StartBatch
        [HttpPost]
        public async Task<IActionResult> StartBatch(
            [FromForm] string? search,
            [FromForm] WordType? type,
            [FromForm] WordLevel? level,
            [FromForm] bool? isLearned,
            [FromForm] bool? dueOnly,
            [FromForm] bool? hasNotes = null,
            [FromForm] bool overwriteExisting = false,
            [FromForm] int? limit = null,
            [FromForm] string? model = null,
            CancellationToken cancellationToken = default)
        {
            var settings = await _settingsService.GetSettingsAsync(cancellationToken);
            if (!settings.HasApiKey)
            {
                return Json(new
                {
                    success = false,
                    message = "DeepSeek API anahtarı tanımlı değil. Lütfen AI Stüdyo sayfasından API anahtarınızı kaydedin."
                });
            }

            var criteria = new WordFilterCriteria
            {
                Search = search,
                Type = type,
                Level = level,
                IsLearned = isLearned,
                DueOnly = dueOnly,
                HasNotes = hasNotes
            };

            var matched = await WordFilterHelper.QueryMatchingWordsAsync(_context, criteria, false, null, cancellationToken);
            var targets = overwriteExisting
                ? matched
                : matched.Where(w => string.IsNullOrWhiteSpace(w.Notes)).ToList();

            if (limit.HasValue && limit.Value > 0)
            {
                targets = targets.Take(limit.Value).ToList();
            }

            if (targets.Count == 0)
            {
                return Json(new
                {
                    success = false,
                    message = overwriteExisting
                        ? "Seçilen filtrelere uyan hiç kelime bulunamadı."
                        : "Seçilen filtrelere uyan notu boş kelime bulunamadı. Mevcut notları yenilemek için 'Üzerine Yaz' seçeneğini işaretleyebilirsiniz."
                });
            }

            var chosenModel = string.IsNullOrWhiteSpace(model) ? settings.NoteModel : model.Trim();

            var job = new AiBatchJob
            {
                Status = AiBatchJobStatus.Pending,
                Model = chosenModel,
                FilterSummary = WordFilterHelper.DescribeFilter(criteria, !overwriteExisting),
                OverwriteExisting = overwriteExisting,
                TotalCount = targets.Count,
                CreatedAt = DateTime.UtcNow,
                Items = targets.Select(w => new AiBatchJobItem
                {
                    WordId = w.Id,
                    WordText = w.Word,
                    Status = AiBatchItemStatus.Pending
                }).ToList()
            };

            _context.AiBatchJobs.Add(job);
            await _context.SaveChangesAsync(cancellationToken);

            _batchQueue.EnqueueJob(job.Id);

            return Json(new
            {
                success = true,
                jobId = job.Id,
                totalCount = job.TotalCount,
                model = job.Model,
                message = $"{job.TotalCount} kelime için arka plan batch işlemi başlatıldı (#{job.Id})."
            });
        }

        // POST: /Ai/CancelBatch
        [HttpPost]
        public async Task<IActionResult> CancelBatch([FromForm] int jobId, CancellationToken cancellationToken)
        {
            var job = await _context.AiBatchJobs.FindAsync(new object[] { jobId }, cancellationToken);
            if (job == null)
                return Json(new { success = false, message = "Batch işi bulunamadı." });

            var signalled = _batchQueue.CancelJob(jobId);

            if (!signalled && (job.Status == AiBatchJobStatus.Pending || job.Status == AiBatchJobStatus.Running))
            {
                job.Status = AiBatchJobStatus.Cancelled;
                job.CompletedAt = DateTime.UtcNow;
                job.CurrentWord = null;
                await _context.SaveChangesAsync(cancellationToken);
            }

            return Json(new { success = true, message = $"Batch #{jobId} durduruluyor..." });
        }

        // POST: /Ai/RetryFailed
        [HttpPost]
        public async Task<IActionResult> RetryFailed([FromForm] int jobId, CancellationToken cancellationToken)
        {
            var settings = await _settingsService.GetSettingsAsync(cancellationToken);
            if (!settings.HasApiKey)
            {
                return Json(new { success = false, message = "DeepSeek API anahtarı tanımlı değil." });
            }

            var job = await _context.AiBatchJobs
                .Include(j => j.Items)
                .FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken);

            if (job == null)
                return Json(new { success = false, message = "Batch işi bulunamadı." });

            if (job.Status == AiBatchJobStatus.Running || job.Status == AiBatchJobStatus.Pending)
                return Json(new { success = false, message = "Bu işlem zaten çalışıyor." });

            var retryable = job.Items
                .Where(i => i.Status == AiBatchItemStatus.Failed
                         || i.Status == AiBatchItemStatus.Pending
                         || i.Status == AiBatchItemStatus.Processing)
                .ToList();

            if (retryable.Count == 0)
                return Json(new { success = false, message = "Tekrar denenecek hatalı veya bekleyen kelime yok." });

            foreach (var item in retryable)
            {
                item.Status = AiBatchItemStatus.Pending;
                item.ErrorMessage = null;
                item.ProcessedAt = null;
            }

            job.Status = AiBatchJobStatus.Pending;
            job.CompletedAt = null;
            job.CurrentWord = null;
            job.ErrorMessage = null;
            job.FailedCount = 0;
            job.ProcessedCount = job.Items.Count(i => i.Status == AiBatchItemStatus.Completed || i.Status == AiBatchItemStatus.Skipped);
            await _context.SaveChangesAsync(cancellationToken);

            _batchQueue.EnqueueJob(job.Id);

            return Json(new
            {
                success = true,
                message = $"{retryable.Count} kelime tekrar kuyruğa alındı (#{job.Id})."
            });
        }

        // POST: /Ai/DeleteBatch
        [HttpPost]
        public async Task<IActionResult> DeleteBatch([FromForm] int jobId, CancellationToken cancellationToken)
        {
            var job = await _context.AiBatchJobs.FindAsync(new object[] { jobId }, cancellationToken);
            if (job == null)
                return Json(new { success = false, message = "Batch işi bulunamadı." });

            if (job.Status == AiBatchJobStatus.Running || job.Status == AiBatchJobStatus.Pending)
            {
                _batchQueue.CancelJob(jobId);
            }

            _context.AiBatchJobs.Remove(job);
            await _context.SaveChangesAsync(cancellationToken);
            return Json(new { success = true, message = $"Batch #{jobId} geçmişten silindi." });
        }

        // GET: /Ai/GetBatchJobs
        [HttpGet]
        public async Task<IActionResult> GetBatchJobs(int? activeJobId = null, CancellationToken cancellationToken = default)
        {
            var jobs = await _context.AiBatchJobs
                .AsNoTracking()
                .OrderByDescending(j => j.CreatedAt)
                .Take(15)
                .ToListAsync(cancellationToken);

            var activeJob = jobs.FirstOrDefault(j => j.Status == AiBatchJobStatus.Running || j.Status == AiBatchJobStatus.Pending);
            var inspectedJobId = activeJobId ?? activeJob?.Id ?? jobs.FirstOrDefault()?.Id;

            object? inspectedItems = null;
            if (inspectedJobId.HasValue)
            {
                inspectedItems = await _context.AiBatchJobItems
                    .AsNoTracking()
                    .Where(i => i.BatchJobId == inspectedJobId.Value)
                    .OrderByDescending(i => i.Status == AiBatchItemStatus.Processing)
                    .ThenByDescending(i => i.ProcessedAt)
                    .ThenBy(i => i.Id)
                    .Take(100)
                    .Select(i => new
                    {
                        i.Id,
                        i.WordId,
                        i.WordText,
                        Status = i.Status.ToString(),
                        i.ErrorMessage,
                        ProcessedAt = i.ProcessedAt
                    })
                    .ToListAsync(cancellationToken);
            }

            return Json(new
            {
                activeJob = activeJob == null ? null : MapJobDto(activeJob),
                inspectedJobId,
                inspectedItems,
                jobs = jobs.Select(MapJobDto).ToList()
            });
        }

        // POST: /Ai/GenerateSingleWordNote
        [HttpPost]
        public async Task<IActionResult> GenerateSingleWordNote(
            [FromForm] int wordId,
            [FromForm] bool saveToWord = true,
            CancellationToken cancellationToken = default)
        {
            var settings = await _settingsService.GetSettingsAsync(cancellationToken);
            if (!settings.HasApiKey)
            {
                return Json(new
                {
                    success = false,
                    message = "DeepSeek API anahtarı tanımlı değil. Lütfen AI Stüdyo sayfasından API anahtarınızı ekleyin."
                });
            }

            var word = await _context.Words.FindAsync(new object[] { wordId }, cancellationToken);
            if (word == null)
            {
                return Json(new { success = false, message = "Kelime bulunamadı." });
            }

            var result = await _deepSeekService.GenerateWordNoteAsync(
                word.Word,
                settings.SystemPrompt,
                settings.ApiKey,
                settings.NoteModel,
                cancellationToken);

            if (!result.Success)
            {
                return Json(new { success = false, message = result.ErrorMessage ?? "Not oluşturulamadı." });
            }

            if (saveToWord)
            {
                word.Notes = result.Content;
                await _context.SaveChangesAsync(cancellationToken);
            }

            return Json(new
            {
                success = true,
                notes = result.Content,
                model = result.ModelUsed,
                promptTokens = result.PromptTokens,
                completionTokens = result.CompletionTokens
            });
        }

        private static object MapJobDto(AiBatchJob j) => new
        {
            j.Id,
            Status = j.Status.ToString(),
            j.Model,
            j.FilterSummary,
            j.OverwriteExisting,
            j.TotalCount,
            j.ProcessedCount,
            j.SucceededCount,
            j.FailedCount,
            j.SkippedCount,
            j.CurrentWord,
            j.ErrorMessage,
            ProgressPercent = j.TotalCount > 0 ? (int)Math.Round((double)j.ProcessedCount * 100 / j.TotalCount) : 0,
            j.CreatedAt,
            j.StartedAt,
            j.CompletedAt
        };
    }
}
