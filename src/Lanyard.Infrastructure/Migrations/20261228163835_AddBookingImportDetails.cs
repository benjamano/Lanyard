using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lanyard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddBookingImportDetails : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ExternalFood",
                table: "PartyBookings",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ExternalHireKind",
                table: "PartyBookings",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ImportEmail",
                table: "BookingImportSettings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "ImportFood",
                table: "BookingImportSettings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "ImportHires",
                table: "BookingImportSettings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "ImportRequests",
                table: "BookingImportSettings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "BookingImportPartyTypes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CompanyId = table.Column<int>(type: "integer", nullable: false),
                    LocationId = table.Column<int>(type: "integer", nullable: false),
                    PartyType = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    HireKind = table.Column<int>(type: "integer", nullable: true),
                    UpdateDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedByUserId = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BookingImportPartyTypes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BookingImportPartyTypes_Companies_CompanyId",
                        column: x => x.CompanyId,
                        principalTable: "Companies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_BookingImportPartyTypes_Locations_LocationId",
                        column: x => x.LocationId,
                        principalTable: "Locations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PartyBookingRequests",
                columns: table => new
                {
                    PartyBookingId = table.Column<Guid>(type: "uuid", nullable: false),
                    CompanyId = table.Column<int>(type: "integer", nullable: false),
                    Text = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    ReadUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReadByUserId = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PartyBookingRequests", x => x.PartyBookingId);
                    table.ForeignKey(
                        name: "FK_PartyBookingRequests_Companies_CompanyId",
                        column: x => x.CompanyId,
                        principalTable: "Companies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_PartyBookingRequests_PartyBookings_PartyBookingId",
                        column: x => x.PartyBookingId,
                        principalTable: "PartyBookings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BookingImportPartyTypes_CompanyId",
                table: "BookingImportPartyTypes",
                column: "CompanyId");

            migrationBuilder.CreateIndex(
                name: "IX_BookingImportPartyTypes_LocationId_PartyType",
                table: "BookingImportPartyTypes",
                columns: new[] { "LocationId", "PartyType" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PartyBookingRequests_CompanyId",
                table: "PartyBookingRequests",
                column: "CompanyId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BookingImportPartyTypes");

            migrationBuilder.DropTable(
                name: "PartyBookingRequests");

            migrationBuilder.DropColumn(
                name: "ExternalFood",
                table: "PartyBookings");

            migrationBuilder.DropColumn(
                name: "ExternalHireKind",
                table: "PartyBookings");

            migrationBuilder.DropColumn(
                name: "ImportEmail",
                table: "BookingImportSettings");

            migrationBuilder.DropColumn(
                name: "ImportFood",
                table: "BookingImportSettings");

            migrationBuilder.DropColumn(
                name: "ImportHires",
                table: "BookingImportSettings");

            migrationBuilder.DropColumn(
                name: "ImportRequests",
                table: "BookingImportSettings");
        }
    }
}
