using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Messenger.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddClosersFlags : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AccepterClosed",
                table: "Rooms",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "RequesterClosed",
                table: "Rooms",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AccepterClosed",
                table: "Rooms");

            migrationBuilder.DropColumn(
                name: "RequesterClosed",
                table: "Rooms");
        }
    }
}
