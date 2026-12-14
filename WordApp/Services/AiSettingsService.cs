using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using WordApp.Data;
using WordApp.Models;

namespace WordApp.Services
{
    public class AiRuntimeSettings
    {
        public string ApiKey { get; set; } = string.Empty;
        public bool HasApiKey => !string.IsNullOrWhiteSpace(ApiKey);
        public string MaskedApiKey { get; set; } = string.Empty;
        public string ApiKeySource { get; set; } = "none"; // "db", "config", "none"
        public string NoteModel { get; set; } = DefaultPrompts.DefaultNoteModel;
        public string GameModel { get; set; } = DefaultPrompts.DefaultGameModel;
        public string SystemPrompt { get; set; } = DefaultPrompts.WordNoteSystemPrompt;
        public string? PromptUpdatedAt { get; set; }
    }

    public interface IAiSettingsService
    {
        Task<AiRuntimeSettings> GetSettingsAsync(CancellationToken cancellationToken = default);
        Task SaveApiConfigAsync(string? apiKey, bool clearApiKey, string? noteModel, string? gameModel, CancellationToken cancellationToken = default);
        Task SaveSystemPromptAsync(string prompt, CancellationToken cancellationToken = default);
        Task ResetSystemPromptToDefaultAsync(CancellationToken cancellationToken = default);
        Task EnsureDefaultPromptSeededAsync(CancellationToken cancellationToken = default);
    }

    public class AiSettingsService : IAiSettingsService
    {
        private readonly ApplicationDbContext _context;
        private readonly IConfiguration _configuration;

        public AiSettingsService(ApplicationDbContext context, IConfiguration configuration)
        {
            _context = context;
            _configuration = configuration;
        }

        public async Task EnsureDefaultPromptSeededAsync(CancellationToken cancellationToken = default)
        {
            var existing = await _context.SystemSettings
                .FirstOrDefaultAsync(s => s.Key == DefaultPrompts.WordNoteSystemPromptKey, cancellationToken);

            if (existing == null || string.IsNullOrWhiteSpace(existing.Value))
            {
                await UpsertSettingAsync(DefaultPrompts.WordNoteSystemPromptKey, DefaultPrompts.WordNoteSystemPrompt, cancellationToken);
                await UpsertSettingAsync(DefaultPrompts.WordNoteSystemPromptUpdatedAtKey, DateTime.UtcNow.ToString("O"), cancellationToken);
                await _context.SaveChangesAsync(cancellationToken);
            }
        }

        public async Task<AiRuntimeSettings> GetSettingsAsync(CancellationToken cancellationToken = default)
        {
            var keys = new[]
            {
                DefaultPrompts.DeepSeekApiKeySettingKey,
                DefaultPrompts.DeepSeekNoteModelSettingKey,
                DefaultPrompts.DeepSeekGameModelSettingKey,
                DefaultPrompts.WordNoteSystemPromptKey,
                DefaultPrompts.WordNoteSystemPromptUpdatedAtKey
            };

            var dbSettings = await _context.SystemSettings
                .AsNoTracking()
                .Where(s => keys.Contains(s.Key))
                .ToDictionaryAsync(s => s.Key, s => s.Value, cancellationToken);

            var dbApiKey = dbSettings.TryGetValue(DefaultPrompts.DeepSeekApiKeySettingKey, out var k) ? k?.Trim() : null;
            var configApiKey = _configuration["DeepSeekSettings:ApiKey"]?.Trim();

            string effectiveApiKey;
            string source;
            if (!string.IsNullOrWhiteSpace(dbApiKey))
            {
                effectiveApiKey = dbApiKey;
                source = "db";
            }
            else if (!string.IsNullOrWhiteSpace(configApiKey))
            {
                effectiveApiKey = configApiKey;
                source = "config";
            }
            else
            {
                effectiveApiKey = string.Empty;
                source = "none";
            }

            var noteModel = dbSettings.TryGetValue(DefaultPrompts.DeepSeekNoteModelSettingKey, out var nm) && !string.IsNullOrWhiteSpace(nm)
                ? nm.Trim()
                : (_configuration["DeepSeekSettings:NoteModel"]?.Trim() is { Length: > 0 } cfgNm ? cfgNm : DefaultPrompts.DefaultNoteModel);

            var gameModel = dbSettings.TryGetValue(DefaultPrompts.DeepSeekGameModelSettingKey, out var gm) && !string.IsNullOrWhiteSpace(gm)
                ? gm.Trim()
                : (_configuration["DeepSeekSettings:GameModel"]?.Trim() is { Length: > 0 } cfgGm ? cfgGm : DefaultPrompts.DefaultGameModel);

            var prompt = dbSettings.TryGetValue(DefaultPrompts.WordNoteSystemPromptKey, out var pr) && !string.IsNullOrWhiteSpace(pr)
                ? pr
                : DefaultPrompts.WordNoteSystemPrompt;

            dbSettings.TryGetValue(DefaultPrompts.WordNoteSystemPromptUpdatedAtKey, out var updatedAt);

            return new AiRuntimeSettings
            {
                ApiKey = effectiveApiKey,
                MaskedApiKey = MaskKey(effectiveApiKey),
                ApiKeySource = source,
                NoteModel = noteModel,
                GameModel = gameModel,
                SystemPrompt = prompt,
                PromptUpdatedAt = updatedAt
            };
        }

        public async Task SaveApiConfigAsync(string? apiKey, bool clearApiKey, string? noteModel, string? gameModel, CancellationToken cancellationToken = default)
        {
            if (clearApiKey)
            {
                var existingKey = await _context.SystemSettings.FindAsync(new object[] { DefaultPrompts.DeepSeekApiKeySettingKey }, cancellationToken);
                if (existingKey != null)
                {
                    _context.SystemSettings.Remove(existingKey);
                }
            }
            else if (!string.IsNullOrWhiteSpace(apiKey))
            {
                await UpsertSettingAsync(DefaultPrompts.DeepSeekApiKeySettingKey, apiKey.Trim(), cancellationToken);
            }

            if (!string.IsNullOrWhiteSpace(noteModel))
            {
                await UpsertSettingAsync(DefaultPrompts.DeepSeekNoteModelSettingKey, noteModel.Trim(), cancellationToken);
            }

            if (!string.IsNullOrWhiteSpace(gameModel))
            {
                await UpsertSettingAsync(DefaultPrompts.DeepSeekGameModelSettingKey, gameModel.Trim(), cancellationToken);
            }

            await _context.SaveChangesAsync(cancellationToken);
        }

        public async Task SaveSystemPromptAsync(string prompt, CancellationToken cancellationToken = default)
        {
            var trimmed = (prompt ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
                throw new ArgumentException("Prompt boş olamaz.");

            await UpsertSettingAsync(DefaultPrompts.WordNoteSystemPromptKey, trimmed, cancellationToken);
            await UpsertSettingAsync(DefaultPrompts.WordNoteSystemPromptUpdatedAtKey, DateTime.UtcNow.ToString("O"), cancellationToken);
            await _context.SaveChangesAsync(cancellationToken);
        }

        public async Task ResetSystemPromptToDefaultAsync(CancellationToken cancellationToken = default)
        {
            await UpsertSettingAsync(DefaultPrompts.WordNoteSystemPromptKey, DefaultPrompts.WordNoteSystemPrompt, cancellationToken);
            await UpsertSettingAsync(DefaultPrompts.WordNoteSystemPromptUpdatedAtKey, DateTime.UtcNow.ToString("O"), cancellationToken);
            await _context.SaveChangesAsync(cancellationToken);
        }

        private async Task UpsertSettingAsync(string key, string value, CancellationToken cancellationToken)
        {
            var setting = await _context.SystemSettings.FindAsync(new object[] { key }, cancellationToken);
            if (setting == null)
            {
                _context.SystemSettings.Add(new SystemSetting { Key = key, Value = value });
            }
            else
            {
                setting.Value = value;
            }
        }

        private static string MaskKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return string.Empty;
            if (key.Length <= 8) return new string('*', key.Length);
            return $"{key[..5]}...{key[^4..]}";
        }
    }
}
