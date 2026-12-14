using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace WordApp.Models
{
    public enum AiBatchJobStatus
    {
        Pending = 0,
        Running = 1,
        Completed = 2,
        CompletedWithErrors = 3,
        Cancelled = 4,
        Failed = 5
    }

    public enum AiBatchItemStatus
    {
        Pending = 0,
        Processing = 1,
        Completed = 2,
        Failed = 3,
        Skipped = 4
    }

    [Table("ai_batch_jobs")]
    public class AiBatchJob
    {
        [Column("id")]
        public int Id { get; set; }

        [Column("status")]
        public AiBatchJobStatus Status { get; set; } = AiBatchJobStatus.Pending;

        [MaxLength(100)]
        [Column("model")]
        public string Model { get; set; } = "deepseek-v4-pro";

        [Column("filter_summary")]
        public string FilterSummary { get; set; } = string.Empty;

        [Column("overwrite_existing")]
        public bool OverwriteExisting { get; set; }

        [Column("total_count")]
        public int TotalCount { get; set; }

        [Column("processed_count")]
        public int ProcessedCount { get; set; }

        [Column("succeeded_count")]
        public int SucceededCount { get; set; }

        [Column("failed_count")]
        public int FailedCount { get; set; }

        [Column("skipped_count")]
        public int SkippedCount { get; set; }

        [MaxLength(200)]
        [Column("current_word")]
        public string? CurrentWord { get; set; }

        [Column("error_message")]
        public string? ErrorMessage { get; set; }

        [Column("created_at")]
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        [Column("started_at")]
        public DateTime? StartedAt { get; set; }

        [Column("completed_at")]
        public DateTime? CompletedAt { get; set; }

        public List<AiBatchJobItem> Items { get; set; } = new();
    }

    [Table("ai_batch_job_items")]
    public class AiBatchJobItem
    {
        [Column("id")]
        public int Id { get; set; }

        [Column("batch_job_id")]
        public int BatchJobId { get; set; }

        [Column("word_id")]
        public int WordId { get; set; }

        [MaxLength(200)]
        [Column("word_text")]
        public string WordText { get; set; } = string.Empty;

        [Column("status")]
        public AiBatchItemStatus Status { get; set; } = AiBatchItemStatus.Pending;

        [Column("error_message")]
        public string? ErrorMessage { get; set; }

        [Column("processed_at")]
        public DateTime? ProcessedAt { get; set; }

        public AiBatchJob? BatchJob { get; set; }
    }
}
