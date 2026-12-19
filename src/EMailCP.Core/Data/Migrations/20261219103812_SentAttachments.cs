using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EMailCP.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class SentAttachments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Attachments",
                table: "SentMail",
                type: "TEXT",
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Attachments",
                table: "SentMail");
        }
    }
}
