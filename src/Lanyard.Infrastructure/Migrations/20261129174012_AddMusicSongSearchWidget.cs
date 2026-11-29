using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lanyard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddMusicSongSearchWidget : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "MusicSongSearchWidget_AllowOnKioskScreens",
                table: "DashboardWidgets",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "MusicSongSearchWidget_ClientId",
                table: "DashboardWidgets",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "MusicSongSearchWidget_PlaylistId",
                table: "DashboardWidgets",
                type: "uuid",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MusicSongSearchWidget_AllowOnKioskScreens",
                table: "DashboardWidgets");

            migrationBuilder.DropColumn(
                name: "MusicSongSearchWidget_ClientId",
                table: "DashboardWidgets");

            migrationBuilder.DropColumn(
                name: "MusicSongSearchWidget_PlaylistId",
                table: "DashboardWidgets");
        }
    }
}
