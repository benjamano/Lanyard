using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lanyard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddGameResultShareToken : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ShareLocationId",
                table: "GameResults",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ShareToken",
                table: "GameResults",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_GameResults_ShareToken",
                table: "GameResults",
                column: "ShareToken",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_GameResults_ShareToken",
                table: "GameResults");

            migrationBuilder.DropColumn(
                name: "ShareLocationId",
                table: "GameResults");

            migrationBuilder.DropColumn(
                name: "ShareToken",
                table: "GameResults");
        }
    }
}
