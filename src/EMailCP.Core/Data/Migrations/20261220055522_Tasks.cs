using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EMailCP.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class Tasks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Until now only calendars with events were stored.
            migrationBuilder.AddColumn<bool>(
                name: "HasEvents",
                table: "DavCollections",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "HasTasks",
                table: "DavCollections",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "HasEvents",
                table: "DavCollections");

            migrationBuilder.DropColumn(
                name: "HasTasks",
                table: "DavCollections");
        }
    }
}
