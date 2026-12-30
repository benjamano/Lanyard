using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lanyard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddShows : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ShowRevisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectionProgramId = table.Column<Guid>(type: "uuid", nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    RevisionNumber = table.Column<int>(type: "integer", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PublishedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PublishedByUserId = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: true),
                    ConvertedFromSteps = table.Column<bool>(type: "boolean", nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShowRevisions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ShowRevisions_ProjectionPrograms_ProjectionProgramId",
                        column: x => x.ProjectionProgramId,
                        principalTable: "ProjectionPrograms",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ShowScenes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ShowRevisionId = table.Column<Guid>(type: "uuid", nullable: false),
                    SortOrder = table.Column<int>(type: "integer", nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Layout = table.Column<int>(type: "integer", nullable: false),
                    BackgroundKind = table.Column<int>(type: "integer", nullable: false),
                    BackgroundColour = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    BackgroundFileId = table.Column<Guid>(type: "uuid", nullable: true),
                    BackgroundVolume = table.Column<int>(type: "integer", nullable: false),
                    BackgroundLoop = table.Column<bool>(type: "boolean", nullable: false),
                    ContinuePreviousBackground = table.Column<bool>(type: "boolean", nullable: false),
                    Transition = table.Column<int>(type: "integer", nullable: false),
                    TransitionMilliseconds = table.Column<int>(type: "integer", nullable: false),
                    AdvanceKind = table.Column<int>(type: "integer", nullable: false),
                    DurationMilliseconds = table.Column<int>(type: "integer", nullable: false),
                    AdvanceSettingsJson = table.Column<string>(type: "text", nullable: true),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShowScenes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ShowScenes_ShowRevisions_ShowRevisionId",
                        column: x => x.ShowRevisionId,
                        principalTable: "ShowRevisions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ShowSceneLayers",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ShowSceneId = table.Column<Guid>(type: "uuid", nullable: false),
                    Slot = table.Column<int>(type: "integer", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    SettingsJson = table.Column<string>(type: "text", nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShowSceneLayers", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ShowSceneLayers_ShowScenes_ShowSceneId",
                        column: x => x.ShowSceneId,
                        principalTable: "ShowScenes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ShowRevisions_ProjectionProgramId_State",
                table: "ShowRevisions",
                columns: new[] { "ProjectionProgramId", "State" },
                unique: true,
                filter: "\"IsActive\" AND \"State\" <> 2");

            migrationBuilder.CreateIndex(
                name: "IX_ShowSceneLayers_ShowSceneId",
                table: "ShowSceneLayers",
                column: "ShowSceneId");

            migrationBuilder.CreateIndex(
                name: "IX_ShowScenes_ShowRevisionId",
                table: "ShowScenes",
                column: "ShowRevisionId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ShowSceneLayers");

            migrationBuilder.DropTable(
                name: "ShowScenes");

            migrationBuilder.DropTable(
                name: "ShowRevisions");
        }
    }
}
