using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Messenger.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddRoomKeySize : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "KeySize",
                table: "Rooms",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "KeySize",
                table: "Rooms");
        }
    }
}
