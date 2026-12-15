using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using WordApp.Data;
using WordApp.Models;

namespace WordApp.Services
{
    public class WordFilterCriteria
    {
        public string? Search { get; set; }
        public WordType? Type { get; set; }
        public WordLevel? Level { get; set; }
        public bool? IsLearned { get; set; }
        public bool? DueOnly { get; set; }
        public bool? HasNotes { get; set; }
    }

    public static class WordFilterHelper
    {
        public static JsonDocument? BuildFormsFilter(WordType? type, WordLevel? level)
        {
            if (type.HasValue && level.HasValue)
            {
                return JsonDocument.Parse(
                    JsonSerializer.Serialize(new[]
                    {
                        new { type = (int)type.Value, level = (int)level.Value }
                    }));
            }

            if (type.HasValue)
            {
                return JsonDocument.Parse(
                    JsonSerializer.Serialize(new[]
                    {
                        new { type = (int)type.Value }
                    }));
            }

            if (level.HasValue)
            {
                return JsonDocument.Parse(
                    JsonSerializer.Serialize(new[]
                    {
                        new { level = (int)level.Value }
                    }));
            }

            return null;
        }

        public static async Task<List<WordItem>> QueryMatchingWordsAsync(
            ApplicationDbContext context,
            WordFilterCriteria criteria,
            bool randomOrder = false,
            int? limit = null,
            CancellationToken cancellationToken = default)
        {
            var query = context.Words.AsQueryable();

            if (!string.IsNullOrWhiteSpace(criteria.Search))
            {
                var searchLower = criteria.Search.ToLower().Trim();
                query = query.Where(w => w.Word.ToLower().Contains(searchLower));
            }

            if (criteria.IsLearned.HasValue)
                query = query.Where(w => w.IsLearned == criteria.IsLearned.Value);

            if (criteria.DueOnly == true)
            {
                var today = DateOnly.FromDateTime(DateTime.Today);
                query = query.Where(w => w.IsLearned && w.NextReviewDate != null && w.NextReviewDate.Value <= today);
            }

            if (criteria.HasNotes == true)
                query = query.Where(w => w.Notes != null && w.Notes.Trim() != "");
            else if (criteria.HasNotes == false)
                query = query.Where(w => w.Notes == null || w.Notes.Trim() == "");

            if (context.Database.IsNpgsql())
            {
                using var formsFilter = BuildFormsFilter(criteria.Type, criteria.Level);
                if (formsFilter != null)
                    query = query.Where(w => EF.Functions.JsonContains(w.FormsJson, formsFilter));

                IQueryable<WordItem> ordered = randomOrder
                    ? query.OrderBy(w => EF.Functions.Random())
                    : query.OrderBy(w => w.Word);

                if (limit.HasValue && limit.Value > 0)
                    ordered = ordered.Take(limit.Value);

                return await ordered.ToListAsync(cancellationToken);
            }
            else
            {
                IEnumerable<WordItem> items = await query.ToListAsync(cancellationToken);

                if (criteria.Type.HasValue || criteria.Level.HasValue)
                {
                    items = items.Where(w =>
                        w.GetForms().Any(f =>
                            (!criteria.Type.HasValue || f.Type == criteria.Type.Value) &&
                            (!criteria.Level.HasValue || f.Level == criteria.Level.Value)));
                }

                items = randomOrder
                    ? items.OrderBy(_ => Random.Shared.Next())
                    : items.OrderBy(w => w.Word, StringComparer.OrdinalIgnoreCase);

                if (limit.HasValue && limit.Value > 0)
                    items = items.Take(limit.Value);

                return items.ToList();
            }
        }

        public static string DescribeFilter(WordFilterCriteria criteria, bool onlyEmptyNotes = false)
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(criteria.Search))
                parts.Add($"Arama: \"{criteria.Search.Trim()}\"");
            if (criteria.Type.HasValue)
                parts.Add($"Tür: {criteria.Type.Value.ToTurkishLabel()}");
            if (criteria.Level.HasValue)
                parts.Add($"Seviye: {criteria.Level.Value}");
            if (criteria.IsLearned == true)
                parts.Add("Durum: Öğrenildi");
            else if (criteria.IsLearned == false)
                parts.Add("Durum: Öğrenilmedi");
            if (criteria.DueOnly == true)
                parts.Add("Sadece Tekrarlar");
            if (criteria.HasNotes == true)
                parts.Add("Not: Dolu");
            else if (criteria.HasNotes == false)
                parts.Add("Not: Boş");
            if (onlyEmptyNotes && criteria.HasNotes != false)
                parts.Add("Sadece Notu Boş");

            return parts.Count > 0 ? string.Join(" · ", parts) : "Tüm Kelimeler";
        }
    }
}
