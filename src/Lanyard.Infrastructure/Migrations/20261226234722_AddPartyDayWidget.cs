using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lanyard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPartyDayWidget : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "PartyDayWidget_LocationId",
                table: "DashboardWidgets",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "PartyDayWidget_ShowAllergies",
                table: "DashboardWidgets",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "PartyDayWidget_ShowNames",
                table: "DashboardWidgets",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "PartyDayWidget_ShowTimeline",
                table: "DashboardWidgets",
                type: "boolean",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PartyDayWidget_LocationId",
                table: "DashboardWidgets");

            migrationBuilder.DropColumn(
                name: "PartyDayWidget_ShowAllergies",
                table: "DashboardWidgets");

            migrationBuilder.DropColumn(
                name: "PartyDayWidget_ShowNames",
                table: "DashboardWidgets");

            migrationBuilder.DropColumn(
                name: "PartyDayWidget_ShowTimeline",
                table: "DashboardWidgets");
        }
    }
}
