using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Procurement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddAssistantConversationHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ClientMessageId",
                table: "ChatMessages",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CostCentreCode",
                table: "ChatMessages",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OfflineProductIdsJson",
                table: "ChatMessages",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RunResponseJson",
                table: "ChatMessages",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AssistantConversations",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    OwnerUserId = table.Column<string>(type: "TEXT", maxLength: 36, nullable: false),
                    Title = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                    IndustryCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LastUpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AssistantConversations", x => x.Id);
                });

            migrationBuilder.Sql("""
                INSERT INTO "AssistantConversations" ("Id", "OwnerUserId", "Title", "IndustryCode", "CreatedAtUtc", "LastUpdatedAtUtc")
                SELECT "ConversationId", '', 'Archived conversation', NULL, MIN("CreatedAtUtc"), MAX("CreatedAtUtc")
                FROM "ChatMessages"
                GROUP BY "ConversationId";
                """);

            migrationBuilder.CreateIndex(
                name: "IX_ChatMessages_ConversationId_ClientMessageId_Role",
                table: "ChatMessages",
                columns: new[] { "ConversationId", "ClientMessageId", "Role" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AssistantConversations_OwnerUserId_LastUpdatedAtUtc_Id",
                table: "AssistantConversations",
                columns: new[] { "OwnerUserId", "LastUpdatedAtUtc", "Id" });

            migrationBuilder.AddForeignKey(
                name: "FK_ChatMessages_AssistantConversations_ConversationId",
                table: "ChatMessages",
                column: "ConversationId",
                principalTable: "AssistantConversations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ChatMessages_AssistantConversations_ConversationId",
                table: "ChatMessages");

            migrationBuilder.DropTable(
                name: "AssistantConversations");

            migrationBuilder.DropIndex(
                name: "IX_ChatMessages_ConversationId_ClientMessageId_Role",
                table: "ChatMessages");

            migrationBuilder.DropColumn(
                name: "ClientMessageId",
                table: "ChatMessages");

            migrationBuilder.DropColumn(
                name: "CostCentreCode",
                table: "ChatMessages");

            migrationBuilder.DropColumn(
                name: "OfflineProductIdsJson",
                table: "ChatMessages");

            migrationBuilder.DropColumn(
                name: "RunResponseJson",
                table: "ChatMessages");
        }
    }
}
