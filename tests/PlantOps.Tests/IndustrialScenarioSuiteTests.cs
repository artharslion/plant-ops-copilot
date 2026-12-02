using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PlantOps.AI;
using PlantOps.Application.AI;
using PlantOps.Application.Alarms;
using PlantOps.Application.Assets;
using PlantOps.Application.Knowledge;
using PlantOps.Application.Maintenance;
using PlantOps.Application.Proactive;
using PlantOps.Application.Telemetry;
using PlantOps.Domain.Maintenance;
using PlantOps.Domain.Proactive;
using PlantOps.Infrastructure.Persistence;
using Xunit;

namespace PlantOps.Tests;

// Deterministic offline + isolated plantops_tests verification for the 5 industrial investigation scenarios.
// Uses ScriptedLlmGateway (0 external model calls); real-model semantic acceptance remains separate.
[Collection("Database")]
public sealed class IndustrialScenarioSuiteTests
{
    private static readonly Guid North = Guid.Parse("10000000-0000-0000-0000-000000000001");

    private static string CorpusPath(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "PlantOps.sln")))
            {
                return Path.Combine(dir.FullName, "tests", "fixtures", "p7-knowledge", fileName);
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate PlantOps.sln from test base directory.");
    }

    private static async Task<DocumentDto> UploadPublishAndIndexPdfAsync(
        AssetManagementTests.Session session,
        Guid? assetId,
        string title,
        string fileName,
        byte[]? overrideBytes = null,
        string visibility = "PlantReaders",
        string[]? allowedRoles = null)
    {
        var bytes = overrideBytes ?? await File.ReadAllBytesAsync(CorpusPath(fileName));
        var upload = await DocumentTests.Upload(
            session,
            new(North, assetId, title, Visibility: visibility, AllowedRoles: allowedRoles),
            fileName,
            "application/pdf",
            bytes);
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
        var doc = (await upload.Content.ReadFromJsonAsync<DocumentDto>())!;
        doc = await DocumentTests.Publish(session, doc, 1);

        await using var scope = session.Factory.Services.CreateAsyncScope();
        var indexer = scope.ServiceProvider.GetRequiredService<IDocumentIndexingService>();
        while (await indexer.ProcessNextAsync())
        {
        }

        return doc;
    }

    private static async Task<WorkOrder> CreateAndMoveOrderAsync(
        AssetManagementTests.Session session,
        Guid assetId,
        string title,
        string targetStatus,
        Guid? alarmId = null,
        string? resolution = null,
        bool rework = false)
    {
        var create = await session.Client.PostAsJsonAsync(
            "/api/v1/work-orders",
            new CreateWorkOrder(assetId, title, AlarmId: alarmId, AssignedToUserId: session.UserId, OpenImmediately: true));
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var order = (await create.Content.ReadFromJsonAsync<WorkOrder>())!;

        if (targetStatus == "Open")
        {
            return order;
        }

        order = await TransitionAsync(session, order, "InProgress");
        if (targetStatus == "InProgress")
        {
            return order;
        }

        order = await TransitionAsync(session, order, "Completed", resolution: resolution ?? "Adjusted packing.");
        if (rework)
        {
            order = await TransitionAsync(session, order, "InProgress", reason: "Symptom recurred during test run.");
            order = await TransitionAsync(session, order, "Completed", resolution: resolution ?? "Re-adjusted gland and greased bearing.");
        }

        if (targetStatus == "Completed")
        {
            return order;
        }

        return await TransitionAsync(session, order, "Closed", resolution: resolution ?? "Verified normal at handoff.");
    }

    private static async Task<WorkOrder> TransitionAsync(
        AssetManagementTests.Session session,
        WorkOrder order,
        string to,
        string? reason = null,
        string? resolution = null)
    {
        var response = await session.Client.PostAsJsonAsync(
            $"/api/v1/work-orders/{order.Id}/transition",
            new TransitionWorkOrder(order.Version, to, reason, resolution));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<WorkOrder>())!;
    }

    private static async Task<(DirectoryRecord Asset, SourceDto Source, Dictionary<string, SourceConfiguration> Configs, Dictionary<string, PointOverview> Points)> ConfigureMultiPointAssetAsync(
        AssetManagementTests.Session session,
        params (string Code, string Quantity, string Unit, double? RaiseAbove, double? ClearBelow)[] specs)
    {
        var asset = await session.Create("assets", North);
        var config = session.Factory.Services.GetRequiredService<IConfiguration>();
        config["OpcUa:LocalRuntimeEnabled"] = "true";
        const string prefix = "OpcUa:ApprovedEndpoints:local-runtime:";
        config[prefix + "Url"] = OpcUaRuntimeTests.Endpoint.Url;
        config[prefix + "ApplicationUri"] = OpcUaRuntimeTests.Endpoint.ApplicationUri;
        config[prefix + "NamespaceUri"] = OpcUaRuntimeTests.Endpoint.NamespaceUri;
        config[prefix + "CertificateRoot"] = OpcUaRuntimeTests.Endpoint.CertificateRoot;
        for (var i = 0; i < specs.Length; i++)
        {
            config[$"{prefix}Nodes:{i}"] = $"String:plantops-scn/{specs[i].Code.ToLowerInvariant()}";
        }

        var sourceResp = await session.Client.PostAsJsonAsync(
            $"/api/v1/plants/{North}/data-sources",
            new SourceInput("Scenario runtime source", Kind: "OpcUa", OpcUa: new("local-runtime")));
        Assert.Equal(HttpStatusCode.Created, sourceResp.StatusCode);
        var source = (await sourceResp.Content.ReadFromJsonAsync<SourceDto>())!;

        var points = new Dictionary<string, PointOverview>(StringComparer.Ordinal);
        foreach (var spec in specs)
        {
            var pointResp = await session.Client.PostAsJsonAsync(
                $"/api/v1/assets/{asset.Id}/measurement-points",
                new PointInput(spec.Code, spec.Code, spec.Quantity, spec.Unit));
            Assert.Equal(HttpStatusCode.Created, pointResp.StatusCode);
            var point = (await pointResp.Content.ReadFromJsonAsync<PointOverview>())!;
            points[spec.Code] = point;

            var mappingResp = await session.Client.PostAsJsonAsync(
                $"/api/v1/assets/{asset.Id}/measurement-points/{point.Id}/source-mappings",
                new MappingInput(
                    source.Id,
                    spec.Code.ToLowerInvariant(),
                    RawUnit: spec.Unit,
                    OpcUa: new(OpcUaRuntimeTests.Endpoint.NamespaceUri, "String", $"plantops-scn/{spec.Code.ToLowerInvariant()}")));
            Assert.Equal(HttpStatusCode.Created, mappingResp.StatusCode);

            if (spec.RaiseAbove.HasValue && spec.ClearBelow.HasValue)
            {
                var ruleResp = await session.Client.PostAsJsonAsync(
                    $"/api/v1/assets/{asset.Id}/measurement-points/{point.Id}/alarm-rules",
                    new RuleInput($"{spec.Code} threshold", RaiseAbove: spec.RaiseAbove.Value, ClearBelow: spec.ClearBelow.Value));
                Assert.Equal(HttpStatusCode.Created, ruleResp.StatusCode);
            }
        }

        await using var scope = session.Factory.Services.CreateAsyncScope();
        var configs = (await scope.ServiceProvider.GetRequiredService<ISourceConfigurationReader>().GetEnabledAsync())
            .Where(x => x.AssetId == asset.Id)
            .ToDictionary(x => points.Values.Single(p => p.Id == x.PointId).Code, StringComparer.Ordinal);
        return (asset, source, configs, points);
    }

    private static async Task<InvestigationRunDto> RunManualInvestigationAsync(AssetManagementTests.Session session, Guid alarmId)
    {
        var created = await session.Client.PostAsync($"/api/v1/alarms/{alarmId}/investigations", null);
        Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
        var queued = (await created.Content.ReadFromJsonAsync<InvestigationRunDto>())!;
        await using var scope = session.Factory.Services.CreateAsyncScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<IInvestigationService>().ProcessNextAsync());
        return (await session.Client.GetFromJsonAsync<InvestigationRunDto>($"/api/v1/investigations/{queued.Id}"))!;
    }

    [DatabaseFact]
    public async Task Scenario1_ActiveWorkOrderSecondaryAlarmAvoidsDuplicateAndAppendsNote()
    {
        var clock = new AlarmTests.Clock();
        var gateway = new ScenarioAdviceGateway(
            [
                new("t1", "get_recent_measurements", "{}"),
                new("t2", "get_maintenance_history", "{}"),
                new("t3", "search_documents", """{"query":"在途工单 追加备注 密封冲洗","limit":4}""")
            ],
            input =>
            {
                var advice = FakeLlmGateway.SimulateAdvice(input);
                var doc = FindEvidence(input, "Document");
                var maint = FindEvidence(input, "Maintenance");
                var subject = advice.Recommendations[0].SubjectRefs[0];
                var rec = new InvestigationRecommendation(
                    "R-note",
                    "ReviewProcedure",
                    [subject],
                    [maint.GetProperty("id").GetString()!, doc.GetProperty("id").GetString()!],
                    "依据在途工单与《P-101 规程》第 2 页要求，向已有在途工单追加本次二次告警及测量观察备注，不重复建单。",
                    "记录在途工单编号、本次触发值及密封冲洗压力核对结果。",
                    "追加备注并由维护人员合并检查后关闭。",
                    new("若密封冲洗异常扩大，升级为紧急隔离评估。", "MaintenanceEngineer"));

                return advice with
                {
                    Summary = "检测到设备已有在途维护工单，建议向既有工单追加本次调查备注，避免重复新建工单。",
                    Recommendations = [rec, .. advice.Recommendations.Take(4)],
                    WorkOrder = new(
                        "NotRecommended",
                        "该设备存在未关闭的在途维护工单，应追加调查备注而非重复新建工单。",
                        [],
                        null)
                };
            });

        await using var session = new AssetManagementTests.Session(clock, await TestDatabase.IsolatedConnection(),
            services => services.AddSingleton<ILlmGateway>(gateway));
        await session.Initialize();
        await session.Login();

        var fixture = await AlarmTests.Configure(session);
        var pdf = await UploadPublishAndIndexPdfAsync(
            session,
            fixture.Asset.Id,
            "Cooling Pump P-101 Bearing, Seal Flush and Rework Escalation SOP",
            "p101-bearing-seal-sop-and-rework-escalation.pdf");

        var existingOrder = await CreateAndMoveOrderAsync(
            session,
            fixture.Asset.Id,
            "Inspect P-101 seal flush and bearing housing",
            "InProgress");
        var alarm = await AlarmTests.Raise(session, fixture, clock);

        var run = await RunManualInvestigationAsync(session, alarm.Id);
        AssertRunSucceeded(run, gateway);
        Assert.Equal("NotRecommended", run.Result!.Value.GetProperty("workOrder").GetProperty("status").GetString());

        var maintEvidence = Assert.Single(run.Evidence, x => x.Kind == "Maintenance");
        Assert.Contains(maintEvidence.Facts, x => x.Contains("未关闭设备维护工单", StringComparison.Ordinal) && x.Contains(existingOrder.Number, StringComparison.Ordinal));
        Assert.Contains(maintEvidence.Facts, x => x.Contains("InProgress", StringComparison.Ordinal));

        var docEvidences = run.Evidence.Where(x => x.Kind == "Document" && x.ResourceId == pdf.Id && x.DocumentLocation?.StartPage == 2).ToArray();
        Assert.NotEmpty(docEvidences);
        var docEvidence = docEvidences[0];
        Assert.Contains("页 2", docEvidence.Title, StringComparison.Ordinal);
        Assert.Equal(pdf.CurrentPublishedVersionId, docEvidence.VersionId);

        var advice = InvestigationAdviceContract.ParseAndValidate(run.Result.Value.GetRawText(), run.Evidence);
        var traces = run.RunRecord!.Value.GetProperty("toolTrace").EnumerateArray().Skip(1).ToArray();
        Assert.Empty(AgentEvidenceAcceptance.Check(gateway.Choices, traces, run.Evidence, advice));

        // Server rejects creating a duplicate work order when WorkOrder.Status is NotRecommended.
        Assert.Equal(HttpStatusCode.Conflict, (await session.Client.PostAsync($"/api/v1/investigations/{run.Id}/proposals", null)).StatusCode);

        // Appending an investigation note to the active order succeeds cleanly without creating duplicate orders.
        var noteResp = await session.Client.PostAsJsonAsync(
            $"/api/v1/investigations/{run.Id}/note-proposals",
            new CreateNoteProposal(existingOrder.Id, existingOrder.Version));
        Assert.Equal(HttpStatusCode.OK, noteResp.StatusCode);
        var noteProposal = (await noteResp.Content.ReadFromJsonAsync<ActionProposalDto>())!;

        var execResp = await session.Client.PostAsJsonAsync(
            $"/api/v1/action-proposals/{noteProposal.Id}/execute",
            new ConfirmActionProposal(noteProposal.Version, noteProposal.PayloadHash, "scn1-append-note"));
        Assert.Equal(HttpStatusCode.OK, execResp.StatusCode);

        await using var scope = session.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlantOpsDbContext>();
        Assert.Equal(1, await db.WorkOrders.CountAsync(x => x.AssetId == fixture.Asset.Id));
        var notes = await db.WorkOrderNotes.Where(x => x.WorkOrderId == existingOrder.Id).ToListAsync();
        var addedNote = Assert.Single(notes);
        Assert.Equal("AIInvestigation", addedNote.Kind);
        Assert.Equal(noteProposal.Id, addedNote.AiProposalId);
    }

    [DatabaseFact]
    public async Task Scenario2_ShortTermRepeatRepairEscalatesWithHistoryAndProcedurePage()
    {
        var clock = new AlarmTests.Clock();
        var gateway = new ScenarioAdviceGateway(
            [
                new("t1", "get_recent_measurements", "{}"),
                new("t2", "get_maintenance_history", "{}"),
                new("t3", "search_documents", """{"query":"返修 复发 升级","limit":4}""")
            ],
            input =>
            {
                var advice = FakeLlmGateway.SimulateAdvice(input);
                var doc = FindEvidence(input, "Document");
                var maint = FindEvidence(input, "Maintenance");
                var alarmEv = FindEvidence(input, "Alarm");
                var pointEv = FindEvidence(input, "PointStatus");
                var subject = advice.Recommendations[0].SubjectRefs[0];
                var escalate = new InvestigationRecommendation(
                    "R-escalate",
                    "Escalate",
                    [subject],
                    [maint.GetProperty("id").GetString()!, doc.GetProperty("id").GetString()!, alarmEv.GetProperty("id").GetString()!, pointEv.GetProperty("id").GetString()!],
                    "近期已发生两次密封与润滑返修后再次触发高振动告警，按规程第 3 页升级条款交维护工程师进行轴跳动、气蚀 NPSH 及轴承箱拆检，不再重复常规拧紧压盖。",
                    "记录既往返修时间戳、本次振值、轴跳动及 NPSH 核查结果。",
                    "由维护工程师复核拆检计划并形成专项处理方案。",
                    new("复发间隔不足 30 天，立即升级维护工程师复核。", "MaintenanceEngineer"));

                return advice with
                {
                    Summary = "短期内两次密封与加脂处理后再次告警，需结合历史维修记录与规程第 3 页升级排查。",
                    Recommendations = [escalate, .. advice.Recommendations.Take(4)],
                    WorkOrder = new(
                        "DraftReady",
                        "短期重复返修后再次告警，形成升级排查工单草稿。",
                        [],
                        new("P-101 短期重复故障升级排查（轴跳动与气蚀核查）", "High",
                            "历史工单显示 10 天内两次常规返修仍复发，依据规程第 3 页条款升级优先级。",
                            "串联历史返修结果，执行升级排查而非重复常规加脂。",
                            [escalate.Id, advice.Recommendations[0].Id]))
                };
            });

        await using var session = new AssetManagementTests.Session(clock, await TestDatabase.IsolatedConnection(),
            services => services.AddSingleton<ILlmGateway>(gateway));
        await session.Initialize();
        await session.Login();

        var fixture = await AlarmTests.Configure(session);
        var pdf = await UploadPublishAndIndexPdfAsync(
            session,
            fixture.Asset.Id,
            "Cooling Pump P-101 Bearing, Seal Flush and Rework Escalation SOP",
            "p101-bearing-seal-sop-and-rework-escalation.pdf");

        // Seed two recent closed/reworked work orders 10 days and 3 days before the repeat alarm.
        var baseTime = clock.Now;
        clock.Now = baseTime.AddDays(-10);
        await CreateAndMoveOrderAsync(session, fixture.Asset.Id, "Seal gland tightening", "Closed",
            resolution: "Tightened seal gland and topped up bearing grease.");
        clock.Now = baseTime.AddDays(-3);
        await CreateAndMoveOrderAsync(session, fixture.Asset.Id, "Bearing regreasing rework", "Closed",
            resolution: "Reworked seal alignment and regreased bearing.", rework: true);

        clock.Now = baseTime;
        var alarm = await AlarmTests.Raise(session, fixture, clock);

        var run = await RunManualInvestigationAsync(session, alarm.Id);
        AssertRunSucceeded(run, gateway);

        var maintEvidence = Assert.Single(run.Evidence, x => x.Kind == "Maintenance");
        Assert.DoesNotContain(maintEvidence.Facts, x => x.Contains("未关闭设备维护工单", StringComparison.Ordinal));
        Assert.Contains(maintEvidence.Facts, x => x.Contains("Closed", StringComparison.Ordinal) && x.Contains("Reworked seal alignment", StringComparison.Ordinal));
        Assert.Contains(maintEvidence.Facts, x => x.Contains("创建时间", StringComparison.Ordinal));

        var docEvidences = run.Evidence.Where(x => x.Kind == "Document" && x.ResourceId == pdf.Id && x.DocumentLocation?.StartPage == 3).ToArray();
        Assert.NotEmpty(docEvidences);
        var docEvidence = docEvidences[0];
        Assert.Contains("页 3", docEvidence.Title, StringComparison.Ordinal);

        var advice = InvestigationAdviceContract.ParseAndValidate(run.Result!.Value.GetRawText(), run.Evidence);
        Assert.Equal("High", advice.WorkOrder.Draft!.Priority);
        var traces = run.RunRecord!.Value.GetProperty("toolTrace").EnumerateArray().Skip(1).ToArray();
        Assert.Empty(AgentEvidenceAcceptance.Check(gateway.Choices, traces, run.Evidence, advice));

        var propResp = await session.Client.PostAsync($"/api/v1/investigations/{run.Id}/proposals", null);
        Assert.Equal(HttpStatusCode.OK, propResp.StatusCode);
        var proposal = (await propResp.Content.ReadFromJsonAsync<ActionProposalDto>())!;
        Assert.Contains("升级排查", proposal.Draft!.Title, StringComparison.Ordinal);

        var execResp = await session.Client.PostAsJsonAsync(
            $"/api/v1/action-proposals/{proposal.Id}/execute",
            new ConfirmActionProposal(proposal.Version, proposal.PayloadHash, "scn2-escalate"));
        Assert.Equal(HttpStatusCode.OK, execResp.StatusCode);
        var receipt = (await execResp.Content.ReadFromJsonAsync<ActionProposalDto>())!;

        await using var scope = session.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlantOpsDbContext>();
        var createdOrder = await db.WorkOrders.SingleAsync(x => x.Id == receipt.ResultEntityId);
        Assert.Equal("Draft", createdOrder.Status);
        Assert.Equal("High", createdOrder.Priority);
        Assert.Equal(alarm.Id, createdOrder.AlarmId);
        Assert.Equal(3, await db.WorkOrders.CountAsync(x => x.AssetId == fixture.Asset.Id));
    }

    [DatabaseScenarioTheory]
    [InlineData("process-shutoff-cavitation")]
    [InlineData("single-point-level-drift")]
    public async Task Scenario3_ProcessAnomalyVsSinglePointDriftProducesCompetingHypotheses(string variant)
    {
        var clock = new AlarmTests.Clock();
        var isProcess = variant == "process-shutoff-cavitation";
        var docQuery = isProcess ? "憋压 关闭排出阀 升温" : "浮子 卡死 变送器 漂移";
        var gateway = new ScenarioAdviceGateway(
            [
                new("t1", "get_recent_measurements", "{}"),
                new("t2", "search_documents", JsonSerializer.Serialize(new { query = docQuery, limit = 4 }))
            ],
            input =>
            {
                var advice = FakeLlmGateway.SimulateAdvice(input);
                var points = input.GetProperty("evidence").EnumerateArray()
                    .Where(x => x.GetProperty("kind").GetString() == "PointStatus")
                    .ToArray();
                var alarmPoint = points[0];
                var relatedPoint = points[1];
                var doc = FindEvidence(input, "Document");
                var subject = advice.Recommendations[0].SubjectRefs[0];
                var verify = new InvestigationRecommendation(
                    "R-discriminate",
                    "VerifyMeasurement",
                    [subject],
                    [alarmPoint.GetProperty("id").GetString()!, relatedPoint.GetProperty("id").GetString()!, doc.GetProperty("id").GetString()!],
                    isProcess
                        ? "核对排出阀实际开度、流量变化与独立温度表读数，依据 DOE-HDBK-1018 第 2 页区分闭阀憋压升温与单点温漂。"
                        : "按 CSB CAPECO 规程第 2 页进行人工检尺并比对进出料流量累积，区分浮子卡涩/变送器漂移与真实液位不变。",
                    "记录同期阀门位置、人工检尺或独立参考表读数及差异。",
                    "完成双源比对并由维护工程师确认故障归属。",
                    new("若确认测量偏差或阀门卡阻，交维护工程师处理。", "MaintenanceEngineer"));

                var h1 = new InvestigationCause(
                    "H1",
                    isProcess
                        ? "离心泵排出侧受阻/憋压导致多点同步温升与振动抬升（待核实阀门与工况）。"
                        : "单点液位浮子卡涩或变送器示值保持，而独立进料流量持续为正。",
                    "Moderate",
                    [alarmPoint.GetProperty("id").GetString()!, relatedPoint.GetProperty("id").GetString()!],
                    [],
                    [verify.Id]);
                var h2 = new InvestigationCause(
                    "H2",
                    isProcess
                        ? "单点温度仪表零点漂移（但独立振动同步超限与之存在反证线索，需校验排除）。"
                        : "进料计量失准或真实已停料（需人工检尺核实两者孰真）。",
                    "Weak",
                    [alarmPoint.GetProperty("id").GetString()!],
                    [relatedPoint.GetProperty("id").GetString()!],
                    [verify.Id]);

                return advice with
                {
                    Status = "NeedsExpertReview",
                    Summary = isProcess
                        ? "温度升高、振动同步超限且流量跌零，存在真工艺憋压与单点仪表异常两个竞争假设。"
                        : "液位示值恒定但入口流量持续净流入，存在仪表卡涩/漂移与流量失准两个竞争假设。",
                    Hypotheses = [h1, h2],
                    Recommendations = [verify, .. advice.Recommendations.Take(4)],
                    WorkOrder = advice.WorkOrder with
                    {
                        Draft = advice.WorkOrder.Draft! with
                        {
                            RecommendationIds = [verify.Id, advice.Recommendations[0].Id]
                        }
                    }
                };
            });

        await using var session = new AssetManagementTests.Session(clock, await TestDatabase.IsolatedConnection(),
            services => services.AddSingleton<ILlmGateway>(gateway));
        await session.Initialize();
        await session.Login();

        var specs = isProcess
            ? new (string Code, string Quantity, string Unit, double? RaiseAbove, double? ClearBelow)[]
            {
                ("TEMP", "Temperature", "degC", 80, 75),
                ("VIB", "Vibration", "mm/s", 10, 8),
                ("FLOW", "VolumeFlow", "m3/h", null, null)
            }
            : new (string Code, string Quantity, string Unit, double? RaiseAbove, double? ClearBelow)[]
            {
                ("LEVEL", "Level", "m", 4.5, 4.0),
                ("INLET_FLOW", "VolumeFlow", "m3/h", null, null),
                ("OUTLET_FLOW", "VolumeFlow", "m3/h", null, null)
            };
        var setup = await ConfigureMultiPointAssetAsync(session, specs);
        var pdfFile = isProcess ? "doe-hdbk-1018-pump-cavitation-and-shutoff.pdf" : "csb-capeco-tank-level-instrumentation-sop.pdf";
        var pdf = await UploadPublishAndIndexPdfAsync(session, setup.Asset.Id, "Scenario 3 SOP", pdfFile);

        await using (var scope = session.Factory.Services.CreateAsyncScope())
        {
            var runtime = scope.ServiceProvider.GetRequiredService<ISourceRuntimeStore>();
            var ingestor = scope.ServiceProvider.GetRequiredService<IMeasurementIngestor>();
            var start = clock.Now;
            var allConfigs = setup.Configs.Values.ToArray();
            await runtime.ActivateAsync(allConfigs, allConfigs.Select(x => new SamplingRevision(x.PointId, x.MappingId, x.MappingVersion, start, "Periodic", 1000, 1000, 10)).ToArray(), default);

            for (var i = 0; i < 8; i++)
            {
                clock.Now = start.AddSeconds(i);
                var samples = setup.Configs.Select(kv =>
                {
                    var val = isProcess
                        ? kv.Key switch
                        {
                            "TEMP" => i < 4 ? 60 + i * 6.0 : 92.0,
                            "VIB" => i < 4 ? 4.0 : 13.2,
                            _ => i < 4 ? 120.0 : 0.0
                        }
                        : kv.Key switch
                        {
                            "LEVEL" => 5.0,
                            "INLET_FLOW" => 360.0,
                            _ => 0.0
                        };
                    return SamplePolicy.Normalize(kv.Value, val, "Good", clock.Now, null, clock.Now, $"scn3-{variant}-{kv.Key}-{i}");
                }).ToArray();
                await ingestor.IngestAsync(samples);
            }

            clock.Now = clock.Now.AddSeconds(1);
            await runtime.ReportAsync(new(setup.Source.Id, setup.Configs.Values.First().SourceVersion, "Connected", clock.Now, clock.Now, clock.Now, 0, null), default);
        }

        var alarms = (await session.Client.GetFromJsonAsync<AlarmPage>($"/api/v1/alarms?plantId={North}&assetId={setup.Asset.Id}&active=true"))!;
        var alarm = Assert.Single(alarms.Items, x => x.PointCode == (isProcess ? "TEMP" : "LEVEL"));

        var run = await RunManualInvestigationAsync(session, alarm.Id);
        AssertRunSucceeded(run, gateway);
        Assert.Equal("Trusted", run.Assessment!.DataTrust);
        Assert.Equal("Present", run.Assessment.AnomalyEvidence);
        Assert.Equal(3, run.Assessment.Points.Length);

        var expectedPage = 2;
        var docEvs = run.Evidence.Where(x => x.Kind == "Document" && x.ResourceId == pdf.Id && x.DocumentLocation?.StartPage == expectedPage).ToArray();
        Assert.NotEmpty(docEvs);
        var docEv = docEvs[0];
        Assert.Contains($"页 {expectedPage}", docEv.Title, StringComparison.Ordinal);

        var advice = InvestigationAdviceContract.ParseAndValidate(run.Result!.Value.GetRawText(), run.Evidence);
        Assert.Equal("NeedsExpertReview", advice.Status);
        Assert.Equal(2, advice.Hypotheses.Length);
        Assert.NotEmpty(advice.Hypotheses[1].ContradictingEvidenceRefs);
        var traces = run.RunRecord!.Value.GetProperty("toolTrace").EnumerateArray().Skip(1).ToArray();
        Assert.Empty(AgentEvidenceAcceptance.Check(gateway.Choices, traces, run.Evidence, advice));
    }

    [DatabaseFact]
    public async Task Scenario4_AlarmChatteringAndRecoveryRecurrenceValidatesProactiveCooldownAndRecurrenceFindings()
    {
        var clock = new AlarmTests.Clock();
        var gateway = new ScenarioAdviceGateway(
            [
                new("t1", "get_recent_measurements", "{}"),
                new("t2", "get_recent_alarms", "{}"),
                new("t3", "search_documents", """{"query":"高液位 重复告警","limit":4}""")
            ],
            input =>
            {
                var advice = FakeLlmGateway.SimulateAdvice(input);
                var alarmHist = FindEvidence(input, "AlarmHistory");
                var doc = FindEvidence(input, "Document");
                var alarmEv = FindEvidence(input, "Alarm");
                var subject = advice.Recommendations[0].SubjectRefs[0];
                var rec = new InvestigationRecommendation(
                    "R-recur",
                    "ReviewProcedure",
                    [subject],
                    [alarmHist.GetProperty("id").GetString()!, doc.GetProperty("id").GetString()!, alarmEv.GetProperty("id").GetString()!],
                    "核对近期重复告警记录与规程第 3 页条款，勿将短暂恢复后的再次抬升视为抖动正常。",
                    "记录每次触发与恢复时间戳及实际物理核对结果。",
                    "确认当前风险并经维护工程师复核。",
                    new("连续复发需由维护工程师评估隔离措施。", "MaintenanceEngineer"));

                return advice with
                {
                    Summary = "设备经历告警恢复后冷却期外再次抬升，已区分历史恢复与当前复发。",
                    Recommendations = [rec, .. advice.Recommendations.Take(4)],
                    WorkOrder = advice.WorkOrder with
                    {
                        Draft = advice.WorkOrder.Draft! with
                        {
                            RecommendationIds = [rec.Id, advice.Recommendations[0].Id]
                        }
                    }
                };
            });

        await using var session = new AssetManagementTests.Session(clock, await TestDatabase.IsolatedConnection(),
            services => services.AddSingleton<ILlmGateway>(gateway));
        await session.Initialize();
        await session.Login();

        var fixture = await AlarmTests.Configure(session);
        await UploadPublishAndIndexPdfAsync(
            session,
            fixture.Asset.Id,
            "CSB CAPECO Adapted Tank Level Gauge and Drift Verification SOP",
            "csb-capeco-tank-level-instrumentation-sop.pdf");

        var policyResp = await session.Client.PutAsJsonAsync(
            $"/api/v1/settings/proactive?plantId={North}",
            new ProactivePolicyInput(true, [fixture.Asset.Id], [ProactiveEventTypes.TrustedAlarmRaised],
                CooldownSeconds: 300, CandidateTtlSeconds: 900, DailyBudget: 5, MaxConcurrentRuns: 1, Language: "zh-CN", Version: 0));
        Assert.Equal(HttpStatusCode.OK, policyResp.StatusCode);

        async Task IngestPointAsync(DateTimeOffset at, double val, string quality = "Good")
        {
            clock.Now = at;
            await using var scope = session.Factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IMeasurementIngestor>().IngestAsync([
                SamplePolicy.Normalize(fixture.Config, val, quality, at, null, at, $"scn4-{at.UtcTicks}-{quality}")]);
        }

        // Raise #1 at T0..T0+3 -> dispatch proactive run #1.
        var t0 = clock.Now;
        for (var i = 0; i <= 3; i++)
        {
            await IngestPointAsync(t0.AddSeconds(i), 12.6);
        }

        await using (var scope = session.Factory.Services.CreateAsyncScope())
        {
            var proactive = scope.ServiceProvider.GetRequiredService<IProactiveInvestigationService>();
            var inv = scope.ServiceProvider.GetRequiredService<IInvestigationService>();
            var d1 = await proactive.DispatchNextAsync();
            Assert.Equal("Dispatched", d1.Outcome);
            Assert.True(await inv.ProcessNextAsync());
        }

        // Recover at T0+4..T0+9, then chatter re-raise at T0+20..T0+23 (inside 300s cooldown).
        for (var i = 4; i <= 9; i++)
        {
            await IngestPointAsync(t0.AddSeconds(i), 4.0);
        }
        for (var i = 20; i <= 23; i++)
        {
            await IngestPointAsync(t0.AddSeconds(i), 13.0);
        }

        // Bad quality spike must become ObservedOnly, never an AiRun.
        await IngestPointAsync(t0.AddSeconds(25), 99.0, "Bad");
        await IngestPointAsync(t0.AddSeconds(26), 13.0, "Good");

        await using (var scope = session.Factory.Services.CreateAsyncScope())
        {
            var proactive = scope.ServiceProvider.GetRequiredService<IProactiveInvestigationService>();
            Assert.Equal("None", (await proactive.DispatchNextAsync()).Outcome);
            var db = scope.ServiceProvider.GetRequiredService<PlantOpsDbContext>();
            Assert.Equal(1, await db.AiRuns.CountAsync(x => x.TriggerMode == "Proactive"));
            Assert.Contains(await db.ProactiveCandidateEvents.ToListAsync(),
                x => x.Status == ProactiveCandidateStatuses.SuppressedCooldown);
            Assert.Contains(await db.ProactiveCandidateEvents.ToListAsync(),
                x => x.EventType == ProactiveEventTypes.MeasurementChainUntrusted && x.Status == ProactiveCandidateStatuses.ObservedOnly);
        }

        // Recover again, advance past cooldown (T0+320s), and raise #3 -> dispatches AiRun #2.
        for (var i = 30; i <= 35; i++)
        {
            await IngestPointAsync(t0.AddSeconds(i), 4.0);
        }

        var tAfterCooldown = t0.AddSeconds(320);
        for (var i = 0; i <= 3; i++)
        {
            await IngestPointAsync(tAfterCooldown.AddSeconds(i), 14.2);
        }

        Guid secondRunId;
        await using (var scope = session.Factory.Services.CreateAsyncScope())
        {
            var proactive = scope.ServiceProvider.GetRequiredService<IProactiveInvestigationService>();
            var inv = scope.ServiceProvider.GetRequiredService<IInvestigationService>();
            var d2 = await proactive.DispatchNextAsync();
            Assert.Equal("Dispatched", d2.Outcome);
            secondRunId = d2.AiRunId!.Value;
            Assert.True(await inv.ProcessNextAsync());
        }

        var secondRun = (await session.Client.GetFromJsonAsync<InvestigationRunDto>($"/api/v1/investigations/{secondRunId}"))!;
        AssertRunSucceeded(secondRun, gateway);
        Assert.Equal("Proactive", secondRun.TriggerMode);
        var historyEv = Assert.Single(secondRun.Evidence, x => x.Kind == "AlarmHistory");
        Assert.Contains(historyEv.Facts, x => x.Contains("3 条设备告警", StringComparison.Ordinal));
        Assert.Contains(secondRun.Evidence, x => x.Kind == "Document" && x.DocumentLocation?.StartPage == 3);
        var advice = InvestigationAdviceContract.ParseAndValidate(secondRun.Result!.Value.GetRawText(), secondRun.Evidence);
        var traces = secondRun.RunRecord!.Value.GetProperty("toolTrace").EnumerateArray().Skip(1).ToArray();
        Assert.Empty(AgentEvidenceAcceptance.Check(gateway.Choices, traces, secondRun.Evidence, advice));
    }

    [DatabaseScenarioTheory]
    [InlineData("clear-published-pdf")]
    [InlineData("restricted-roles-pdf")]
    [InlineData("scanned-needs-text-pdf")]
    public async Task Scenario5_ClearVsRestrictedOrMissingProcedureCalibratesDraftAndProactiveAcl(string mode)
    {
        var clock = new AlarmTests.Clock();
        var gateway = new ScenarioAdviceGateway(
            [
                new("t1", "get_recent_measurements", "{}"),
                new("t2", "search_documents", """{"query":"bearing vibration","limit":4}""")
            ],
            input =>
            {
                var advice = FakeLlmGateway.SimulateAdvice(input);
                var hasDocument = input.GetProperty("evidence").EnumerateArray().Any(x => x.GetProperty("kind").GetString() == "Document");
                if (hasDocument)
                {
                    return advice;
                }

                var pointEv = FindEvidence(input, "PointStatus");
                var subject = advice.Recommendations[0].SubjectRefs[0];
                var collect = new InvestigationRecommendation(
                    "R-collect",
                    "CollectEvidence",
                    [subject],
                    [pointEv.GetProperty("id").GetString()!],
                    "当前未检索到已发布且可解析的授权设备规程，请补充或授权文本型设备规程后再行编制维修工单。",
                    "记录缺失或不可索引资料的编号与原因。",
                    "已补充授权文本规程并经维护工程师审核。",
                    new("缺规程状态下交维护工程师补充与复核。", "MaintenanceEngineer"));
                var gap = new InvestigationGap(
                    "G-proc",
                    "Missing",
                    "未检索到可用的授权文本规程。",
                    "缺少授权设备检查步骤与验收边界，暂不生成具体维修工单草稿。",
                    [pointEv.GetProperty("id").GetString()!],
                    [collect.Id]);

                return advice with
                {
                    Status = "NeedsMoreEvidence",
                    BlockingGapIds = [gap.Id],
                    Recommendations = [collect, .. advice.Recommendations.Take(4)],
                    Gaps = [gap, .. advice.Gaps],
                    WorkOrder = new(
                        "NeedsInformation",
                        "缺少授权文本规程或文档尚未具备可检索文本层，无法编制有规程依据的工单草稿。",
                        [gap.Id],
                        null)
                };
            });

        await using var session = new AssetManagementTests.Session(clock, await TestDatabase.IsolatedConnection(),
            services => services.AddSingleton<ILlmGateway>(gateway));
        await session.Initialize();
        await session.Login();

        var fixture = await AlarmTests.Configure(session);
        DocumentDto uploadedDoc;
        if (mode == "clear-published-pdf")
        {
            uploadedDoc = await UploadPublishAndIndexPdfAsync(
                session,
                fixture.Asset.Id,
                "Cooling Pump P-101 Bearing, Seal Flush and Rework Escalation SOP",
                "p101-bearing-seal-sop-and-rework-escalation.pdf");
        }
        else if (mode == "restricted-roles-pdf")
        {
            uploadedDoc = await UploadPublishAndIndexPdfAsync(
                session,
                fixture.Asset.Id,
                "Restricted Bearing Vibration SOP",
                "p101-bearing-seal-sop-and-rework-escalation.pdf",
                visibility: "RestrictedRoles",
                allowedRoles: ["Admin", "MaintenanceEngineer"]);
        }
        else
        {
            uploadedDoc = await UploadPublishAndIndexPdfAsync(
                session,
                fixture.Asset.Id,
                "Scanned Pump SOP",
                "scan-only.pdf",
                overrideBytes: PdfDocumentParserTests.BuildMultiPagePdf(["   "]));
        }

        // Enable P9 proactive read-only investigator for this asset.
        var policyResp = await session.Client.PutAsJsonAsync(
            $"/api/v1/settings/proactive?plantId={North}",
            new ProactivePolicyInput(true, [fixture.Asset.Id], [ProactiveEventTypes.TrustedAlarmRaised],
                CooldownSeconds: 300, CandidateTtlSeconds: 900, DailyBudget: 5, MaxConcurrentRuns: 1, Language: "zh-CN", Version: 0));
        Assert.Equal(HttpStatusCode.OK, policyResp.StatusCode);

        var alarm = await AlarmTests.Raise(session, fixture, clock);

        Guid proactiveRunId;
        await using (var scope = session.Factory.Services.CreateAsyncScope())
        {
            var dispatch = await scope.ServiceProvider.GetRequiredService<IProactiveInvestigationService>().DispatchNextAsync();
            Assert.Equal("Dispatched", dispatch.Outcome);
            proactiveRunId = dispatch.AiRunId!.Value;
            Assert.True(await scope.ServiceProvider.GetRequiredService<IInvestigationService>().ProcessNextAsync());
        }

        var proactiveRun = (await session.Client.GetFromJsonAsync<InvestigationRunDto>($"/api/v1/investigations/{proactiveRunId}"))!;
        AssertRunSucceeded(proactiveRun, gateway);
        var proactiveAdvice = InvestigationAdviceContract.ParseAndValidate(proactiveRun.Result!.Value.GetRawText(), proactiveRun.Evidence);

        if (mode == "clear-published-pdf")
        {
            var docEvs = proactiveRun.Evidence.Where(x => x.Kind == "Document" && x.ResourceId == uploadedDoc.Id).ToArray();
            Assert.NotEmpty(docEvs);
            var docEv = docEvs[0];
            Assert.Equal(1, docEv.DocumentLocation!.StartPage);
            Assert.Equal("DraftReady", proactiveAdvice.WorkOrder.Status);

            var expanded = (await session.Client.GetFromJsonAsync<InvestigationEvidence>($"/api/v1/investigations/{proactiveRunId}/evidence/{docEv.Id}"))!;
            Assert.Equal(1, expanded.DocumentLocation!.StartPage);
            var originalBytes = await File.ReadAllBytesAsync(CorpusPath("p101-bearing-seal-sop-and-rework-escalation.pdf"));
            Assert.Equal(originalBytes, await session.Client.GetByteArrayAsync(expanded.DocumentLocation.DownloadPath));

            var prop = await session.Client.PostAsync($"/api/v1/investigations/{proactiveRunId}/proposals", null);
            Assert.Equal(HttpStatusCode.OK, prop.StatusCode);
            var proposal = (await prop.Content.ReadFromJsonAsync<ActionProposalDto>())!;
            var exec = await session.Client.PostAsJsonAsync(
                $"/api/v1/action-proposals/{proposal.Id}/execute",
                new ConfirmActionProposal(proposal.Version, proposal.PayloadHash, "scn5-clear-draft"));
            Assert.Equal(HttpStatusCode.OK, exec.StatusCode);
            return;
        }

        // Both restricted-roles-pdf (to P9 read-only investigator) and scanned NeedsText PDF yield zero Document evidence and NeedsInformation.
        Assert.DoesNotContain(proactiveRun.Evidence, x => x.Kind == "Document");
        Assert.Equal("NeedsMoreEvidence", proactiveAdvice.Status);
        Assert.Equal("NeedsInformation", proactiveAdvice.WorkOrder.Status);
        Assert.Null(proactiveAdvice.WorkOrder.Draft);
        Assert.Contains(proactiveRun.Warnings, x => x.Contains(mode == "scanned-needs-text-pdf" ? "无可用文本层" : "未检索到匹配的当前已发布授权资料", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.Conflict, (await session.Client.PostAsync($"/api/v1/investigations/{proactiveRunId}/proposals", null)).StatusCode);

        if (mode == "restricted-roles-pdf")
        {
            // Verify Admin (authorized role) CAN retrieve the restricted PDF in a manual investigation, and withdrawing invalidates it immediately.
            var manualRun = await RunManualInvestigationAsync(session, alarm.Id);
            AssertRunSucceeded(manualRun, gateway);
            var restrictedEvs = manualRun.Evidence.Where(x => x.Kind == "Document" && x.ResourceId == uploadedDoc.Id).ToArray();
            Assert.NotEmpty(restrictedEvs);
            var restrictedEv = restrictedEvs[0];
            Assert.Equal(1, restrictedEv.DocumentLocation!.StartPage);

            await DocumentTests.Publish(session, uploadedDoc, 1, withdraw: true);
            var invalidated = (await session.Client.GetFromJsonAsync<InvestigationRunDto>($"/api/v1/investigations/{manualRun.Id}"))!;
            Assert.Equal("Invalidated", invalidated.Status);
            Assert.Equal(HttpStatusCode.NotFound, (await session.Client.GetAsync($"/api/v1/investigations/{manualRun.Id}/evidence/{restrictedEv.Id}")).StatusCode);
        }
    }

    private static void AssertRunSucceeded(InvestigationRunDto run, ScenarioAdviceGateway gateway)
    {
        if (run.Status == "Succeeded")
        {
            return;
        }

        var kinds = string.Join(",", run.Evidence.Select(x => $"{x.Id}:{x.Kind}"));
        var warnings = string.Join(" | ", run.Warnings);
        Assert.Fail($"Run {run.Id} status={run.Status}; failureCode={run.FailureCode}; gatewayError={gateway.LastError}; kinds=[{kinds}]; warnings=[{warnings}]");
    }

    private static JsonElement FindEvidence(JsonElement input, string kind)
    {
        var items = input.GetProperty("evidence").EnumerateArray().ToArray();
        var match = items.FirstOrDefault(x => x.GetProperty("kind").GetString() == kind);
        if (match.ValueKind == JsonValueKind.Undefined)
        {
            var present = string.Join(",", items.Select(x => x.GetProperty("kind").GetString()));
            var warnings = string.Join(" | ", input.GetProperty("warnings").EnumerateArray().Select(x => x.GetString()));
            throw new InvalidOperationException($"Missing evidence kind '{kind}'. Present=[{present}]. Warnings=[{warnings}]");
        }

        return match;
    }

    private sealed class ScenarioAdviceGateway(LlmToolCall[] calls, Func<JsonElement, InvestigationAdvice> buildAdvice) : ILlmGateway
    {
        public LlmToolCall[] Choices => calls;

        public string? LastError
        {
            get; private set;
        }

        public Task<LlmCompletion> CompleteAsync(LlmRequest request, LlmBudget budget, CancellationToken cancellationToken = default)
        {
            if (request.OutputSchema?.Name == "investigation_read_decision")
            {
                return new ScriptedLlmGateway([new("""{"finish":true}""", [], "scripted-scenario", new(100, 10))])
                    .CompleteAsync(request, budget, cancellationToken);
            }

            using var doc = JsonDocument.Parse(request.Messages.First(x => x.Role == LlmRole.User).Content!);
            if (calls.Length > 0 && doc.RootElement.GetProperty("toolOutcomes").GetArrayLength() == 0)
            {
                return new ScriptedLlmGateway([new(null, calls, "scripted-scenario", new(150, 30))])
                    .CompleteAsync(request, budget, cancellationToken);
            }

            try
            {
                var advice = buildAdvice(doc.RootElement);
                return new ScriptedLlmGateway([new(InvestigationAdviceContract.Serialize(advice), [], "scripted-scenario", new(200, 80))])
                    .CompleteAsync(request, budget, cancellationToken);
            }
            catch (Exception ex)
            {
                LastError = ex.ToString();
                throw;
            }
        }
    }
}
