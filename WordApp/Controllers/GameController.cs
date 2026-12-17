using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using WordApp.Data;
using WordApp.Models;
using WordApp.Services;

namespace WordApp.Controllers
{
    [Authorize]
    public class GameController : Controller
    {
        private readonly ApplicationDbContext _context;
        private readonly IAiSettingsService _settingsService;
        private readonly IDeepSeekService _deepSeekService;
        private readonly ILogger<GameController> _logger;

        public GameController(
            ApplicationDbContext context,
            IAiSettingsService settingsService,
            IDeepSeekService deepSeekService,
            ILogger<GameController> logger)
        {
            _context = context;
            _settingsService = settingsService;
            _deepSeekService = deepSeekService;
            _logger = logger;
        }

        // GET: /Game
        public async Task<IActionResult> Index(CancellationToken cancellationToken)
        {
            var settings = await _settingsService.GetSettingsAsync(cancellationToken);
            var today = DateOnly.FromDateTime(DateTime.Today);

            ViewBag.LearnedCount = await _context.Words.CountAsync(w => w.IsLearned, cancellationToken);
            ViewBag.DueCount = await _context.Words.CountAsync(w => w.IsLearned && w.NextReviewDate != null && w.NextReviewDate.Value <= today, cancellationToken);
            ViewBag.HasApiKey = settings.HasApiKey;
            ViewBag.GameModel = settings.GameModel;
            return View();
        }

        // GET: /Game/PreviewPool
        [HttpGet]
        public async Task<IActionResult> PreviewPool(
            string source = "random",
            string? search = null,
            WordType? type = null,
            WordLevel? level = null,
            bool? dueOnly = null,
            int? count = null,
            CancellationToken cancellationToken = default)
        {
            var criteria = BuildGameCriteria(source, search, type, level, dueOnly);
            var matched = await WordFilterHelper.QueryMatchingWordsAsync(_context, criteria, false, null, cancellationToken);

            var available = matched.Count;
            var effectiveCount = ResolveRequestedCount(source, count, available);

            return Json(new
            {
                success = true,
                availableCount = available,
                selectedCount = effectiveCount,
                description = DescribeGamePool(source, criteria, effectiveCount, available)
            });
        }

        // POST: /Game/StartSession
        [HttpPost]
        public async Task<IActionResult> StartSession(
            [FromForm] string source = "random",
            [FromForm] string mode = "sentence",
            [FromForm] string? search = null,
            [FromForm] WordType? type = null,
            [FromForm] WordLevel? level = null,
            [FromForm] bool? dueOnly = null,
            [FromForm] int? count = null,
            CancellationToken cancellationToken = default)
        {
            var criteria = BuildGameCriteria(source, search, type, level, dueOnly);
            var matched = await WordFilterHelper.QueryMatchingWordsAsync(_context, criteria, randomOrder: true, limit: null, cancellationToken);

            if (matched.Count == 0)
            {
                return Json(new
                {
                    success = false,
                    message = "Seçilen kriterlere uyan öğrenilmiş kelime bulunamadı. Önce birkaç kelimeyi 'Öğrendim' olarak işaretleyin veya filtreyi genişletin."
                });
            }

            var takeCount = ResolveRequestedCount(source, count, matched.Count);
            var selected = matched.Take(takeCount).ToList();
            var settings = await _settingsService.GetSettingsAsync(cancellationToken);

            var today = DateOnly.FromDateTime(DateTime.Today);
            var wordsDto = selected.Select(w => new
            {
                w.Id,
                w.Word,
                Forms = w.GetForms().Select(f => new
                {
                    Type = f.Type.ToString(),
                    TypeLabel = f.Type.ToTurkishLabel(),
                    Level = f.Level.ToString()
                }).ToList(),
                w.UkMp3,
                w.UsMp3,
                w.Notes,
                w.IntervalDays,
                NextReviewDate = w.NextReviewDate?.ToString("yyyy-MM-dd"),
                ReviewEnabled = w.NextReviewDate.HasValue,
                IsDue = w.NextReviewDate.HasValue && w.NextReviewDate.Value <= today
            }).ToList();

            return Json(new
            {
                success = true,
                mode,
                aiEnabled = settings.HasApiKey,
                aiModel = settings.GameModel,
                poolDescription = DescribeGamePool(source, criteria, selected.Count, matched.Count),
                words = wordsDto
            });
        }

        // POST: /Game/EvaluateAnswer
        [HttpPost]
        public async Task<IActionResult> EvaluateAnswer(
            [FromForm] int wordId,
            [FromForm] string mode,
            [FromForm] string userAnswer,
            [FromForm] bool useAi = true,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(userAnswer))
            {
                return Json(new { success = false, message = "Lütfen bir cevap yazın." });
            }

            var word = await _context.Words.FindAsync(new object[] { wordId }, cancellationToken);
            if (word == null)
            {
                return Json(new { success = false, message = "Kelime bulunamadı." });
            }

            var settings = await _settingsService.GetSettingsAsync(cancellationToken);
            var formsSummary = string.Join(", ", word.GetForms().Select(f => $"{f.Type} ({f.Level})"));
            var cleanNotesSnippet = StripHtmlAndTrim(word.Notes, 500);

            string? aiFailureReason = null;
            if (useAi && settings.HasApiKey)
            {
                var isHeavyModel = settings.GameModel.Contains("v4-pro", StringComparison.OrdinalIgnoreCase)
                                   || settings.GameModel.Contains("reasoner", StringComparison.OrdinalIgnoreCase);
                var (systemPrompt, userPrompt) = BuildEvaluationPrompts(mode, word.Word, formsSummary, cleanNotesSnippet, userAnswer.Trim());
                var aiRes = await _deepSeekService.SendChatAsync(
                    systemPrompt: systemPrompt,
                    userPrompt: userPrompt,
                    apiKey: settings.ApiKey,
                    model: settings.GameModel,
                    jsonMode: true,
                    maxTokens: isHeavyModel ? 4096 : 2048,
                    temperature: 0.2,
                    disableThinking: true,
                    cancellationToken: cancellationToken);

                if (aiRes.Success && TryParseEvaluationJson(aiRes.Content, out var parsed))
                {
                    return Json(new
                    {
                        success = true,
                        evaluatedBy = aiRes.ModelUsed,
                        isCorrect = parsed.IsCorrect,
                        score = parsed.Score,
                        verdict = parsed.Verdict,
                        feedbackTr = parsed.FeedbackTr,
                        correctedOrModelAnswer = parsed.CorrectedAnswer,
                        bonusTipTr = parsed.BonusTipTr,
                        suggestedSrsScore = parsed.SuggestedSrsScore
                    });
                }

                aiFailureReason = aiRes.Success
                    ? "AI yanıtı JSON formatında çözümlenemedi."
                    : (aiRes.ErrorMessage ?? "Bilinmeyen AI hatası.");
                _logger.LogWarning("Game EvaluateAnswer AI fallback triggered for word '{Word}': {Reason}", word.Word, aiFailureReason);
            }

            // Graceful local fallback when API key is not configured or temporarily unavailable
            return Json(EvaluateLocally(word, mode, userAnswer.Trim(), cleanNotesSnippet, settings.HasApiKey, aiFailureReason));
        }

        // POST: /Game/GenerateContextBatch
        [HttpPost]
        public async Task<IActionResult> GenerateContextBatch(
            [FromForm] int[] wordIds,
            [FromForm] bool useAi = true,
            CancellationToken cancellationToken = default)
        {
            if (wordIds == null || wordIds.Length == 0)
            {
                return Json(new { success = false, message = "Kelime listesi boş." });
            }

            var targetIds = wordIds.Take(5).ToArray();
            var words = await _context.Words
                .AsNoTracking()
                .Where(w => targetIds.Contains(w.Id))
                .ToListAsync(cancellationToken);

            // Preserve requested order
            var orderedWords = targetIds
                .Select(id => words.FirstOrDefault(w => w.Id == id))
                .Where(w => w != null)
                .Cast<WordItem>()
                .ToList();

            var settings = await _settingsService.GetSettingsAsync(cancellationToken);

            string? aiFailureReason = null;
            if (useAi && settings.HasApiKey && orderedWords.Count > 0)
            {
                var isHeavyModel = settings.GameModel.Contains("v4-pro", StringComparison.OrdinalIgnoreCase)
                                   || settings.GameModel.Contains("reasoner", StringComparison.OrdinalIgnoreCase);

                var wordListJson = JsonSerializer.Serialize(orderedWords.Select(w => new
                {
                    wordId = w.Id,
                    word = w.Word,
                    forms = string.Join(", ", w.GetForms().Select(f => $"{f.Type} ({f.Level})"))
                }));

                var systemPrompt = """
You are an expert English vocabulary quiz designer for Turkish learners.
You MUST respond with valid JSON only (no markdown fences, no extra text).
For each word in the input list, create one natural, practical fill-in-the-blank context question (daily life, business, IELTS, or tech context) where the exact target word (or natural form) fits the blank "____".
Provide 4 options (one is the exact target word, three are plausible same-POS/similar-level distractors that do NOT fit the blank).
Keep the exact "wordId" integer from the input list for every question.
Return JSON matching this exact schema:
{
  "questions": [
    {
      "wordId": 123,
      "sentence": "Natural English sentence with ____ in place of the target word.",
      "sentenceTr": "Turkish translation of the complete sentence (without giving away the English word).",
      "options": ["target", "distractor1", "distractor2", "distractor3"],
      "correctOption": "target",
      "explanationTr": "Short 1-2 sentence Turkish explanation of why this word fits the context and key preposition/collocation."
    }
  ]
}
Keep sentences natural, clear, and unambiguously pointing to the target word.
""";

                var userPrompt = $"Generate JSON context quiz questions for these learned words:\n{wordListJson}";

                var contextMaxTokens = orderedWords.Count == 1
                    ? (isHeavyModel ? 4096 : 1024)
                    : (isHeavyModel ? 8192 : 4096);

                var aiRes = await _deepSeekService.SendChatAsync(
                    systemPrompt: systemPrompt,
                    userPrompt: userPrompt,
                    apiKey: settings.ApiKey,
                    model: settings.GameModel,
                    jsonMode: true,
                    maxTokens: contextMaxTokens,
                    temperature: 0.5,
                    disableThinking: true,
                    cancellationToken: cancellationToken);

                if (aiRes.Success && TryParseContextBatchJson(aiRes.Content, orderedWords, out var aiQuestions))
                {
                    return Json(new
                    {
                        success = true,
                        generatedBy = aiRes.ModelUsed,
                        questions = aiQuestions
                    });
                }

                aiFailureReason = aiRes.Success
                    ? "AI yanıtı beklenen JSON soru formatında çözümlenemedi."
                    : (aiRes.ErrorMessage ?? "Bilinmeyen AI hatası.");
                _logger.LogWarning("Game GenerateContextBatch AI fallback triggered ({Model}): {Reason}", settings.GameModel, aiFailureReason);
            }

            // Deterministic local fallback using learned words pool
            var distractorPool = await _context.Words
                .AsNoTracking()
                .Select(w => w.Word)
                .Take(100)
                .ToListAsync(cancellationToken);

            var fallbackQuestions = orderedWords.Select(w =>
            {
                var others = distractorPool
                    .Where(x => !x.Equals(w.Word, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(_ => Random.Shared.Next())
                    .Take(3)
                    .ToList();

                while (others.Count < 3)
                {
                    var fillers = new[] { "achieve", "maintain", "consider", "develop", "provide", "require" };
                    var candidate = fillers.First(f => !f.Equals(w.Word, StringComparison.OrdinalIgnoreCase) && !others.Contains(f));
                    others.Add(candidate);
                }

                var options = others.Append(w.Word).OrderBy(_ => Random.Shared.Next()).ToList();
                var hintText = StripHtmlAndTrim(w.Notes, 220);
                var maskedHint = string.IsNullOrWhiteSpace(hintText)
                    ? $"({string.Join(", ", w.GetForms().Select(f => $"{f.Level} {f.Type.ToTurkishLabel()}"))}) Bu kelimeyi hatırlıyor musunuz?"
                    : Regex.Replace(hintText, Regex.Escape(w.Word), "____", RegexOptions.IgnoreCase);

                var fallbackNote = settings.HasApiKey && useAi
                    ? $"AI soru üretimi yerel yedeğe düştü ({aiFailureReason ?? "bağlantı/format hatası"})."
                    : "Not ipucuna göre doğru İngilizce kelimeyi seçin (DeepSeek API anahtarı eklendiğinde özgün bağlam cümleleri üretilir).";

                return new
                {
                    wordId = w.Id,
                    sentence = maskedHint,
                    sentenceTr = fallbackNote,
                    options,
                    correctOption = w.Word,
                    explanationTr = string.IsNullOrWhiteSpace(hintText)
                        ? $"Doğru kelime: {w.Word}"
                        : hintText
                };
            }).ToList();

            return Json(new
            {
                success = true,
                generatedBy = "local-fallback",
                questions = fallbackQuestions
            });
        }

        private static WordFilterCriteria BuildGameCriteria(string source, string? search, WordType? type, WordLevel? level, bool? dueOnly)
        {
            if (string.Equals(source, "filtered", StringComparison.OrdinalIgnoreCase))
            {
                return new WordFilterCriteria
                {
                    Search = search,
                    Type = type,
                    Level = level,
                    IsLearned = true,
                    DueOnly = dueOnly
                };
            }

            return new WordFilterCriteria
            {
                IsLearned = true
            };
        }

        private static int ResolveRequestedCount(string source, int? count, int available)
        {
            if (available <= 0) return 0;

            if (string.Equals(source, "random", StringComparison.OrdinalIgnoreCase))
            {
                var requested = count.HasValue && count.Value > 0 ? count.Value : 10;
                return Math.Clamp(requested, 1, available);
            }

            if (count.HasValue && count.Value > 0)
            {
                return Math.Clamp(count.Value, 1, available);
            }

            return available;
        }

        private static string DescribeGamePool(string source, WordFilterCriteria criteria, int selectedCount, int availableCount)
        {
            return source.ToLowerInvariant() switch
            {
                "all" => $"Tüm Öğrenilen Kelimeler ({selectedCount}/{availableCount})",
                "filtered" => $"{WordFilterHelper.DescribeFilter(criteria)} ({selectedCount}/{availableCount})",
                _ => $"Rastgele {selectedCount} Öğrenilen Kelime (Toplam {availableCount} öğrenilen içinden)"
            };
        }

        private static (string SystemPrompt, string UserPrompt) BuildEvaluationPrompts(
            string mode,
            string word,
            string formsSummary,
            string notesSnippet,
            string userAnswer)
        {
            if (string.Equals(mode, "meaning", StringComparison.OrdinalIgnoreCase))
            {
                var sys = """
You are a concise, encouraging English-Turkish vocabulary coach.
You MUST return a valid JSON object only.
Evaluate whether the learner accurately understands the target English word based on their Turkish meaning/explanation.
Accept natural Turkish synonyms and conceptual explanations (do not require exact dictionary wording).
Return JSON with this exact schema:
{
  "isCorrect": true,
  "score": 85,
  "verdict": "excellent",
  "feedbackTr": "1-2 sentence Turkish feedback explaining what was accurate or missing.",
  "correctedAnswer": "Clear, concise core Turkish meaning(s) of the word",
  "bonusTipTr": "1 short Turkish tip on nuance, preposition, or common usage.",
  "suggestedSrsScore": 8
}
Rules:
- "verdict" must be one of: "excellent" (score 85-100), "good" (score 60-84), "needs_work" (score 0-59).
- "isCorrect" is true if score >= 60.
- "suggestedSrsScore" is integer 1-10 reflecting how well the learner recalled the word.
""";
                var usr = $"Target word: {word}\nForms: {formsSummary}\nReference notes (if any): {notesSnippet}\nLearner's Turkish meaning answer: {userAnswer}\nEvaluate and reply in JSON.";
                return (sys, usr);
            }
            else
            {
                var sys = """
You are a concise, practical English vocabulary & grammar coach for a Turkish learner.
You MUST return a valid JSON object only.
Evaluate the English sentence written by the learner using the target word.
Check:
1) Did they use the target word (or a valid inflected form) with the right meaning?
2) Are the preposition, collocation, and grammar natural and correct?
Return JSON with this exact schema:
{
  "isCorrect": true,
  "score": 88,
  "verdict": "excellent",
  "feedbackTr": "1-2 short, clear Turkish sentences explaining what is right and any grammar/preposition fix.",
  "correctedAnswer": "The most natural/corrected English version of the learner's sentence.",
  "bonusTipTr": "1 concise Turkish tip about preposition, collocation, or similar word nuance.",
  "suggestedSrsScore": 8
}
Rules:
- "verdict" must be one of: "excellent" (score 85-100), "good" (score 60-84), "needs_work" (score 0-59).
- "isCorrect" is true if score >= 60.
- If the learner didn't use the target word at all or used it with a completely wrong meaning, score must be < 50 and isCorrect = false.
- "suggestedSrsScore" is integer 1-10.
""";
                var usr = $"Target word: {word}\nForms: {formsSummary}\nReference notes (if any): {notesSnippet}\nLearner's English sentence: {userAnswer}\nEvaluate and reply in JSON.";
                return (sys, usr);
            }
        }

        private class EvalDto
        {
            public bool IsCorrect { get; set; }
            public int Score { get; set; }
            public string Verdict { get; set; } = "good";
            public string FeedbackTr { get; set; } = string.Empty;
            public string CorrectedAnswer { get; set; } = string.Empty;
            public string BonusTipTr { get; set; } = string.Empty;
            public int SuggestedSrsScore { get; set; } = 6;
        }

        private static bool TryParseEvaluationJson(string rawJson, out EvalDto result)
        {
            result = new EvalDto();
            try
            {
                var cleaned = ExtractJsonBlock(rawJson);
                using var doc = JsonDocument.Parse(cleaned);
                var root = doc.RootElement;

                var score = root.TryGetProperty("score", out var sProp) && sProp.TryGetInt32(out var sVal)
                    ? Math.Clamp(sVal, 0, 100)
                    : 70;

                var isCorrect = root.TryGetProperty("isCorrect", out var cProp) && (cProp.ValueKind == JsonValueKind.True || cProp.ValueKind == JsonValueKind.False)
                    ? cProp.GetBoolean()
                    : score >= 60;

                var verdict = root.TryGetProperty("verdict", out var vProp) && vProp.ValueKind == JsonValueKind.String
                    ? vProp.GetString() ?? (score >= 85 ? "excellent" : score >= 60 ? "good" : "needs_work")
                    : (score >= 85 ? "excellent" : score >= 60 ? "good" : "needs_work");

                var feedbackTr = root.TryGetProperty("feedbackTr", out var fProp) && fProp.ValueKind == JsonValueKind.String
                    ? fProp.GetString() ?? ""
                    : "";

                var corrected = root.TryGetProperty("correctedAnswer", out var caProp) && caProp.ValueKind == JsonValueKind.String
                    ? caProp.GetString() ?? ""
                    : "";

                var tip = root.TryGetProperty("bonusTipTr", out var tProp) && tProp.ValueKind == JsonValueKind.String
                    ? tProp.GetString() ?? ""
                    : "";

                var srs = root.TryGetProperty("suggestedSrsScore", out var srsProp) && srsProp.TryGetInt32(out var srsVal)
                    ? Math.Clamp(srsVal, 1, 10)
                    : Math.Clamp((int)Math.Round(score / 10.0), 1, 10);

                result = new EvalDto
                {
                    IsCorrect = isCorrect,
                    Score = score,
                    Verdict = verdict,
                    FeedbackTr = feedbackTr,
                    CorrectedAnswer = corrected,
                    BonusTipTr = tip,
                    SuggestedSrsScore = srs
                };
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryParseContextBatchJson(string rawJson, List<WordItem> orderedWords, out List<object> questions)
        {
            questions = new List<object>();
            try
            {
                var cleaned = ExtractJsonBlock(rawJson);
                using var doc = JsonDocument.Parse(cleaned);
                if (!doc.RootElement.TryGetProperty("questions", out var qArr) || qArr.ValueKind != JsonValueKind.Array)
                    return false;

                var validWordIds = orderedWords.ToDictionary(w => w.Id, w => w.Word);
                var usedWordIds = new HashSet<int>();
                int itemIndex = 0;

                foreach (var item in qArr.EnumerateArray())
                {
                    var sentence = item.TryGetProperty("sentence", out var sP) ? sP.GetString() ?? "" : "";
                    var sentenceTr = item.TryGetProperty("sentenceTr", out var stP) ? stP.GetString() ?? "" : "";
                    var rawCorrect = item.TryGetProperty("correctOption", out var coP) ? coP.GetString() ?? "" : "";
                    var explanationTr = item.TryGetProperty("explanationTr", out var exP) ? exP.GetString() ?? "" : "";

                    // Resolve wordId flexibly: "wordId" int/string -> "id" int/string -> match by correctOption -> positional fallback
                    int wid = -1;
                    if (TryReadIntProperty(item, "wordId", out var parsedWid) && validWordIds.ContainsKey(parsedWid))
                    {
                        wid = parsedWid;
                    }
                    else if (TryReadIntProperty(item, "id", out var parsedId) && validWordIds.ContainsKey(parsedId))
                    {
                        wid = parsedId;
                    }
                    else if (!string.IsNullOrWhiteSpace(rawCorrect))
                    {
                        var byWord = orderedWords.FirstOrDefault(w =>
                            !usedWordIds.Contains(w.Id) &&
                            w.Word.Equals(rawCorrect.Trim(), StringComparison.OrdinalIgnoreCase));
                        if (byWord != null) wid = byWord.Id;
                    }

                    if (wid == -1 && itemIndex < orderedWords.Count && !usedWordIds.Contains(orderedWords[itemIndex].Id))
                    {
                        wid = orderedWords[itemIndex].Id;
                    }

                    itemIndex++;
                    if (wid == -1 || !validWordIds.ContainsKey(wid) || usedWordIds.Contains(wid))
                        continue;

                    var correctOption = string.IsNullOrWhiteSpace(rawCorrect) ? validWordIds[wid] : rawCorrect.Trim();

                    var options = new List<string>();
                    if (item.TryGetProperty("options", out var optArr) && optArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var o in optArr.EnumerateArray())
                        {
                            var val = o.GetString();
                            if (!string.IsNullOrWhiteSpace(val)) options.Add(val.Trim());
                        }
                    }

                    if (string.IsNullOrWhiteSpace(sentence) || options.Count < 2)
                        continue;

                    if (!options.Any(o => o.Equals(correctOption, StringComparison.OrdinalIgnoreCase)))
                    {
                        options[0] = correctOption;
                    }

                    // Shuffle options
                    options = options.OrderBy(_ => Random.Shared.Next()).ToList();
                    usedWordIds.Add(wid);

                    questions.Add(new
                    {
                        wordId = wid,
                        sentence,
                        sentenceTr,
                        options,
                        correctOption,
                        explanationTr
                    });
                }

                return questions.Count > 0;
            }
            catch
            {
                return false;
            }
        }

        private static object EvaluateLocally(WordItem word, string mode, string userAnswer, string notesSnippet, bool hadApiKey, string? aiFailureReason = null)
        {
            var noteSuffix = hadApiKey
                ? $" (AI yerel moda düştü: {aiFailureReason ?? "bağlantı hatası"})"
                : " (AI değerlendirmesi için AI Stüdyo'dan DeepSeek API key ekleyin.)";

            if (string.Equals(mode, "sentence", StringComparison.OrdinalIgnoreCase))
            {
                var stem = word.Word.Length > 4 ? word.Word[..^1] : word.Word;
                var containsWord = userAnswer.Contains(word.Word, StringComparison.OrdinalIgnoreCase)
                                   || userAnswer.Contains(stem, StringComparison.OrdinalIgnoreCase);
                var wordCount = userAnswer.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

                if (containsWord && wordCount >= 4)
                {
                    return new
                    {
                        success = true,
                        evaluatedBy = "local",
                        isCorrect = true,
                        score = 75,
                        verdict = "good",
                        feedbackTr = $"Hedef kelimeyi anlamlı uzunlukta bir cümlede kullandınız.{noteSuffix}",
                        correctedOrModelAnswer = userAnswer,
                        bonusTipTr = string.IsNullOrWhiteSpace(notesSnippet) ? "Notlarınızı inceleyerek gramer kalıplarını kontrol edin." : notesSnippet,
                        suggestedSrsScore = 7
                    };
                }

                return new
                {
                    success = true,
                    evaluatedBy = "local",
                    isCorrect = false,
                    score = 35,
                    verdict = "needs_work",
                    feedbackTr = containsWord
                        ? $"Cümleniz biraz kısa kaldı; kelimeyi bağlam içinde gösteren en az 4 kelimelik bir cümle deneyin.{noteSuffix}"
                        : $"Cümlenizde \"{word.Word}\" kelimesini göremedim.{noteSuffix}",
                    correctedOrModelAnswer = "",
                    bonusTipTr = notesSnippet,
                    suggestedSrsScore = 3
                };
            }
            else
            {
                var tokens = userAnswer.ToLowerInvariant().Split(new[] { ' ', ',', ';', '.', '!' }, StringSplitOptions.RemoveEmptyEntries)
                    .Where(t => t.Length >= 3).ToList();
                var lowerNotes = notesSnippet.ToLowerInvariant();
                var matched = tokens.Any(t => lowerNotes.Contains(t));

                return new
                {
                    success = true,
                    evaluatedBy = "local",
                    isCorrect = matched,
                    score = matched ? 80 : 40,
                    verdict = matched ? "good" : "needs_work",
                    feedbackTr = matched
                        ? $"Yazdığınız anlam kayıtlı notlarınızla örtüşüyor.{noteSuffix}"
                        : $"Kayıtlı notlarla tam eşleşme bulunamadı; aşağıdan kelime notunu kontrol edebilirsiniz.{noteSuffix}",
                    correctedOrModelAnswer = notesSnippet,
                    bonusTipTr = "DeepSeek Flash ile eş anlamlı Türkçe ifadeleriniz akıllıca değerlendirilir.",
                    suggestedSrsScore = matched ? 7 : 3
                };
            }
        }

        private static bool TryReadIntProperty(JsonElement obj, string propName, out int value)
        {
            value = 0;
            if (!obj.TryGetProperty(propName, out var prop)) return false;
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out value)) return true;
            if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), out value)) return true;
            return false;
        }

        private static string ExtractJsonBlock(string raw)
        {
            var trimmed = raw.Trim();
            if (trimmed.StartsWith("```"))
            {
                var firstNewline = trimmed.IndexOf('\n');
                if (firstNewline >= 0) trimmed = trimmed[(firstNewline + 1)..];
                if (trimmed.EndsWith("```")) trimmed = trimmed[..^3];
                trimmed = trimmed.Trim();
            }

            var start = trimmed.IndexOf('{');
            var end = trimmed.LastIndexOf('}');
            if (start >= 0 && end > start)
            {
                return trimmed[start..(end + 1)];
            }
            return trimmed;
        }

        private static string StripHtmlAndTrim(string? text, int maxLen)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            var stripped = Regex.Replace(text, "<.*?>", " ");
            stripped = Regex.Replace(stripped, @"\s+", " ").Trim();
            return stripped.Length > maxLen ? stripped[..maxLen] + "..." : stripped;
        }
    }
}
