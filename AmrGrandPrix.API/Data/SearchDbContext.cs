using Microsoft.EntityFrameworkCore;
using AmrGrandPrix.API.Models.Search;

namespace AmrGrandPrix.API.Data;

/// <summary>
/// The only database access natural-language search (<c>Services/Ask</c>) has: read-only views in
/// the <c>search</c> schema holding public fields, so its queries can't reach Runners or the Identity
/// tables. The views are created by <see cref="ApplicationDbContext"/>'s migrations — never add
/// migrations for this context.
/// </summary>
public class SearchDbContext : DbContext
{
    public SearchDbContext(DbContextOptions<SearchDbContext> options) : base(options) { }

    public DbSet<SearchResultRow> Results { get; set; } = null!;
    public DbSet<SearchCourse> Courses { get; set; } = null!;
    public DbSet<SearchStandingRow> Standings { get; set; } = null!;
    public DbSet<SearchPointsRow> Points { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SearchResultRow>(entity =>
        {
            entity.ToView("race_results", "search");
            entity.HasKey(r => r.ResultId);
        });

        modelBuilder.Entity<SearchCourse>(entity =>
        {
            entity.ToView("courses", "search");
            entity.HasKey(c => c.RaceVariantId);
        });

        modelBuilder.Entity<SearchStandingRow>(entity =>
        {
            entity.ToView("grand_prix_standings", "search");
            entity.HasKey(s => s.StandingId);
        });

        modelBuilder.Entity<SearchPointsRow>(entity =>
        {
            entity.ToView("grand_prix_points", "search");
            entity.HasKey(p => p.PointsId);
        });
    }
}
