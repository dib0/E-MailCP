using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EMailCP.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class SignIn : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "LoginId",
                table: "MailAccounts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "LoginId",
                table: "DavAccounts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ExternalLogins",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    UserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Provider = table.Column<string>(type: "TEXT", nullable: false),
                    IsForCalendars = table.Column<bool>(type: "INTEGER", nullable: false),
                    EmailAddress = table.Column<string>(type: "TEXT", nullable: false),
                    RefreshTokenProtected = table.Column<string>(type: "TEXT", nullable: false),
                    AccessTokenProtected = table.Column<string>(type: "TEXT", nullable: false),
                    AccessExpiresUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExternalLogins", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ExternalLogins_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MailAccounts_LoginId",
                table: "MailAccounts",
                column: "LoginId");

            migrationBuilder.CreateIndex(
                name: "IX_DavAccounts_LoginId",
                table: "DavAccounts",
                column: "LoginId");

            migrationBuilder.CreateIndex(
                name: "IX_ExternalLogins_UserId_Provider_IsForCalendars_EmailAddress",
                table: "ExternalLogins",
                columns: new[] { "UserId", "Provider", "IsForCalendars", "EmailAddress" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_DavAccounts_ExternalLogins_LoginId",
                table: "DavAccounts",
                column: "LoginId",
                principalTable: "ExternalLogins",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_MailAccounts_ExternalLogins_LoginId",
                table: "MailAccounts",
                column: "LoginId",
                principalTable: "ExternalLogins",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_DavAccounts_ExternalLogins_LoginId",
                table: "DavAccounts");

            migrationBuilder.DropForeignKey(
                name: "FK_MailAccounts_ExternalLogins_LoginId",
                table: "MailAccounts");

            migrationBuilder.DropTable(
                name: "ExternalLogins");

            migrationBuilder.DropIndex(
                name: "IX_MailAccounts_LoginId",
                table: "MailAccounts");

            migrationBuilder.DropIndex(
                name: "IX_DavAccounts_LoginId",
                table: "DavAccounts");

            migrationBuilder.DropColumn(
                name: "LoginId",
                table: "MailAccounts");

            migrationBuilder.DropColumn(
                name: "LoginId",
                table: "DavAccounts");
        }
    }
}
