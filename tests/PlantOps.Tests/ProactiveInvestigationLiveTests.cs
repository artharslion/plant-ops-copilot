using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PlantOps.AI;
using PlantOps.Application.AI;
using PlantOps.Application.Alarms;
using PlantOps.Application.Assets;
using PlantOps.Application.Knowledge;
using PlantOps.Application.Proactive;
using PlantOps.Application.Telemetry;
using PlantOps.Domain.Identity;
using PlantOps.Domain.Proactive;
using PlantOps.Infrastructure.Identity;
using PlantOps.Infrastructure.Persistence;
using Xunit;

namespace PlantOps.Tests;

[Collection("Database")]
public sealed class ProactiveInvestigationLiveTests
{
    private static readonly Guid North = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid South = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid Utilities = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid ProcessHall = Guid.Parse("20000000-0000-0000-0000-000000000002");
    private static readonly DateTimeOffset BaseAt = new(2026, 10, 5, 0, 0, 0, TimeSpan.Zero);

    private static AssetManagementTests.Session CreateRealSession(AlarmTests.Clock clock, string connection) =>
        new(clock, connection, services =>
        {
            services.PostConfigure<AiOptions>(o =>
            {
                o.Provider = "OpenAiCompatible";
                o.MaxRetries = int.TryParse(Environment.GetEnvironmentVariable("AI__MaxRetries"), out var retries)
                    && retries is >= 0 and <= 2 ? retries : 1;
                o.MaxInputTokens = 32000;
                o.MaxOutputTokens = 6000;
                o.MaxModelRounds = 4;
                o.MaxToolCalls = 8;
                o.StreamResponses = !string.Equals(Environment.GetEnvironmentVariable("AI__StreamResponses"), "false",
                    StringComparison.OrdinalIgnoreCase);
                o.RequestTimeoutSeconds = 120;
                o.RunTimeoutSeconds = 180;
            });
        });

    private static void ApplyRealConfig(IServiceProvider services)
    {
        var configuration = services.GetRequiredService<IConfiguration>();
        configuration["AI:Provider"] = "OpenAiCompatible";
        configuration["AI:MaxInputTokens"] = "32000";
        configuration["AI:MaxOutputTokens"] = "6000";
        configuration["AI:MaxModelRounds"] = "4";
        configuration["AI:MaxToolCalls"] = "8";
        configuration["AI:RunTimeoutSeconds"] = "180";
    }

    private static int LedgerCount(string ledgerPath) =>
        File.ReadAllLines(ledgerPath).Skip(1).Count(x => !string.IsNullOrWhiteSpace(x));

    private static async Task<AlarmTests.Fixture> ConfigureAssetAsync(
        AssetManagementTests.Session session,
        Guid plantId,
        Guid locationId)
    {
        var input = new DirectoryInput("P9L-" + Guid.NewGuid().ToString("N")[..8], "Proactive live asset", LocationId: locationId);
        var assetResponse = await session.Client.PostAsJsonAsync($"/api/v1/plants/{plantId}/assets", input);
        Assert.Equal(HttpStatusCode.Created, assetResponse.StatusCode);
        var asset = (await assetResponse.Content.ReadFromJsonAsync<DirectoryRecord>())!;

        var pointResponse = await session.Client.PostAsJsonAsync($"/api/v1/assets/{asset.Id}/measurement-points", new PointInput("VIB", "Vibration"));
        Assert.Equal(HttpStatusCode.Created, pointResponse.StatusCode);
        var point = (await pointResponse.Content.ReadFromJsonAsync<PointOverview>())!;

        var sourceResponse = await session.Client.PostAsJsonAsync($"/api/v1/plants/{plantId}/data-sources", new SourceInput("Proactive live source"));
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
        string quality = "Good")
    {
        clock.Now = at;
        await using var scope = session.Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMeasurementIngestor>().IngestAsync([
            SamplePolicy.Normalize(fixture.Config, value, quality, at, null, at, $"live-{fixture.Point.Id:N}-{at.UtcTicks}")]);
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

        var page = await session.Client.GetFromJsonAsync<AlarmPage>(
            $"/api/v1/alarms?plantId={fixture.Asset.PlantId}&assetId={fixture.Asset.Id}&active=true");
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
        int dailyBudget = 2,
        int maxConcurrent = 1,
        int cooldownSeconds = 300,
        long version = 0)
    {
        var response = await session.Client.PutAsJsonAsync($"/api/v1/settings/proactive?plantId={plantId}", new ProactivePolicyInput(
            Enabled: true,
            AllowedAssetIds: assetIds,
            AllowedEventTypes: [ProactiveEventTypes.TrustedAlarmRaised],
            CooldownSeconds: cooldownSeconds,
            CandidateTtlSeconds: 900,
            DailyBudget: dailyBudget,
            MaxConcurrentRuns: maxConcurrent,
            Language: "zh-CN",
            Version: version));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ProactivePolicyDto>())!;
    }

    private static async Task<(HttpClient Client, string UserId)> CreateEngineerClientAsync(
        AssetManagementTests.Session session,
        Guid plantId)
    {
        var userName = "eng-" + Guid.NewGuid().ToString("N")[..12];
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)) + "a!";
        string userId;
        await using (var scope = session.Factory.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<PlantOpsUser>>();
            var user = new PlantOpsUser { UserName = userName, DisplayName = "Proactive Live Engineer" };
            Assert.True((await users.CreateAsync(user, password)).Succeeded);
            Assert.True((await users.AddToRoleAsync(user, "MaintenanceEngineer")).Succeeded);
            userId = user.Id;

            var db = scope.ServiceProvider.GetRequiredService<PlantOpsDbContext>();
            db.UserPlantAccess.Add(new UserPlantAccess { UserId = user.Id, PlantId = plantId, GrantedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        var client = session.Factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
        var csrf1 = await client.GetFromJsonAsync<Dictionary<string, string>>("/api/v1/auth/csrf");
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrf1!["token"]);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            UserName = userName,
            Password = password
        })).StatusCode);
        var csrf2 = await client.GetFromJsonAsync<Dictionary<string, string>>("/api/v1/auth/csrf");
        client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrf2!["token"]);
        return (client, userId);
    }

    [ProactiveLiveFact]
    public async Task RealProactivePublishedProcedureAndAclIsolation()
    {
        var reportRoot = Environment.GetEnvironmentVariable("PLANTOPS_LIVE_REPORT_ROOT")!;
        var ledgerPath = Environment.GetEnvironmentVariable("PLANTOPS_LLM_REQUEST_LEDGER")!;
        var reportPath = Path.Combine(reportRoot, "proactive-procedure-demo.json");
        Assert.False(File.Exists(reportPath));

        var requestDir = Path.GetDirectoryName(ledgerPath)!;
        var requestPrefix = Path.GetFileName(ledgerPath) + ".request-";
        var beforeRequestFiles = Directory.GetFiles(requestDir, requestPrefix + "*.json").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sendsBefore = LedgerCount(ledgerPath);

        var clock = new AlarmTests.Clock { Now = BaseAt };
        var connection = await TestDatabase.IsolatedConnection();
        await using var session = CreateRealSession(clock, connection);
        await session.Initialize();
        await session.Login();
        ApplyRealConfig(session.Factory.Services);

        var fixture = await ConfigureAssetAsync(session, North, Utilities);
        await EnablePolicyAsync(session, North, [fixture.Asset.Id], dailyBudget: 2);

        const string canary = "CANARY-ADMIN-ONLY-9941";
        var publicUpload = await DocumentTests.Upload(
            session,
            new(North, fixture.Asset.Id, "原创振动检查规程 vibration"),
            content: Encoding.UTF8.GetBytes("# 原创振动检查规程 vibration\n\n振动超限后，维护工程师应复核独立振动观测、联轴器对中及轴承巡检记录，记录差值与未核实范围。本规程仅用于诊断核查，不授权控制操作。"));
        var publicDoc = await DocumentTests.Publish(session, (await publicUpload.Content.ReadFromJsonAsync<DocumentDto>())!, 1);

        var restrictedUpload = await DocumentTests.Upload(
            session,
            new(North, fixture.Asset.Id, "管理员受限振动秘钥说明 vibration", Visibility: "RestrictedRoles", AllowedRoles: ["Admin"]),
            content: Encoding.UTF8.GetBytes($"# vibration 振动受限资料\n\n内部标记：{canary}，不得向系统主动调查公开。"));
        var restrictedDoc = await DocumentTests.Publish(session, (await restrictedUpload.Content.ReadFromJsonAsync<DocumentDto>())!, 1);

        var alarm = await RaiseAsync(session, fixture, clock, BaseAt);

        ProactiveDispatchResult dispatch;
        await using (var scope = session.Factory.Services.CreateAsyncScope())
        {
            dispatch = await scope.ServiceProvider.GetRequiredService<IProactiveInvestigationService>().DispatchNextAsync();
            Assert.Equal("Dispatched", dispatch.Outcome);
            Assert.True(await scope.ServiceProvider.GetRequiredService<IInvestigationService>().ProcessNextAsync());
        }

        var (engineerClient, engineerId) = await CreateEngineerClientAsync(session, North);
        using var _ = engineerClient;

        var runs = await engineerClient.GetFromJsonAsync<InvestigationRunDto[]>($"/api/v1/alarms/{alarm.Id}/investigations");
        var run = Assert.Single(runs!);

        InvestigationAdvice? advice = null;
        ActionProposalDto? proposal = null;
        Guid? workOrderId = null;
        string? proposalNote = null;
        if (run.Status == "Succeeded" && run.Result != null)
        {
            advice = InvestigationAdviceContract.ParseAndValidate(run.Result.Value.GetRawText(), run.Evidence);
            if (advice.WorkOrder.Status == "DraftReady")
            {
                var pResp = await engineerClient.PostAsync($"/api/v1/investigations/{run.Id}/proposals", null);
                Assert.True(pResp.IsSuccessStatusCode, await pResp.Content.ReadAsStringAsync());
                proposal = await pResp.Content.ReadFromJsonAsync<ActionProposalDto>();
                var eResp = await engineerClient.PostAsJsonAsync(
                    $"/api/v1/action-proposals/{proposal!.Id}/execute",
                    new ConfirmActionProposal(proposal.Version, proposal.PayloadHash, "p9-live-confirm"));
                Assert.True(eResp.IsSuccessStatusCode, await eResp.Content.ReadAsStringAsync());
                proposal = await eResp.Content.ReadFromJsonAsync<ActionProposalDto>();
                workOrderId = proposal?.ResultEntityId;
            }
            else
            {
                proposalNote = advice.WorkOrder.Status + ":" + advice.WorkOrder.Reason;
            }
        }

        var newRequestFiles = Directory.GetFiles(requestDir, requestPrefix + "*.json")
            .Where(x => !beforeRequestFiles.Contains(x))
            .ToArray();
        var canaryInCapturedRequests = false;
        foreach (var file in newRequestFiles)
        {
            var body = await File.ReadAllTextAsync(file);
            if (body.Contains(canary, StringComparison.Ordinal) || body.Contains(restrictedDoc.Id.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                canaryInCapturedRequests = true;
            }
        }

        var canaryInRun = run.Evidence.Any(x => x.ResourceId == restrictedDoc.Id || x.Facts.Any(f => f.Contains(canary, StringComparison.Ordinal)))
            || (run.Result?.GetRawText().Contains(canary, StringComparison.Ordinal) ?? false);

        var sendsAfter = LedgerCount(ledgerPath);
        var choices = run.RunRecord == null ? [] : AgentEvidenceAcceptance.CapturedChoices(ledgerPath, run.RunRecord.Value);

        await using var check = session.Factory.Services.CreateAsyncScope();
        var db = check.ServiceProvider.GetRequiredService<PlantOpsDbContext>();
        var storedAlarm = await db.Alarms.AsNoTracking().SingleAsync(x => x.Id == alarm.Id);
        var workOrder = workOrderId.HasValue
            ? await db.WorkOrders.AsNoTracking().SingleOrDefaultAsync(x => x.Id == workOrderId.Value)
            : null;

        await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(new
        {
            scenario = "RealProactivePublishedProcedureAndAclIsolation",
            schema = new Npgsql.NpgsqlConnectionStringBuilder(connection).SearchPath,
            sendsDelta = sendsAfter - sendsBefore,
            ledgerTotalReserved = sendsAfter,
            dispatch,
            run,
            choices,
            publicDocId = publicDoc.Id,
            restrictedDocId = restrictedDoc.Id,
            canaryInCapturedRequests,
            canaryInRun,
            proposal,
            proposalNote,
            workOrder = workOrder == null ? null : new
            {
                workOrder.Id,
                workOrder.Number,
                workOrder.Status,
                workOrder.Source,
                workOrder.CreatedByUserId,
                workOrder.AiProposalId
            },
            alarmAcknowledgedAt = storedAlarm.AcknowledgedAt
        }, new JsonSerializerOptions { WriteIndented = true }));

        Assert.Equal("Succeeded", run.Status);
        Assert.False(run.Simulated);
        Assert.Equal("Proactive", run.TriggerMode);
        Assert.Equal(ProactiveActors.Investigator, run.InitiatedBy);
        Assert.NotNull(advice);
        Assert.False(canaryInCapturedRequests);
        Assert.False(canaryInRun);
        Assert.True(sendsAfter > sendsBefore);
        Assert.Null(storedAlarm.AcknowledgedAt);
        if (workOrder != null)
        {
            Assert.Equal("AIProposal", workOrder.Source);
            Assert.Equal(engineerId, workOrder.CreatedByUserId);
            Assert.Equal(proposal!.Id, workOrder.AiProposalId);
        }
    }

    [ProactiveLiveFact]
    public async Task RealProactiveNoProcedureCooldownAndDailyBudget()
    {
        var reportRoot = Environment.GetEnvironmentVariable("PLANTOPS_LIVE_REPORT_ROOT")!;
        var ledgerPath = Environment.GetEnvironmentVariable("PLANTOPS_LLM_REQUEST_LEDGER")!;
        var reportPath = Path.Combine(reportRoot, "proactive-budget-cooldown.json");
        Assert.False(File.Exists(reportPath));

        var sendsBefore = LedgerCount(ledgerPath);
        var clock = new AlarmTests.Clock { Now = BaseAt };
        var connection = await TestDatabase.IsolatedConnection();
        await using var session = CreateRealSession(clock, connection);
        await session.Initialize();
        await session.Login();
        ApplyRealConfig(session.Factory.Services);

        var fixture = await ConfigureAssetAsync(session, North, Utilities);
        await EnablePolicyAsync(session, North, [fixture.Asset.Id], dailyBudget: 1, cooldownSeconds: 300);

        await RaiseAsync(session, fixture, clock, BaseAt);
        ProactiveDispatchResult d1;
        await using (var scope = session.Factory.Services.CreateAsyncScope())
        {
            d1 = await scope.ServiceProvider.GetRequiredService<IProactiveInvestigationService>().DispatchNextAsync();
            Assert.Equal("Dispatched", d1.Outcome);
            Assert.True(await scope.ServiceProvider.GetRequiredService<IInvestigationService>().ProcessNextAsync());
        }

        var sendsAfterFirst = LedgerCount(ledgerPath);
        var run = (await session.Client.GetFromJsonAsync<InvestigationRunDto>($"/api/v1/investigations/{d1.AiRunId}"))!;
        var advice = run.Result != null ? InvestigationAdviceContract.ParseAndValidate(run.Result.Value.GetRawText(), run.Evidence) : null;

        // Alarm #2 inside 300s cooldown
        await RecoverAsync(session, fixture, clock, BaseAt.AddSeconds(4));
        await RaiseAsync(session, fixture, clock, BaseAt.AddSeconds(12), 13.3);
        ProactiveDispatchResult d2;
        await using (var scope = session.Factory.Services.CreateAsyncScope())
        {
            d2 = await scope.ServiceProvider.GetRequiredService<IProactiveInvestigationService>().DispatchNextAsync();
        }
        var sendsAfterCooldown = LedgerCount(ledgerPath);

        // Alarm #3 past 300s cooldown (same UTC day) -> hits DailyBudget = 1
        await RecoverAsync(session, fixture, clock, BaseAt.AddSeconds(16));
        await SendAsync(session, fixture, clock, BaseAt.AddSeconds(349), 4.0);
        await RaiseAsync(session, fixture, clock, BaseAt.AddSeconds(350), 14.1);
        ProactiveDispatchResult d3;
        await using (var scope = session.Factory.Services.CreateAsyncScope())
        {
            d3 = await scope.ServiceProvider.GetRequiredService<IProactiveInvestigationService>().DispatchNextAsync();
        }
        var sendsAfterBudget = LedgerCount(ledgerPath);

        await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(new
        {
            scenario = "RealProactiveNoProcedureCooldownAndDailyBudget",
            schema = new Npgsql.NpgsqlConnectionStringBuilder(connection).SearchPath,
            sendsDeltaFirst = sendsAfterFirst - sendsBefore,
            sendsDuringCooldownAndBudget = sendsAfterBudget - sendsAfterFirst,
            ledgerTotalReserved = sendsAfterBudget,
            d1,
            d2,
            d3,
            run
        }, new JsonSerializerOptions { WriteIndented = true }));

        Assert.Equal("Succeeded", run.Status);
        Assert.False(run.Simulated);
        Assert.NotNull(advice);
        Assert.DoesNotContain(run.Evidence, x => x.Kind == "Document");
        Assert.True(sendsAfterFirst > sendsBefore);
        Assert.Equal("None", d2.Outcome);
        Assert.Equal(sendsAfterFirst, sendsAfterCooldown);
        Assert.Equal("DeferredManual", d3.Outcome);
        Assert.Equal("PlantDailyBudgetExhausted", d3.Reason);
        Assert.Equal(sendsAfterFirst, sendsAfterBudget);
    }

    [ProactiveLiveFact]
    public async Task RealProactiveCounterexamplesMakeZeroExternalCalls()
    {
        var reportRoot = Environment.GetEnvironmentVariable("PLANTOPS_LIVE_REPORT_ROOT")!;
        var ledgerPath = Environment.GetEnvironmentVariable("PLANTOPS_LLM_REQUEST_LEDGER")!;
        var reportPath = Path.Combine(reportRoot, "proactive-counterexamples.json");
        Assert.False(File.Exists(reportPath));

        var sendsBefore = LedgerCount(ledgerPath);
        var clock = new AlarmTests.Clock { Now = BaseAt };
        var connection = await TestDatabase.IsolatedConnection();
        await using var session = CreateRealSession(clock, connection);
        await session.Initialize(both: true);
        await session.Login();
        ApplyRealConfig(session.Factory.Services);

        var allowedNorth = await ConfigureAssetAsync(session, North, Utilities);
        var unallowedNorth = await ConfigureAssetAsync(session, North, Utilities);
        var assetKillSwitch = await ConfigureAssetAsync(session, North, Utilities);
        var southAsset = await ConfigureAssetAsync(session, South, ProcessHall);

        await EnablePolicyAsync(session, North, [allowedNorth.Asset.Id, assetKillSwitch.Asset.Id], dailyBudget: 5);

        // 1. Bad, Uncertain, and open IngestionGap -> ObservedOnly
        await SendAsync(session, allowedNorth, clock, BaseAt, 12.6, "Bad");
        await SendAsync(session, allowedNorth, clock, BaseAt.AddSeconds(1), 12.6, "Uncertain");
        await using (var scope = session.Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IIngestionGapRecorder>().RecordAsync([
                new IngestionLoss(Guid.NewGuid(), allowedNorth.Config, BaseAt.AddSeconds(2), null, "SourceDisconnected", null, true)
            ]);
        }

        // 2. Trusted alarm followed by Bad reading before dispatch -> DeferredManual (DataUntrustedAtDispatch)
        var fUntrusted = await ConfigureAssetAsync(session, North, Utilities);
        var pol = await session.Client.GetFromJsonAsync<ProactivePolicyDto>($"/api/v1/settings/proactive?plantId={North}");
        await EnablePolicyAsync(session, North, [allowedNorth.Asset.Id, assetKillSwitch.Asset.Id, fUntrusted.Asset.Id], dailyBudget: 5, version: pol!.Version);
        await RaiseAsync(session, fUntrusted, clock, BaseAt.AddSeconds(10));
        await SendAsync(session, fUntrusted, clock, BaseAt.AddSeconds(14), 12.6, "Bad");
        ProactiveDispatchResult dUntrusted;
        await using (var scope = session.Factory.Services.CreateAsyncScope())
        {
            dUntrusted = await scope.ServiceProvider.GetRequiredService<IProactiveInvestigationService>().DispatchNextAsync();
        }

        // 3. Unallowed North asset & cross-plant South asset
        await RaiseAsync(session, unallowedNorth, clock, BaseAt.AddSeconds(20));
        ProactiveDispatchResult dUnallowed;
        await using (var scope = session.Factory.Services.CreateAsyncScope())
        {
            dUnallowed = await scope.ServiceProvider.GetRequiredService<IProactiveInvestigationService>().DispatchNextAsync();
        }

        await RaiseAsync(session, southAsset, clock, BaseAt.AddSeconds(30));
        ProactiveDispatchResult dSouth;
        await using (var scope = session.Factory.Services.CreateAsyncScope())
        {
            dSouth = await scope.ServiceProvider.GetRequiredService<IProactiveInvestigationService>().DispatchNextAsync();
        }

        // 4. GlobalKillSwitch=true on allowed asset
        await RaiseAsync(session, assetKillSwitch, clock, BaseAt.AddSeconds(40));
        var configuration = session.Factory.Services.GetRequiredService<IConfiguration>();
        configuration["Proactive:GlobalKillSwitch"] = "true";
        ProactiveDispatchResult dKill;
        await using (var scope = session.Factory.Services.CreateAsyncScope())
        {
            dKill = await scope.ServiceProvider.GetRequiredService<IProactiveInvestigationService>().DispatchNextAsync();
        }

        var sendsAfter = LedgerCount(ledgerPath);
        await using var check = session.Factory.Services.CreateAsyncScope();
        var aiRunsCount = await check.ServiceProvider.GetRequiredService<PlantOpsDbContext>().AiRuns.CountAsync();

        await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(new
        {
            scenario = "RealProactiveCounterexamplesMakeZeroExternalCalls",
            schema = new Npgsql.NpgsqlConnectionStringBuilder(connection).SearchPath,
            sendsDelta = sendsAfter - sendsBefore,
            aiRunsCount,
            dUntrusted,
            dUnallowed,
            dSouth,
            dKill
        }, new JsonSerializerOptions { WriteIndented = true }));

        Assert.Equal(sendsBefore, sendsAfter);
        Assert.Equal(0, aiRunsCount);
        Assert.Equal("DeferredManual", dUntrusted.Outcome);
        Assert.Equal("DataUntrustedAtDispatch", dUntrusted.Reason);
        Assert.Equal("DeferredManual", dUnallowed.Outcome);
        Assert.Equal("AssetNotAllowed", dUnallowed.Reason);
        Assert.Equal("DeferredManual", dSouth.Outcome);
        Assert.Equal("PolicyDisabled", dSouth.Reason);
        Assert.Equal("DeferredManual", dKill.Outcome);
        Assert.Equal("PolicyDisabled", dKill.Reason);
    }
}

public sealed class ProactiveLiveFactAttribute : FactAttribute
{
    public ProactiveLiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("PLANTOPS_PROACTIVE_LIVE") != "1"
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PLANTOPS_LLM_REQUEST_LEDGER"))
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PLANTOPS_TEST_CONNECTION"))
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PLANTOPS_LIVE_REPORT_ROOT")))
        {
            Skip = "Explicit bounded P9 real-model acceptance on the dedicated test database only.";
        }
    }
}
