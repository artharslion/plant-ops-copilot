using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using PlantOps.Application.AI;
using PlantOps.Application.Assets;
using PlantOps.Application.Proactive;
using PlantOps.Application.Telemetry;
using PlantOps.Domain.AI;
using PlantOps.Domain.Identity;
using PlantOps.Domain.Proactive;
using PlantOps.Infrastructure.Persistence;

namespace PlantOps.Infrastructure.Proactive;

public sealed class ProactiveInvestigationService(
    PlantOpsDbContext db,
    IAssetDirectory directory,
    IAiSettingsService settings,
    IAiRunConfiguration runConfiguration,
    IProactiveCandidateService candidateService,
    IConfiguration configuration,
    TimeProvider clock) : IProactiveInvestigationService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private async Task AdminAsync(Actor actor, CancellationToken ct)
    {
        var isAdmin = await (from user in db.Users.AsNoTracking()
                             join grant in db.UserRoles on user.Id equals grant.UserId
                             join role in db.Roles on grant.RoleId equals role.Id
                             where user.Id == actor.UserId && user.IsEnabled && role.Name == "Admin"
                             select user.Id).AnyAsync(ct);
        if (!isAdmin)
        {
            throw new DirectoryException(403, "仅管理员可查看或修改主动调查策略。");
        }
    }

    public async Task<ProactivePolicyDto> GetPolicyAsync(Actor actor, Guid plantId, CancellationToken ct = default)
    {
        await AdminAsync(actor, ct);
        await directory.GetAsync(actor, "plants", plantId);
        return await ReadPolicyAsync(plantId, ct);
    }

    public async Task<ProactivePolicyDto> SavePolicyAsync(Actor actor, Guid plantId, ProactivePolicyInput input, CancellationToken ct = default)
    {
        await AdminAsync(actor, ct);
        await directory.GetAsync(actor, "plants", plantId);

        if (input.Version < 0
            || input.CooldownSeconds is < 30 or > 86400
            || input.CandidateTtlSeconds is < 60 or > 86400
            || input.DailyBudget is < 1 or > 100
            || input.MaxConcurrentRuns is < 1 or > 5
            || input.Language is not ("zh-CN" or "en"))
        {
            throw new DirectoryException(400, "主动调查策略参数超出允许范围。");
        }

        var allowedEvents = (input.AllowedEventTypes ?? [])
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (allowedEvents.Any(x => x != ProactiveEventTypes.TrustedAlarmRaised))
        {
            throw new DirectoryException(400, "仅允许可信阈值告警触发自动调查；测量链故障仅作观测记录。");
        }

        var allowedAssets = (input.AllowedAssetIds ?? [])
            .Where(x => x != Guid.Empty)
            .Distinct()
            .ToArray();
        if (input.Enabled && (allowedAssets.Length == 0 || allowedEvents.Length == 0))
        {
            throw new DirectoryException(400, "启用主动调查前必须至少选择一台允许的设备并启用触发事件类型。");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({plantId.ToString()}, 0))", ct);
        await AdminAsync(actor, ct);
        await directory.GetAsync(actor, "plants", plantId);

        if (!await db.Plants.AsNoTracking().AnyAsync(x => x.Id == plantId && !x.IsArchived, ct))
        {
            throw new DirectoryException(400, "已归档工厂不可配置主动调查策略。");
        }

        if (allowedAssets.Length > 0)
        {
            var validAssets = await db.Assets.AsNoTracking()
                .CountAsync(x => x.PlantId == plantId && !x.IsArchived && allowedAssets.Contains(x.Id), ct);
            if (validAssets != allowedAssets.Length)
            {
                throw new DirectoryException(400, "允许范围只能包含当前工厂内未归档的设备。");
            }
        }

        var row = await db.ProactivePlantPolicies.SingleOrDefaultAsync(x => x.PlantId == plantId, ct);
        if ((row?.Version ?? 0) != input.Version)
        {
            throw new DirectoryException(409, "主动调查策略已变化，请刷新后重试。");
        }

        var before = row == null ? null : JsonSerializer.Serialize(row, Json);
        var action = row == null ? "Create" : "Update";
        if (row == null)
        {
            row = new ProactivePlantPolicy { PlantId = plantId };
            db.ProactivePlantPolicies.Add(row);
        }
        else
        {
            row.Version++;
        }

        var now = clock.GetUtcNow();
        row.Enabled = input.Enabled;
        row.AllowedAssetIds = allowedAssets;
        row.AllowedEventTypes = allowedEvents.Length == 0 ? [ProactiveEventTypes.TrustedAlarmRaised] : allowedEvents;
        row.CooldownSeconds = input.CooldownSeconds;
        row.CandidateTtlSeconds = input.CandidateTtlSeconds;
        row.DailyBudget = input.DailyBudget;
        row.MaxConcurrentRuns = input.MaxConcurrentRuns;
        row.Language = input.Language;
        row.UpdatedAt = now;
        row.UpdatedByUserId = actor.UserId;

        db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = actor.UserId,
            PlantId = plantId,
            ResourceId = plantId,
            ResourceType = "ProactivePolicy",
            Action = action,
            Before = before,
            After = JsonSerializer.Serialize(row, Json),
            OccurredAt = now,
            CorrelationId = actor.CorrelationId
        });

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return await ReadPolicyAsync(plantId, ct);
    }

    public async Task<ProactiveDispatchResult> DispatchNextAsync(CancellationToken ct = default)
    {
        await candidateService.ExpireStaleAsync(ct);

        var pending = await db.ProactiveCandidateEvents.AsNoTracking()
            .Where(x => x.Status == ProactiveCandidateStatuses.Pending)
            .OrderBy(x => x.DetectedAt)
            .ThenBy(x => x.Id)
            .Select(x => new { x.PlantId, x.Id })
            .Take(20)
            .ToListAsync(ct);

        if (pending.Count == 0)
        {
            return new("None");
        }

        var deferredPlants = new HashSet<Guid>();
        ProactiveDispatchResult? deferredResult = null;

        foreach (var item in pending)
        {
            if (deferredPlants.Contains(item.PlantId))
            {
                continue;
            }

            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"proactive-dispatch:global"}, 0))", ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"proactive-dispatch:" + item.PlantId.ToString()}, 0))", ct);

            var candidate = await db.ProactiveCandidateEvents
                .FromSqlInterpolated($"SELECT * FROM \"ProactiveCandidateEvents\" WHERE \"Id\" = {item.Id} FOR UPDATE")
                .SingleOrDefaultAsync(ct);
            if (candidate == null || candidate.Status != ProactiveCandidateStatuses.Pending)
            {
                await transaction.CommitAsync(ct);
                continue;
            }

            var now = clock.GetUtcNow();

            // Gate 1: Expiration
            if (candidate.ExpiresAt <= now)
            {
                candidate.Status = ProactiveCandidateStatuses.Expired;
                candidate.DecisionReason = "ExpiredBeforeDispatch";
                candidate.Version++;
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return new("Expired", candidate.Id, Reason: candidate.DecisionReason);
            }

            // Gate 2: Event type & measurement-chain trust at detection
            if (candidate.EventType != ProactiveEventTypes.TrustedAlarmRaised || candidate.MeasurementChainState != "Trusted")
            {
                candidate.Status = ProactiveCandidateStatuses.ObservedOnly;
                candidate.DecisionReason = "MeasurementChainOnlyNoAiRun";
                candidate.Version++;
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return new("ObservedOnly", candidate.Id, Reason: candidate.DecisionReason);
            }

            // Gate 3: Global kill switch and per-plant policy
            var killSwitch = configuration.GetValue("Proactive:GlobalKillSwitch", false);
            var policy = await db.ProactivePlantPolicies.AsNoTracking()
                .SingleOrDefaultAsync(x => x.PlantId == candidate.PlantId, ct);
            if (killSwitch || policy == null || !policy.Enabled)
            {
                candidate.Status = ProactiveCandidateStatuses.DeferredManual;
                candidate.DecisionReason = "PolicyDisabled";
                candidate.Version++;
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return new("DeferredManual", candidate.Id, Reason: candidate.DecisionReason);
            }

            // Gate 4: Policy allowlists
            if (!policy.AllowedEventTypes.Contains(candidate.EventType))
            {
                candidate.Status = ProactiveCandidateStatuses.DeferredManual;
                candidate.DecisionReason = "EventTypeNotAllowed";
                candidate.Version++;
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return new("DeferredManual", candidate.Id, Reason: candidate.DecisionReason);
            }

            if (!policy.AllowedAssetIds.Contains(candidate.AssetId))
            {
                candidate.Status = ProactiveCandidateStatuses.DeferredManual;
                candidate.DecisionReason = "AssetNotAllowed";
                candidate.Version++;
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return new("DeferredManual", candidate.Id, Reason: candidate.DecisionReason);
            }

            // Gate 5: Persistent deduplication & active cooldown
            var alreadyInvestigated = await db.AiRuns.AsNoTracking()
                .AnyAsync(x => x.TriggerMode == "Proactive"
                    && (x.ProactiveCandidateEventId == candidate.Id || x.AlarmId == candidate.AlarmId), ct);
            if (alreadyInvestigated)
            {
                candidate.Status = ProactiveCandidateStatuses.SuppressedDuplicate;
                candidate.DecisionReason = "AlarmAlreadyInvestigated";
                candidate.Version++;
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return new("Suppressed", candidate.Id, Reason: candidate.DecisionReason);
            }

            var activeCooldown = await db.ProactiveCandidateEvents.AsNoTracking()
                .Where(x => x.Id != candidate.Id
                    && x.PlantId == candidate.PlantId
                    && x.PointId == candidate.PointId
                    && x.RuleId == candidate.RuleId
                    && x.EventType == ProactiveEventTypes.TrustedAlarmRaised
                    && x.Status == ProactiveCandidateStatuses.Dispatched
                    && x.CooldownUntil > now)
                .OrderByDescending(x => x.CooldownUntil)
                .FirstOrDefaultAsync(ct);
            if (activeCooldown != null)
            {
                candidate.Status = ProactiveCandidateStatuses.SuppressedCooldown;
                candidate.DecisionReason = "CooldownActive";
                candidate.CooldownUntil = activeCooldown.CooldownUntil;
                candidate.Version++;
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return new("Suppressed", candidate.Id, Reason: candidate.DecisionReason);
            }

            // Gate 6: Current measurement-chain trustworthiness at dispatch time
            if (!await IsDispatchMeasurementChainTrustedAsync(candidate, now, ct))
            {
                candidate.Status = ProactiveCandidateStatuses.DeferredManual;
                candidate.DecisionReason = "DataUntrustedAtDispatch";
                candidate.Version++;
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return new("DeferredManual", candidate.Id, Reason: candidate.DecisionReason);
            }

            // Gate 7: Model availability
            var selection = await settings.SelectionAsync(ct);
            if (selection.Provider == "OpenAiCompatible" && !runConfiguration.RealConfigured)
            {
                candidate.Status = ProactiveCandidateStatuses.DeferredManual;
                candidate.DecisionReason = "ModelUnavailable";
                candidate.Version++;
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return new("DeferredManual", candidate.Id, Reason: candidate.DecisionReason);
            }

            // Gate 8: Concurrency control (per-plant and global)
            var plantActive = await db.AiRuns.AsNoTracking()
                .CountAsync(x => x.PlantId == candidate.PlantId
                    && x.TriggerMode == "Proactive"
                    && (x.Status == "Pending" || x.Status == "Running"), ct);
            var globalActive = await db.AiRuns.AsNoTracking()
                .CountAsync(x => x.TriggerMode == "Proactive"
                    && (x.Status == "Pending" || x.Status == "Running"), ct);
            var globalMaxConcurrent = Math.Clamp(configuration.GetValue("Proactive:MaxGlobalConcurrentRuns", 2), 1, 20);
            if (plantActive >= policy.MaxConcurrentRuns || globalActive >= globalMaxConcurrent)
            {
                candidate.DecisionReason = "ConcurrencyLimitDeferred";
                candidate.Version++;
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                deferredPlants.Add(item.PlantId);
                deferredResult ??= new("ConcurrencyDeferred", candidate.Id, Reason: candidate.DecisionReason);
                continue;
            }

            // Gate 9: Daily per-plant & global budget
            var dayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
            var dayEnd = dayStart.AddDays(1);
            var plantDailyUsed = await db.AiRuns.AsNoTracking()
                .CountAsync(x => x.PlantId == candidate.PlantId
                    && x.TriggerMode == "Proactive"
                    && x.CreatedAt >= dayStart
                    && x.CreatedAt < dayEnd, ct);
            if (plantDailyUsed >= policy.DailyBudget)
            {
                candidate.Status = ProactiveCandidateStatuses.DeferredManual;
                candidate.DecisionReason = "PlantDailyBudgetExhausted";
                candidate.Version++;
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return new("DeferredManual", candidate.Id, Reason: candidate.DecisionReason);
            }

            var globalDailyUsed = await db.AiRuns.AsNoTracking()
                .CountAsync(x => x.TriggerMode == "Proactive"
                    && x.CreatedAt >= dayStart
                    && x.CreatedAt < dayEnd, ct);
            var globalDailyBudget = Math.Clamp(configuration.GetValue("Proactive:GlobalDailyBudget", 20), 1, 500);
            if (globalDailyUsed >= globalDailyBudget)
            {
                candidate.Status = ProactiveCandidateStatuses.DeferredManual;
                candidate.DecisionReason = "GlobalDailyBudgetExhausted";
                candidate.Version++;
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return new("DeferredManual", candidate.Id, Reason: candidate.DecisionReason);
            }

            // Gate 10: Atomic dispatch of read-only proactive AiRun
            var correlationId = "proactive-" + candidate.Id.ToString("N");
            var run = new AiRun
            {
                ActorUserId = ProactiveActors.Investigator,
                TriggerMode = "Proactive",
                ProactiveCandidateEventId = candidate.Id,
                CorrelationId = correlationId,
                PlantId = candidate.PlantId,
                AssetId = candidate.AssetId,
                AlarmId = candidate.AlarmId!.Value,
                CreatedAt = now,
                Provider = selection.Provider,
                Model = selection.Model,
                Language = policy.Language,
                Simulated = selection.Provider == "Fake"
            };
            db.AiRuns.Add(run);

            candidate.Status = ProactiveCandidateStatuses.Dispatched;
            candidate.AiRunId = run.Id;
            candidate.DispatchedAt = now;
            candidate.CooldownUntil = now.AddSeconds(policy.CooldownSeconds);
            candidate.DecisionReason = "DispatchedToReadOnlyInvestigation";
            candidate.Version++;

            db.AuditLogs.Add(new AuditLog
            {
                ActorUserId = ProactiveActors.Investigator,
                PlantId = candidate.PlantId,
                ResourceId = candidate.Id,
                ResourceType = "ProactiveCandidate",
                Action = "DispatchAiRun",
                Before = null,
                After = JsonSerializer.Serialize(new
                {
                    candidate.Id,
                    candidate.AlarmId,
                    candidate.AssetId,
                    candidate.PointId,
                    AiRunId = run.Id,
                    run.Provider,
                    run.Model,
                    run.Language
                }, Json),
                OccurredAt = now,
                CorrelationId = correlationId
            });

            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return new("Dispatched", candidate.Id, run.Id, candidate.DecisionReason);
        }

        return deferredResult ?? new("None");
    }

    private async Task<bool> IsDispatchMeasurementChainTrustedAsync(ProactiveCandidateEvent candidate, DateTimeOffset now, CancellationToken ct)
    {
        var plantActive = await db.Plants.AsNoTracking().AnyAsync(x => x.Id == candidate.PlantId && !x.IsArchived, ct);
        var assetActive = await db.Assets.AsNoTracking().AnyAsync(x => x.Id == candidate.AssetId && x.PlantId == candidate.PlantId && !x.IsArchived, ct);
        var alarmExists = candidate.AlarmId.HasValue && await db.Alarms.AsNoTracking()
            .AnyAsync(x => x.Id == candidate.AlarmId.Value && x.PlantId == candidate.PlantId && x.AssetId == candidate.AssetId, ct);
        var point = await db.MeasurementPoints.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == candidate.PointId && x.AssetId == candidate.AssetId && x.PlantId == candidate.PlantId && x.Enabled, ct);
        if (!plantActive || !assetActive || !alarmExists || point == null)
        {
            return false;
        }

        var mapping = await db.SourceMappings.AsNoTracking()
            .SingleOrDefaultAsync(x => x.PointId == point.Id && x.Enabled, ct);
        var source = mapping == null ? null : await db.DataSources.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == mapping.DataSourceId && x.Enabled, ct);
        if (mapping == null || source == null)
        {
            return false;
        }

        var latest = await db.PointLatestStates.AsNoTracking()
            .SingleOrDefaultAsync(x => x.PointId == point.Id, ct);
        var hasOpenGap = await db.IngestionGaps.AsNoTracking()
            .AnyAsync(x => x.PointId == point.Id && x.To == null, ct);
        if (latest is not { LatestObservedReadingId: not null, LastGoodReadingId: not null, LatestObservedEffectiveAt: not null }
            || latest.LatestObservedReadingId != latest.LastGoodReadingId
            || latest.LatestObservedQuality != "Good"
            || !SamplePolicy.IsFresh(latest.LatestObservedEffectiveAt.Value, now, point.StaleAfterMs)
            || hasOpenGap)
        {
            return false;
        }

        if (source.Kind == "OpcUa")
        {
            var health = await db.DataSourceHealth.AsNoTracking()
                .SingleOrDefaultAsync(x => x.DataSourceId == source.Id, ct);
            if (health == null
                || health.SourceVersion != source.Version
                || health.State != "Connected"
                || health.UpdatedAt > now
                || now - health.UpdatedAt > TimeSpan.FromSeconds(10))
            {
                return false;
            }
        }

        return true;
    }

    private async Task<ProactivePolicyDto> ReadPolicyAsync(Guid plantId, CancellationToken ct)
    {
        var policy = await db.ProactivePlantPolicies.AsNoTracking()
            .SingleOrDefaultAsync(x => x.PlantId == plantId, ct);
        var now = clock.GetUtcNow();
        var dayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var dayEnd = dayStart.AddDays(1);
        var dailyUsed = await db.AiRuns.AsNoTracking()
            .CountAsync(x => x.PlantId == plantId
                && x.TriggerMode == "Proactive"
                && x.CreatedAt >= dayStart
                && x.CreatedAt < dayEnd, ct);
        var activeRuns = await db.AiRuns.AsNoTracking()
            .CountAsync(x => x.PlantId == plantId
                && x.TriggerMode == "Proactive"
                && (x.Status == "Pending" || x.Status == "Running"), ct);
        var dailyBudget = policy?.DailyBudget ?? 5;
        return new ProactivePolicyDto(
            plantId,
            policy?.Enabled ?? false,
            policy?.AllowedAssetIds ?? [],
            policy?.AllowedEventTypes ?? [ProactiveEventTypes.TrustedAlarmRaised],
            policy?.CooldownSeconds ?? ProactiveCandidatePolicy.DefaultCooldownSeconds,
            policy?.CandidateTtlSeconds ?? ProactiveCandidatePolicy.DefaultCandidateTtlSeconds,
            dailyBudget,
            policy?.MaxConcurrentRuns ?? 1,
            policy?.Language ?? "zh-CN",
            policy?.Version ?? 0,
            dailyUsed,
            Math.Max(0, dailyBudget - dailyUsed),
            activeRuns,
            configuration.GetValue("Proactive:GlobalKillSwitch", false));
    }
}
