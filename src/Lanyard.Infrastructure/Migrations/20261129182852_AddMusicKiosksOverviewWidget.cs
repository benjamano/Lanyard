using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lanyard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddMusicKiosksOverviewWidget : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "MusicKiosksOverviewWidget_LocationId",
                table: "DashboardWidgets",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "MusicKiosksOverviewWidget_ShowMasterButtons",
                table: "DashboardWidgets",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "MusicKiosksOverviewWidget_ShowVolume",
                table: "DashboardWidgets",
                type: "boolean",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MusicKiosksOverviewWidget_LocationId",
                table: "DashboardWidgets");

            migrationBuilder.DropColumn(
                name: "MusicKiosksOverviewWidget_ShowMasterButtons",
                table: "DashboardWidgets");

            migrationBuilder.DropColumn(
                name: "MusicKiosksOverviewWidget_ShowVolume",
                table: "DashboardWidgets");
        }
    }
}
