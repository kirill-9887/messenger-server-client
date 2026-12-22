using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Messenger.Server.Migrations
{
    /// <inheritdoc />
    public partial class ChangeContactsDataFormat : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Contacts_Users_AddresseeId",
                table: "Contacts");

            migrationBuilder.DropForeignKey(
                name: "FK_Contacts_Users_RequesterId",
                table: "Contacts");

            migrationBuilder.DropIndex(
                name: "IX_Contacts_RequesterId_AddresseeId",
                table: "Contacts");

            migrationBuilder.RenameColumn(
                name: "AddresseeId",
                table: "Contacts",
                newName: "UserBId");

            migrationBuilder.RenameIndex(
                name: "IX_Contacts_AddresseeId",
                table: "Contacts",
                newName: "IX_Contacts_UserBId");

            migrationBuilder.AddColumn<Guid>(
                name: "UserAId",
                table: "Contacts",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.CreateIndex(
                name: "IX_Contacts_UserAId_UserBId",
                table: "Contacts",
                columns: new[] { "UserAId", "UserBId" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Contacts_Users_UserAId",
                table: "Contacts",
                column: "UserAId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Contacts_Users_UserBId",
                table: "Contacts",
                column: "UserBId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Contacts_Users_UserAId",
                table: "Contacts");

            migrationBuilder.DropForeignKey(
                name: "FK_Contacts_Users_UserBId",
                table: "Contacts");

            migrationBuilder.DropIndex(
                name: "IX_Contacts_UserAId_UserBId",
                table: "Contacts");

            migrationBuilder.DropColumn(
                name: "UserAId",
                table: "Contacts");

            migrationBuilder.RenameColumn(
                name: "UserBId",
                table: "Contacts",
                newName: "AddresseeId");

            migrationBuilder.RenameIndex(
                name: "IX_Contacts_UserBId",
                table: "Contacts",
                newName: "IX_Contacts_AddresseeId");

            migrationBuilder.CreateIndex(
                name: "IX_Contacts_RequesterId_AddresseeId",
                table: "Contacts",
                columns: new[] { "RequesterId", "AddresseeId" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Contacts_Users_AddresseeId",
                table: "Contacts",
                column: "AddresseeId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Contacts_Users_RequesterId",
                table: "Contacts",
                column: "RequesterId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }
    }
}
