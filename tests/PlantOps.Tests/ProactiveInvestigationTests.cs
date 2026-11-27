using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PlantOps.Application.AI;
using PlantOps.Application.Alarms;
using PlantOps.Application.Assets;
using PlantOps.Application.Knowledge;
using PlantOps.Application.Maintenance;
using PlantOps.Application.Proactive;
using PlantOps.Application.Telemetry;
using PlantOps.Domain.Identity;
using PlantOps.Domain.Maintenance;
using PlantOps.Domain.Proactive;
using PlantOps.Infrastructure.Identity;
using PlantOps.Infrastructure.Persistence;
using Xunit;

namespace PlantOps.Tests;

[Collection("Database")]
public sealed class ProactiveInvestigationTests
{
    private static readonly Guid North = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid South = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid ProcessHall = Guid.Parse("20000000-0000-0000-0000-000000000002");
    private static readonly DateTimeOffset BaseAt = new(2026, 10, 5, 0, 0, 0, TimeSpan.Zero);

    private sealed class FailingGateway(LlmFailure failure) : ILlmGateway
    {
        public bool Fail { get; set; } = true;

        public Task<LlmCompletion> CompleteAsync(LlmRequest request, LlmBudget budget, CancellationToken cancellationToken = default)
        {
            if (Fail)
            {
                throw new LlmException(failure);
            }

            return new PlantOps.AI.FakeLlmGateway().CompleteAsync(request, budget, cancellationToken);
        }
    }

    private static async Task<AlarmTests.Fixture> ConfigureAssetAsync(
        AssetManagementTests.Session session,
        Guid plantId,
        Guid locationId)
    {
        var input = new DirectoryInput("PRO-" + Guid.NewGuid().ToString("N")[..8], "Proactive test asset", LocationId: locationId);
        var assetResponse = await session.Client.PostAsJsonAsync($"/api/v1/plants/{plantId}/assets", input);
        Assert.Equal(HttpStatusCode.Created, assetResponse.StatusCode);
        var asset = (await assetResponse.Content.ReadFromJsonAsync<DirectoryRecord>())!;

        var pointResponse = await session.Client.PostAsJsonAsync($"/api/v1/assets/{asset.Id}/measurement-points", new PointInput("VIB", "Vibration"));
        Assert.Equal(HttpStatusCode.Created, pointResponse.StatusCode);
        var point = (await pointResponse.Content.ReadFromJsonAsync<PointOverview>())!;

        var sourceResponse = await session.Client.PostAsJsonAsync($"/api/v1/plants/{plantId}/data-sources", new SourceInput("Proactive test source"));
        Assert.Equal(HttpStatusCode.Created, sourceResponse.StatusCode);
        var source = (await sourceResponse.Content.ReadFromJsonAsync<SourceDto>())!;

        var mappingResponse = await session.Client.PostAsJsonAsync(
            $"/api/v1/assets/{asset.Id}/measurement-points/{point.Id}/source-mappings",
            new MappingInput(source.Id, "vibration"));
        Assert.Equal(HttpStatusCode.Created, mappingResponse.StatusCode);

        var ruleResponse = await session.Client.PostAsJsonAsync(
            $"/api/v1/assets/{asset.Id}/measurement-points/{point.Id}/alarm-rules",
            new RuleInput("High vibration"));
        Assert.Equal(HttpStatusCode.Created, ruleResponse.StatusCode);
        var rule = (await ruleResponse.Content.ReadFromJsonAsync<RuleDto>())!;

        await using var scope = session.Factory.Services.CreateAsyncScope();
        var config = (await scope.ServiceProvider.GetRequiredService<ISourceConfigurationReader>().GetEnabledAsync())
            .Single(x => x.PointId == point.Id);
        return new(asset, point, rule, config);
    }

    private static async Task SendAsync(
        AssetManagementTests.Session session,
        AlarmTests.Fixture fixture,
        AlarmTests.Clock clock,
        DateTimeOffset at,
        double value = 12.6,
        string quality = "Good",
        string? key = null,
        int delaySeconds = 0)
    {
        var receivedAt = at.AddSeconds(delaySeconds);
        clock.Now = receivedAt;
        await using var scope = session.Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMeasurementIngestor>().IngestAsync([
            SamplePolicy.Normalize(fixture.Config, value, quality, at, null, receivedAt, key ?? $"evt-{fixture.Point.Id:N}-{at.UtcTicks}")]);
    }

    private static async Task<AlarmDto> RaiseAsync(
        AssetManagementTests.Session session,
        AlarmTests.Fixture fixture,
        AlarmTests.Clock clock,
        DateTimeOffset startAt,
        double value = 12.6)
    {
        for (var i = 0; i <= 3; i++)
        {
            await SendAsync(session, fixture, clock, startAt.AddSeconds(i), value);
        }

        var page = await session.Client.GetFromJsonAsync<AlarmPage>($"/api/v1/alarms?plantId={fixture.Asset.PlantId}&assetId={fixture.Asset.Id}&active=true");
        return Assert.Single(page!.Items);
    }

    private static async Task RecoverAsync(
        AssetManagementTests.Session session,
        AlarmTests.Fixture fixture,
        AlarmTests.Clock clock,
        DateTimeOffset startAt)
    {
        for (var i = 0; i <= 5; i++)
        {
            await SendAsync(session, fixture, clock, startAt.AddSeconds(i), 4.0);
        }
    }

    private static async Task<ProactivePolicyDto> EnablePolicyAsync(
        AssetManagementTests.Session session,
        Guid plantId,
        Guid[] assetIds,
        int dailyBudget = 5,
        int maxConcurrent = 1,
        int cooldownSeconds = 300,
        int ttlSeconds = 900,
        long version = 0)
    {
        var response = await session.Client.PutAsJsonAsync($"/api/v1/settings/proactive?plantId={plantId}", new ProactivePolicyInput(
            Enabled: true,
            AllowedAssetIds: assetIds,
            AllowedEventTypes: [ProactiveEventTypes.TrustedAlarmRaised],
            CooldownSeconds: cooldownSeconds,
            CandidateTtlSeconds: ttlSeconds,
            DailyBudget: dailyBudget,
            MaxConcurrentRuns: maxConcurrent,
            Language: "zh-CN",
            Version: version));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ProactivePolicyDto>())!;
    }

    private static async Task<(HttpClient Client, string UserId)> CreateUserClientAsync(
        AssetManagementTests.Session session,
        string role,
        params Guid[] plantIds)
    {
        var userName = "user-" + Guid.NewGuid().ToString("N")[..12];
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)) + "a!";
        string userId;
        await using (var scope = session.Factory.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<PlantOpsUser>>();
            var user = new PlantOpsUser { UserName = userName, DisplayName = role };
            Assert.True((await users.CreateAsync(user, password)).Succeeded);
            Assert.True((await users.AddToRoleAsync(user, role)).Succeeded);
            userId = user.Id;

            var db = scope.ServiceProvider.GetRequiredService<PlantOpsDbContext>();
            foreach (var plantId in plantIds)
            {
                db.UserPlantAccess.Add(new UserPlantAccess
                {
                    UserId = user.Id,
                    PlantId = plantId,
                    GrantedAt = DateTimeOffset.UtcNow
                });
            }

            await db.SaveChangesAsync();
        }

        var client = session.Factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
        var csrf1 = await client.GetFromJsonAsync<Dictionary<string, string>>("/api/v1/auth/csrf");
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrf1!["token"]);
        var login = await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            UserName = userName,
            Password = password
        });
        Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);
        var csrf2 = await client.GetFromJsonAsync<Dictionary<string, string>>("/api/v1/auth/csrf");
        client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrf2!["token"]);
        return (client, userId);
    }

    private static async Task<ProactiveDispatchResult> DispatchAsync(AssetManagementTests.Session session)
    {
        await using var scope = session.Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IProactiveInvestigationService>().DispatchNextAsync();
    }

    private static async Task<bool> ProcessAsync(AssetManagementTests.Session session)
    {
        await using var scope = session.Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IInvestigationService>().ProcessNextAsync();
    }

    [DatabaseFact]
    public async Task MinimalProactiveDemoEndToEndEnforcesReadScopeAndHumanApprovalOwnership()
    {
        var clock = new AlarmTests.Clock { Now = BaseAt };
        await using var s = new AssetManagementTests.Session(clock, await TestDatabase.IsolatedConnection());
        await s.Initialize();
        await s.Login();

        var fixture = await AlarmTests.Configure(s);
        await EnablePolicyAsync(s, North, [fixture.Asset.Id]);

        var publicUpload = await DocumentTests.Upload(
            s,
            new(North, fixture.Asset.Id, "振动检查规程"),
            content: Encoding.UTF8.GetBytes("# vibration 振动\n\n核查轴承与联轴器对中。"));
        var publicDoc = await DocumentTests.Publish(s, (await publicUpload.Content.ReadFromJsonAsync<DocumentDto>())!, 1);

        var restrictedUpload = await DocumentTests.Upload(
            s,
            new(North, fixture.Asset.Id, "机密维修指令", Visibility: "RestrictedRoles", AllowedRoles: ["Admin"]),
            content: Encoding.UTF8.GetBytes("# vibration 振动\n\n仅管理员可见机密内容。"));
        var restrictedDoc = await DocumentTests.Publish(s, (await restrictedUpload.Content.ReadFromJsonAsync<DocumentDto>())!, 1);

        var alarm = await RaiseAsync(s, fixture, clock, BaseAt);

        var dispatch = await DispatchAsync(s);
        Assert.Equal("Dispatched", dispatch.Outcome);
        Assert.NotNull(dispatch.AiRunId);
        Assert.True(await ProcessAsync(s));

        var (engineerClient, engineerId) = await CreateUserClientAsync(s, "MaintenanceEngineer", North);
        using var _ = engineerClient;

        var runs = await engineerClient.GetFromJsonAsync<InvestigationRunDto[]>($"/api/v1/alarms/{alarm.Id}/investigations");
        var run = Assert.Single(runs!);
        Assert.Equal("Succeeded", run.Status);
        Assert.Equal("Proactive", run.TriggerMode);
        Assert.Equal(ProactiveActors.Investigator, run.InitiatedBy);
        Assert.Equal(dispatch.CandidateId, run.ProactiveCandidateEventId);
        Assert.Contains(run.Evidence, x => x.Kind == "Document" && x.ResourceId == publicDoc.Id);
        Assert.DoesNotContain(run.Evidence, x => x.ResourceId == restrictedDoc.Id);

        // MaintenanceEngineer takes ownership of the proposal and approves creation of a Draft work order
        var proposalResponse = await engineerClient.PostAsync($"/api/v1/investigations/{run.Id}/proposals", null);
        Assert.True(proposalResponse.IsSuccessStatusCode, await proposalResponse.Content.ReadAsStringAsync());
        var proposal = (await proposalResponse.Content.ReadFromJsonAsync<ActionProposalDto>())!;

        var execResponse = await engineerClient.PostAsJsonAsync(
            $"/api/v1/action-proposals/{proposal.Id}/execute",
            new ConfirmActionProposal(proposal.Version, proposal.PayloadHash, "proactive-demo-confirm"));
        Assert.True(execResponse.IsSuccessStatusCode, await execResponse.Content.ReadAsStringAsync());
        var receipt = (await execResponse.Content.ReadFromJsonAsync<ActionProposalDto>())!;
        Assert.Equal("Executed", receipt.Status);
        Assert.NotNull(receipt.ResultEntityId);

        await using var check = s.Factory.Services.CreateAsyncScope();
        var db = check.ServiceProvider.GetRequiredService<PlantOpsDbContext>();
        var order = await db.WorkOrders.AsNoTracking().SingleAsync(x => x.Id == receipt.ResultEntityId);
        Assert.Equal("AIProposal", order.Source);
        Assert.Equal(engineerId, order.CreatedByUserId);
        Assert.Equal(alarm.Id, order.AlarmId);
        Assert.Equal(proposal.Id, order.AiProposalId);

        var storedProposal = await db.ActionProposals.AsNoTracking().SingleAsync(x => x.Id == proposal.Id);
        Assert.Equal(engineerId, storedProposal.OwnerUserId);
        Assert.Equal(run.Id, storedProposal.AiRunId);

        var storedCandidate = await db.ProactiveCandidateEvents.AsNoTracking().SingleAsync(x => x.Id == dispatch.CandidateId);
        Assert.Equal(ProactiveCandidateStatuses.Dispatched, storedCandidate.Status);
        Assert.Equal(run.Id, storedCandidate.AiRunId);
        Assert.Equal(alarm.Id, storedCandidate.AlarmId);

        var storedAlarm = await db.Alarms.AsNoTracking().SingleAsync(x => x.Id == alarm.Id);
        Assert.Null(storedAlarm.AcknowledgedAt);
    }

    [DatabaseFact]
    public async Task DisabledByDefaultAndGlobalKillSwitchDeferWithoutCreatingAiRun()
    {
        var clock = new AlarmTests.Clock { Now = BaseAt };
        await using var s = new AssetManagementTests.Session(clock, await TestDatabase.IsolatedConnection());
        await s.Initialize();
        await s.Login();

        var fixture = await AlarmTests.Configure(s);
        await RaiseAsync(s, fixture, clock, BaseAt);

        var defaultDispatch = await DispatchAsync(s);
        Assert.Equal("DeferredManual", defaultDispatch.Outcome);
        Assert.Equal("PolicyDisabled", defaultDispatch.Reason);

        await using (var scope = s.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PlantOpsDbContext>();
            Assert.Equal(0, await db.AiRuns.CountAsync());
        }

        // Now test GlobalKillSwitch=true even when plant policy is enabled
        await using var killFactory = s.Factory.WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, cfg) =>
            cfg.AddInMemoryCollection(new Dictionary<string, string?> { ["Proactive:GlobalKillSwitch"] = "true" })));

        await EnablePolicyAsync(s, North, [fixture.Asset.Id]);
        var fixture2 = await ConfigureAssetAsync(s, North, Guid.Parse("20000000-0000-0000-0000-000000000001"));
        await EnablePolicyAsync(s, North, [fixture.Asset.Id, fixture2.Asset.Id], version: 1);
        await RaiseAsync(s, fixture2, clock, BaseAt.AddSeconds(20));

        await using var killScope = killFactory.Services.CreateAsyncScope();
        var killDispatch = await killScope.ServiceProvider.GetRequiredService<IProactiveInvestigationService>().DispatchNextAsync();
        Assert.Equal("DeferredManual", killDispatch.Outcome);
        Assert.Equal("PolicyDisabled", killDispatch.Reason);
        Assert.Equal(0, await killScope.ServiceProvider.GetRequiredService<PlantOpsDbContext>().AiRuns.CountAsync());
    }

    [DatabaseFact]
    public async Task CooldownAndRestartPersistenceSuppressRepeatRaises()
    {
        var clock = new AlarmTests.Clock { Now = BaseAt };
        var connection = await TestDatabase.IsolatedConnection();
        await using var s = new AssetManagementTests.Session(clock, connection);
        await s.Initialize();
        await s.Login();

        var fixture = await AlarmTests.Configure(s);
        await EnablePolicyAsync(s, North, [fixture.Asset.Id], cooldownSeconds: 300);

        await RaiseAsync(s, fixture, clock, BaseAt);
        var d1 = await DispatchAsync(s);
        Assert.Equal("Dispatched", d1.Outcome);
        Assert.True(await ProcessAsync(s));

        await RecoverAsync(s, fixture, clock, BaseAt.AddSeconds(4));

        // Simulate worker restart with a completely new WebApplicationFactory on the same database schema
        await using var restarted = new AssetManagementTests.Session(clock, connection);
        await RaiseAsync(s, fixture, clock, BaseAt.AddSeconds(12), 13.4);
        var d2 = await DispatchAsync(restarted);
        Assert.Equal("None", d2.Outcome);

        await using var scope = restarted.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlantOpsDbContext>();
        Assert.Equal(1, await db.AiRuns.CountAsync(x => x.TriggerMode == "Proactive"));
        var secondCandidate = await db.ProactiveCandidateEvents.AsNoTracking()
            .Where(x => x.PointId == fixture.Point.Id && x.EventType == ProactiveEventTypes.TrustedAlarmRaised)
            .OrderByDescending(x => x.DetectedAt)
            .FirstAsync();
        Assert.Equal(ProactiveCandidateStatuses.SuppressedCooldown, secondCandidate.Status);
    }

    [DatabaseFact]
    public async Task EnforcesPlantAndAssetAllowlists()
    {
        var clock = new AlarmTests.Clock { Now = BaseAt };
        await using var s = new AssetManagementTests.Session(clock, await TestDatabase.IsolatedConnection());
        await s.Initialize(both: true);
        await s.Login();

        var allowedNorth = await AlarmTests.Configure(s);
        var unallowedNorth = await AlarmTests.Configure(s);
        var southAsset = await ConfigureAssetAsync(s, South, ProcessHall);

        // Saving North policy with a South asset must be rejected (400)
        var invalidSave = await s.Client.PutAsJsonAsync($"/api/v1/settings/proactive?plantId={North}", new ProactivePolicyInput(
            true, [southAsset.Asset.Id], [ProactiveEventTypes.TrustedAlarmRaised], 300, 900, 5, 1, "zh-CN", 0));
        Assert.Equal(HttpStatusCode.BadRequest, invalidSave.StatusCode);

        // Saving policy with non-trusted event type must be rejected (400)
        var invalidEvent = await s.Client.PutAsJsonAsync($"/api/v1/settings/proactive?plantId={North}", new ProactivePolicyInput(
            true, [allowedNorth.Asset.Id], [ProactiveEventTypes.MeasurementChainUntrusted], 300, 900, 5, 1, "zh-CN", 0));
        Assert.Equal(HttpStatusCode.BadRequest, invalidEvent.StatusCode);

        await EnablePolicyAsync(s, North, [allowedNorth.Asset.Id]);

        await RaiseAsync(s, unallowedNorth, clock, BaseAt);
        var dUnallowed = await DispatchAsync(s);
        Assert.Equal("DeferredManual", dUnallowed.Outcome);
        Assert.Equal("AssetNotAllowed", dUnallowed.Reason);

        await RaiseAsync(s, southAsset, clock, BaseAt.AddSeconds(10));
        var dSouth = await DispatchAsync(s);
        Assert.Equal("DeferredManual", dSouth.Outcome);
        Assert.Equal("PolicyDisabled", dSouth.Reason);

        // North-only admin cannot read South proactive settings
        var (northAdmin, _) = await CreateUserClientAsync(s, "Admin", North);
        using var _ = northAdmin;
        Assert.Equal(HttpStatusCode.NotFound, (await northAdmin.GetAsync($"/api/v1/settings/proactive?plantId={South}")).StatusCode);

        await using var scope = s.Factory.Services.CreateAsyncScope();
        Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<PlantOpsDbContext>().AiRuns.CountAsync());
    }

    [DatabaseFact]
    public async Task UntrustedMeasurementChainBeforeDispatchDefersToManualWithoutAiRun()
    {
        var clock = new AlarmTests.Clock { Now = BaseAt };
        await using var s = new AssetManagementTests.Session(clock, await TestDatabase.IsolatedConnection());
        await s.Initialize();
        await s.Login();

        var fixture = await AlarmTests.Configure(s);
        await EnablePolicyAsync(s, North, [fixture.Asset.Id]);

        // Case 1: Bad reading after alarm raise before dispatch
        await RaiseAsync(s, fixture, clock, BaseAt);
        await SendAsync(s, fixture, clock, BaseAt.AddSeconds(4), 12.6, "Bad", "bad-after-raise");

        var d1 = await DispatchAsync(s);
        Assert.Equal("DeferredManual", d1.Outcome);
        Assert.Equal("DataUntrustedAtDispatch", d1.Reason);

        // Case 2: Open IngestionGap before dispatch on second asset
        var fixture2 = await AlarmTests.Configure(s);
        await EnablePolicyAsync(s, North, [fixture.Asset.Id, fixture2.Asset.Id], version: 1);
        await RaiseAsync(s, fixture2, clock, BaseAt.AddSeconds(10));
        await using (var gapScope = s.Factory.Services.CreateAsyncScope())
        {
            await gapScope.ServiceProvider.GetRequiredService<IIngestionGapRecorder>().RecordAsync([
                new IngestionLoss(Guid.NewGuid(), fixture2.Config, BaseAt.AddSeconds(14), null, "SourceDisconnected", null, true)
            ]);
        }

        var d2 = await DispatchAsync(s);
        Assert.Equal("DeferredManual", d2.Outcome);
        Assert.Equal("DataUntrustedAtDispatch", d2.Reason);

        await using var check = s.Factory.Services.CreateAsyncScope();
        Assert.Equal(0, await check.ServiceProvider.GetRequiredService<PlantOpsDbContext>().AiRuns.CountAsync());
    }

    [DatabaseFact]
    public async Task EnforcesDailyBudgetAndConcurrencyCaps()
    {
        var clock = new AlarmTests.Clock { Now = BaseAt };
        await using var s = new AssetManagementTests.Session(clock, await TestDatabase.IsolatedConnection());
        await s.Initialize();
        await s.Login();

        var f1 = await AlarmTests.Configure(s);
        var f2 = await AlarmTests.Configure(s);
        await EnablePolicyAsync(s, North, [f1.Asset.Id, f2.Asset.Id], dailyBudget: 1, maxConcurrent: 1, cooldownSeconds: 30);

        await RaiseAsync(s, f1, clock, BaseAt);
        await RaiseAsync(s, f2, clock, BaseAt.AddSeconds(1));

        // 1st dispatches (Pending); 2nd is concurrency-deferred because MaxConcurrentRuns=1
        var d1 = await DispatchAsync(s);
        Assert.Equal("Dispatched", d1.Outcome);

        var d2 = await DispatchAsync(s);
        Assert.Equal("ConcurrencyDeferred", d2.Outcome);

        // Finish 1st run; now daily budget (1/1) is exhausted so 2nd falls back to DeferredManual
        Assert.True(await ProcessAsync(s));
        var d3 = await DispatchAsync(s);
        Assert.Equal("DeferredManual", d3.Outcome);
        Assert.Equal("PlantDailyBudgetExhausted", d3.Reason);

        // Next UTC day resets budget and allows a new alarm to dispatch
        var nextDay = BaseAt.AddDays(1);
        await RecoverAsync(s, f1, clock, nextDay.AddSeconds(-10));
        await s.Login();
        await RaiseAsync(s, f1, clock, nextDay);
        var dNextDay = await DispatchAsync(s);
        Assert.Equal("Dispatched", dNextDay.Outcome);
    }

    [DatabaseFact]
    public async Task UnconfiguredOrUnavailableModelFallsBackToDeferredManualWhileManualRemainsUsable()
    {
        var clock = new AlarmTests.Clock { Now = BaseAt };
        await using var unconfiguredBase = new AssetManagementTests.Session(clock, await TestDatabase.IsolatedConnection());
        await unconfiguredBase.Initialize();
        await unconfiguredBase.Login();
        var unconfFixture = await AlarmTests.Configure(unconfiguredBase);
        await EnablePolicyAsync(unconfiguredBase, North, [unconfFixture.Asset.Id]);
        await RaiseAsync(unconfiguredBase, unconfFixture, clock, BaseAt);
        await using var unconfiguredFactory = unconfiguredBase.Factory.WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, cfg) =>
            cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AI:Provider"] = "OpenAiCompatible",
                ["AI:BaseUrl"] = "",
                ["AI:ApiKey"] = ""
            })));
        await using (var unconfScope = unconfiguredFactory.Services.CreateAsyncScope())
        {
            var unconfDispatch = await unconfScope.ServiceProvider.GetRequiredService<IProactiveInvestigationService>().DispatchNextAsync();
            Assert.Equal("DeferredManual", unconfDispatch.Outcome);
            Assert.Equal("ModelUnavailable", unconfDispatch.Reason);
            Assert.Equal(0, await unconfScope.ServiceProvider.GetRequiredService<PlantOpsDbContext>().AiRuns.CountAsync());
        }

        // Test gateway failure during proactive execution
        var gateway = new FailingGateway(LlmFailure.Unavailable);
        await using var s = new AssetManagementTests.Session(
            clock,
            await TestDatabase.IsolatedConnection(),
            services => services.AddSingleton<ILlmGateway>(gateway));
        await s.Initialize();
        await s.Login();

        var fixture = await AlarmTests.Configure(s);
        await EnablePolicyAsync(s, North, [fixture.Asset.Id]);
        var alarm = await RaiseAsync(s, fixture, clock, BaseAt);

        var dispatch = await DispatchAsync(s);
        Assert.Equal("Dispatched", dispatch.Outcome);
        Assert.True(await ProcessAsync(s));

        await using (var scope = s.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PlantOpsDbContext>();
            var run = await db.AiRuns.AsNoTracking().SingleAsync(x => x.Id == dispatch.AiRunId);
            Assert.Equal("Failed", run.Status);
            Assert.Equal("Unavailable", run.FailureCode);

            var candidate = await db.ProactiveCandidateEvents.AsNoTracking().SingleAsync(x => x.Id == dispatch.CandidateId);
            Assert.Equal(ProactiveCandidateStatuses.DeferredManual, candidate.Status);
            Assert.Equal("ModelUnavailable:Unavailable", candidate.DecisionReason);
        }

        // Once gateway recovers, manual investigation still succeeds
        gateway.Fail = false;
        var manualResponse = await s.Client.PostAsync($"/api/v1/alarms/{alarm.Id}/investigations", null);
        Assert.Equal(HttpStatusCode.Accepted, manualResponse.StatusCode);
        var manualRun = (await manualResponse.Content.ReadFromJsonAsync<InvestigationRunDto>())!;
        Assert.True(await ProcessAsync(s));
        var finished = await s.Client.GetFromJsonAsync<InvestigationRunDto>($"/api/v1/investigations/{manualRun.Id}");
        Assert.Equal("Succeeded", finished!.Status);
        Assert.Equal("Manual", finished.TriggerMode);
    }

    [DatabaseFact]
    public async Task SystemIdentityIsReadOnlyAndViewerOrOtherUsersCannotHijackExecution()
    {
        var clock = new AlarmTests.Clock { Now = BaseAt };
        await using var s = new AssetManagementTests.Session(clock, await TestDatabase.IsolatedConnection());
        await s.Initialize();
        await s.Login();

        var fixture = await AlarmTests.Configure(s);
        await EnablePolicyAsync(s, North, [fixture.Asset.Id]);
        var alarm = await RaiseAsync(s, fixture, clock, BaseAt);

        // Verify system identity cannot perform any business mutation directly
        var systemActor = new Actor(ProactiveActors.Investigator, "proactive-guard-test");
        await using (var scope = s.Factory.Services.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider;
            var ackEx = await Assert.ThrowsAsync<DirectoryException>(() =>
                sp.GetRequiredService<IAlarmService>().AcknowledgeAsync(systemActor, alarm.Id, alarm.Version));
            Assert.InRange(ackEx.Status, 401, 403);

            var woEx = await Assert.ThrowsAsync<DirectoryException>(() =>
                sp.GetRequiredService<IWorkOrderService>().CreateAsync(systemActor, new CreateWorkOrder(fixture.Asset.Id, "Unauthorized")));
            Assert.InRange(woEx.Status, 401, 403);

            var dirEx = await Assert.ThrowsAsync<DirectoryException>(() =>
                sp.GetRequiredService<IAssetDirectory>().SaveAsync(systemActor, "assets", fixture.Asset.Id, North, new DirectoryInput("X", "Y", LocationId: Guid.Empty)));
            Assert.Equal(403, dirEx.Status);

            var docEx = await Assert.ThrowsAsync<DirectoryException>(() =>
                sp.GetRequiredService<IDocumentService>().UploadAsync(systemActor, null, new DocumentInput(North, fixture.Asset.Id, "Doc"), new DocumentFile("a.md", "text/markdown", [1])));
            Assert.InRange(docEx.Status, 401, 403);
        }

        // Dispatch proactive run, then verify disabling policy mid-flight aborts run with AuthorizationChanged
        var d1 = await DispatchAsync(s);
        Assert.Equal("Dispatched", d1.Outcome);
        var policy = await s.Client.GetFromJsonAsync<ProactivePolicyDto>($"/api/v1/settings/proactive?plantId={North}");
        var disableResp = await s.Client.PutAsJsonAsync($"/api/v1/settings/proactive?plantId={North}", new ProactivePolicyInput(
            false, [fixture.Asset.Id], [ProactiveEventTypes.TrustedAlarmRaised], 300, 900, 5, 1, "zh-CN", policy!.Version));
        Assert.Equal(HttpStatusCode.OK, disableResp.StatusCode);
        Assert.True(await ProcessAsync(s));

        await using (var scope = s.Factory.Services.CreateAsyncScope())
        {
            var run = await scope.ServiceProvider.GetRequiredService<PlantOpsDbContext>().AiRuns.AsNoTracking().SingleAsync(x => x.Id == d1.AiRunId);
            Assert.Equal("Failed", run.Status);
            Assert.Equal("AuthorizationChanged", run.FailureCode);
        }

        // Re-enable on a fresh asset, dispatch, and test Viewer vs MaintenanceEngineer permissions
        var f2 = await AlarmTests.Configure(s);
        await EnablePolicyAsync(s, North, [f2.Asset.Id], version: policy.Version + 1);
        await RaiseAsync(s, f2, clock, BaseAt.AddSeconds(20));
        var d2 = await DispatchAsync(s);
        Assert.Equal("Dispatched", d2.Outcome);

        var (viewerClient, _) = await CreateUserClientAsync(s, "Viewer", North);
        using var _v = viewerClient;
        Assert.Equal(HttpStatusCode.OK, (await viewerClient.GetAsync($"/api/v1/investigations/{d2.AiRunId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.PostAsync($"/api/v1/investigations/{d2.AiRunId}/cancel", null)).StatusCode);

        Assert.True(await ProcessAsync(s));
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.PostAsync($"/api/v1/investigations/{d2.AiRunId}/proposals", null)).StatusCode);

        var (eng1, _) = await CreateUserClientAsync(s, "MaintenanceEngineer", North);
        var (eng2, _) = await CreateUserClientAsync(s, "MaintenanceEngineer", North);
        using var _e1 = eng1;
        using var _e2 = eng2;

        var pResp = await eng1.PostAsync($"/api/v1/investigations/{d2.AiRunId}/proposals", null);
        Assert.Equal(HttpStatusCode.OK, pResp.StatusCode);
        var proposal = (await pResp.Content.ReadFromJsonAsync<ActionProposalDto>())!;

        // Engineer 2 cannot execute Engineer 1's proposal
        var hijack = await eng2.PostAsJsonAsync(
            $"/api/v1/action-proposals/{proposal.Id}/execute",
            new ConfirmActionProposal(proposal.Version, proposal.PayloadHash, "hijack"));
        Assert.Equal(HttpStatusCode.NotFound, hijack.StatusCode);
    }
}
