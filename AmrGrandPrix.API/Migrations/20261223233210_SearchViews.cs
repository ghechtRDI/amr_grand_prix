using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AmrGrandPrix.API.Migrations
{
    /// <summary>
    /// Views behind natural-language search (<c>SearchDbContext</c>). They hold public fields only:
    /// don't add dates of birth, emails, alternate names, or notes. Postgres refuses to drop or
    /// retype a column a view uses, so a later migration that does must drop and recreate the view.
    /// </summary>
    public partial class SearchViews : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE SCHEMA search;

                CREATE VIEW search.race_results AS
                SELECT rr."ResultId",
                       rr."RaceId",
                       rr."RunnerId",
                       ru."FirstName" || ' ' || ru."LastName" AS "RunnerName",
                       s."Name" AS "Series",
                       v."Name" AS "Course",
                       r."Year",
                       r."Date" AS "RaceDate",
                       r."IsGrandPrixRace",
                       rr."Gender",
                       rr."AgeCategory",
                       rr."IsAgeInferred",
                       rr."Status",
                       rr."Time",
                       rr."Place",
                       rr."PlaceGender",
                       rr."IsNewRecord" AS "IsCourseRecord"
                FROM "RaceResults" rr
                JOIN "Runners" ru ON ru."RunnerId" = rr."RunnerId"
                JOIN "Races" r ON r."RaceId" = rr."RaceId"
                JOIN "RaceVariants" v ON v."RaceVariantId" = r."RaceVariantId"
                JOIN "RaceSeries" s ON s."RaceSeriesId" = v."RaceSeriesId";

                CREATE VIEW search.courses AS
                SELECT v."RaceVariantId",
                       s."Name" AS "Series",
                       v."Name" AS "Course",
                       v."Aliases",
                       v."DisplayOrder",
                       MIN(r."Year") AS "FirstYear",
                       MAX(r."Year") AS "LastYear"
                FROM "RaceVariants" v
                JOIN "RaceSeries" s ON s."RaceSeriesId" = v."RaceSeriesId"
                JOIN "Races" r ON r."RaceVariantId" = v."RaceVariantId"
                WHERE EXISTS (SELECT 1 FROM "RaceResults" rr WHERE rr."RaceId" = r."RaceId")
                GROUP BY v."RaceVariantId", s."Name";
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP VIEW search.courses;
                DROP VIEW search.race_results;
                DROP SCHEMA search;
                """);
        }
    }
}
