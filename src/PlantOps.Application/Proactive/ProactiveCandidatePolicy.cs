using System.Security.Cryptography;
using System.Text;
using PlantOps.Application.Telemetry;
using PlantOps.Domain.Telemetry;

namespace PlantOps.Application.Proactive;

public static class ProactiveCandidatePolicy
{
    public const int DefaultCooldownSeconds = 300;
    public const int DefaultCandidateTtlSeconds = 900;

    public static string AlarmDeduplicationKey(Guid ruleId, long ruleVersion, DateTimeOffset effectiveAt, string sourceEventKey) =>
        $"alarm-raised:{ruleId:N}:v{ruleVersion}:{effectiveAt.UtcTicks}:{ShortHash(sourceEventKey)}";

    public static string UntrustedDeduplicationKey(Guid pointId, string chainState, DateTimeOffset at, int cooldownSeconds) =>
        $"chain-untrusted:{pointId:N}:{chainState}:{Bucket(at, cooldownSeconds)}";

    public static string GapDeduplicationKey(Guid pointId, Guid lossId) =>
        $"chain-gap:{pointId:N}:{lossId:N}";

    public static string IntervalGapDeduplicationKey(Guid pointId, string reason, DateTimeOffset at, int cooldownSeconds) =>
        $"chain-interval-gap:{pointId:N}:{reason}:{Bucket(at, cooldownSeconds)}";

    public static string HealthDisconnectDeduplicationKey(Guid pointId, Guid dataSourceId, string healthState, DateTimeOffset at, int cooldownSeconds) =>
        $"chain-health:{pointId:N}:{dataSourceId:N}:{healthState}:{Bucket(at, cooldownSeconds)}";

    public static string? ClassifyUntrustedReading(MeasurementReading reading, int staleAfterMs, DateTimeOffset evaluatedAt)
    {
        if (SamplePolicy.IsGood(reading)
            && SamplePolicy.IsFresh(reading.EffectiveAt, reading.ReceivedAt, staleAfterMs)
            && SamplePolicy.IsFresh(reading.EffectiveAt, evaluatedAt, staleAfterMs))
        {
            return null;
        }

        if (reading.TimeAnomaly)
        {
            return "TimeAnomaly";
        }

        if (SamplePolicy.HasOverflow(reading.RawStatusCode))
        {
            return "ServerOverflow";
        }

        if (reading.Quality == "Bad")
        {
            return "BadQuality";
        }

        if (reading.Quality == "Uncertain")
        {
            return "UncertainQuality";
        }

        return "Stale";
    }

    public static string ClassifyGapReason(string reason)
    {
        if (reason is "SourceDisconnected" or "Disconnected" or "SubscriptionInactive" or "ConnectionLost")
        {
            return "Disconnected";
        }

        if (reason == "ServerOverflow")
        {
            return "ServerOverflow";
        }

        return "GapDetected";
    }

    private static long Bucket(DateTimeOffset at, int cooldownSeconds)
    {
        var window = Math.Max(30, cooldownSeconds);
        return at.ToUnixTimeSeconds() / window;
    }

    private static string ShortHash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value ?? ""));
        return Convert.ToHexStringLower(bytes.AsSpan(0, 8));
    }
}
