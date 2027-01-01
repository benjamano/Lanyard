using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lanyard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddLightingScenesWidget : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "LightingScenesWidget_ClientId",
                table: "DashboardWidgets",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LightingScenesWidget_Columns",
                table: "DashboardWidgets",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LightingScenesWidget_MomentarySeconds",
                table: "DashboardWidgets",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LightingScenesWidget_SceneIds",
                table: "DashboardWidgets",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LightingScenesWidget_ClientId",
                table: "DashboardWidgets");

            migrationBuilder.DropColumn(
                name: "LightingScenesWidget_Columns",
                table: "DashboardWidgets");

            migrationBuilder.DropColumn(
                name: "LightingScenesWidget_MomentarySeconds",
                table: "DashboardWidgets");

            migrationBuilder.DropColumn(
                name: "LightingScenesWidget_SceneIds",
                table: "DashboardWidgets");
        }
    }
}
