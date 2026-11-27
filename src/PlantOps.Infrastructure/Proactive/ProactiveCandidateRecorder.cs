using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using PlantOps.Application.Proactive;
using PlantOps.Application.Telemetry;
using PlantOps.Domain.Alarms;
using PlantOps.Domain.Proactive;
using PlantOps.Domain.Telemetry;
using PlantOps.Infrastructure.Persistence;

namespace PlantOps.Infrastructure.Proactive;

// Caller owns the transaction and plant advisory locks. Nothing commits separately.
public sealed class ProactiveCandidateRecorder(PlantOpsDbContext db, TimeProvider clock, IConfiguration? settings = null)
{
    private readonly Dictionary<(Guid PlantId, string Key), ProactiveCandidateEvent> cache = new();

    public int GetCooldownSeconds() =>
        Math.Clamp(settings?.GetValue("Proactive:CooldownSeconds", ProactiveCandidatePolicy.DefaultCooldownSeconds)
            ?? ProactiveCandidatePolicy.DefaultCooldownSeconds, 30, 86400);

    public int GetCandidateTtlSeconds() =>
        Math.Clamp(settings?.GetValue("Proactive:CandidateTtlSeconds", ProactiveCandidatePolicy.DefaultCandidateTtlSeconds)
            ?? ProactiveCandidatePolicy.DefaultCandidateTtlSeconds, 60, 86400);

    public async Task<ProactiveCandidateEvent> RecordAlarmRaisedAsync(
        Alarm alarm,
        AlarmRule rule,
        MeasurementReading reading,
        SourceConfiguration config,
        DateTimeOffset? pendingRaiseSince,
        string correlationId,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var policy = await db.ProactivePlantPolicies.AsNoTracking()
            .SingleOrDefaultAsync(x => x.PlantId == alarm.PlantId, ct);
        var cooldownSeconds = policy?.CooldownSeconds ?? GetCooldownSeconds();
        var ttlSeconds = policy?.CandidateTtlSeconds ?? GetCandidateTtlSeconds();
        var chainState = "Trusted";
        var status = ProactiveCandidateStatuses.Pending;
        var decisionReason = "TrustedThresholdAlarm";

        if (config.SourceKind == "OpcUa")
        {
            var health = await db.DataSourceHealth.AsNoTracking()
                .SingleOrDefaultAsync(x => x.DataSourceId == config.DataSourceId, ct);
            var healthVerified = health != null
                && health.SourceVersion == config.SourceVersion
                && health.State == "Connected"
                && health.UpdatedAt <= now
                && now - health.UpdatedAt <= TimeSpan.FromSeconds(10);
            if (!healthVerified)
            {
                chainState = "Degraded";
                status = ProactiveCandidateStatuses.ObservedOnly;
                decisionReason = "SourceHealthUnverified";
            }
        }

        var windowFrom = pendingRaiseSince ?? reading.EffectiveAt.AddMilliseconds(-rule.RaiseForMs);
        if (windowFrom > reading.EffectiveAt)
        {
            windowFrom = reading.EffectiveAt;
        }

        var windowTo = reading.EffectiveAt;
        var dedupKey = ProactiveCandidatePolicy.AlarmDeduplicationKey(rule.Id, rule.Version, reading.EffectiveAt, reading.SourceEventKey);
        var existing = await FindExistingAsync(alarm.PlantId, dedupKey, ct);
        if (existing != null)
        {
            existing.DuplicateDeliveryCount++;
            existing.LastSeenAt = now;
            existing.Version++;
            return existing;
        }

        DateTimeOffset? cooldownUntil = null;
        if (chainState == "Trusted")
        {
            var activeCooldown = cache.Values
                .Where(x => x.PlantId == alarm.PlantId
                    && x.PointId == alarm.PointId
                    && x.RuleId == rule.Id
                    && x.EventType == ProactiveEventTypes.TrustedAlarmRaised
                    && (x.Status == ProactiveCandidateStatuses.Pending || x.Status == ProactiveCandidateStatuses.Dispatched)
                    && x.CooldownUntil > now)
                .OrderByDescending(x => x.CooldownUntil)
                .FirstOrDefault()
                ?? await db.ProactiveCandidateEvents.AsNoTracking()
                    .Where(x => x.PlantId == alarm.PlantId
                        && x.PointId == alarm.PointId
                        && x.RuleId == rule.Id
                        && x.EventType == ProactiveEventTypes.TrustedAlarmRaised
                        && (x.Status == ProactiveCandidateStatuses.Pending || x.Status == ProactiveCandidateStatuses.Dispatched)
                        && x.CooldownUntil > now)
                    .OrderByDescending(x => x.CooldownUntil)
                    .FirstOrDefaultAsync(ct);

            if (activeCooldown != null)
            {
                status = ProactiveCandidateStatuses.SuppressedCooldown;
                decisionReason = "CooldownActive";
                cooldownUntil = activeCooldown.CooldownUntil;
            }
            else
            {
                cooldownUntil = now.AddSeconds(cooldownSeconds);
            }
        }

        var candidate = new ProactiveCandidateEvent
        {
            PlantId = alarm.PlantId,
            AssetId = alarm.AssetId,
            PointId = alarm.PointId,
            AlarmId = alarm.Id,
            RuleId = rule.Id,
            RuleVersion = rule.Version,
            DataSourceId = config.DataSourceId,
            SourceMappingId = config.MappingId,
            MappingVersion = config.MappingVersion,
            SourceKind = config.SourceKind,
            EventType = ProactiveEventTypes.TrustedAlarmRaised,
            MeasurementChainState = chainState,
            Status = status,
            DeduplicationKey = dedupKey,
            WindowFrom = windowFrom,
            WindowTo = windowTo,
            DetectedAt = now,
            CooldownUntil = cooldownUntil,
            ExpiresAt = now.AddSeconds(ttlSeconds),
            DecisionReason = decisionReason,
            DuplicateDeliveryCount = 0,
            LastSeenAt = now,
            SummaryJson = JsonSerializer.Serialize(new
            {
                alarm.TriggerValue,
                reading.CanonicalUnit,
                rule.Name,
                rule.Severity,
                rule.RaiseAbove,
                rule.ClearBelow,
                triggerReadingId = reading.Id,
                reading.Quality
            }),
            CorrelationId = correlationId
        };

        cache[(alarm.PlantId, dedupKey)] = candidate;
        db.ProactiveCandidateEvents.Add(candidate);
        return candidate;
    }

    public async Task<ProactiveCandidateEvent> RecordMeasurementChainAsync(
        SourceConfiguration config,
        string eventType,
        string chainState,
        string dedupKey,
        DateTimeOffset windowFrom,
        DateTimeOffset windowTo,
        string correlationId,
        object summary,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var ttlSeconds = GetCandidateTtlSeconds();
        if (windowTo < windowFrom)
        {
            windowTo = windowFrom;
        }

        var existing = await FindExistingAsync(config.PlantId, dedupKey, ct);
        if (existing != null)
        {
            if (windowFrom < existing.WindowFrom)
            {
                existing.WindowFrom = windowFrom;
            }

            if (windowTo > existing.WindowTo)
            {
                existing.WindowTo = windowTo;
            }

            existing.DuplicateDeliveryCount++;
            existing.LastSeenAt = now;
            existing.Version++;
            return existing;
        }

        var candidate = new ProactiveCandidateEvent
        {
            PlantId = config.PlantId,
            AssetId = config.AssetId,
            PointId = config.PointId,
            AlarmId = null,
            RuleId = null,
            RuleVersion = null,
            DataSourceId = config.DataSourceId,
            SourceMappingId = config.MappingId,
            MappingVersion = config.MappingVersion,
            SourceKind = config.SourceKind,
            EventType = eventType,
            MeasurementChainState = chainState,
            Status = ProactiveCandidateStatuses.ObservedOnly,
            DeduplicationKey = dedupKey,
            WindowFrom = windowFrom,
            WindowTo = windowTo,
            DetectedAt = now,
            CooldownUntil = null,
            ExpiresAt = now.AddSeconds(ttlSeconds),
            DecisionReason = "MeasurementChainOnlyNoAiRun",
            DuplicateDeliveryCount = 0,
            LastSeenAt = now,
            SummaryJson = JsonSerializer.Serialize(summary),
            CorrelationId = correlationId
        };

        cache[(config.PlantId, dedupKey)] = candidate;
        db.ProactiveCandidateEvents.Add(candidate);
        return candidate;
    }

    private async Task<ProactiveCandidateEvent?> FindExistingAsync(Guid plantId, string dedupKey, CancellationToken ct)
    {
        if (cache.TryGetValue((plantId, dedupKey), out var cached))
        {
            return cached;
        }

        var persisted = await db.ProactiveCandidateEvents
            .SingleOrDefaultAsync(x => x.PlantId == plantId && x.DeduplicationKey == dedupKey, ct);
        if (persisted != null)
        {
            cache[(plantId, dedupKey)] = persisted;
        }

        return persisted;
    }
}
