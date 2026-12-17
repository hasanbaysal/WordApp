using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace WordApp.Services
{
    public class DeepSeekChatResult
    {
        public bool Success { get; set; }
        public string Content { get; set; } = string.Empty;
        public string ReasoningContent { get; set; } = string.Empty;
        public string? FinishReason { get; set; }
        public string? ErrorMessage { get; set; }
        public int PromptTokens { get; set; }
        public int CompletionTokens { get; set; }
        public string ModelUsed { get; set; } = string.Empty;
    }

    public interface IDeepSeekService
    {
        Task<DeepSeekChatResult> GenerateWordNoteAsync(
            string word,
            string systemPrompt,
            string apiKey,
            string model,
            CancellationToken cancellationToken = default);

        Task<DeepSeekChatResult> SendChatAsync(
            string systemPrompt,
            string userPrompt,
            string apiKey,
            string model,
            bool jsonMode = false,
            int maxTokens = 2048,
            double? temperature = null,
            bool disableThinking = false,
            CancellationToken cancellationToken = default);

        Task<(bool Success, string Message)> TestConnectionAsync(
            string apiKey,
            string model,
            CancellationToken cancellationToken = default);
    }

    public class DeepSeekService : IDeepSeekService
    {
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IConfiguration _configuration;
        private readonly ILogger<DeepSeekService> _logger;

        private const string DefaultBaseUrl = "https://api.deepseek.com";

        public DeepSeekService(
            IHttpClientFactory httpClientFactory,
            IConfiguration configuration,
            ILogger<DeepSeekService> logger)
        {
            _httpClientFactory = httpClientFactory;
            _configuration = configuration;
            _logger = logger;
        }

        public Task<DeepSeekChatResult> GenerateWordNoteAsync(
            string word,
            string systemPrompt,
            string apiKey,
            string model,
            CancellationToken cancellationToken = default)
        {
            var userPrompt = $"### {word.Trim()}";
            return SendChatAsync(
                systemPrompt: systemPrompt,
                userPrompt: userPrompt,
                apiKey: apiKey,
                model: model,
                jsonMode: false,
                maxTokens: 16384,
                temperature: null,
                cancellationToken: cancellationToken);
        }

        public async Task<(bool Success, string Message)> TestConnectionAsync(
            string apiKey,
            string model,
            CancellationToken cancellationToken = default)
        {
            var isFlash = model.Contains("flash", StringComparison.OrdinalIgnoreCase);
            var result = await SendChatAsync(
                systemPrompt: "Reply with OK only.",
                userPrompt: "Ping",
                apiKey: apiKey,
                model: model,
                jsonMode: false,
                maxTokens: isFlash ? 256 : 1024,
                temperature: null,
                disableThinking: isFlash,
                cancellationToken: cancellationToken);

            if (result.Success)
            {
                var replyPreview = result.Content.Trim();
                if (replyPreview.Length > 40) replyPreview = replyPreview[..40] + "...";
                return (true, $"Bağlantı başarılı! Model: {result.ModelUsed} (Yanıt: {replyPreview})");
            }

            // If a heavy thinking model still returned valid HTTP 200 reasoning tokens, connection itself is healthy
            if (!string.IsNullOrWhiteSpace(result.ReasoningContent))
            {
                return (true, $"Bağlantı başarılı! Model: {result.ModelUsed} (Düşünme yanıtı alındı, {result.CompletionTokens} token)");
            }

            return (false, result.ErrorMessage ?? "DeepSeek API bağlantısı başarısız.");
        }

        public async Task<DeepSeekChatResult> SendChatAsync(
            string systemPrompt,
            string userPrompt,
            string apiKey,
            string model,
            bool jsonMode = false,
            int maxTokens = 2048,
            double? temperature = null,
            bool disableThinking = false,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                return new DeepSeekChatResult
                {
                    Success = false,
                    ErrorMessage = "DeepSeek API anahtarı tanımlı değil. Lütfen AI Stüdyo sayfasından API anahtarınızı kaydedin."
                };
            }

            var baseUrl = (_configuration["DeepSeekSettings:BaseUrl"] ?? DefaultBaseUrl).TrimEnd('/');
            var endpoint = $"{baseUrl}/chat/completions";

            var payloadDict = new Dictionary<string, object>
            {
                ["model"] = model,
                ["messages"] = new object[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = userPrompt }
                },
                ["max_tokens"] = maxTokens,
                ["stream"] = false
            };

            var isHeavyReasoningModel = model.Contains("reasoner", StringComparison.OrdinalIgnoreCase)
                                        || model.Contains("v4-pro", StringComparison.OrdinalIgnoreCase);

            if (jsonMode && !isHeavyReasoningModel)
            {
                payloadDict["response_format"] = new { type = "json_object" };
            }

            if (disableThinking && model.Contains("flash", StringComparison.OrdinalIgnoreCase))
            {
                payloadDict["thinking"] = new { type = "disabled" };
            }

            if (temperature.HasValue && !isHeavyReasoningModel)
            {
                payloadDict["temperature"] = temperature.Value;
            }

            var jsonPayload = JsonSerializer.Serialize(payloadDict);
            var client = _httpClientFactory.CreateClient("DeepSeek");

            const int maxAttempts = 3;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                    request.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");

                    using var response = await client.SendAsync(request, cancellationToken);
                    var responseText = await response.Content.ReadAsStringAsync(cancellationToken);

                    if (response.IsSuccessStatusCode)
                    {
                        using var doc = JsonDocument.Parse(responseText);
                        var root = doc.RootElement;

                        string content = string.Empty;
                        string reasoningContent = string.Empty;
                        string? finishReason = null;
                        if (root.TryGetProperty("choices", out var choices) &&
                            choices.ValueKind == JsonValueKind.Array &&
                            choices.GetArrayLength() > 0)
                        {
                            var firstChoice = choices[0];
                            if (firstChoice.TryGetProperty("finish_reason", out var frProp) && frProp.ValueKind == JsonValueKind.String)
                            {
                                finishReason = frProp.GetString();
                            }

                            var msg = firstChoice.GetProperty("message");
                            if (msg.TryGetProperty("content", out var contentProp) && contentProp.ValueKind == JsonValueKind.String)
                            {
                                content = contentProp.GetString() ?? string.Empty;
                            }
                            if (msg.TryGetProperty("reasoning_content", out var rcProp) && rcProp.ValueKind == JsonValueKind.String)
                            {
                                reasoningContent = rcProp.GetString() ?? string.Empty;
                            }
                        }

                        int promptTokens = 0;
                        int completionTokens = 0;
                        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                        {
                            if (usage.TryGetProperty("prompt_tokens", out var pt) && pt.TryGetInt32(out var ptVal))
                                promptTokens = ptVal;
                            if (usage.TryGetProperty("completion_tokens", out var ct) && ct.TryGetInt32(out var ctVal))
                                completionTokens = ctVal;
                        }

                        var modelUsed = root.TryGetProperty("model", out var mProp) && mProp.ValueKind == JsonValueKind.String
                            ? mProp.GetString() ?? model
                            : model;

                        if (string.IsNullOrWhiteSpace(content))
                        {
                            var emptyReason = finishReason == "length" && !string.IsNullOrWhiteSpace(reasoningContent)
                                ? "Model tüm token bütçesini düşünme (reasoning) aşamasında tükettiği için son içerik boş kaldı (max_tokens yetersiz)."
                                : "DeepSeek API boş yanıt döndürdü.";

                            return new DeepSeekChatResult
                            {
                                Success = false,
                                ReasoningContent = reasoningContent.Trim(),
                                FinishReason = finishReason,
                                PromptTokens = promptTokens,
                                CompletionTokens = completionTokens,
                                ErrorMessage = emptyReason,
                                ModelUsed = modelUsed
                            };
                        }

                        return new DeepSeekChatResult
                        {
                            Success = true,
                            Content = content.Trim(),
                            ReasoningContent = reasoningContent.Trim(),
                            FinishReason = finishReason,
                            PromptTokens = promptTokens,
                            CompletionTokens = completionTokens,
                            ModelUsed = modelUsed
                        };
                    }

                    // Transient errors: 429 TooManyRequests, 500, 502, 503, 504
                    bool isTransient = response.StatusCode == HttpStatusCode.TooManyRequests ||
                                       (int)response.StatusCode >= 500;

                    var parsedError = ExtractErrorMessage(responseText, response.StatusCode);

                    if (isTransient && attempt < maxAttempts)
                    {
                        var delaySeconds = Math.Pow(2, attempt) * 2; // 4s, 8s
                        _logger.LogWarning("DeepSeek transient HTTP {Status} (attempt {Attempt}/{Max}). Retrying in {Delay}s...",
                            (int)response.StatusCode, attempt, maxAttempts, delaySeconds);
                        await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken);
                        continue;
                    }

                    return new DeepSeekChatResult
                    {
                        Success = false,
                        ErrorMessage = parsedError,
                        ModelUsed = model
                    };
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    bool isTimeout = ex is TaskCanceledException or OperationCanceledException;
                    if (attempt < maxAttempts)
                    {
                        var delaySeconds = attempt * 3;
                        _logger.LogWarning(ex, "DeepSeek request {Kind} (attempt {Attempt}/{Max}). Retrying in {Delay}s...",
                            isTimeout ? "timed out" : "failed", attempt, maxAttempts, delaySeconds);
                        await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken);
                        continue;
                    }

                    _logger.LogError(ex, "DeepSeek API call failed after {Attempts} attempts.", maxAttempts);
                    return new DeepSeekChatResult
                    {
                        Success = false,
                        ErrorMessage = isTimeout
                            ? "DeepSeek API zaman aşımına uğradı (yanıt çok uzun sürdü)."
                            : $"Bağlantı hatası: {ex.Message}",
                        ModelUsed = model
                    };
                }
            }

            return new DeepSeekChatResult
            {
                Success = false,
                ErrorMessage = "DeepSeek API isteği tamamlanamadı.",
                ModelUsed = model
            };
        }

        private static string ExtractErrorMessage(string body, HttpStatusCode statusCode)
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("error", out var err))
                {
                    if (err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var msg))
                    {
                        return $"DeepSeek HTTP {(int)statusCode}: {msg.GetString()}";
                    }
                    if (err.ValueKind == JsonValueKind.String)
                    {
                        return $"DeepSeek HTTP {(int)statusCode}: {err.GetString()}";
                    }
                }
            }
            catch
            {
                // Ignore JSON parse error
            }

            var snippet = body.Length > 250 ? body[..250] + "..." : body;
            return $"DeepSeek HTTP {(int)statusCode}: {snippet}";
        }
    }
}
