using System.Text.Json.Serialization;
using PlantOps.Application.Assets;

namespace PlantOps.Application.Proactive;

public sealed record ProactiveCandidateDto(
    Guid Id,
    Guid PlantId,
    Guid AssetId,
    string AssetCode,
    Guid PointId,
    string PointCode,
    Guid? AlarmId,
    Guid? RuleId,
    long? RuleVersion,
    Guid? DataSourceId,
    Guid? SourceMappingId,
    long? MappingVersion,
    string SourceKind,
    string EventType,
    string MeasurementChainState,
    string Status,
    string DeduplicationKey,
    DateTimeOffset WindowFrom,
    DateTimeOffset WindowTo,
    DateTimeOffset DetectedAt,
    DateTimeOffset? CooldownUntil,
    DateTimeOffset ExpiresAt,
    string? DecisionReason,
    int DuplicateDeliveryCount,
    DateTimeOffset? LastSeenAt,
    string SummaryJson,
    string CorrelationId,
    long Version,
    Guid? AiRunId = null,
    DateTimeOffset? DispatchedAt = null);

public sealed record ProactivePolicyDto(
    Guid PlantId,
    bool Enabled,
    Guid[] AllowedAssetIds,
    string[] AllowedEventTypes,
    int CooldownSeconds,
    int CandidateTtlSeconds,
    int DailyBudget,
    int MaxConcurrentRuns,
    string Language,
    long Version,
    int DailyUsed,
    int DailyRemaining,
    int ActiveProactiveRuns,
    bool GlobalKillSwitchActive);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ProactivePolicyInput(
    bool Enabled,
    Guid[] AllowedAssetIds,
    string[] AllowedEventTypes,
    int CooldownSeconds,
    int CandidateTtlSeconds,
    int DailyBudget,
    int MaxConcurrentRuns,
    string Language,
    long Version);

public sealed record ProactiveDispatchResult(
    string Outcome,
    Guid? CandidateId = null,
    Guid? AiRunId = null,
    string? Reason = null);

public interface IProactiveCandidateService
{
    Task<IReadOnlyList<ProactiveCandidateDto>> ListAsync(Actor actor, Guid plantId, Guid? assetId = null, string? status = null, int limit = 50, CancellationToken ct = default);

    Task<ProactiveCandidateDto> GetAsync(Actor actor, Guid id, CancellationToken ct = default);

    Task<int> ExpireStaleAsync(CancellationToken ct = default);
}

public interface IProactiveInvestigationService
{
    Task<ProactivePolicyDto> GetPolicyAsync(Actor actor, Guid plantId, CancellationToken ct = default);

    Task<ProactivePolicyDto> SavePolicyAsync(Actor actor, Guid plantId, ProactivePolicyInput input, CancellationToken ct = default);

    Task<ProactiveDispatchResult> DispatchNextAsync(CancellationToken ct = default);
}
