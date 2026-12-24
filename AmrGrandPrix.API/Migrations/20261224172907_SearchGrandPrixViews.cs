using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AmrGrandPrix.API.Migrations
{
    /// <summary>
    /// Grand Prix standings and points for natural-language search. As with <see cref="SearchViews"/>:
    /// public fields only, and a later migration that drops or retypes a column these use must drop
    /// and recreate them.
    /// </summary>
    public partial class SearchGrandPrixViews : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE VIEW search.grand_prix_standings AS
                SELECT st."StandingId",
                       st."RunnerId",
                       ru."FirstName" || ' ' || ru."LastName" AS "RunnerName",
                       st."Year",
                       st."Division",
                       st."AgeCategory",
                       st."Rank",
                       st."TotalPoints",
                       COALESCE(gs."IsFinalized", FALSE) AS "IsFinal"
                FROM "GrandPrixStandings" st
                JOIN "Runners" ru ON ru."RunnerId" = st."RunnerId"
                LEFT JOIN "GrandPrixSeasons" gs ON gs."Year" = st."Year";

                CREATE VIEW search.grand_prix_points AS
                SELECT p."PointsId",
                       p."RunnerId",
                       p."RaceId",
                       s."Name" AS "Series",
                       v."Name" AS "Course",
                       p."Year",
                       r."Date" AS "RaceDate",
                       p."Division",
                       p."AgeCategory",
                       p."Points",
                       p."IsRecordBonus"
                FROM "GrandPrixPoints" p
                JOIN "Races" r ON r."RaceId" = p."RaceId"
                JOIN "RaceVariants" v ON v."RaceVariantId" = r."RaceVariantId"
                JOIN "RaceSeries" s ON s."RaceSeriesId" = v."RaceSeriesId";
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP VIEW search.grand_prix_points;
                DROP VIEW search.grand_prix_standings;
                """);
        }
    }
}
