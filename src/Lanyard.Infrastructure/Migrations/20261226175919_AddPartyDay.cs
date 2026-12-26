using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lanyard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPartyDay : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DelayMinutes",
                table: "PartyBookings",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "DelayStartUtc",
                table: "PartyBookings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PartyDaySteps",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CompanyId = table.Column<int>(type: "integer", nullable: false),
                    PartyBookingId = table.Column<Guid>(type: "uuid", nullable: false),
                    Day = table.Column<DateOnly>(type: "date", nullable: false),
                    Step = table.Column<int>(type: "integer", nullable: false),
                    DoneUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DoneByUserId = table.Column<string>(type: "text", nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    UndoneUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UndoneByUserId = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PartyDaySteps", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PartyDaySteps_Companies_CompanyId",
                        column: x => x.CompanyId,
                        principalTable: "Companies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_PartyDaySteps_PartyBookings_PartyBookingId",
                        column: x => x.PartyBookingId,
                        principalTable: "PartyBookings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PartyDaySteps_CompanyId",
                table: "PartyDaySteps",
                column: "CompanyId");

            migrationBuilder.CreateIndex(
                name: "IX_PartyDaySteps_PartyBookingId_Day_Step",
                table: "PartyDaySteps",
                columns: new[] { "PartyBookingId", "Day", "Step" },
                unique: true,
                filter: "\"IsActive\"");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PartyDaySteps");

            migrationBuilder.DropColumn(
                name: "DelayMinutes",
                table: "PartyBookings");

            migrationBuilder.DropColumn(
                name: "DelayStartUtc",
                table: "PartyBookings");
        }
    }
}
