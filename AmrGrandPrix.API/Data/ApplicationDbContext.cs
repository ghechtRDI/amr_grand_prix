using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using AmrGrandPrix.API.Models;

namespace AmrGrandPrix.API.Data;

public class ApplicationDbContext : IdentityDbContext<ApplicationUser>
{
    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
        : base(options)
    {
    }

    // Race Results DbSets
    public DbSet<Race> Races { get; set; } = null!;
    public DbSet<RaceSeries> RaceSeries { get; set; } = null!;
    public DbSet<RaceVariant> RaceVariants { get; set; } = null!;
    public DbSet<RaceVariantSplit> RaceVariantSplits { get; set; } = null!;
    public DbSet<Runner> Runners { get; set; } = null!;
    public DbSet<RaceResult> RaceResults { get; set; } = null!;
    public DbSet<RaceResultSplit> RaceResultSplits { get; set; } = null!;
    public DbSet<GrandPrixPoints> GrandPrixPoints { get; set; } = null!;
    public DbSet<GrandPrixStanding> GrandPrixStandings { get; set; } = null!;
    public DbSet<GrandPrixSeason> GrandPrixSeasons { get; set; } = null!;
    public DbSet<UploadBatch> UploadBatches { get; set; } = null!;
    public DbSet<RunnerClaim> RunnerClaims { get; set; } = null!;
    public DbSet<RunnerNotDuplicate> RunnerNotDuplicates { get; set; } = null!;
    public DbSet<ResultReport> ResultReports { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        // Customize Identity table names
        builder.Entity<ApplicationUser>(entity =>
        {
            entity.ToTable("Users");

            entity.HasOne(u => u.Runner)
                .WithMany()
                .HasForeignKey(u => u.RunnerId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<IdentityRole>(entity =>
        {
            entity.ToTable("Roles");
        });

        builder.Entity<IdentityUserRole<string>>(entity =>
        {
            entity.ToTable("UserRoles");
        });

        builder.Entity<IdentityUserClaim<string>>(entity =>
        {
            entity.ToTable("UserClaims");
        });

        builder.Entity<IdentityUserLogin<string>>(entity =>
        {
            entity.ToTable("UserLogins");
        });

        builder.Entity<IdentityRoleClaim<string>>(entity =>
        {
            entity.ToTable("RoleClaims");
        });

        builder.Entity<IdentityUserToken<string>>(entity =>
        {
            entity.ToTable("UserTokens");
        });

        // Configure Race entity
        builder.Entity<Race>(entity =>
        {
            entity.HasKey(r => r.RaceId);
            entity.HasIndex(r => r.Year);
            entity.HasIndex(r => new { r.Year, r.IsGrandPrixRace });

            entity.Property(r => r.Date).IsRequired();
            entity.Property(r => r.Year).IsRequired();

            // One running of a variant per year
            entity.HasIndex(r => new { r.RaceVariantId, r.Year }).IsUnique();

            entity.HasOne(r => r.RaceVariant)
                .WithMany(v => v.Races)
                .HasForeignKey(r => r.RaceVariantId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // Configure RaceSeries entity
        builder.Entity<RaceSeries>(entity =>
        {
            entity.HasKey(s => s.RaceSeriesId);
            entity.HasIndex(s => s.Name).IsUnique();

            entity.Property(s => s.Name).IsRequired().HasMaxLength(200);
        });

        // Configure GrandPrixSeason entity (key is the year itself, not generated)
        builder.Entity<GrandPrixSeason>(entity =>
        {
            entity.HasKey(s => s.Year);
            entity.Property(s => s.Year).ValueGeneratedNever();
        });

        // Configure RaceVariant entity
        builder.Entity<RaceVariant>(entity =>
        {
            entity.HasKey(v => v.RaceVariantId);
            entity.HasIndex(v => new { v.RaceSeriesId, v.Name }).IsUnique();

            entity.Property(v => v.Name).IsRequired().HasMaxLength(100);

            entity.HasOne(v => v.RaceSeries)
                .WithMany(s => s.Variants)
                .HasForeignKey(v => v.RaceSeriesId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Configure RaceVariantSplit entity
        builder.Entity<RaceVariantSplit>(entity =>
        {
            entity.HasKey(s => s.RaceVariantSplitId);
            entity.HasIndex(s => new { s.RaceVariantId, s.Name, s.Kind }).IsUnique();

            entity.HasOne(s => s.RaceVariant)
                .WithMany(v => v.Splits)
                .HasForeignKey(s => s.RaceVariantId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Configure Runner entity
        builder.Entity<Runner>(entity =>
        {
            entity.HasKey(r => r.RunnerId);
            entity.HasIndex(r => new { r.LastName, r.FirstName });
            entity.HasIndex(r => r.Email);

            entity.Property(r => r.FirstName).IsRequired().HasMaxLength(100);
            entity.Property(r => r.LastName).IsRequired().HasMaxLength(100);
            entity.Property(r => r.Gender).IsRequired();
            entity.Ignore(r => r.FullName); // Computed property, not stored in DB
            // Computed from EstimatedDobEarliest/EstimatedDobLatest, which are the stored columns
            entity.Ignore(r => r.EstimatedBirthRange);
            entity.Ignore(r => r.EstimatedBirthYear);
        });

        // Configure RaceResult entity
        builder.Entity<RaceResult>(entity =>
        {
            entity.HasKey(r => r.ResultId);
            entity.HasIndex(r => r.RaceId);
            entity.HasIndex(r => r.RunnerId);
            entity.HasIndex(r => r.UploadBatchId);
            // One result per runner per race (SaveResults skips repeats; this is the backstop)
            entity.HasIndex(r => new { r.RaceId, r.RunnerId }).IsUnique();

            entity.Property(r => r.Gender).IsRequired();
            entity.Property(r => r.Status).IsRequired();

            // Configure relationships
            entity.HasOne(r => r.Race)
                .WithMany(race => race.Results)
                .HasForeignKey(r => r.RaceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(r => r.Runner)
                .WithMany(runner => runner.Results)
                .HasForeignKey(r => r.RunnerId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(r => r.UploadBatch)
                .WithMany(batch => batch.Results)
                .HasForeignKey(r => r.UploadBatchId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // Configure RaceResultSplit entity
        builder.Entity<RaceResultSplit>(entity =>
        {
            entity.HasKey(s => s.RaceResultSplitId);
            entity.HasIndex(s => new { s.ResultId, s.RaceVariantSplitId }).IsUnique();

            entity.HasOne(s => s.Result)
                .WithMany(r => r.Splits)
                .HasForeignKey(s => s.ResultId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(s => s.Split)
                .WithMany(d => d.ResultSplits)
                .HasForeignKey(s => s.RaceVariantSplitId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // Configure GrandPrixPoints entity
        builder.Entity<GrandPrixPoints>(entity =>
        {
            entity.HasKey(p => p.PointsId);
            entity.HasIndex(p => new { p.Year, p.Division });
            entity.HasIndex(p => p.RunnerId);
            entity.HasIndex(p => new { p.RunnerId, p.Year, p.Division });

            entity.Property(p => p.Year).IsRequired();
            entity.Property(p => p.Division).IsRequired();
            entity.Property(p => p.Points).IsRequired();

            // Configure relationships
            entity.HasOne(p => p.Runner)
                .WithMany(runner => runner.GrandPrixPoints)
                .HasForeignKey(p => p.RunnerId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(p => p.Result)
                .WithMany(result => result.GrandPrixPoints)
                .HasForeignKey(p => p.ResultId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Configure GrandPrixStanding entity
        builder.Entity<GrandPrixStanding>(entity =>
        {
            entity.HasKey(s => s.StandingId);
            entity.HasIndex(s => new { s.Year, s.Division, s.Rank });
            entity.HasIndex(s => s.RunnerId);
            entity.HasIndex(s => new { s.RunnerId, s.Year });

            entity.Property(s => s.Year).IsRequired();
            entity.Property(s => s.Division).IsRequired();
            entity.Property(s => s.TotalPoints).IsRequired();
            entity.Property(s => s.Rank).IsRequired();

            // Configure relationship
            entity.HasOne(s => s.Runner)
                .WithMany(runner => runner.GrandPrixStandings)
                .HasForeignKey(s => s.RunnerId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Configure UploadBatch entity
        builder.Entity<UploadBatch>(entity =>
        {
            entity.HasKey(b => b.UploadBatchId);
            entity.HasIndex(b => b.RaceId);
            entity.HasIndex(b => b.UploadedAt);

            entity.Property(b => b.FileName).IsRequired().HasMaxLength(255);
            entity.Property(b => b.FileType).IsRequired();
            entity.Property(b => b.Status).IsRequired();
            entity.Property(b => b.UploadedBy).IsRequired();
            entity.PrimitiveCollection(b => b.IncludedVariantIds).HasDefaultValueSql("'{}'");
            entity.PrimitiveCollection(b => b.KnownVariants).HasDefaultValueSql("'{}'");
            entity.HasIndex(b => b.Status);

            // Configure relationship
            entity.HasOne(b => b.Race)
                .WithMany(race => race.UploadBatches)
                .HasForeignKey(b => b.RaceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(b => b.RaceSeries)
                .WithMany()
                .HasForeignKey(b => b.RaceSeriesId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Configure RunnerClaim entity
        builder.Entity<RunnerClaim>(entity =>
        {
            entity.HasKey(c => c.ClaimId);
            entity.HasIndex(c => c.RunnerId);
            entity.HasIndex(c => c.ApplicationUserId);

            entity.Property(c => c.Status).IsRequired();

            entity.HasOne(c => c.ApplicationUser)
                .WithMany()
                .HasForeignKey(c => c.ApplicationUserId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(c => c.Runner)
                .WithMany()
                .HasForeignKey(c => c.RunnerId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Configure RunnerNotDuplicate entity
        builder.Entity<RunnerNotDuplicate>(entity =>
        {
            entity.HasIndex(n => new { n.RunnerAId, n.RunnerBId }).IsUnique();
            entity.HasIndex(n => n.RunnerBId);

            entity.HasOne(n => n.RunnerA)
                .WithMany()
                .HasForeignKey(n => n.RunnerAId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(n => n.RunnerB)
                .WithMany()
                .HasForeignKey(n => n.RunnerBId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Configure ResultReport entity
        builder.Entity<ResultReport>(entity =>
        {
            entity.HasKey(r => r.ReportId);
            entity.HasIndex(r => r.SubmittedAt);
            entity.HasIndex(r => r.Status);

            entity.Property(r => r.Status).IsRequired();

            entity.HasOne(r => r.Race)
                .WithMany()
                .HasForeignKey(r => r.RaceId)
                .OnDelete(DeleteBehavior.SetNull);
        });
    }
}
