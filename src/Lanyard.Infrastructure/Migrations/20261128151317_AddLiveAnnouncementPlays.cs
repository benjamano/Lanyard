using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lanyard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddLiveAnnouncementPlays : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "AudioClipId",
                table: "AudioClipPlays",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<string>(
                name: "AnnouncementText",
                table: "AudioClipPlays",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Live announcements have no clip, so they can't survive AudioClipId becoming required.
            migrationBuilder.Sql("DELETE FROM \"AudioClipPlays\" WHERE \"AudioClipId\" IS NULL;");

            migrationBuilder.DropColumn(
                name: "AnnouncementText",
                table: "AudioClipPlays");

            migrationBuilder.AlterColumn<Guid>(
                name: "AudioClipId",
                table: "AudioClipPlays",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);
        }
    }
}
