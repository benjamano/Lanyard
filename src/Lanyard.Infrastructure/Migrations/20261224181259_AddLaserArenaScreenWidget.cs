using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lanyard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddLaserArenaScreenWidget : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "LaserArenaScreenWidget_ClientId",
                table: "DashboardWidgets",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LaserArenaScreenWidget_Period",
                table: "DashboardWidgets",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "LaserArenaScreenWidget_ShowParties",
                table: "DashboardWidgets",
                type: "boolean",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LaserArenaScreenWidget_ClientId",
                table: "DashboardWidgets");

            migrationBuilder.DropColumn(
                name: "LaserArenaScreenWidget_Period",
                table: "DashboardWidgets");

            migrationBuilder.DropColumn(
                name: "LaserArenaScreenWidget_ShowParties",
                table: "DashboardWidgets");
        }
    }
}
