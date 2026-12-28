using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lanyard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddNightlySelfTests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsNightly",
                table: "ClientSelfTestRuns",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "Parts",
                table: "ClientSelfTestRuns",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "NightlyTestAfterRestart",
                table: "Clients",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "NightlyTestEnabled",
                table: "Clients",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "NightlyTestHandledUtc",
                table: "Clients",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "NightlyTestParts",
                table: "Clients",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<TimeOnly>(
                name: "NightlyTestTime",
                table: "Clients",
                type: "time without time zone",
                nullable: false,
                defaultValue: new TimeOnly(4, 30, 0));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IsNightly",
                table: "ClientSelfTestRuns");

            migrationBuilder.DropColumn(
                name: "Parts",
                table: "ClientSelfTestRuns");

            migrationBuilder.DropColumn(
                name: "NightlyTestAfterRestart",
                table: "Clients");

            migrationBuilder.DropColumn(
                name: "NightlyTestEnabled",
                table: "Clients");

            migrationBuilder.DropColumn(
                name: "NightlyTestHandledUtc",
                table: "Clients");

            migrationBuilder.DropColumn(
                name: "NightlyTestParts",
                table: "Clients");

            migrationBuilder.DropColumn(
                name: "NightlyTestTime",
                table: "Clients");
        }
    }
}
