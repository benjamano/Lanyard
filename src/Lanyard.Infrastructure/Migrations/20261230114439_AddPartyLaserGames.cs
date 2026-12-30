using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lanyard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPartyLaserGames : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AddLaserGamesAutomatically",
                table: "PartyLocationSettings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "LaserGamesAddedUntilUtc",
                table: "PartyLocationSettings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LaserGamesPerParty",
                table: "PartyLocationSettings",
                type: "integer",
                nullable: false,
                defaultValue: 2);

            migrationBuilder.AddColumn<string>(
                name: "LaserPartyWords",
                table: "PartyLocationSettings",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PartyLaserGames",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CompanyId = table.Column<int>(type: "integer", nullable: false),
                    PartyBookingId = table.Column<Guid>(type: "uuid", nullable: false),
                    GameResultId = table.Column<Guid>(type: "uuid", nullable: false),
                    IsAutomatic = table.Column<bool>(type: "boolean", nullable: false),
                    AddedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    AddedByUserId = table.Column<string>(type: "text", nullable: true),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    RemovedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RemovedByUserId = table.Column<string>(type: "text", nullable: true),
                    IsUndone = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PartyLaserGames", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PartyLaserGames_Companies_CompanyId",
                        column: x => x.CompanyId,
                        principalTable: "Companies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_PartyLaserGames_GameResults_GameResultId",
                        column: x => x.GameResultId,
                        principalTable: "GameResults",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_PartyLaserGames_PartyBookings_PartyBookingId",
                        column: x => x.PartyBookingId,
                        principalTable: "PartyBookings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PartyLaserGames_CompanyId",
                table: "PartyLaserGames",
                column: "CompanyId");

            migrationBuilder.CreateIndex(
                name: "IX_PartyLaserGames_GameResultId",
                table: "PartyLaserGames",
                column: "GameResultId");

            migrationBuilder.CreateIndex(
                name: "IX_PartyLaserGames_PartyBookingId_GameResultId",
                table: "PartyLaserGames",
                columns: new[] { "PartyBookingId", "GameResultId" },
                unique: true,
                filter: "\"IsActive\"");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PartyLaserGames");

            migrationBuilder.DropColumn(
                name: "AddLaserGamesAutomatically",
                table: "PartyLocationSettings");

            migrationBuilder.DropColumn(
                name: "LaserGamesAddedUntilUtc",
                table: "PartyLocationSettings");

            migrationBuilder.DropColumn(
                name: "LaserGamesPerParty",
                table: "PartyLocationSettings");

            migrationBuilder.DropColumn(
                name: "LaserPartyWords",
                table: "PartyLocationSettings");
        }
    }
}
