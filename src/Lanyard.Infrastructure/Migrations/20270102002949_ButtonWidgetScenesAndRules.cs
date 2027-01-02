using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lanyard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ButtonWidgetScenesAndRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ButtonWidget_AutomationRuleId",
                table: "DashboardWidgets",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ButtonWidget_DmxSceneId",
                table: "DashboardWidgets",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ButtonWidget_MomentarySeconds",
                table: "DashboardWidgets",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ButtonWidget_AutomationRuleId",
                table: "DashboardWidgets");

            migrationBuilder.DropColumn(
                name: "ButtonWidget_DmxSceneId",
                table: "DashboardWidgets");

            migrationBuilder.DropColumn(
                name: "ButtonWidget_MomentarySeconds",
                table: "DashboardWidgets");
        }
    }
}
