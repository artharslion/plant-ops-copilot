using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PlantOps.Application.Alarms;
using PlantOps.Application.Assets;
using PlantOps.Application.Proactive;
using PlantOps.Application.Telemetry;
using PlantOps.Domain.Proactive;
using PlantOps.Infrastructure.Persistence;
using PlantOps.Infrastructure.Proactive;
using Xunit;

namespace PlantOps.Tests;

[Collection("Database")]
public sealed class ProactiveCandidateTests
{
    private static readonly Guid North = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid South = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly DateTimeOffset BaseAt = new(2026, 10, 5, 0, 0, 0, TimeSpan.Zero);

    private static async Task SendAsync(
        AssetManagementTests.Session session,
        AlarmTests.Fixture fixture,
        AlarmTests.Clock clock,
        int second,
        double value = 12.6,
        string quality = "Good",
        string? key = null,
        int receiveDelaySeconds = 0,
        DateTimeOffset? sourceAtOverride = null,
        uint? statusCode = null)
    {
        var sourceAt = sourceAtOverride ?? BaseAt.AddSeconds(second);
        var receivedAt = BaseAt.AddSeconds(second + receiveDelaySeconds);
        clock.Now = receivedAt;
        await using var scope = session.Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMeasurementIngestor>().IngestAsync([
            SamplePolicy.Normalize(fixture.Config, value, quality, sourceAt, null, receivedAt, key ?? $"k-{second}", statusCode)]);
    }

    [Fact]
    public void DeduplicationKeysAndClassificationsAreDeterministic()
    {
        var ruleId = Guid.NewGuid();
        var at = BaseAt;
        var k1 = ProactiveCandidatePolicy.AlarmDeduplicationKey(ruleId, 1, at, "evt-1");
        var k2 = ProactiveCandidatePolicy.AlarmDeduplicationKey(ruleId, 1, at, "evt-1");
        var k3 = ProactiveCandidatePolicy.AlarmDeduplicationKey(ruleId, 2, at, "evt-1");
        Assert.Equal(k1, k2);
        Assert.NotEqual(k1, k3);

        var config = SamplePolicyTests.Configuration;
        var good = SamplePolicy.ToReading(SamplePolicy.Normalize(config, 4.0, "Good", at, null, at, "g"));
        Assert.Null(ProactiveCandidatePolicy.ClassifyUntrustedReading(good, 5000, at.AddSeconds(1)));

        var bad = SamplePolicy.ToReading(SamplePolicy.Normalize(config, 12.6, "Bad", at, null, at, "b"));
        Assert.Equal("BadQuality", ProactiveCandidatePolicy.ClassifyUntrustedReading(bad, 5000, at));

        var uncertain = SamplePolicy.ToReading(SamplePolicy.Normalize(config, 12.6, "Uncertain", at, null, at, "u"));
        Assert.Equal("UncertainQuality", ProactiveCandidatePolicy.ClassifyUntrustedReading(uncertain, 5000, at));

        var future = SamplePolicy.ToReading(SamplePolicy.Normalize(config, 12.6, "Good", at.AddMinutes(1), null, at, "f"));
        Assert.Equal("TimeAnomaly", ProactiveCandidatePolicy.ClassifyUntrustedReading(future, 5000, at));

        var overflow = SamplePolicy.ToReading(SamplePolicy.Normalize(config, 12.6, "Good", at, null, at, "o", 0x00000480));
        Assert.Equal("ServerOverflow", ProactiveCandidatePolicy.ClassifyUntrustedReading(overflow, 5000, at));

        Assert.Equal("Stale", ProactiveCandidatePolicy.ClassifyUntrustedReading(good, 5000, at.AddSeconds(10)));
        Assert.Equal("Disconnected", ProactiveCandidatePolicy.ClassifyGapReason("SourceDisconnected"));
        Assert.Equal("ServerOverflow", ProactiveCandidatePolicy.ClassifyGapReason("ServerOverflow"));
        Assert.Equal("GapDetected", ProactiveCandidatePolicy.ClassifyGapReason("PossibleCrashTail"));
    }

    [DatabaseFact]
    public async Task TrustedAlarmRecordsPendingCandidateWithoutAiRun()
    {
        var clock = new AlarmTests.Clock { Now = BaseAt };
        await using var s = new AssetManagementTests.Session(clock, await TestDatabase.IsolatedConnection());
        await s.Initialize();
        await s.Login();
        var fixture = await AlarmTests.Configure(s);
        var alarm = await AlarmTests.Raise(s, fixture, clock);

        var list = await s.Client.GetFromJsonAsync<ProactiveCandidateDto[]>(
            $"/api/v1/proactive/candidates?plantId={North}&assetId={fixture.Asset.Id}&status=Pending");
        Assert.NotNull(list);
        var candidate = Assert.Single(list);
        Assert.Equal(alarm.Id, candidate.AlarmId);
        Assert.Equal(fixture.Rule.Id, candidate.RuleId);
        Assert.Equal(fixture.Rule.Version, candidate.RuleVersion);
        Assert.Equal(fixture.Point.Id, candidate.PointId);
        Assert.Equal(fixture.Point.Code, candidate.PointCode);
        Assert.Equal(fixture.Asset.Code, candidate.AssetCode);
        Assert.Equal("Simulation", candidate.SourceKind);
        Assert.Equal(ProactiveEventTypes.TrustedAlarmRaised, candidate.EventType);
        Assert.Equal("Trusted", candidate.MeasurementChainState);
        Assert.Equal(ProactiveCandidateStatuses.Pending, candidate.Status);
        Assert.Equal("TrustedThresholdAlarm", candidate.DecisionReason);
        Assert.True(candidate.WindowTo >= candidate.WindowFrom);
        Assert.NotNull(candidate.CooldownUntil);
        Assert.True(candidate.ExpiresAt > candidate.DetectedAt);
        Assert.Equal(0, candidate.DuplicateDeliveryCount);

        var single = await s.Client.GetFromJsonAsync<ProactiveCandidateDto>($"/api/v1/proactive/candidates/{candidate.Id}");
        Assert.Equal(candidate.Id, single!.Id);

        await using var scope = s.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlantOpsDbContext>();
        Assert.Equal(0, await db.AiRuns.CountAsync());
    }

    [DatabaseFact]
    public async Task DuplicateDeliveryMergesCandidateWithoutDuplicateRows()
    {
        var clock = new AlarmTests.Clock { Now = BaseAt };
        await using var s = new AssetManagementTests.Session(clock, await TestDatabase.IsolatedConnection());
        await s.Initialize();
        await s.Login();
        var fixture = await AlarmTests.Configure(s);
        var alarm = await AlarmTests.Raise(s, fixture, clock);

        await using var scope = s.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlantOpsDbContext>();
        var alarmEntity = await db.Alarms.SingleAsync(x => x.Id == alarm.Id);
        var ruleEntity = await db.AlarmRules.SingleAsync(x => x.Id == fixture.Rule.Id);
        var triggerDate = DateOnly.FromDateTime(alarm.StartedAt.UtcDateTime);
        var readingEntity = await db.MeasurementReadings.SingleAsync(x => x.EffectiveDate == triggerDate && x.Id == alarm.TriggerReadingId);

        clock.Now = clock.Now.AddSeconds(2);
        var recorder = new ProactiveCandidateRecorder(db, clock);
        await recorder.RecordAlarmRaisedAsync(alarmEntity, ruleEntity, readingEntity, fixture.Config, alarm.StartedAt.AddSeconds(-3), "dup-delivery", CancellationToken.None);
        await db.SaveChangesAsync();

        var candidates = await db.ProactiveCandidateEvents.AsNoTracking()
            .Where(x => x.AlarmId == alarm.Id)
            .ToListAsync();
        var merged = Assert.Single(candidates);
        Assert.Equal(1, merged.DuplicateDeliveryCount);
        Assert.Equal(clock.Now, merged.LastSeenAt);
    }

    [DatabaseFact]
    public async Task CooldownSuppressesRepeatRaiseAndAllowsAfterExpirationAndRestart()
    {
        var clock = new AlarmTests.Clock { Now = BaseAt };
        var connection = await TestDatabase.IsolatedConnection();
        await using var s = new AssetManagementTests.Session(clock, connection);
        await s.Initialize();
        await s.Login();
        var fixture = await AlarmTests.Configure(s);

        // First raise at t=0..3
        for (var t = 0; t <= 3; t++)
        {
            await SendAsync(s, fixture, clock, t, 12.6);
        }

        // Recover at t=4..9
        for (var t = 4; t <= 9; t++)
        {
            await SendAsync(s, fixture, clock, t, 4.0);
        }

        // Second raise within default 300s cooldown at t=10..13
        for (var t = 10; t <= 13; t++)
        {
            await SendAsync(s, fixture, clock, t, 13.5);
        }

        // Verify persisted state survives a fresh scope (simulating worker restart)
        await using (var scope = s.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PlantOpsDbContext>();
            var events = await db.ProactiveCandidateEvents.AsNoTracking()
                .Where(x => x.PointId == fixture.Point.Id && x.EventType == ProactiveEventTypes.TrustedAlarmRaised)
                .OrderBy(x => x.DetectedAt)
                .ToListAsync();
            Assert.Equal(2, events.Count);
            Assert.Equal(ProactiveCandidateStatuses.Pending, events[0].Status);
            Assert.Equal(ProactiveCandidateStatuses.SuppressedCooldown, events[1].Status);
            Assert.Equal("CooldownActive", events[1].DecisionReason);
        }

        // Recover at t=14..19, then advance beyond 300s cooldown (t=350..353)
        for (var t = 14; t <= 19; t++)
        {
            await SendAsync(s, fixture, clock, t, 4.0);
        }

        // Send a gap-bridging fresh normal value at t=349 so continuity starts cleanly at t=350
        await SendAsync(s, fixture, clock, 349, 4.0);
        for (var t = 350; t <= 353; t++)
        {
            await SendAsync(s, fixture, clock, t, 14.2);
        }

        await using var checkScope = s.Factory.Services.CreateAsyncScope();
        var checkDb = checkScope.ServiceProvider.GetRequiredService<PlantOpsDbContext>();
        var allRaised = await checkDb.ProactiveCandidateEvents.AsNoTracking()
            .Where(x => x.PointId == fixture.Point.Id && x.EventType == ProactiveEventTypes.TrustedAlarmRaised)
            .OrderBy(x => x.DetectedAt)
            .ToListAsync();
        Assert.Equal(3, allRaised.Count);
        Assert.Equal(ProactiveCandidateStatuses.Pending, allRaised[2].Status);
        Assert.Equal(0, await checkDb.AiRuns.CountAsync());
    }

    [DatabaseFact]
    public async Task ExpireStaleTransitionsPendingCandidatesToExpired()
    {
        var clock = new AlarmTests.Clock { Now = BaseAt };
        await using var s = new AssetManagementTests.Session(clock, await TestDatabase.IsolatedConnection());
        await s.Initialize();
        await s.Login();
        var fixture = await AlarmTests.Configure(s);
        await AlarmTests.Raise(s, fixture, clock);

        clock.Now = clock.Now.AddSeconds(ProactiveCandidatePolicy.DefaultCandidateTtlSeconds + 10);
        await using var scope = s.Factory.Services.CreateAsyncScope();
        var expiredCount = await scope.ServiceProvider.GetRequiredService<IProactiveCandidateService>().ExpireStaleAsync();
        Assert.Equal(1, expiredCount);

        var db = scope.ServiceProvider.GetRequiredService<PlantOpsDbContext>();
        var candidate = await db.ProactiveCandidateEvents.AsNoTracking().SingleAsync(x => x.PointId == fixture.Point.Id);
        Assert.Equal(ProactiveCandidateStatuses.Expired, candidate.Status);
        Assert.Equal("ExpiredBeforeDispatch", candidate.DecisionReason);
    }

    [DatabaseFact]
    public async Task MeasurementChainFaultsRecordObservedOnlyAndNeverCreateAiRun()
    {
        var clock = new AlarmTests.Clock { Now = BaseAt };
        await using var s = new AssetManagementTests.Session(clock, await TestDatabase.IsolatedConnection());
        await s.Initialize();
        await s.Login();
        var fixture = await AlarmTests.Configure(s);

        // Repeated 1Hz Bad readings in same bucket should merge via DuplicateDeliveryCount
        await SendAsync(s, fixture, clock, 0, 12.6, "Bad", "bad-0");
        await SendAsync(s, fixture, clock, 1, 12.6, "Bad", "bad-1");
        await SendAsync(s, fixture, clock, 2, 12.6, "Uncertain", "unc-2");
        await SendAsync(s, fixture, clock, 3, 12.6, "Good", "future-3", sourceAtOverride: BaseAt.AddMinutes(2));
        await SendAsync(s, fixture, clock, 4, 12.6, "Good", "overflow-4", statusCode: 0x00000480);
        await SendAsync(s, fixture, clock, 5, 12.6, "Good", "stale-5", receiveDelaySeconds: 10);

        await using (var scope = s.Factory.Services.CreateAsyncScope())
        {
            var gaps = scope.ServiceProvider.GetRequiredService<IIngestionGapRecorder>();
            await gaps.RecordAsync([
                new IngestionLoss(Guid.NewGuid(), fixture.Config, BaseAt.AddSeconds(20), null, "SourceDisconnected", null, true)
            ]);
        }

        await using var check = s.Factory.Services.CreateAsyncScope();
        var db = check.ServiceProvider.GetRequiredService<PlantOpsDbContext>();
        var events = await db.ProactiveCandidateEvents.AsNoTracking()
            .Where(x => x.PointId == fixture.Point.Id)
            .ToListAsync();
        Assert.NotEmpty(events);
        Assert.All(events, e =>
        {
            Assert.Equal(ProactiveCandidateStatuses.ObservedOnly, e.Status);
            Assert.NotEqual(ProactiveEventTypes.TrustedAlarmRaised, e.EventType);
        });
        var badEvent = Assert.Single(events, x => x.MeasurementChainState == "BadQuality");
        Assert.Equal(1, badEvent.DuplicateDeliveryCount);
        Assert.Contains(events, x => x.MeasurementChainState == "UncertainQuality");
        Assert.Contains(events, x => x.MeasurementChainState == "TimeAnomaly");
        Assert.Contains(events, x => x.MeasurementChainState == "ServerOverflow");
        Assert.Contains(events, x => x.MeasurementChainState == "Stale");
        Assert.Contains(events, x => x.EventType == ProactiveEventTypes.MeasurementChainDisconnected && x.MeasurementChainState == "Disconnected");
        Assert.Equal(0, await db.AiRuns.CountAsync());
    }

    [DatabaseFact]
    public async Task CandidateQueryEnforcesPlantScope()
    {
        var clock = new AlarmTests.Clock { Now = BaseAt };
        await using var s = new AssetManagementTests.Session(clock, await TestDatabase.IsolatedConnection());
        await s.Initialize(role: "Viewer", both: false);
        await s.Login();

        Guid southCandidateId;
        await using (var scope = s.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PlantOpsDbContext>();
            var southAsset = await db.Assets.AsNoTracking().FirstAsync(x => x.PlantId == South && !x.IsArchived);
            var southPoint = await db.MeasurementPoints.AsNoTracking().FirstAsync(x => x.AssetId == southAsset.Id && x.Enabled);
            var candidate = new ProactiveCandidateEvent
            {
                PlantId = South,
                AssetId = southAsset.Id,
                PointId = southPoint.Id,
                SourceKind = "Simulation",
                EventType = ProactiveEventTypes.MeasurementChainUntrusted,
                MeasurementChainState = "BadQuality",
                Status = ProactiveCandidateStatuses.ObservedOnly,
                DeduplicationKey = "south-bad-1",
                WindowFrom = BaseAt,
                WindowTo = BaseAt,
                DetectedAt = BaseAt,
                ExpiresAt = BaseAt.AddMinutes(15),
                CorrelationId = "test-scope"
            };
            db.ProactiveCandidateEvents.Add(candidate);
            await db.SaveChangesAsync();
            southCandidateId = candidate.Id;
        }

        var listResponse = await s.Client.GetAsync($"/api/v1/proactive/candidates?plantId={South}");
        Assert.Equal(HttpStatusCode.NotFound, listResponse.StatusCode);

        var getResponse = await s.Client.GetAsync($"/api/v1/proactive/candidates/{southCandidateId}");
        Assert.Equal(HttpStatusCode.NotFound, getResponse.StatusCode);
    }
}
