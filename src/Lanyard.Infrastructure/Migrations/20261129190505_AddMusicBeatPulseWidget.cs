using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lanyard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddMusicBeatPulseWidget : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "MusicBeatPulseWidget_ClientId",
                table: "DashboardWidgets",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "MusicBeatPulseWidget_ShowBpm",
                table: "DashboardWidgets",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MusicBeatPulseWidget_Style",
                table: "DashboardWidgets",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MusicBeatPulseWidget_ClientId",
                table: "DashboardWidgets");

            migrationBuilder.DropColumn(
                name: "MusicBeatPulseWidget_ShowBpm",
                table: "DashboardWidgets");

            migrationBuilder.DropColumn(
                name: "MusicBeatPulseWidget_Style",
                table: "DashboardWidgets");
        }
    }
}
