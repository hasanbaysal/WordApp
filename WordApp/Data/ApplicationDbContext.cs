using Microsoft.EntityFrameworkCore;
using WordApp.Models;

namespace WordApp.Data
{
    public class ApplicationDbContext : DbContext
    {
        public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
            : base(options)
        {
        }

        public DbSet<WordItem> Words { get; set; }
        public DbSet<Story> Stories { get; set; }
        public DbSet<GrammarNote> GrammarNotes { get; set; }
        public DbSet<StickyNote> StickyNotes { get; set; }
        public DbSet<RefreshToken> RefreshTokens { get; set; }
        public DbSet<SystemSetting> SystemSettings { get; set; }
        public DbSet<User> Users { get; set; }
        public DbSet<AiBatchJob> AiBatchJobs { get; set; }
        public DbSet<AiBatchJobItem> AiBatchJobItems { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<GrammarNote>()
                .HasIndex(g => g.OrderNumber)
                .HasDatabaseName("ix_grammar_notes_order_number");

            modelBuilder.Entity<StickyNote>()
                .HasIndex(n => new { n.UserId, n.IsDeleted, n.UpdatedAt })
                .HasDatabaseName("ix_sticky_notes_user_deleted_updated");

            modelBuilder.Entity<RefreshToken>()
                .HasIndex(t => t.TokenHash)
                .IsUnique()
                .HasDatabaseName("ix_refresh_tokens_token_hash");

            modelBuilder.Entity<AiBatchJob>()
                .HasIndex(j => j.CreatedAt)
                .HasDatabaseName("ix_ai_batch_jobs_created_at");

            modelBuilder.Entity<AiBatchJobItem>()
                .HasOne(i => i.BatchJob)
                .WithMany(j => j.Items)
                .HasForeignKey(i => i.BatchJobId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<AiBatchJobItem>()
                .HasIndex(i => new { i.BatchJobId, i.Status })
                .HasDatabaseName("ix_ai_batch_job_items_job_status");
        }
    }
}
