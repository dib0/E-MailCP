using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EMailCP.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class Calendars : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DavAccounts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    UserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    DisplayName = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    ServerUrl = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: false),
                    Username = table.Column<string>(type: "TEXT", maxLength: 254, nullable: false),
                    PasswordProtected = table.Column<string>(type: "TEXT", nullable: false),
                    TimeZone = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DavAccounts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DavAccounts_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "DavCollections",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    DavAccountId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Url = table.Column<string>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    ReadEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    WriteEnabled = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DavCollections", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DavCollections_DavAccounts_DavAccountId",
                        column: x => x.DavAccountId,
                        principalTable: "DavAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DavAccounts_UserId",
                table: "DavAccounts",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_DavCollections_DavAccountId_Url",
                table: "DavCollections",
                columns: new[] { "DavAccountId", "Url" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DavCollections");

            migrationBuilder.DropTable(
                name: "DavAccounts");
        }
    }
}
