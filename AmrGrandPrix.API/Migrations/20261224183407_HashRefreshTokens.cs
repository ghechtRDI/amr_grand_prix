using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AmrGrandPrix.API.Migrations
{
    /// <summary>
    /// Refresh tokens are now stored hashed (<c>TokenService.HashRefreshToken</c>). Hashes the
    /// existing ones the same way, so nobody is signed out, and ends the sessions of accounts an
    /// admin has locked, which used to survive the lock. No schema change.
    /// </summary>
    public partial class HashRefreshTokens : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE "Users"
                SET "RefreshToken" = NULL, "RefreshTokenExpiryTime" = NULL
                WHERE "LockoutEnd" > now() + interval '1 day';

                UPDATE "Users"
                SET "RefreshToken" = encode(sha256(convert_to("RefreshToken", 'UTF8')), 'base64')
                WHERE "RefreshToken" IS NOT NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Hashes can't be reversed; everyone signs in again
            migrationBuilder.Sql("""
                UPDATE "Users" SET "RefreshToken" = NULL, "RefreshTokenExpiryTime" = NULL;
                """);
        }
    }
}
