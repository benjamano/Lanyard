using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lanyard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddAutomaticPartyRooms : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "AutoRoomClearMinutes",
                table: "PartyLocationSettings",
                type: "integer",
                nullable: false,
                defaultValue: 30);

            migrationBuilder.AddColumn<bool>(
                name: "AutoRoomEnabled",
                table: "PartyLocationSettings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "AutoRoomSinceUtc",
                table: "PartyLocationSettings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RoomSource",
                table: "PartyBookings",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            // Every room set so far was chosen by someone: nothing set them automatically before this.
            migrationBuilder.Sql("""UPDATE "PartyBookings" SET "RoomSource" = 2 WHERE btrim(coalesce("Room", '')) <> '';""");

            migrationBuilder.CreateTable(
                name: "PartyRoomRules",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CompanyId = table.Column<int>(type: "integer", nullable: false),
                    LocationId = table.Column<int>(type: "integer", nullable: false),
                    SortOrder = table.Column<int>(type: "integer", nullable: false),
                    Words = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    AnyPrivateHire = table.Column<bool>(type: "boolean", nullable: false),
                    AllOthers = table.Column<bool>(type: "boolean", nullable: false),
                    WholeVenue = table.Column<bool>(type: "boolean", nullable: false),
                    RoomIds = table.Column<List<Guid>>(type: "uuid[]", nullable: false),
                    FromMinutes = table.Column<int>(type: "integer", nullable: false),
                    ForMinutes = table.Column<int>(type: "integer", nullable: true),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    UpdateDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedByUserId = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PartyRoomRules", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PartyRoomRules_Companies_CompanyId",
                        column: x => x.CompanyId,
                        principalTable: "Companies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_PartyRoomRules_Locations_LocationId",
                        column: x => x.LocationId,
                        principalTable: "Locations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PartyRoomRules_CompanyId",
                table: "PartyRoomRules",
                column: "CompanyId");

            migrationBuilder.CreateIndex(
                name: "IX_PartyRoomRules_LocationId",
                table: "PartyRoomRules",
                column: "LocationId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PartyRoomRules");

            migrationBuilder.DropColumn(
                name: "AutoRoomClearMinutes",
                table: "PartyLocationSettings");

            migrationBuilder.DropColumn(
                name: "AutoRoomEnabled",
                table: "PartyLocationSettings");

            migrationBuilder.DropColumn(
                name: "AutoRoomSinceUtc",
                table: "PartyLocationSettings");

            migrationBuilder.DropColumn(
                name: "RoomSource",
                table: "PartyBookings");
        }
    }
}
