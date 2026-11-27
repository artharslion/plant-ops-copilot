using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PlantOps.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ProactiveAutoInvestigation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_ProactiveCandidateEvent",
                table: "ProactiveCandidateEvents");

            migrationBuilder.DropCheckConstraint(
                name: "CK_AiRun_Status",
                table: "AiRuns");

            migrationBuilder.AddColumn<Guid>(
                name: "AiRunId",
                table: "ProactiveCandidateEvents",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DispatchedAt",
                table: "ProactiveCandidateEvents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ProactiveCandidateEventId",
                table: "AiRuns",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TriggerMode",
                table: "AiRuns",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "Manual");

            migrationBuilder.CreateTable(
                name: "ProactivePlantPolicies",
                columns: table => new
                {
                    PlantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    AllowedAssetIds = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                    AllowedEventTypes = table.Column<string[]>(type: "text[]", nullable: false),
                    CooldownSeconds = table.Column<int>(type: "integer", nullable: false),
                    CandidateTtlSeconds = table.Column<int>(type: "integer", nullable: false),
                    DailyBudget = table.Column<int>(type: "integer", nullable: false),
                    MaxConcurrentRuns = table.Column<int>(type: "integer", nullable: false),
                    Language = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedByUserId = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProactivePlantPolicies", x => x.PlantId);
                    table.CheckConstraint("CK_ProactivePlantPolicy", "\"CooldownSeconds\" BETWEEN 30 AND 86400 AND \"CandidateTtlSeconds\" BETWEEN 60 AND 86400 AND \"DailyBudget\" BETWEEN 1 AND 100 AND \"MaxConcurrentRuns\" BETWEEN 1 AND 5 AND \"Language\" IN ('zh-CN','en') AND \"Version\" > 0");
                    table.ForeignKey(
                        name: "FK_ProactivePlantPolicies_Plants_PlantId",
                        column: x => x.PlantId,
                        principalTable: "Plants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ProactiveCandidateEvents_AiRunId",
                table: "ProactiveCandidateEvents",
                column: "AiRunId",
                unique: true,
                filter: "\"AiRunId\" IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ProactiveCandidateEvent",
                table: "ProactiveCandidateEvents",
                sql: "\"EventType\" IN ('TrustedAlarmRaised','MeasurementChainUntrusted','MeasurementChainDisconnected') AND \"Status\" IN ('Pending','SuppressedCooldown','ObservedOnly','Expired','Dispatched','DeferredManual','SuppressedDuplicate') AND \"DuplicateDeliveryCount\" >= 0 AND \"Version\" > 0 AND \"WindowTo\" >= \"WindowFrom\" AND \"ExpiresAt\" > \"DetectedAt\" AND ((\"EventType\" = 'TrustedAlarmRaised' AND \"AlarmId\" IS NOT NULL AND \"RuleId\" IS NOT NULL AND \"RuleVersion\" IS NOT NULL) OR (\"EventType\" <> 'TrustedAlarmRaised' AND \"Status\" = 'ObservedOnly' AND \"AiRunId\" IS NULL))");

            migrationBuilder.CreateIndex(
                name: "IX_AiRuns_PlantId_TriggerMode_CreatedAt",
                table: "AiRuns",
                columns: new[] { "PlantId", "TriggerMode", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AiRuns_PlantId_TriggerMode_Status",
                table: "AiRuns",
                columns: new[] { "PlantId", "TriggerMode", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_AiRuns_ProactiveCandidateEventId",
                table: "AiRuns",
                column: "ProactiveCandidateEventId",
                unique: true,
                filter: "\"ProactiveCandidateEventId\" IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_AiRun_Status",
                table: "AiRuns",
                sql: "\"Status\" IN ('Pending','Running','Succeeded','Failed','Cancelled') AND \"Attempts\" BETWEEN 0 AND 2 AND \"TriggerMode\" IN ('Manual','Proactive') AND ((\"TriggerMode\" = 'Manual' AND \"ProactiveCandidateEventId\" IS NULL) OR (\"TriggerMode\" = 'Proactive' AND \"ProactiveCandidateEventId\" IS NOT NULL))");

            migrationBuilder.AddForeignKey(
                name: "FK_AiRuns_ProactiveCandidateEvents_ProactiveCandidateEventId",
                table: "AiRuns",
                column: "ProactiveCandidateEventId",
                principalTable: "ProactiveCandidateEvents",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_ProactiveCandidateEvents_AiRuns_AiRunId",
                table: "ProactiveCandidateEvents",
                column: "AiRunId",
                principalTable: "AiRuns",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AiRuns_ProactiveCandidateEvents_ProactiveCandidateEventId",
                table: "AiRuns");

            migrationBuilder.DropForeignKey(
                name: "FK_ProactiveCandidateEvents_AiRuns_AiRunId",
                table: "ProactiveCandidateEvents");

            migrationBuilder.DropTable(
                name: "ProactivePlantPolicies");

            migrationBuilder.DropIndex(
                name: "IX_ProactiveCandidateEvents_AiRunId",
                table: "ProactiveCandidateEvents");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ProactiveCandidateEvent",
                table: "ProactiveCandidateEvents");

            migrationBuilder.DropIndex(
                name: "IX_AiRuns_PlantId_TriggerMode_CreatedAt",
                table: "AiRuns");

            migrationBuilder.DropIndex(
                name: "IX_AiRuns_PlantId_TriggerMode_Status",
                table: "AiRuns");

            migrationBuilder.DropIndex(
                name: "IX_AiRuns_ProactiveCandidateEventId",
                table: "AiRuns");

            migrationBuilder.DropCheckConstraint(
                name: "CK_AiRun_Status",
                table: "AiRuns");

            migrationBuilder.DropColumn(
                name: "AiRunId",
                table: "ProactiveCandidateEvents");

            migrationBuilder.DropColumn(
                name: "DispatchedAt",
                table: "ProactiveCandidateEvents");

            migrationBuilder.DropColumn(
                name: "ProactiveCandidateEventId",
                table: "AiRuns");

            migrationBuilder.DropColumn(
                name: "TriggerMode",
                table: "AiRuns");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ProactiveCandidateEvent",
                table: "ProactiveCandidateEvents",
                sql: "\"EventType\" IN ('TrustedAlarmRaised','MeasurementChainUntrusted','MeasurementChainDisconnected') AND \"Status\" IN ('Pending','SuppressedCooldown','ObservedOnly','Expired') AND \"DuplicateDeliveryCount\" >= 0 AND \"Version\" > 0 AND \"WindowTo\" >= \"WindowFrom\" AND \"ExpiresAt\" > \"DetectedAt\" AND ((\"EventType\" = 'TrustedAlarmRaised' AND \"AlarmId\" IS NOT NULL AND \"RuleId\" IS NOT NULL AND \"RuleVersion\" IS NOT NULL) OR (\"EventType\" <> 'TrustedAlarmRaised' AND \"Status\" = 'ObservedOnly'))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_AiRun_Status",
                table: "AiRuns",
                sql: "\"Status\" IN ('Pending','Running','Succeeded','Failed','Cancelled') AND \"Attempts\" BETWEEN 0 AND 2");
        }
    }
}
