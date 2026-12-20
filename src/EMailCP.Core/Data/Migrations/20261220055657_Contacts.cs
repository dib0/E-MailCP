using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EMailCP.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class Contacts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "HasContacts",
                table: "DavCollections",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "ContactsUrl",
                table: "DavAccounts",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "HasContacts",
                table: "DavCollections");

            migrationBuilder.DropColumn(
                name: "ContactsUrl",
                table: "DavAccounts");
        }
    }
}
