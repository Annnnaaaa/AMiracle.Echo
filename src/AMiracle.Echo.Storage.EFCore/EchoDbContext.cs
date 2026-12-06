using AMiracle.Echo.Storage.EFCore.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace AMiracle.Echo.Storage.EFCore;

public sealed class EchoDbContext : DbContext
{
    public EchoDbContext(DbContextOptions<EchoDbContext> options) : base(options) { }

    internal DbSet<ProjectEntity> Projects => Set<ProjectEntity>();
    internal DbSet<FeedbackEntity> Feedbacks => Set<FeedbackEntity>();
    internal DbSet<FeedbackCommentEntity> FeedbackComments => Set<FeedbackCommentEntity>();

    /// <summary>Adds feedback analysis and triage fields to legacy SQLite databases.</summary>
    public async Task UpgradeLegacySqliteFeedbackAsync(CancellationToken ct = default)
    {
        if (Database.ProviderName != "Microsoft.EntityFrameworkCore.Sqlite") return;

        await using var transaction = await Database.BeginTransactionAsync(ct);
        var columns = await Database.SqlQueryRaw<string>("""
            SELECT name AS "Value" FROM pragma_table_info('feedbacks')
            """).ToListAsync(ct);
        var existing = columns.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!existing.Contains("Summary"))
            await Database.ExecuteSqlRawAsync("ALTER TABLE feedbacks ADD COLUMN Summary TEXT", ct);
        if (!existing.Contains("AnalysisVersion"))
            await Database.ExecuteSqlRawAsync("ALTER TABLE feedbacks ADD COLUMN AnalysisVersion INTEGER NOT NULL DEFAULT 0", ct);
        if (!existing.Contains("AnalyzedAt"))
            await Database.ExecuteSqlRawAsync("ALTER TABLE feedbacks ADD COLUMN AnalyzedAt INTEGER", ct);
        if (!existing.Contains("AnalysisError"))
            await Database.ExecuteSqlRawAsync("ALTER TABLE feedbacks ADD COLUMN AnalysisError TEXT", ct);
        if (!existing.Contains("Assignee"))
            await Database.ExecuteSqlRawAsync("ALTER TABLE feedbacks ADD COLUMN Assignee TEXT", ct);

        await Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS feedback_comments (
                Id TEXT NOT NULL PRIMARY KEY,
                FeedbackId TEXT NOT NULL,
                Body TEXT NOT NULL,
                Author TEXT NOT NULL,
                CreatedAt INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_feedback_comments_FeedbackId_CreatedAt ON feedback_comments (FeedbackId, CreatedAt);
            CREATE INDEX IF NOT EXISTS IX_feedbacks_AnalysisVersion ON feedbacks (AnalysisVersion);
            CREATE INDEX IF NOT EXISTS IX_feedbacks_Assignee ON feedbacks (Assignee);
            """, ct);
        await transaction.CommitAsync(ct);
    }

    // SQLite cannot ORDER BY DateTimeOffset; store as long ticks to keep ordering portable across providers.
    private static readonly ValueConverter<DateTimeOffset, long> _dtoConverter =
        new(v => v.UtcTicks, v => new DateTimeOffset(v, TimeSpan.Zero));
    private static readonly ValueConverter<DateTimeOffset?, long?> _dtoNullableConverter =
        new(v => v.HasValue ? v.Value.UtcTicks : (long?)null,
            v => v.HasValue ? new DateTimeOffset(v.Value, TimeSpan.Zero) : (DateTimeOffset?)null);

    private const string VibeCodingListTableSql = """
        CREATE TABLE IF NOT EXISTS echo_vcl_connection (
            "Id" integer NOT NULL PRIMARY KEY,
            "Revision" text NOT NULL,
            "AccountId" bigint NOT NULL,
            "Username" text NOT NULL,
            "ProtectedApiKey" text NOT NULL,
            "ProjectLinksJson" text NOT NULL,
            "SettingsJson" text
        )
        """;

    /// <summary>Creates or upgrades VibeCodingList storage on SQLite or PostgreSQL.</summary>
    public async Task EnsureVibeCodingListStorageAsync(CancellationToken ct = default)
    {
        if (Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
        {
            await using var transaction = await Database.BeginTransactionAsync(ct);
            await Database.ExecuteSqlRawAsync(VibeCodingListTableSql, ct);
            var columns = await Database.SqlQueryRaw<string>("""
                SELECT name AS "Value" FROM pragma_table_info('echo_vcl_connection')
                """).ToListAsync(ct);
            if (!columns.Contains("SettingsJson", StringComparer.OrdinalIgnoreCase))
                await Database.ExecuteSqlRawAsync("""ALTER TABLE echo_vcl_connection ADD COLUMN "SettingsJson" text""", ct);
            await transaction.CommitAsync(ct);
            return;
        }

        await Database.ExecuteSqlRawAsync(VibeCodingListTableSql, ct);
        await Database.ExecuteSqlRawAsync("""ALTER TABLE echo_vcl_connection ADD COLUMN IF NOT EXISTS "SettingsJson" text""", ct);
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<VibeCodingListConnectionEntity>(e =>
        {
            e.ToTable("echo_vcl_connection");
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Revision).IsConcurrencyToken();
        });

        b.Entity<ProjectEntity>().Property(p => p.CreatedAt).HasConversion(_dtoConverter);
        b.Entity<ProjectEntity>().Property(p => p.ArchivedAt).HasConversion(_dtoNullableConverter);
        b.Entity<FeedbackEntity>().Property(f => f.CreatedAt).HasConversion(_dtoConverter);
        b.Entity<FeedbackEntity>().Property(f => f.DeletedAt).HasConversion(_dtoNullableConverter);
        b.Entity<FeedbackEntity>().Property(f => f.AnalyzedAt).HasConversion(_dtoNullableConverter);
        b.Entity<FeedbackCommentEntity>().Property(c => c.CreatedAt).HasConversion(_dtoConverter);

        b.Entity<ProjectEntity>(e =>
        {
            e.ToTable("projects");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.PublicKey).HasMaxLength(64).IsRequired();
            e.HasIndex(x => x.PublicKey).IsUnique();
            e.Property(x => x.AllowedOriginsJson).IsRequired();
            e.Property(x => x.RetentionDays);
            e.Property(x => x.CreatedAt);
            e.Property(x => x.ArchivedAt);
        });

        b.Entity<FeedbackEntity>(e =>
        {
            e.ToTable("feedbacks");
            e.HasKey(x => x.Id);
            e.Property(x => x.Type).HasMaxLength(16).IsRequired();
            e.Property(x => x.Text);
            e.Property(x => x.AudioBlobKey).HasMaxLength(512);
            e.Property(x => x.ScreenshotKey).HasMaxLength(512);
            e.Property(x => x.PageUrl).HasMaxLength(2048);
            e.Property(x => x.UserAgent).HasMaxLength(1024);
            e.Property(x => x.SubmitterJson);
            e.Property(x => x.SubmitterId).HasMaxLength(256);
            e.Property(x => x.CustomMetadataJson);
            e.Property(x => x.Category).HasMaxLength(32);
            e.Property(x => x.Status).HasMaxLength(16).IsRequired();
            e.Property(x => x.Priority);
            e.Property(x => x.ConsentText).HasMaxLength(2000);
            e.Property(x => x.CreatedAt);
            e.Property(x => x.DeletedAt);
            // Phase 2 fields.
            e.Property(x => x.Summary);
            e.Property(x => x.AnalysisVersion);
            e.Property(x => x.AnalyzedAt);
            e.Property(x => x.AnalysisError).HasMaxLength(2000);
            // Phase 3 field.
            e.Property(x => x.Assignee).HasMaxLength(256);
            e.HasIndex(x => new { x.ProjectId, x.CreatedAt });
            e.HasIndex(x => new { x.ProjectId, x.Status });
            e.HasIndex(x => x.SubmitterId);
            e.HasIndex(x => x.AnalysisVersion); // for "pending analysis" lookups
            e.HasIndex(x => x.Assignee);
        });

        b.Entity<FeedbackCommentEntity>(e =>
        {
            e.ToTable("feedback_comments");
            e.HasKey(x => x.Id);
            e.Property(x => x.Body).IsRequired();
            e.Property(x => x.Author).HasMaxLength(256).IsRequired();
            e.HasIndex(x => new { x.FeedbackId, x.CreatedAt });
        });
    }
}
