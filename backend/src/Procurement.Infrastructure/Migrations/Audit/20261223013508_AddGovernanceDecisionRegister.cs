using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Procurement.Infrastructure.Migrations.Audit
{
    /// <inheritdoc />
    public partial class AddGovernanceDecisionRegister : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "GovernanceDecisionRecords",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    GovernanceDecisionId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    RunId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    RecordKind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    GovernanceOutcome = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    SealedProposalHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    EvaluatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    RecordedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    SpecificationName = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    SpecificationVersion = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    PolicyConfigurationHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    InitialPersistenceStatus = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    LatestPersistenceStatus = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    LastReasonCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    LastUpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    AttemptCount = table.Column<int>(type: "INTEGER", nullable: false),
                    ReconciliationStatus = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    ConfirmedCheckpointReference = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    PreparedRecords = table.Column<string>(type: "TEXT", nullable: true),
                    PreparedRecordsHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GovernanceDecisionRecords", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GovernanceDecisionRecords_GovernanceDecisionId",
                table: "GovernanceDecisionRecords",
                column: "GovernanceDecisionId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "GovernanceDecisionRecords");
        }
    }
}
