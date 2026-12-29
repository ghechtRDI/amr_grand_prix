using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AmrGrandPrix.API.Migrations
{
    /// <inheritdoc />
    public partial class ResultSplits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RaceVariantSplits",
                columns: table => new
                {
                    RaceVariantSplitId = table.Column<Guid>(type: "uuid", nullable: false),
                    RaceVariantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Aliases = table.Column<List<string>>(type: "text[]", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    DisplayOrder = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RaceVariantSplits", x => x.RaceVariantSplitId);
                    table.ForeignKey(
                        name: "FK_RaceVariantSplits_RaceVariants_RaceVariantId",
                        column: x => x.RaceVariantId,
                        principalTable: "RaceVariants",
                        principalColumn: "RaceVariantId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "RaceResultSplits",
                columns: table => new
                {
                    RaceResultSplitId = table.Column<Guid>(type: "uuid", nullable: false),
                    ResultId = table.Column<Guid>(type: "uuid", nullable: false),
                    RaceVariantSplitId = table.Column<Guid>(type: "uuid", nullable: false),
                    Time = table.Column<TimeSpan>(type: "interval", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RaceResultSplits", x => x.RaceResultSplitId);
                    table.ForeignKey(
                        name: "FK_RaceResultSplits_RaceResults_ResultId",
                        column: x => x.ResultId,
                        principalTable: "RaceResults",
                        principalColumn: "ResultId",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_RaceResultSplits_RaceVariantSplits_RaceVariantSplitId",
                        column: x => x.RaceVariantSplitId,
                        principalTable: "RaceVariantSplits",
                        principalColumn: "RaceVariantSplitId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RaceResultSplits_RaceVariantSplitId",
                table: "RaceResultSplits",
                column: "RaceVariantSplitId");

            migrationBuilder.CreateIndex(
                name: "IX_RaceResultSplits_ResultId_RaceVariantSplitId",
                table: "RaceResultSplits",
                columns: new[] { "ResultId", "RaceVariantSplitId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RaceVariantSplits_RaceVariantId_Name_Kind",
                table: "RaceVariantSplits",
                columns: new[] { "RaceVariantId", "Name", "Kind" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RaceResultSplits");

            migrationBuilder.DropTable(
                name: "RaceVariantSplits");
        }
    }
}
