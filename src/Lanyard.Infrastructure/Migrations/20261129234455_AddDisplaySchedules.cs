using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lanyard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddDisplaySchedules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ClientProjectionScheduleSlots",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientProjectionSettingsId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectionProgramId = table.Column<Guid>(type: "uuid", nullable: false),
                    Days = table.Column<int>(type: "integer", nullable: false),
                    StartTime = table.Column<TimeOnly>(type: "time without time zone", nullable: false),
                    EndTime = table.Column<TimeOnly>(type: "time without time zone", nullable: false),
                    SortOrder = table.Column<int>(type: "integer", nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientProjectionScheduleSlots", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ClientProjectionScheduleSlots_ClientProjectionSettings_Clie~",
                        column: x => x.ClientProjectionSettingsId,
                        principalTable: "ClientProjectionSettings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ClientProjectionScheduleSlots_ProjectionPrograms_Projection~",
                        column: x => x.ProjectionProgramId,
                        principalTable: "ProjectionPrograms",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ClientProjectionScheduleSlots_ClientProjectionSettingsId",
                table: "ClientProjectionScheduleSlots",
                column: "ClientProjectionSettingsId");

            migrationBuilder.CreateIndex(
                name: "IX_ClientProjectionScheduleSlots_ProjectionProgramId",
                table: "ClientProjectionScheduleSlots",
                column: "ProjectionProgramId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ClientProjectionScheduleSlots");
        }
    }
}
