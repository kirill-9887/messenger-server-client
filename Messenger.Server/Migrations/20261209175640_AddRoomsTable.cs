using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Messenger.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddRoomsTable : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Rooms",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    RequesterId = table.Column<Guid>(type: "uuid", nullable: false),
                    AccepterId = table.Column<Guid>(type: "uuid", nullable: false),
                    CipherAlgorithm = table.Column<int>(type: "integer", nullable: false),
                    CryptMode = table.Column<int>(type: "integer", nullable: false),
                    PaddingMode = table.Column<int>(type: "integer", nullable: false),
                    DhP = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    DhG = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    RequesterPublicKey = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    AccepterPublicKey = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Rooms", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Rooms_AccepterId",
                table: "Rooms",
                column: "AccepterId");

            migrationBuilder.CreateIndex(
                name: "IX_Rooms_RequesterId",
                table: "Rooms",
                column: "RequesterId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Rooms");
        }
    }
}
