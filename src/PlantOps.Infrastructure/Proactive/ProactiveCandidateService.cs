using Microsoft.EntityFrameworkCore;
using PlantOps.Application.Assets;
using PlantOps.Application.Proactive;
using PlantOps.Domain.Proactive;
using PlantOps.Infrastructure.Persistence;

namespace PlantOps.Infrastructure.Proactive;

public sealed class ProactiveCandidateService(
    PlantOpsDbContext db,
    IAssetDirectory directory,
    TimeProvider clock) : IProactiveCandidateService
{
    public async Task<IReadOnlyList<ProactiveCandidateDto>> ListAsync(
        Actor actor,
        Guid plantId,
        Guid? assetId = null,
        string? status = null,
        int limit = 50,
        CancellationToken ct = default)
    {
        await directory.GetAsync(actor, "plants", plantId);
        if (assetId.HasValue && (await directory.GetAsync(actor, "assets", assetId.Value)).PlantId != plantId)
        {
            throw new DirectoryException(404, "Asset not found.");
        }

        if (limit is < 1 or > 200)
        {
            throw new DirectoryException(400, "Invalid page size.");
        }

        if (status != null && status is not (ProactiveCandidateStatuses.Pending
            or ProactiveCandidateStatuses.SuppressedCooldown
            or ProactiveCandidateStatuses.ObservedOnly
            or ProactiveCandidateStatuses.Expired
            or ProactiveCandidateStatuses.Dispatched
            or ProactiveCandidateStatuses.DeferredManual
            or ProactiveCandidateStatuses.SuppressedDuplicate))
        {
            throw new DirectoryException(400, "Invalid candidate status.");
        }

        var query = db.ProactiveCandidateEvents.AsNoTracking()
            .Where(x => x.PlantId == plantId
                && (!assetId.HasValue || x.AssetId == assetId.Value)
                && (status == null || x.Status == status));

        var rows = await query
            .OrderByDescending(x => x.DetectedAt)
            .ThenByDescending(x => x.Id)
            .Take(limit)
            .ToListAsync(ct);

        return await MapAsync(rows, ct);
    }

    public async Task<ProactiveCandidateDto> GetAsync(Actor actor, Guid id, CancellationToken ct = default)
    {
        var row = await db.ProactiveCandidateEvents.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new DirectoryException(404, "Candidate event not found.");
        await directory.GetAsync(actor, "plants", row.PlantId);
        return (await MapAsync([row], ct)).Single();
    }

    public async Task<int> ExpireStaleAsync(CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        return await db.ProactiveCandidateEvents
            .Where(x => x.Status == ProactiveCandidateStatuses.Pending && x.ExpiresAt <= now)
            .ExecuteUpdateAsync(update => update
                .SetProperty(x => x.Status, ProactiveCandidateStatuses.Expired)
                .SetProperty(x => x.DecisionReason, "ExpiredBeforeDispatch")
                .SetProperty(x => x.Version, x => x.Version + 1), ct);
    }

    private async Task<IReadOnlyList<ProactiveCandidateDto>> MapAsync(IReadOnlyList<ProactiveCandidateEvent> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var assetIds = rows.Select(x => x.AssetId).Distinct().ToArray();
        var pointIds = rows.Select(x => x.PointId).Distinct().ToArray();
        var assets = await db.Assets.AsNoTracking()
            .Where(x => assetIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.Code, ct);
        var points = await db.MeasurementPoints.AsNoTracking()
            .Where(x => pointIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.Code, ct);

        return rows.Select(x => new ProactiveCandidateDto(
            x.Id,
            x.PlantId,
            x.AssetId,
            assets.GetValueOrDefault(x.AssetId, ""),
            x.PointId,
            points.GetValueOrDefault(x.PointId, ""),
            x.AlarmId,
            x.RuleId,
            x.RuleVersion,
            x.DataSourceId,
            x.SourceMappingId,
            x.MappingVersion,
            x.SourceKind,
            x.EventType,
            x.MeasurementChainState,
            x.Status,
            x.DeduplicationKey,
            x.WindowFrom,
            x.WindowTo,
            x.DetectedAt,
            x.CooldownUntil,
            x.ExpiresAt,
            x.DecisionReason,
            x.DuplicateDeliveryCount,
            x.LastSeenAt,
            x.SummaryJson,
            x.CorrelationId,
            x.Version,
            x.AiRunId,
            x.DispatchedAt)).ToArray();
    }
}
