using Microsoft.EntityFrameworkCore;
using PlantOps.Domain.AI;
using PlantOps.Domain.Alarms;
using PlantOps.Domain.Assets;
using PlantOps.Domain.Proactive;
using PlantOps.Domain.Telemetry;

namespace PlantOps.Infrastructure.Persistence;

internal static class ProactiveModel
{
    public static void Configure(ModelBuilder model)
    {
        var candidate = model.Entity<ProactiveCandidateEvent>();
        candidate.ToTable("ProactiveCandidateEvents", table => table.HasCheckConstraint(
            "CK_ProactiveCandidateEvent",
            "\"EventType\" IN ('TrustedAlarmRaised','MeasurementChainUntrusted','MeasurementChainDisconnected')"
            + " AND \"Status\" IN ('Pending','SuppressedCooldown','ObservedOnly','Expired','Dispatched','DeferredManual','SuppressedDuplicate')"
            + " AND \"DuplicateDeliveryCount\" >= 0 AND \"Version\" > 0"
            + " AND \"WindowTo\" >= \"WindowFrom\" AND \"ExpiresAt\" > \"DetectedAt\""
            + " AND ((\"EventType\" = 'TrustedAlarmRaised' AND \"AlarmId\" IS NOT NULL AND \"RuleId\" IS NOT NULL AND \"RuleVersion\" IS NOT NULL)"
            + " OR (\"EventType\" <> 'TrustedAlarmRaised' AND \"Status\" = 'ObservedOnly' AND \"AiRunId\" IS NULL))"));

        candidate.HasKey(x => x.Id);
        candidate.Property(x => x.SourceKind).HasMaxLength(32);
        candidate.Property(x => x.EventType).HasMaxLength(64);
        candidate.Property(x => x.MeasurementChainState).HasMaxLength(32);
        candidate.Property(x => x.Status).HasMaxLength(32);
        candidate.Property(x => x.DeduplicationKey).HasMaxLength(200);
        candidate.Property(x => x.DecisionReason).HasMaxLength(128);
        candidate.Property(x => x.CorrelationId).HasMaxLength(200);
        candidate.Property(x => x.SummaryJson).HasColumnType("jsonb");
        candidate.Property(x => x.Version).IsConcurrencyToken();

        candidate.HasOne<Plant>().WithMany().HasForeignKey(x => x.PlantId).OnDelete(DeleteBehavior.Restrict);
        candidate.HasOne<Asset>().WithMany().HasForeignKey(x => new { x.PlantId, x.AssetId })
            .HasPrincipalKey(x => new { x.PlantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        candidate.HasOne<MeasurementPoint>().WithMany().HasForeignKey(x => new { x.PlantId, x.AssetId, x.PointId })
            .HasPrincipalKey(x => new { x.PlantId, x.AssetId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        candidate.HasOne<Alarm>().WithMany().HasForeignKey(x => x.AlarmId).OnDelete(DeleteBehavior.Restrict);
        candidate.HasOne<AlarmRule>().WithMany().HasForeignKey(x => x.RuleId).OnDelete(DeleteBehavior.Restrict);
        candidate.HasOne<DataSource>().WithMany().HasForeignKey(x => x.DataSourceId).OnDelete(DeleteBehavior.Restrict);
        candidate.HasOne<AiRun>().WithMany().HasForeignKey(x => x.AiRunId).OnDelete(DeleteBehavior.Restrict);

        candidate.HasIndex(x => new { x.PlantId, x.DeduplicationKey }).IsUnique();
        candidate.HasIndex(x => new { x.PlantId, x.DetectedAt, x.Id });
        candidate.HasIndex(x => new { x.PlantId, x.PointId, x.RuleId, x.CooldownUntil });
        candidate.HasIndex(x => new { x.Status, x.ExpiresAt }).HasFilter("\"Status\" = 'Pending'");
        candidate.HasIndex(x => x.AiRunId).IsUnique().HasFilter("\"AiRunId\" IS NOT NULL");

        var policy = model.Entity<ProactivePlantPolicy>();
        policy.ToTable("ProactivePlantPolicies", table => table.HasCheckConstraint(
            "CK_ProactivePlantPolicy",
            "\"CooldownSeconds\" BETWEEN 30 AND 86400"
            + " AND \"CandidateTtlSeconds\" BETWEEN 60 AND 86400"
            + " AND \"DailyBudget\" BETWEEN 1 AND 100"
            + " AND \"MaxConcurrentRuns\" BETWEEN 1 AND 5"
            + " AND \"Language\" IN ('zh-CN','en')"
            + " AND \"Version\" > 0"));

        policy.HasKey(x => x.PlantId);
        policy.Property(x => x.Language).HasMaxLength(16);
        policy.Property(x => x.UpdatedByUserId).HasMaxLength(450);
        policy.Property(x => x.Version).IsConcurrencyToken();
        policy.HasOne<Plant>().WithMany().HasForeignKey(x => x.PlantId).OnDelete(DeleteBehavior.Restrict);
    }
}
