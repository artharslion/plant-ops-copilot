using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PlantOps.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ProactiveCandidateEvents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ProactiveCandidateEvents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PlantId = table.Column<Guid>(type: "uuid", nullable: false),
                    AssetId = table.Column<Guid>(type: "uuid", nullable: false),
                    PointId = table.Column<Guid>(type: "uuid", nullable: false),
                    AlarmId = table.Column<Guid>(type: "uuid", nullable: true),
                    RuleId = table.Column<Guid>(type: "uuid", nullable: true),
                    RuleVersion = table.Column<long>(type: "bigint", nullable: true),
                    DataSourceId = table.Column<Guid>(type: "uuid", nullable: true),
                    SourceMappingId = table.Column<Guid>(type: "uuid", nullable: true),
                    MappingVersion = table.Column<long>(type: "bigint", nullable: true),
                    SourceKind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    EventType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    MeasurementChainState = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    DeduplicationKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    WindowFrom = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    WindowTo = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DetectedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CooldownUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DecisionReason = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    DuplicateDeliveryCount = table.Column<int>(type: "integer", nullable: false),
                    LastSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SummaryJson = table.Column<string>(type: "jsonb", nullable: false),
                    CorrelationId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProactiveCandidateEvents", x => x.Id);
                    table.CheckConstraint("CK_ProactiveCandidateEvent", "\"EventType\" IN ('TrustedAlarmRaised','MeasurementChainUntrusted','MeasurementChainDisconnected') AND \"Status\" IN ('Pending','SuppressedCooldown','ObservedOnly','Expired') AND \"DuplicateDeliveryCount\" >= 0 AND \"Version\" > 0 AND \"WindowTo\" >= \"WindowFrom\" AND \"ExpiresAt\" > \"DetectedAt\" AND ((\"EventType\" = 'TrustedAlarmRaised' AND \"AlarmId\" IS NOT NULL AND \"RuleId\" IS NOT NULL AND \"RuleVersion\" IS NOT NULL) OR (\"EventType\" <> 'TrustedAlarmRaised' AND \"Status\" = 'ObservedOnly'))");
                    table.ForeignKey(
                        name: "FK_ProactiveCandidateEvents_AlarmRules_RuleId",
                        column: x => x.RuleId,
                        principalTable: "AlarmRules",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ProactiveCandidateEvents_Alarms_AlarmId",
                        column: x => x.AlarmId,
                        principalTable: "Alarms",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ProactiveCandidateEvents_Assets_PlantId_AssetId",
                        columns: x => new { x.PlantId, x.AssetId },
                        principalTable: "Assets",
                        principalColumns: new[] { "PlantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ProactiveCandidateEvents_DataSources_DataSourceId",
                        column: x => x.DataSourceId,
                        principalTable: "DataSources",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ProactiveCandidateEvents_MeasurementPoints_PlantId_AssetId_~",
                        columns: x => new { x.PlantId, x.AssetId, x.PointId },
                        principalTable: "MeasurementPoints",
                        principalColumns: new[] { "PlantId", "AssetId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ProactiveCandidateEvents_Plants_PlantId",
                        column: x => x.PlantId,
                        principalTable: "Plants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ProactiveCandidateEvents_AlarmId",
                table: "ProactiveCandidateEvents",
                column: "AlarmId");

            migrationBuilder.CreateIndex(
                name: "IX_ProactiveCandidateEvents_DataSourceId",
                table: "ProactiveCandidateEvents",
                column: "DataSourceId");

            migrationBuilder.CreateIndex(
                name: "IX_ProactiveCandidateEvents_PlantId_AssetId_PointId",
                table: "ProactiveCandidateEvents",
                columns: new[] { "PlantId", "AssetId", "PointId" });

            migrationBuilder.CreateIndex(
                name: "IX_ProactiveCandidateEvents_PlantId_DeduplicationKey",
                table: "ProactiveCandidateEvents",
                columns: new[] { "PlantId", "DeduplicationKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProactiveCandidateEvents_PlantId_DetectedAt_Id",
                table: "ProactiveCandidateEvents",
                columns: new[] { "PlantId", "DetectedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_ProactiveCandidateEvents_PlantId_PointId_RuleId_CooldownUnt~",
                table: "ProactiveCandidateEvents",
                columns: new[] { "PlantId", "PointId", "RuleId", "CooldownUntil" });

            migrationBuilder.CreateIndex(
                name: "IX_ProactiveCandidateEvents_RuleId",
                table: "ProactiveCandidateEvents",
                column: "RuleId");

            migrationBuilder.CreateIndex(
                name: "IX_ProactiveCandidateEvents_Status_ExpiresAt",
                table: "ProactiveCandidateEvents",
                columns: new[] { "Status", "ExpiresAt" },
                filter: "\"Status\" = 'Pending'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ProactiveCandidateEvents");
        }
    }
}
