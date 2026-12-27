using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lanyard.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddKioskSignIn : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "SignInEnabled",
                table: "Clients",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "SignInIdleMinutes",
                table: "Clients",
                type: "integer",
                nullable: false,
                defaultValue: 2);

            migrationBuilder.AddColumn<bool>(
                name: "SignInWithPin",
                table: "Clients",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "SignInWithQr",
                table: "Clients",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "HasInput",
                table: "ClientProjectionSettings",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<int>(
                name: "SignInMode",
                table: "ClientProjectionSettings",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "KioskSignIns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CompanyId = table.Column<int>(type: "integer", nullable: false),
                    ClientId = table.Column<Guid>(type: "uuid", nullable: false),
                    DisplayIndex = table.Column<int>(type: "integer", nullable: false),
                    UserId = table.Column<string>(type: "text", nullable: false),
                    Method = table.Column<int>(type: "integer", nullable: false),
                    StartedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EndedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EndReason = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KioskSignIns", x => x.Id);
                    table.ForeignKey(
                        name: "FK_KioskSignIns_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_KioskSignIns_Clients_ClientId",
                        column: x => x.ClientId,
                        principalTable: "Clients",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_KioskSignIns_Companies_CompanyId",
                        column: x => x.CompanyId,
                        principalTable: "Companies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_KioskSignIns_ClientId_DisplayIndex",
                table: "KioskSignIns",
                columns: new[] { "ClientId", "DisplayIndex" },
                unique: true,
                filter: "\"EndedAtUtc\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_KioskSignIns_ClientId_StartedAtUtc",
                table: "KioskSignIns",
                columns: new[] { "ClientId", "StartedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_KioskSignIns_CompanyId",
                table: "KioskSignIns",
                column: "CompanyId");

            migrationBuilder.CreateIndex(
                name: "IX_KioskSignIns_StartedAtUtc",
                table: "KioskSignIns",
                column: "StartedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_KioskSignIns_UserId",
                table: "KioskSignIns",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "KioskSignIns");

            migrationBuilder.DropColumn(
                name: "SignInEnabled",
                table: "Clients");

            migrationBuilder.DropColumn(
                name: "SignInIdleMinutes",
                table: "Clients");

            migrationBuilder.DropColumn(
                name: "SignInWithPin",
                table: "Clients");

            migrationBuilder.DropColumn(
                name: "SignInWithQr",
                table: "Clients");

            migrationBuilder.DropColumn(
                name: "HasInput",
                table: "ClientProjectionSettings");

            migrationBuilder.DropColumn(
                name: "SignInMode",
                table: "ClientProjectionSettings");
        }
    }
}
