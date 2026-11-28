using System.Text.Json;
using EchoWave.Application.Abstractions;
using EchoWave.Domain;
using EchoWave.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Storage;

namespace EchoWave.Infrastructure.Persistence;

/// <summary>The PostgreSQL 16 database of LLD 9.2 and 9.3. Tables and columns are snake_case; enums are stored as text.</summary>
public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options), IAppDbContext
{
    public DbSet<User> Users => Set<User>();

    public DbSet<Dataset> Datasets => Set<Dataset>();

    public DbSet<AnnotationTask> Tasks => Set<AnnotationTask>();

    public DbSet<CineLoop> CineLoops => Set<CineLoop>();

    public DbSet<Frame> Frames => Set<Frame>();

    public DbSet<AnchorFrame> AnchorFrames => Set<AnchorFrame>();

    public DbSet<Annotation> Annotations => Set<Annotation>();

    public DbSet<AnnotationRevision> AnnotationRevisions => Set<AnnotationRevision>();

    public DbSet<PropagationJob> PropagationJobs => Set<PropagationJob>();

    public DbSet<PropagationInterval> PropagationIntervals => Set<PropagationInterval>();

    public DbSet<FrameResult> FrameResults => Set<FrameResult>();

    public DbSet<AnnotationSetVersion> SetVersions => Set<AnnotationSetVersion>();

    public DbSet<ReviewDecision> ReviewDecisions => Set<ReviewDecision>();

    public DbSet<LoopReturn> LoopReturns => Set<LoopReturn>();

    public DbSet<ModelVersion> ModelVersions => Set<ModelVersion>();

    public DbSet<ExportJob> ExportJobs => Set<ExportJob>();

    public DbSet<AuditLogEntry> AuditLog => Set<AuditLogEntry>();

    /// <summary>Idempotency-Key records of the API (LLD 11.2); not part of the application's model.</summary>
    public DbSet<IdempotencyRecord> IdempotencyKeys => Set<IdempotencyRecord>();

    public void ClearChanges() => ChangeTracker.Clear();

    public Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken ct) => Database.BeginTransactionAsync(ct);

    public Task LockLoopAsync(Guid loopId, CancellationToken ct) =>
        Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM cine_loops WHERE id = {loopId} FOR UPDATE", ct);

    public Task LockAccountsAsync(Guid userId, CancellationToken ct) =>
        Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM users WHERE id = {userId} OR (role = 'Manager' AND NOT is_suspended) ORDER BY id FOR UPDATE", ct);

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        // The data dictionary stores enums as text (target_structure text, status text, ...).
        foreach (var enumType in typeof(LoopStatus).Assembly.GetTypes().Where(type => type.IsEnum))
        {
            configurationBuilder.Properties(enumType).HaveConversion<string>();
        }
    }

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<User>(e =>
        {
            e.ToTable("users");
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => x.Username).IsUnique();
        });

        model.Entity<Dataset>(e =>
        {
            e.ToTable("datasets", t =>
            {
                t.HasCheckConstraint("ck_datasets_thresholds", Between("lv_cavity_threshold") + " AND " + Between("myocardium_threshold") + " AND " + Between("left_atrium_threshold"));
                t.HasCheckConstraint("ck_datasets_minimum_anchors", "minimum_anchors >= 2");
            });
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => x.Name).IsUnique();
        });

        model.Entity<AnnotationTask>(e =>
        {
            e.ToTable("annotation_tasks", t =>
            {
                t.HasCheckConstraint("ck_annotation_tasks_annotator_is_not_reviewer", "annotator_id <> reviewer_id");
                t.HasCheckConstraint("ck_annotation_tasks_threshold_override", "threshold_override IS NULL OR " + Between("threshold_override"));
            });
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasOne<Dataset>().WithMany().HasForeignKey(x => x.DatasetId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.AnnotatorId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.ReviewerId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<CineLoop>(e =>
        {
            e.ToTable("cine_loops", t => t.HasCheckConstraint("ck_cine_loops_frame_count", "frame_count BETWEEN 2 AND 300"));
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => new { x.DatasetId, x.SourceSha256 }).IsUnique();
            e.HasOne<Dataset>().WithMany().HasForeignKey(x => x.DatasetId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<AnnotationTask>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<Frame>(e =>
        {
            e.ToTable("frames");
            e.HasKey(x => new { x.LoopId, x.FrameIndex });
            e.HasOne<CineLoop>().WithMany().HasForeignKey(x => x.LoopId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<AnchorFrame>(e =>
        {
            e.ToTable("anchor_frames");
            e.HasKey(x => new { x.LoopId, x.FrameIndex });
            e.HasOne<CineLoop>().WithMany().HasForeignKey(x => x.LoopId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<Annotation>(e =>
        {
            e.ToTable("annotations");
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => new { x.LoopId, x.FrameIndex, x.Scope, x.VersionNumber }).IsUnique().AreNullsDistinct(false);
            e.HasOne<CineLoop>().WithMany().HasForeignKey(x => x.LoopId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(x => x.Revisions).WithOne().HasForeignKey(x => x.AnnotationId).OnDelete(DeleteBehavior.Restrict);
            e.Ignore(x => x.Current);
        });

        model.Entity<AnnotationRevision>(e =>
        {
            e.ToTable("annotation_revisions");
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => new { x.AnnotationId, x.RevisionNo }).IsUnique();
            e.Property(x => x.Box).HasColumnType("jsonb").HasConversion(box => RoiBoxJson.Write(box!), json => RoiBoxJson.Read(json));
            e.HasOne<User>().WithMany().HasForeignKey(x => x.AuthorId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ModelVersion>().WithMany().HasForeignKey(x => x.ModelVersionId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<PropagationJob>(e =>
        {
            e.ToTable("propagation_jobs");
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => x.LoopId).IsUnique().HasFilter("status IN ('Queued', 'Running')").HasDatabaseName("ux_propagation_jobs_one_active_per_loop");
            e.HasOne<CineLoop>().WithMany().HasForeignKey(x => x.LoopId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.RequestedBy).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(x => x.Intervals).WithOne().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
            e.ToTable(t => t.HasCheckConstraint(
                "ck_propagation_jobs_repropagation",
                "(purpose = 'Repropagation') = (version_number IS NOT NULL AND rejected_frame IS NOT NULL)"));
        });

        model.Entity<PropagationInterval>(e =>
        {
            e.ToTable("propagation_intervals");
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => new { x.JobId, x.Start }).IsUnique();
        });

        model.Entity<FrameResult>(e =>
        {
            e.ToTable("propagation_frame_results");
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => new { x.JobId, x.FrameIndex }).IsUnique();
            e.HasOne<PropagationJob>().WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<AnnotationSetVersion>(e =>
        {
            e.ToTable("annotation_set_versions");
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => new { x.LoopId, x.Number }).IsUnique();
            e.HasOne<CineLoop>().WithMany().HasForeignKey(x => x.LoopId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.CreatedBy).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<ReviewDecision>(e =>
        {
            e.ToTable("review_decisions");
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => new { x.LoopId, x.VersionNumber, x.FrameIndex }).IsUnique();
            e.HasOne<CineLoop>().WithMany().HasForeignKey(x => x.LoopId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.ReviewerId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<LoopReturn>(e =>
        {
            e.ToTable("loop_returns");
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasOne<CineLoop>().WithMany().HasForeignKey(x => x.LoopId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.ReviewerId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<ModelVersion>(e =>
        {
            e.ToTable("model_versions");
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => new { x.ModelId, x.Version }).IsUnique();
        });

        model.Entity<ExportJob>(e =>
        {
            e.ToTable("export_jobs");
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.LoopIds).HasColumnType("uuid[]");
            e.HasOne<User>().WithMany().HasForeignKey(x => x.RequestedBy).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<IdempotencyRecord>(e =>
        {
            e.ToTable("idempotency_keys");
            e.HasKey(x => new { x.UserId, x.Key });
            e.Property(x => x.Key).HasMaxLength(200);
            e.HasIndex(x => x.CreatedAt);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<AuditLogEntry>(e =>
        {
            e.ToTable("audit_log");
            e.Property(x => x.Id).UseIdentityAlwaysColumn();
            e.Property(x => x.DetailsJson).HasColumnType("jsonb");
            e.HasIndex(x => x.LoopId);
        });
    }

    private static string Between(string column) => $"{column} > 0 AND {column} < 1";
}

/// <summary>ROI boxes are stored as JSON {x, y, width, height} (LLD 9.1).</summary>
internal static class RoiBoxJson
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static string Write(RoiBox box) => JsonSerializer.Serialize(box, Options);

    public static RoiBox? Read(string json) => JsonSerializer.Deserialize<RoiBox>(json, Options);
}

/// <summary>Lets `dotnet ef` build the model without the API. Migrations need no live database.</summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var connection = Environment.GetEnvironmentVariable("ECHOWAVE_DB") ?? "Host=localhost;Database=echowave;Username=echowave";
        return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).UseSnakeCaseNamingConvention().Options);
    }
}
