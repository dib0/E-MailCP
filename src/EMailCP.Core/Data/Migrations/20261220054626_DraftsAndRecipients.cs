using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EMailCP.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class DraftsAndRecipients : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AllowedRecipients",
                table: "MailAccounts",
                type: "TEXT",
                maxLength: 4000,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<bool>(
                name: "DraftsEnabled",
                table: "MailAccounts",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "DraftsFolder",
                table: "MailAccounts",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "SaveSentCopy",
                table: "MailAccounts",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "SentFolder",
                table: "MailAccounts",
                type: "TEXT",
                maxLength: 200,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AllowedRecipients",
                table: "MailAccounts");

            migrationBuilder.DropColumn(
                name: "DraftsEnabled",
                table: "MailAccounts");

            migrationBuilder.DropColumn(
                name: "DraftsFolder",
                table: "MailAccounts");

            migrationBuilder.DropColumn(
                name: "SaveSentCopy",
                table: "MailAccounts");

            migrationBuilder.DropColumn(
                name: "SentFolder",
                table: "MailAccounts");
        }
    }
}
