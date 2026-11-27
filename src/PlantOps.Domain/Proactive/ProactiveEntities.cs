namespace PlantOps.Domain.Proactive;

public static class ProactiveActors
{
    public const string Investigator = "worker:proactive-investigator";
}

public static class ProactiveEventTypes
{
    public const string TrustedAlarmRaised = "TrustedAlarmRaised";
    public const string MeasurementChainUntrusted = "MeasurementChainUntrusted";
    public const string MeasurementChainDisconnected = "MeasurementChainDisconnected";
}

public static class ProactiveCandidateStatuses
{
    public const string Pending = "Pending";
    public const string SuppressedCooldown = "SuppressedCooldown";
    public const string ObservedOnly = "ObservedOnly";
    public const string Expired = "Expired";
    public const string Dispatched = "Dispatched";
    public const string DeferredManual = "DeferredManual";
    public const string SuppressedDuplicate = "SuppressedDuplicate";
}

public sealed class ProactiveCandidateEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid PlantId
    {
        get; set;
    }

    public Guid AssetId
    {
        get; set;
    }

    public Guid PointId
    {
        get; set;
    }

    public Guid? AlarmId
    {
        get; set;
    }

    public Guid? RuleId
    {
        get; set;
    }

    public long? RuleVersion
    {
        get; set;
    }

    public Guid? DataSourceId
    {
        get; set;
    }

    public Guid? SourceMappingId
    {
        get; set;
    }

    public long? MappingVersion
    {
        get; set;
    }

    public string SourceKind { get; set; } = "Unknown";

    public string EventType { get; set; } = "";

    public string MeasurementChainState { get; set; } = "Trusted";

    public string Status { get; set; } = ProactiveCandidateStatuses.Pending;

    public string DeduplicationKey { get; set; } = "";

    public DateTimeOffset WindowFrom
    {
        get; set;
    }

    public DateTimeOffset WindowTo
    {
        get; set;
    }

    public DateTimeOffset DetectedAt
    {
        get; set;
    }

    public DateTimeOffset? CooldownUntil
    {
        get; set;
    }

    public DateTimeOffset ExpiresAt
    {
        get; set;
    }

    public string? DecisionReason
    {
        get; set;
    }

    public int DuplicateDeliveryCount
    {
        get; set;
    }

    public DateTimeOffset? LastSeenAt
    {
        get; set;
    }

    public string SummaryJson { get; set; } = "{}";

    public string CorrelationId { get; set; } = "";

    public Guid? AiRunId
    {
        get; set;
    }

    public DateTimeOffset? DispatchedAt
    {
        get; set;
    }

    public long Version { get; set; } = 1;
}

public sealed class ProactivePlantPolicy
{
    public Guid PlantId
    {
        get; set;
    }

    public bool Enabled
    {
        get; set;
    }

    public Guid[] AllowedAssetIds { get; set; } = [];

    public string[] AllowedEventTypes { get; set; } = [ProactiveEventTypes.TrustedAlarmRaised];

    public int CooldownSeconds { get; set; } = 300;

    public int CandidateTtlSeconds { get; set; } = 900;

    public int DailyBudget { get; set; } = 5;

    public int MaxConcurrentRuns { get; set; } = 1;

    public string Language { get; set; } = "zh-CN";

    public long Version { get; set; } = 1;

    public DateTimeOffset UpdatedAt
    {
        get; set;
    }

    public string? UpdatedByUserId
    {
        get; set;
    }
}
