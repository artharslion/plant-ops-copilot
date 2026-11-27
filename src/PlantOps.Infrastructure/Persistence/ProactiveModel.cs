using Microsoft.EntityFrameworkCore;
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
            + " AND \"Status\" IN ('Pending','SuppressedCooldown','ObservedOnly','Expired')"
            + " AND \"DuplicateDeliveryCount\" >= 0 AND \"Version\" > 0"
            + " AND \"WindowTo\" >= \"WindowFrom\" AND \"ExpiresAt\" > \"DetectedAt\""
            + " AND ((\"EventType\" = 'TrustedAlarmRaised' AND \"AlarmId\" IS NOT NULL AND \"RuleId\" IS NOT NULL AND \"RuleVersion\" IS NOT NULL)"
            + " OR (\"EventType\" <> 'TrustedAlarmRaised' AND \"Status\" = 'ObservedOnly'))"));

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

        candidate.HasIndex(x => new { x.PlantId, x.DeduplicationKey }).IsUnique();
        candidate.HasIndex(x => new { x.PlantId, x.DetectedAt, x.Id });
        candidate.HasIndex(x => new { x.PlantId, x.PointId, x.RuleId, x.CooldownUntil });
        candidate.HasIndex(x => new { x.Status, x.ExpiresAt }).HasFilter("\"Status\" = 'Pending'");
    }
}
