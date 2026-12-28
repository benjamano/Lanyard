using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lanyard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddBookedDatesAndTakings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ExternalBookedAtCheckedUtc",
                table: "PartyBookings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ExternalBookedAtUtc",
                table: "PartyBookings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "Takings",
                table: "BookedSessions",
                type: "numeric(10,2)",
                precision: 10,
                scale: 2,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ExternalBookedAtCheckedUtc",
                table: "PartyBookings");

            migrationBuilder.DropColumn(
                name: "ExternalBookedAtUtc",
                table: "PartyBookings");

            migrationBuilder.DropColumn(
                name: "Takings",
                table: "BookedSessions");
        }
    }
}
