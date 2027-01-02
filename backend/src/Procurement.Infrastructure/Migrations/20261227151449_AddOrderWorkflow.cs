using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Procurement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderWorkflow : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CategoryName",
                table: "Orders",
                type: "TEXT",
                maxLength: 200,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "CostCentreCode",
                table: "Orders",
                type: "TEXT",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Currency",
                table: "Orders",
                type: "TEXT",
                maxLength: 3,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Department",
                table: "Orders",
                type: "TEXT",
                maxLength: 200,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "IndustryCode",
                table: "Orders",
                type: "TEXT",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "ItemDescription",
                table: "Orders",
                type: "TEXT",
                maxLength: 500,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "LatestDecisionId",
                table: "Orders",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RecommendationId",
                table: "Orders",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RequesterUserId",
                table: "Orders",
                type: "TEXT",
                maxLength: 36,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Revision",
                table: "Orders",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "SubmittedAtUtc",
                table: "Orders",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SupplierId",
                table: "Orders",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "SupplierName",
                table: "Orders",
                type: "TEXT",
                maxLength: 200,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "ActorId",
                table: "AuditEvents",
                type: "TEXT",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Category",
                table: "AuditEvents",
                type: "TEXT",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CorrelationId",
                table: "AuditEvents",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EventId",
                table: "AuditEvents",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Outcome",
                table: "AuditEvents",
                type: "TEXT",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReasonCode",
                table: "AuditEvents",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SnapshotHash",
                table: "AuditEvents",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AlterColumn<int>(
                name: "DemoRoleId",
                table: "ApprovalRecords",
                type: "INTEGER",
                nullable: true,
                oldClrType: typeof(int),
                oldType: "INTEGER");

            migrationBuilder.AddColumn<string>(
                name: "ApproverRole",
                table: "ApprovalRecords",
                type: "TEXT",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ApproverUserId",
                table: "ApprovalRecords",
                type: "TEXT",
                maxLength: 36,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AuthorityCostCentre",
                table: "ApprovalRecords",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AuthorityDepartment",
                table: "ApprovalRecords",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "AuthorityLimitCents",
                table: "ApprovalRecords",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "GovernanceDecisionId",
                table: "ApprovalRecords",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Signature",
                table: "ApprovalRecords",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SignedPayload",
                table: "ApprovalRecords",
                type: "TEXT",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SigningKeyId",
                table: "ApprovalRecords",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Recommendations",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    RequesterUserId = table.Column<string>(type: "TEXT", maxLength: 36, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    AgentId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    ProposalJson = table.Column<string>(type: "TEXT", nullable: false),
                    ProposalHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    GovernanceJson = table.Column<string>(type: "TEXT", nullable: true),
                    Deadline = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Recommendations", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Orders_Department_CostCentreCode",
                table: "Orders",
                columns: new[] { "Department", "CostCentreCode" });

            migrationBuilder.CreateIndex(
                name: "IX_Orders_RecommendationId",
                table: "Orders",
                column: "RecommendationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Orders_RequesterUserId",
                table: "Orders",
                column: "RequesterUserId");

            migrationBuilder.CreateIndex(
                name: "IX_AuditEvents_EventId",
                table: "AuditEvents",
                column: "EventId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ApprovalRecords_OneCurrentDecision",
                table: "ApprovalRecords",
                columns: new[] { "OrderId", "OrderVersion", "Level" },
                unique: true,
                filter: "\"IsSuperseded\" = 0 AND \"ApproverUserId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Recommendations_RequesterUserId_CreatedAtUtc",
                table: "Recommendations",
                columns: new[] { "RequesterUserId", "CreatedAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Recommendations");

            migrationBuilder.DropIndex(
                name: "IX_Orders_Department_CostCentreCode",
                table: "Orders");

            migrationBuilder.DropIndex(
                name: "IX_Orders_RecommendationId",
                table: "Orders");

            migrationBuilder.DropIndex(
                name: "IX_Orders_RequesterUserId",
                table: "Orders");

            migrationBuilder.DropIndex(
                name: "IX_AuditEvents_EventId",
                table: "AuditEvents");

            migrationBuilder.DropIndex(
                name: "IX_ApprovalRecords_OneCurrentDecision",
                table: "ApprovalRecords");

            migrationBuilder.DropColumn(
                name: "CategoryName",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "CostCentreCode",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "Currency",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "Department",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "IndustryCode",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "ItemDescription",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "LatestDecisionId",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "RecommendationId",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "RequesterUserId",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "Revision",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "SubmittedAtUtc",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "SupplierId",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "SupplierName",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "ActorId",
                table: "AuditEvents");

            migrationBuilder.DropColumn(
                name: "Category",
                table: "AuditEvents");

            migrationBuilder.DropColumn(
                name: "CorrelationId",
                table: "AuditEvents");

            migrationBuilder.DropColumn(
                name: "EventId",
                table: "AuditEvents");

            migrationBuilder.DropColumn(
                name: "Outcome",
                table: "AuditEvents");

            migrationBuilder.DropColumn(
                name: "ReasonCode",
                table: "AuditEvents");

            migrationBuilder.DropColumn(
                name: "SnapshotHash",
                table: "AuditEvents");

            migrationBuilder.DropColumn(
                name: "ApproverRole",
                table: "ApprovalRecords");

            migrationBuilder.DropColumn(
                name: "ApproverUserId",
                table: "ApprovalRecords");

            migrationBuilder.DropColumn(
                name: "AuthorityCostCentre",
                table: "ApprovalRecords");

            migrationBuilder.DropColumn(
                name: "AuthorityDepartment",
                table: "ApprovalRecords");

            migrationBuilder.DropColumn(
                name: "AuthorityLimitCents",
                table: "ApprovalRecords");

            migrationBuilder.DropColumn(
                name: "GovernanceDecisionId",
                table: "ApprovalRecords");

            migrationBuilder.DropColumn(
                name: "Signature",
                table: "ApprovalRecords");

            migrationBuilder.DropColumn(
                name: "SignedPayload",
                table: "ApprovalRecords");

            migrationBuilder.DropColumn(
                name: "SigningKeyId",
                table: "ApprovalRecords");

            migrationBuilder.AlterColumn<int>(
                name: "DemoRoleId",
                table: "ApprovalRecords",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0,
                oldClrType: typeof(int),
                oldType: "INTEGER",
                oldNullable: true);
        }
    }
}
