using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lanyard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPartyParentPages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ParentChangesDaysBefore",
                table: "PartyLocationSettings",
                type: "integer",
                nullable: false,
                defaultValue: 2);

            migrationBuilder.AddColumn<string>(
                name: "VenueAddress",
                table: "PartyLocationSettings",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "VenuePhone",
                table: "PartyLocationSettings",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WhatToBring",
                table: "PartyLocationSettings",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PartyParentLinks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CompanyId = table.Column<int>(type: "integer", nullable: false),
                    PartyBookingId = table.Column<Guid>(type: "uuid", nullable: false),
                    ParentToken = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    InviteToken = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    TurnedOffUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TurnedOffByUserId = table.Column<string>(type: "text", nullable: true),
                    SentUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SentByUserId = table.Column<string>(type: "text", nullable: false),
                    ConfirmedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    BookedChildren = table.Column<int>(type: "integer", nullable: true),
                    BookedAdults = table.Column<int>(type: "integer", nullable: true),
                    ConfirmedChildren = table.Column<int>(type: "integer", nullable: true),
                    ConfirmedAdults = table.Column<int>(type: "integer", nullable: true),
                    AllergyNotes = table.Column<string>(type: "text", nullable: true),
                    AllergiesGiven = table.Column<bool>(type: "boolean", nullable: false),
                    AllergyConsentUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PartyParentLinks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PartyParentLinks_Companies_CompanyId",
                        column: x => x.CompanyId,
                        principalTable: "Companies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_PartyParentLinks_PartyBookings_PartyBookingId",
                        column: x => x.PartyBookingId,
                        principalTable: "PartyBookings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PartyParentLinks_CompanyId",
                table: "PartyParentLinks",
                column: "CompanyId");

            migrationBuilder.CreateIndex(
                name: "IX_PartyParentLinks_InviteToken",
                table: "PartyParentLinks",
                column: "InviteToken",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PartyParentLinks_ParentToken",
                table: "PartyParentLinks",
                column: "ParentToken",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PartyParentLinks_PartyBookingId",
                table: "PartyParentLinks",
                column: "PartyBookingId",
                unique: true,
                filter: "\"IsActive\"");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PartyParentLinks");

            migrationBuilder.DropColumn(
                name: "ParentChangesDaysBefore",
                table: "PartyLocationSettings");

            migrationBuilder.DropColumn(
                name: "VenueAddress",
                table: "PartyLocationSettings");

            migrationBuilder.DropColumn(
                name: "VenuePhone",
                table: "PartyLocationSettings");

            migrationBuilder.DropColumn(
                name: "WhatToBring",
                table: "PartyLocationSettings");
        }
    }
}
