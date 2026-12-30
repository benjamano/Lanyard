using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lanyard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddAudioClipSoundboardWidget : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "AudioClipSoundboardWidget_ClientId",
                table: "DashboardWidgets",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AudioClipSoundboardWidget_ClipIds",
                table: "DashboardWidgets",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AudioClipSoundboardWidget_Columns",
                table: "DashboardWidgets",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "AudioClipSoundboardWidget_PlayOnScreenKiosk",
                table: "DashboardWidgets",
                type: "boolean",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AudioClipSoundboardWidget_ClientId",
                table: "DashboardWidgets");

            migrationBuilder.DropColumn(
                name: "AudioClipSoundboardWidget_ClipIds",
                table: "DashboardWidgets");

            migrationBuilder.DropColumn(
                name: "AudioClipSoundboardWidget_Columns",
                table: "DashboardWidgets");

            migrationBuilder.DropColumn(
                name: "AudioClipSoundboardWidget_PlayOnScreenKiosk",
                table: "DashboardWidgets");
        }
    }
}
