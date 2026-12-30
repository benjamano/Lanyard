using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lanyard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddMusicUpNextWidget : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "MusicUpNextWidget_ClientId",
                table: "DashboardWidgets",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MusicUpNextWidget_MaxItems",
                table: "DashboardWidgets",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "MusicUpNextWidget_ShowPendingPlaylist",
                table: "DashboardWidgets",
                type: "boolean",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MusicUpNextWidget_ClientId",
                table: "DashboardWidgets");

            migrationBuilder.DropColumn(
                name: "MusicUpNextWidget_MaxItems",
                table: "DashboardWidgets");

            migrationBuilder.DropColumn(
                name: "MusicUpNextWidget_ShowPendingPlaylist",
                table: "DashboardWidgets");
        }
    }
}
