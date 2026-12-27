using System;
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
            migrationBuilder.AddColumn<bool>(
                name: "AutoRoomEnabled",
                table: "PartyLocationSettings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "AutoRoomId",
                table: "PartyLocationSettings",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "AutoRoomSinceUtc",
                table: "PartyLocationSettings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AutoRoomWords",
                table: "PartyLocationSettings",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RoomSource",
                table: "PartyBookings",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            // Every room set so far was chosen by someone: nothing set them automatically before this.
            migrationBuilder.Sql("""UPDATE "PartyBookings" SET "RoomSource" = 2 WHERE btrim(coalesce("Room", '')) <> '';""");

            migrationBuilder.CreateIndex(
                name: "IX_PartyLocationSettings_AutoRoomId",
                table: "PartyLocationSettings",
                column: "AutoRoomId");

            migrationBuilder.AddForeignKey(
                name: "FK_PartyLocationSettings_PartyRooms_AutoRoomId",
                table: "PartyLocationSettings",
                column: "AutoRoomId",
                principalTable: "PartyRooms",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_PartyLocationSettings_PartyRooms_AutoRoomId",
                table: "PartyLocationSettings");

            migrationBuilder.DropIndex(
                name: "IX_PartyLocationSettings_AutoRoomId",
                table: "PartyLocationSettings");

            migrationBuilder.DropColumn(
                name: "AutoRoomEnabled",
                table: "PartyLocationSettings");

            migrationBuilder.DropColumn(
                name: "AutoRoomId",
                table: "PartyLocationSettings");

            migrationBuilder.DropColumn(
                name: "AutoRoomSinceUtc",
                table: "PartyLocationSettings");

            migrationBuilder.DropColumn(
                name: "AutoRoomWords",
                table: "PartyLocationSettings");

            migrationBuilder.DropColumn(
                name: "RoomSource",
                table: "PartyBookings");
        }
    }
}
