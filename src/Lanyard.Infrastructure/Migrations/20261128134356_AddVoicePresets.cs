using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lanyard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddVoicePresets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "VoicePresetId",
                table: "AudioClips",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "VoicePresets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CompanyId = table.Column<int>(type: "integer", nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    LocationId = table.Column<int>(type: "integer", nullable: true),
                    Engine = table.Column<int>(type: "integer", nullable: false),
                    VoiceId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Rate = table.Column<double>(type: "double precision", nullable: false),
                    Pitch = table.Column<int>(type: "integer", nullable: false),
                    EffectsJson = table.Column<string>(type: "text", nullable: false, defaultValue: "[]"),
                    CreateDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdateDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DeleteDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedByUserId = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VoicePresets", x => x.Id);
                    table.ForeignKey(
                        name: "FK_VoicePresets_AspNetUsers_CreatedByUserId",
                        column: x => x.CreatedByUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_VoicePresets_Companies_CompanyId",
                        column: x => x.CompanyId,
                        principalTable: "Companies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_VoicePresets_Locations_LocationId",
                        column: x => x.LocationId,
                        principalTable: "Locations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AudioClips_VoicePresetId",
                table: "AudioClips",
                column: "VoicePresetId");

            migrationBuilder.CreateIndex(
                name: "IX_VoicePresets_CompanyId",
                table: "VoicePresets",
                column: "CompanyId");

            migrationBuilder.CreateIndex(
                name: "IX_VoicePresets_CreatedByUserId",
                table: "VoicePresets",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_VoicePresets_LocationId",
                table: "VoicePresets",
                column: "LocationId");

            migrationBuilder.AddForeignKey(
                name: "FK_AudioClips_VoicePresets_VoicePresetId",
                table: "AudioClips",
                column: "VoicePresetId",
                principalTable: "VoicePresets",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AudioClips_VoicePresets_VoicePresetId",
                table: "AudioClips");

            migrationBuilder.DropTable(
                name: "VoicePresets");

            migrationBuilder.DropIndex(
                name: "IX_AudioClips_VoicePresetId",
                table: "AudioClips");

            migrationBuilder.DropColumn(
                name: "VoicePresetId",
                table: "AudioClips");
        }
    }
}
