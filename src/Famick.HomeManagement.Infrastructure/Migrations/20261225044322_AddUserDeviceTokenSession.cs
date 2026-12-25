using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Famick.HomeManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddUserDeviceTokenSession : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "SessionId",
                table: "user_device_tokens",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_user_device_tokens_session",
                table: "user_device_tokens",
                column: "SessionId");

            // A device kept in more than one household keeps only its most recent registration.
            migrationBuilder.Sql("""
                DELETE FROM user_device_tokens older
                USING user_device_tokens newer
                WHERE older."Token" = newer."Token"
                  AND (COALESCE(older."LastUsedAt", older."CreatedAt"), older."Id")
                    < (COALESCE(newer."LastUsedAt", newer."CreatedAt"), newer."Id");
                """);

            migrationBuilder.CreateIndex(
                name: "ix_user_device_tokens_token",
                table: "user_device_tokens",
                column: "Token",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_user_device_tokens_session",
                table: "user_device_tokens");

            migrationBuilder.DropIndex(
                name: "ix_user_device_tokens_token",
                table: "user_device_tokens");

            migrationBuilder.DropColumn(
                name: "SessionId",
                table: "user_device_tokens");
        }
    }
}
