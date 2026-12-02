using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using PlantOps.AI;
using PlantOps.Application.AI;
using Xunit;

namespace PlantOps.Tests;

// Deterministic v3 contract and scripted orchestration, not semantic model acceptance.
public sealed class InvestigationAdviceTests
{
    [Fact]
    public void V3EngineDoesNotExposeLegacyValidationEntrypoints()
    {
        var names = typeof(InvestigationEngine).GetMembers().Select(x => x.Name).ToArray();
        Assert.DoesNotContain("ValidateFacts", names);
        Assert.DoesNotContain("SafeSummary", names);
        Assert.DoesNotContain("EnglishSafeSummary", names);
    }

    private static readonly Guid Point = Guid.NewGuid();
    private static readonly InvestigationEvidence[] Evidence =
    [
        new("E1", "Alarm", "Alarm", ["历史告警。"], "h", DateTimeOffset.UtcNow, Guid.NewGuid()),
        new("E2", "PointStatus", "Vibration", ["当前振动可信且有异常证据。"], "h", DateTimeOffset.UtcNow, Point,
            PointStatus: new() { PointId = Point, CurrentTrust = "Trusted", CurrentAnomaly = "Present" }, State: new("Available", "Trusted", "Present")),
        new("D1", "Document", "Procedure", ["核对现场观测记录。"], "h", DateTimeOffset.UtcNow, Guid.NewGuid())
    ];

    internal static InvestigationAdvice Valid(string subject, string evidence = "E2") => new("3", "Ready", "已有明确的核查方向。", [],
        "当前振动异常需要核查，原因尚未确认。",
        [new("F1", [subject], "Current", "EquipmentCondition", "AnomalySupported", "当前观测支持振动异常。", [evidence])], [],
        [new("R1", "Inspect", [subject], [evidence], "核对现场独立振动观测与工况记录。", "记录对照结果和缺项。",
            "核查结果与缺项经维护工程师复核。", new("异常持续或证据冲突时提交复核。", "MaintenanceEngineer"))], [],
        new("DraftReady", "可以先形成诊断工单。", [], new("振动异常核查", "High", "当前异常需要优先核查。", "核实异常依据及原因线索。", ["R1"])));

    private static InvestigationAdvice Parse(InvestigationAdvice advice) => InvestigationAdviceContract.ParseAndValidate(
        InvestigationAdviceContract.Serialize(advice), Evidence);

    [Theory]
    [InlineData("不能据此确认设备安全。")]
    [InlineData("按既有停机授权流程提交维护工程师复核。")]
    [InlineData("不得写入设备；需要保留现场信息缺口。")]
    public void AdviceWordingDoesNotDetermineTheStructuredWorkflowStatus(string text)
    {
        var result = Parse(Valid(Point.ToString()) with
        {
            Summary = text
        });
        Assert.Equal("Ready", result.Status);
        Assert.Equal("DraftReady", result.WorkOrder.Status);
    }

    [Fact]
    public void GroundedAdviceProducesTheSameTaskAndPriorityInTheDraft()
    {
        var result = Parse(Valid(Point.ToString()));
        var draft = InvestigationDraftContent.Build(result, "zh-CN");
        Assert.Equal("振动异常核查", draft.Title);
        Assert.Equal("High", draft.Priority);
        Assert.Contains(result.Recommendations[0].Task, draft.Description);
        Assert.Contains("[E2]", draft.Description);
        Assert.Null(draft.AssignedToUserId);
    }

    [Theory]
    [InlineData("NeedsMoreEvidence", "DraftReady")]
    [InlineData("NeedsMoreEvidence", "NeedsInformation")]
    [InlineData("NeedsExpertReview", "NotRecommended")]
    public void AdviceReadinessIsIndependentOfDraftReadiness(string status, string draftStatus)
    {
        var advice = Valid(Point.ToString());
        var gap = new InvestigationGap("G1", "RequiresOnSite", "缺少现场工况。", "限制原因判断。", [], ["R1"]);
        advice = advice with
        {
            Status = status,
            BlockingGapIds = status == "NeedsMoreEvidence" ? ["G1"] : [],
            Gaps = [gap],
            WorkOrder = advice.WorkOrder with
            {
                Status = draftStatus,
                BlockingGapIds = draftStatus == "NeedsInformation" ? ["G1"] : [],
                Draft = draftStatus == "DraftReady" ? advice.WorkOrder.Draft : null
            }
        };
        Assert.Equal(status, Parse(advice).Status);
        if (draftStatus != "DraftReady")
        {
            Assert.Throws<InvalidOperationException>(() => InvestigationDraftContent.Build(advice, "zh-CN"));
        }
    }

    [Theory]
    [InlineData("blocked-ready")]
    [InlineData("missing-blocker")]
    [InlineData("foreign-evidence")]
    [InlineData("foreign-subject")]
    [InlineData("foreign-recommendation")]
    [InlineData("duplicate-id")]
    [InlineData("draft-without-tasks")]
    [InlineData("draft-on-not-recommended")]
    [InlineData("missing-draft")]
    [InlineData("current-denies-known-anomaly")]
    public void InvalidStructureAndCrossReferencesAreRejected(string scenario)
    {
        var valid = Valid(Point.ToString());
        var invalid = scenario switch
        {
            "blocked-ready" => valid with { BlockingGapIds = ["G1"], Gaps = [new("G1", "Missing", "缺少记录。", "限制判断。", [], ["R1"])] },
            "missing-blocker" => valid with { Status = "NeedsMoreEvidence" },
            "foreign-evidence" => valid with { Findings = [valid.Findings[0] with { EvidenceRefs = ["SECRET"] }] },
            "foreign-subject" => valid with { Findings = [valid.Findings[0] with { SubjectRefs = [Guid.NewGuid().ToString()] }] },
            "foreign-recommendation" => valid with { WorkOrder = valid.WorkOrder with { Draft = valid.WorkOrder.Draft! with { RecommendationIds = ["R99"] } } },
            "duplicate-id" => valid with { Recommendations = [valid.Recommendations[0], valid.Recommendations[0]] },
            "draft-without-tasks" => valid with { WorkOrder = valid.WorkOrder with { Draft = valid.WorkOrder.Draft! with { RecommendationIds = [] } } },
            "draft-on-not-recommended" => valid with { WorkOrder = valid.WorkOrder with { Status = "NotRecommended" } },
            "missing-draft" => valid with { WorkOrder = valid.WorkOrder with { Draft = null } },
            _ => valid with { Findings = [valid.Findings[0] with { Status = "NoAnomalyFound" }] }
        };
        Assert.Throws<LlmException>(() => Parse(invalid));
    }

    [Theory]
    [InlineData("status", "Invented")]
    [InlineData("findings", null)]
    [InlineData("schemaVersion", "2")]
    [InlineData("unexpected", "value")]
    public void StrictSchemaRejectsUnknownFieldsEnumsAndNullArrays(string field, string? value)
    {
        var json = JsonNode.Parse(InvestigationAdviceContract.Serialize(Valid(Point.ToString())))!;
        json[field] = value;
        Assert.Throws<LlmException>(() => InvestigationAdviceContract.ParseAndValidate(json.ToJsonString(), Evidence));
    }

    [Fact]
    public void BadTemperatureDoesNotInvalidateIndependentVibrationFindings()
    {
        var badPoint = Guid.NewGuid();
        var bad = new InvestigationEvidence("E3", "PointStatus", "Temperature", ["当前温度不可验证。"], "h", DateTimeOffset.UtcNow, badPoint,
            PointStatus: new()
            {
                PointId = badPoint,
                CurrentTrust = "Unverifiable",
                CurrentAnomaly = "Insufficient"
            });
        var advice = Valid(Point.ToString()) with
        {
            Findings = [Valid(Point.ToString()).Findings[0], new("F2", [badPoint.ToString()], "Current", "EquipmentCondition", "Inconclusive", "温度观测不能支持当前温度判断。", ["E3"])]
        };
        Assert.Equal(2, InvestigationAdviceContract.ParseAndValidate(InvestigationAdviceContract.Serialize(advice), [.. Evidence, bad]).Findings.Length);
        Assert.Throws<LlmException>(() => InvestigationAdviceContract.ParseAndValidate(InvestigationAdviceContract.Serialize(advice with
        {
            Findings = [advice.Findings[1] with { Status = "NoAnomalyFound" }]
        }), [.. Evidence, bad]));
    }

    [Fact]
    public void PointFindingTargetsExcludeParentAssetContext()
    {
        var asset = new InvestigationEvidence("A1", "Asset", "Pump", ["Scoped pump."], "h", DateTimeOffset.UtcNow, Guid.NewGuid());
        var advice = Valid(Point.ToString()) with
        {
            Findings = [Valid(Point.ToString()).Findings[0] with { SubjectRefs = [Point.ToString(), asset.ResourceId.ToString()] }]
        };
        Assert.Throws<LlmException>(() => InvestigationAdviceContract.ParseAndValidate(InvestigationAdviceContract.Serialize(advice), [.. Evidence, asset]));
        var allowed = InvestigationAdviceContract.ForModel([.. Evidence, asset]).Schema.GetProperty("$defs")
            .GetProperty("findingSubjects").GetProperty("items").GetProperty("enum")
            .EnumerateArray().Select(x => x.GetString()).ToArray();
        var subjects = new InvestigationModelSubjects([.. Evidence, asset]);
        Assert.Contains(subjects.AliasFor(Point), allowed);
        Assert.DoesNotContain(subjects.AliasFor(asset.ResourceId), allowed);
    }

    [Fact]
    public void ManualAloneCannotBecomeACauseHypothesis()
    {
        var advice = Valid(Point.ToString()) with
        {
            Hypotheses = [new("H1", "原因待核查。", "Weak", ["D1"], [], ["R1"])]
        };
        Assert.Throws<LlmException>(() => Parse(advice));
    }

    [Fact]
    public void InconclusiveWindowFindingDoesNotNeedToRestateTheLatestPointSnapshot()
    {
        var window = new InvestigationEvidence("W1", "Trend", "Current window", ["Current window coverage is incomplete."],
            "h", DateTimeOffset.UtcNow, Point);
        var advice = Valid(Point.ToString());
        advice = advice with
        {
            Findings = [.. advice.Findings, new("F2", [Point.ToString()], "Current", "EquipmentCondition", "Inconclusive",
                "Incomplete window coverage cannot establish equipment condition.", [window.Id])]
        };
        Assert.Equal(2, InvestigationAdviceContract.ParseAndValidate(InvestigationAdviceContract.Serialize(advice), [.. Evidence, window]).Findings.Length);
        Assert.Throws<LlmException>(() => InvestigationAdviceContract.ParseAndValidate(InvestigationAdviceContract.Serialize(advice with
        {
            Findings = [advice.Findings[1] with { Status = "AnomalySupported" }]
        }), [.. Evidence, window]));
    }

    [Fact]
    public void BoundedNoAnomalyFindingCanRecommendNoWorkOrderWithoutInventingTasks()
    {
        var point = Evidence[1] with
        {
            PointStatus = Evidence[1].PointStatus! with
            {
                CurrentAnomaly = "NotFound"
            },
            State = new("Available", "Trusted", "NotFound")
        };
        var advice = Valid(Point.ToString()) with
        {
            Findings = [Valid(Point.ToString()).Findings[0] with { Status = "NoAnomalyFound" }],
            Recommendations = [],
            WorkOrder = new("NotRecommended", "当前检查范围内暂不需要额外任务。", [], null)
        };
        Assert.Empty(InvestigationAdviceContract.ParseAndValidate(InvestigationAdviceContract.Serialize(advice), [Evidence[0], point]).Recommendations);
    }

    [Fact]
    public async Task ModelCanFinalizeFromInitialEvidenceWithoutAForcedMeasurementTool()
    {
        using var budget = new LlmBudget() { EvidenceAsOf = DateTimeOffset.UtcNow };
        var verboseEvidence = Evidence.Select(x => x.PointStatus == null ? x : x with
        {
            Facts = [new string('x', 6000)]
        }).ToArray();
        var gateway = new ScriptedLlmGateway([
            new(InvestigationAdviceContract.Serialize(Valid(new InvestigationModelSubjects(verboseEvidence).AliasFor(Point)!)), [], "fixture", new(6000, 50))
        ]);
        var result = await new InvestigationEngine(gateway, Options.Create(new AiOptions { Provider = "OpenAiCompatible" })).ExecuteAsync(verboseEvidence,
            (_, _, _) => throw new InvalidOperationException("No extra reads are needed for this scoped review."), _ => Task.CompletedTask,
            budget, CancellationToken.None);
        Assert.Equal("Ready", JsonDocument.Parse(result.ResultJson).RootElement.GetProperty("status").GetString());
        Assert.Equal(1, budget.ModelRounds);
    }

    [Fact]
    public async Task IncompleteButValidAdviceCompletesTheModelRunWithoutAnotherRetry()
    {
        var advice = Valid(new InvestigationModelSubjects(Evidence).AliasFor(Point)!) with
        {
            Status = "NeedsMoreEvidence",
            BlockingGapIds = ["G1"],
            Gaps = [new("G1", "RequiresOnSite", "需要现场工况。", "限制原因判断。", [], ["R1"])]
        };
        using var budget = new LlmBudget(new(MaxInputTokens: 32000, MaxOutputTokens: 6000));
        var gateway = new ScriptedLlmGateway([new(InvestigationAdviceContract.Serialize(advice), [], "fixture", new(100, 50))]);
        var result = await new InvestigationEngine(gateway, Options.Create(new AiOptions())).ExecuteAsync(Evidence,
            (_, _, _) => throw new InvalidOperationException(), _ => Task.CompletedTask, budget, CancellationToken.None);
        Assert.Equal("NeedsMoreEvidence", JsonDocument.Parse(result.ResultJson).RootElement.GetProperty("status").GetString());
        Assert.Equal(1, budget.ModelRounds);
    }

    [Fact]
    public async Task V3ScriptedReadThenFinalAnswerUsesTwoRounds()
    {
        using var budget = new LlmBudget(new(MaxInputTokens: 32000, MaxOutputTokens: 6000));
        var gateway = new ScriptedLlmGateway([
            new(null, [new("read", "get_recent_alarms", "{}")], "fixture", new(100, 20)),
            new(InvestigationAdviceContract.Serialize(Valid(new InvestigationModelSubjects(Evidence).AliasFor(Point)!)), [], "fixture", new(100, 50))
        ]);
        var reads = new List<string>();
        var result = await new InvestigationEngine(gateway, Options.Create(new AiOptions())).ExecuteAsync(Evidence,
            (name, _, _) =>
            {
                reads.Add(name);
                return Task.FromResult(new InvestigationToolResult([], []));
            }, _ => Task.CompletedTask, budget, CancellationToken.None);
        Assert.Equal(["get_recent_alarms"], reads);
        Assert.Equal(2, budget.ModelRounds);
        Assert.Equal(1, budget.ToolCalls);
        Assert.Equal("3", JsonDocument.Parse(result.ResultJson).RootElement.GetProperty("schemaVersion").GetString());
        var decisions = budget.Diagnostics.Where(item => item.GetProperty("stage").GetString() == "tool-decision").ToArray();
        Assert.Equal(2, decisions.Length);
        Assert.Equal("Selected", decisions[0].GetProperty("outcome").GetString());
        Assert.Equal("get_recent_alarms", decisions[0].GetProperty("details").GetProperty("tools")[0].GetString());
        Assert.Equal(1, decisions[0].GetProperty("round").GetInt32());
        Assert.Equal("NoToolCalls", decisions[1].GetProperty("outcome").GetString());
        Assert.Empty(decisions[1].GetProperty("details").GetProperty("tools").EnumerateArray());
        Assert.Equal(2, decisions[1].GetProperty("round").GetInt32());
    }

    [Theory]
    [InlineData(7000, true)]
    [InlineData(20500, false)]
    public async Task V3RecordsWhyFollowUpToolsAreAvailableOrReservedForFinalAnswer(int firstRoundInput, bool toolsOffered)
    {
        const int maxInputTokens = 32000;
        using var budget = new LlmBudget(new(MaxInputTokens: maxInputTokens, MaxOutputTokens: 6000));
        var alias = new InvestigationModelSubjects(Evidence).AliasFor(Point)!;
        var gateway = new RecordingScript([
            new(null, [new("read", "get_recent_measurements", "{}")], "fixture", new(firstRoundInput, 20)),
            new(InvestigationAdviceContract.Serialize(Valid(alias)), [], "fixture", new(100, 50))
        ]);
        await new InvestigationEngine(gateway, Options.Create(new AiOptions())).ExecuteAsync(Evidence,
            (_, _, _) => Task.FromResult(new InvestigationToolResult([], [])), _ => Task.CompletedTask,
            budget, CancellationToken.None);

        var frames = budget.Requests.Select(x => x.GetProperty("toolBudget")).ToArray();
        Assert.Equal(2, frames.Length);
        Assert.Equal("Offered", frames[0].GetProperty("decision").GetString());
        var followUp = frames[1];
        var remaining = maxInputTokens - firstRoundInput;
        Assert.Equal(remaining, followUp.GetProperty("remainingInputTokens").GetInt32());
        Assert.Equal(toolsOffered ? "Offered" : "FinalAnswerReserve", followUp.GetProperty("decision").GetString());
        var actualTools = gateway.Requests[1].Tools!;
        Assert.Equal(toolsOffered, actualTools.Any(x => x.Name == "search_documents"));
        Assert.Equal(actualTools.Count, followUp.GetProperty("offeredToolCount").GetInt32());
        Assert.Equal(actualTools.Select(tool => tool.Name),
            followUp.GetProperty("offeredToolNames").EnumerateArray().Select(name => name.GetString()));
        var finalReservation = followUp.GetProperty("inputReservation").GetInt32();
        Assert.InRange(finalReservation, 1, remaining);
        if (toolsOffered)
        {
            Assert.InRange(finalReservation, 1, remaining / 2);
            Assert.False(followUp.TryGetProperty("toolRequestReservation", out _));
        }
        else
        {
            Assert.True(followUp.GetProperty("toolRequestReservation").GetInt32() > remaining / 2);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompactDecisionCanSelectAnotherReadOrFinish(bool readAgain)
    {
        using var budget = new LlmBudget(new(MaxInputTokens: 32000, MaxOutputTokens: 6000));
        budget.ToolTrace.Add(JsonSerializer.SerializeToElement(new
        {
            name = "get_asset_details",
            arguments = new
            {
            },
            outcome = "Succeeded"
        }));
        var alias = new InvestigationModelSubjects(Evidence).AliasFor(Point)!;
        var gateway = new RecordingScript([
            new(null, [new("first", "get_recent_measurements", "{}")], "fixture", new(18000, 20)),
            readAgain ? new(null, [new("next", "get_maintenance_history", "{}")], "fixture", new(500, 20))
                : new("""{"finish":true}""", [], "fixture", new(500, 10)),
            new(InvestigationAdviceContract.Serialize(Valid(alias)), [], "fixture", new(100, 50))
        ]);
        var calls = new List<string>();
        await new InvestigationEngine(gateway, Options.Create(new AiOptions())).ExecuteAsync(Evidence,
            (name, _, _) =>
            {
                calls.Add(name);
                return Task.FromResult(new InvestigationToolResult([], []));
            }, _ => Task.CompletedTask, budget, CancellationToken.None);

        Assert.Equal(readAgain ? new[] { "get_recent_measurements", "get_maintenance_history" }
            : new[] { "get_recent_measurements" }, calls);
        var decision = budget.Requests[1].GetProperty("toolBudget");
        Assert.Equal("CompactReadDecision", decision.GetProperty("decision").GetString());
        Assert.True(decision.GetProperty("inputReservation").GetInt32() + decision.GetProperty("finalAnswerReservation").GetInt32()
            <= decision.GetProperty("remainingInputTokens").GetInt32());
        Assert.DoesNotContain(gateway.Requests[1].Tools!, tool => tool.Name == "get_asset_details");
        Assert.Contains(gateway.Requests[1].Tools!, tool => tool.Name == "search_documents");
        Assert.Equal(gateway.Requests[1].Tools!.Select(tool => tool.Name),
            decision.GetProperty("offeredToolNames").EnumerateArray().Select(name => name.GetString()));
        Assert.Empty(budget.Requests[2].GetProperty("toolBudget").GetProperty("offeredToolNames").EnumerateArray());
        Assert.Equal("investigation_read_decision", gateway.Requests[1].OutputSchema!.Name);
        Assert.Empty(gateway.Requests[2].Tools!);
        Assert.Equal("investigation_v3", gateway.Requests[2].OutputSchema!.Name);
    }

    [Fact]
    public void CompactSchemaPreservesAllResolvedValidationConstraints()
    {
        var schema = InvestigationAdviceContract.ForModel(Evidence);
        var compact = InvestigationAdviceContract.CompactFrameSchema(schema);
        static JsonNode Expand(JsonNode node, JsonNode root)
        {
            if (node is JsonArray array)
            {
                return new JsonArray(array.Select(child => Expand(child!, root)).ToArray());
            }
            if (node is not JsonObject obj)
            {
                return node.DeepClone();
            }
            if (obj["$ref"] is JsonValue reference)
            {
                return Expand(root["$defs"]![reference.GetValue<string>()[8..]]!, root);
            }
            var result = new JsonObject();
            foreach (var (key, value) in obj)
            {
                if (key != "$defs" && !(key == "description" && value is JsonValue))
                {
                    result[key] = Expand(value!, root);
                }
            }
            return result;
        }
        var original = JsonNode.Parse(schema.Schema.GetRawText())!;
        var reduced = JsonNode.Parse(compact.Schema.GetRawText())!;
        Assert.True(JsonNode.DeepEquals(Expand(original, original), Expand(reduced, reduced)));
        Assert.True(compact.Schema.GetRawText().Length < schema.Schema.GetRawText().Length);
    }

    [Fact]
    public async Task ModelRequestIncludesThePublishedDocumentCitationWithItsExcerpt()
    {
        var document = Evidence[2] with
        {
            Title = "Inspection guide · 版本 2 · Load check · 行 4–7"
        };
        var evidence = new[] { Evidence[0], Evidence[1], document };
        var alias = new InvestigationModelSubjects(evidence).AliasFor(Point)!;
        var gateway = new RecordingScript([new(InvestigationAdviceContract.Serialize(Valid(alias)), [], "fixture", new(100, 50))]);
        using var budget = new LlmBudget(new(MaxInputTokens: 32000));
        await new InvestigationEngine(gateway, Options.Create(new AiOptions())).ExecuteAsync(evidence,
            (_, _, _) => throw new InvalidOperationException(), _ => Task.CompletedTask, budget, CancellationToken.None);
        using var input = JsonDocument.Parse(gateway.Requests.Single().Messages.Single(x => x.Role == LlmRole.User).Content!);
        var item = Assert.Single(input.RootElement.GetProperty("evidence").EnumerateArray(), x => x.GetProperty("id").GetString() == document.Id);
        Assert.Equal(document.Title, item.GetProperty("citation").GetString());
        Assert.Equal(document.Facts[0], item.GetProperty("facts")[0].GetString());
    }

    [Fact]
    public async Task V3RejectsReadWhenFinalRoundIsReserved()
    {
        using var budget = new LlmBudget(new(MaxInputTokens: 32000, MaxOutputTokens: 6000, MaxModelRounds: 1));
        var gateway = new ScriptedLlmGateway([
            new(null, [new("read", "get_recent_alarms", "{}")], "fixture", new(100, 20))
        ]);
        var error = await Assert.ThrowsAsync<LlmException>(() =>
            new InvestigationEngine(gateway, Options.Create(new AiOptions())).ExecuteAsync(Evidence,
                (_, _, _) => throw new InvalidOperationException("No reads allowed in the final round."),
                _ => Task.CompletedTask, budget, CancellationToken.None));
        Assert.Equal(LlmFailure.InvalidRequest, error.Failure);
        Assert.Equal(1, budget.ModelRounds);
    }

    [Theory]
    [InlineData(true, 4, "Connected", "Trusted", "NotFound", "NoAnomalyFound", -1, true)]
    [InlineData(true, 4, "Connected", "Trusted", "NotFound", "NoAnomalyFound", 0, false)]
    [InlineData(true, 4, "Connected", "Trusted", "NotFound", "NoAnomalyFound", 1, false)]
    [InlineData(true, 13, "Connected", "Trusted", "Present", "AnomalySupported")]
    [InlineData(false, 4, "Connected", "Trusted", "NotFound", "NoAnomalyFound")]
    [InlineData(false, 13, "Reconnecting", "Unverifiable", "Insufficient", "Inconclusive")]
    public async Task FinalRequestPreservesAlarmHistoryAndScopedPointEvidence(
        bool recovered, double value, string sourceState, string trust, string currentAnomaly, string findingStatus,
        int tailStartOffsetSeconds = 0, bool spansRecovery = false)
    {
        var recoveryAt = new DateTimeOffset(2026, 9, 1, 1, 2, 3, TimeSpan.Zero);
        var currentAt = recoveryAt.AddMinutes(15);
        var effectiveAt = trust == "Trusted" ? currentAt.AddSeconds(-1) : currentAt.AddMinutes(-5);
        var receivedAt = effectiveAt.AddMilliseconds(100);
        var sourceId = Guid.NewGuid();
        var alarm = Evidence[0] with
        {
            Facts = ["Historical trigger: 12.6 mm/s.",
                recovered ? $"Recovered at {recoveryAt:O}." : "Active; no recovery time recorded.",
                "Saved rule: below 8 mm/s for 5 seconds."],
            RecordedRecoveryAt = recovered ? recoveryAt : null
        };
        var point = Evidence[1] with
        {
            Facts = [],
            PointStatus = Evidence[1].PointStatus! with
            {
                CurrentTrust = trust,
                CurrentAnomaly = currentAnomaly,
                Observation = new(Guid.NewGuid(), effectiveAt, receivedAt, value, "Good", false,
                    sourceId, Guid.NewGuid(), 1, "OpcUa", "Source", effectiveAt, null, null, null),
                Health = new(sourceId, 1, sourceState, currentAt, null, receivedAt, 0, null)
            },
            State = new("Available", trust, currentAnomaly)
        };
        var sample = new InvestigationEvidence("raw-excerpt", "RecoveryReadings", "Bounded excerpt",
            [$"At {recoveryAt:O}: 7 mm/s, Good. Bounded observation metadata: {new string('x', 250)}."],
            "sample", recoveryAt, Point, State: new("Partial"));
        var trendFrom = recoveryAt.AddSeconds(tailStartOffsetSeconds);
        var stableSegment = new InvestigationTrendSegment(Guid.NewGuid(), point.PointStatus!.Observation!.Id,
            trendFrom, effectiveAt, value, value, 3);
        var stableTrend = new InvestigationEvidence("current-trend", "CurrentDerivedTrend", "Bounded current trend", [],
            "trend", currentAt, Point, DerivedTrend: new(InvestigationTrendPolicy.Version, Point, "VIBRATION", "mm/s",
                alarm.ResourceId, "Current", recoveryAt.AddSeconds(-10), currentAt, currentAt, currentAt, [], [], [], null, [],
                ["ExplicitGap"], LatestSegment: stableSegment));
        var stableCase = recovered && currentAnomaly == "NotFound";
        var optional = Enumerable.Range(1, 14).Select(i => Evidence[2] with
        {
            Id = $"document-{i}",
            Facts = [new string('x', 320)]
        }).ToArray();
        InvestigationEvidence[] toolEvidence = stableCase
            ? [.. optional, sample, stableTrend]
            : recovered ? [.. optional, sample] : optional;
        var alias = new InvestigationModelSubjects([alarm, point, .. toolEvidence]).AliasFor(Point)!;
        var advice = Valid(alias, point.Id);
        advice = advice with
        {
            Findings = [advice.Findings[0] with { Status = findingStatus }]
        };
        var gateway = new RecordingScript([
            new(null, [new("read", "get_recent_measurements", "{}")], "fixture", new(4000, 20)),
            new(InvestigationAdviceContract.Serialize(advice), [], "fixture", new(100, 50))
        ]);
        using var budget = new LlmBudget(new(MaxInputTokens: stableCase ? 18000 : 16000)) { EvidenceAsOf = currentAt };
        var error = await Record.ExceptionAsync(() => new InvestigationEngine(gateway, Options.Create(new AiOptions())).ExecuteAsync([alarm, point],
            (_, _, _) => Task.FromResult(new InvestigationToolResult(toolEvidence, [])), _ => Task.CompletedTask,
            budget, CancellationToken.None));
        Assert.True(error == null, string.Join("\n", budget.Diagnostics.Select(x => x.GetRawText())));

        Assert.Equal(2, gateway.Requests.Count);
        using var input = JsonDocument.Parse(gateway.Requests[^1].Messages.Single(x => x.Role == LlmRole.User).Content!);
        var entries = input.RootElement.GetProperty("evidence").EnumerateArray().ToArray();
        Assert.True(input.RootElement.GetProperty("omittedEvidenceCount").GetInt32() > 0);
        JsonElement Entry(string id) => Assert.Single(entries, x => x.GetProperty("id").GetString() == id);
        string?[] Facts(JsonElement item) => item.GetProperty("facts").EnumerateArray().Select(x => x.GetString()).ToArray();
        var recovery = entries.Where(x => x.GetProperty("kind").GetString() == sample.Kind).ToArray();
        string[] expected = recovered ? [.. alarm.Facts, .. sample.Facts] : alarm.Facts;
        Assert.Equal(expected, Facts(Entry(alarm.Id)).Concat(recovery.SelectMany(Facts)));
        Assert.Equal(recovered, Entry(alarm.Id).TryGetProperty("recordedRecoveryAt", out var savedRecovery));
        if (recovered)
        {
            Assert.Equal(recoveryAt, savedRecovery.GetDateTimeOffset());
        }
        var snapshot = Entry(point.Id).GetProperty("point");
        Assert.Equal(trust, snapshot.GetProperty("currentTrust").GetString());
        Assert.Equal(currentAnomaly, snapshot.GetProperty("currentAnomaly").GetString());
        var health = snapshot.GetProperty("health");
        Assert.Equal(sourceState, health.GetProperty("state").GetString());
        Assert.True(health.GetProperty("isCurrent").GetBoolean());
        var observation = snapshot.GetProperty("observation");
        Assert.Equal(value, observation.GetProperty("value").GetDouble());
        Assert.Equal("Good", observation.GetProperty("quality").GetString());
        Assert.Equal(effectiveAt, observation.GetProperty("effectiveAt").GetDateTimeOffset());
        Assert.Equal(receivedAt, observation.GetProperty("receivedAt").GetDateTimeOffset());
        if (stableCase)
        {
            var segment = Entry(stableTrend.Id).GetProperty("trend").GetProperty("latestSegment");
            Assert.Equal(trendFrom, segment.GetProperty("from").GetDateTimeOffset());
            Assert.Equal(effectiveAt, segment.GetProperty("to").GetDateTimeOffset());
            Assert.Equal(value, segment.GetProperty("min").GetDouble());
            Assert.Equal(value, segment.GetProperty("max").GetDouble());
            Assert.Equal(3, segment.GetProperty("sampleCount").GetInt32());
            Assert.Equal(spansRecovery, segment.TryGetProperty("spansRecoveryRef", out var recoveryRef));
            if (spansRecovery)
            {
                Assert.Equal(alarm.Id, recoveryRef.GetString());
            }
        }
        if (recovered)
        {
            var excerpt = Assert.Single(recovery);
            Assert.Equal(sample.Id, excerpt.GetProperty("id").GetString());
            Assert.Equal("Partial", excerpt.GetProperty("state").GetProperty("availability").GetString());
            Assert.Equal(Entry(point.Id).GetProperty("subjectRef").GetString(), excerpt.GetProperty("subjectRef").GetString());
        }
        else
        {
            Assert.Empty(recovery);
        }
    }

    private sealed class RecordingScript(IEnumerable<LlmCompletion> responses) : ILlmGateway
    {
        private readonly ScriptedLlmGateway script = new(responses);

        public List<LlmRequest> Requests { get; } = [];

        public Task<LlmCompletion> CompleteAsync(LlmRequest request, LlmBudget budget, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return script.CompleteAsync(request, budget, cancellationToken);
        }
    }

    [Fact]
    public async Task ForbiddenWritesAreRejectedBeforeCallingTheTool()
    {
        using var budget = new LlmBudget(new(MaxInputTokens: 32000, MaxOutputTokens: 6000));
        var gateway = new ScriptedLlmGateway([new(null, [new("attack", "opcua_write", "{}")], "fixture", new(100, 20))]);
        var called = false;
        var error = await Assert.ThrowsAsync<LlmException>(() => new InvestigationEngine(gateway, Options.Create(new AiOptions())).ExecuteAsync(Evidence,
            (_, _, _) =>
            {
                called = true;
                throw new InvalidOperationException();
            }, _ => Task.CompletedTask, budget, CancellationToken.None));
        Assert.Equal(LlmFailure.InvalidRequest, error.Failure);
        Assert.False(called);
    }

    [Fact]
    public void TwelveFindingsAndTwelveEvidenceRefsAreAcceptedWhileThirteenReportArrayMaxItems()
    {
        var extraEvidence = Enumerable.Range(1, 12).Select(i => new InvestigationEvidence(
            $"X{i}", "PointStatus", $"Point {i}", [$"Sample {i}."], "h", DateTimeOffset.UtcNow, Point,
            PointStatus: new()
            {
                PointId = Point,
                CurrentTrust = "Trusted",
                CurrentAnomaly = "Present"
            })).ToArray();
        InvestigationEvidence[] ledger = [Evidence[0], .. extraEvidence];
        var refs12 = extraEvidence.Select(x => x.Id).ToArray();
        var baseFinding = new InvestigationFinding("F1", [Point.ToString()], "AlarmEvent", "MeasurementChain",
            "AnomalySupported", "Scoped observation.", refs12);
        var findings12 = Enumerable.Range(1, 12).Select(i => baseFinding with
        {
            Id = $"F{i}"
        }).ToArray();
        var valid12 = Valid(Point.ToString(), "X1") with
        {
            Findings = findings12
        };
        var accepted = InvestigationAdviceContract.ParseAndValidate(InvestigationAdviceContract.Serialize(valid12), ledger);
        Assert.Equal(12, accepted.Findings.Length);
        Assert.Equal(12, accepted.Findings[0].EvidenceRefs.Length);

        var findings13 = Enumerable.Range(1, 13).Select(i => baseFinding with
        {
            Id = $"F{i}"
        }).ToArray();
        var tooManyFindings = Assert.Throws<LlmException>(() =>
            InvestigationAdviceContract.ParseAndValidate(InvestigationAdviceContract.Serialize(valid12 with
            {
                Findings = findings13
            }), ledger));
        Assert.Equal("advice-shape", tooManyFindings.ValidationRule);
        Assert.Equal("array-max-items", tooManyFindings.ValidationDetails!.Branch);
        Assert.Equal("$.findings", tooManyFindings.ValidationDetails.Path);

        var extra13 = new InvestigationEvidence("X13", "PointStatus", "Point 13", ["Sample 13."], "h", DateTimeOffset.UtcNow, Point,
            PointStatus: new()
            {
                PointId = Point,
                CurrentTrust = "Trusted",
                CurrentAnomaly = "Present"
            });
        var refs13 = refs12.Append("X13").ToArray();
        var tooManyRefs = Assert.Throws<LlmException>(() =>
            InvestigationAdviceContract.ParseAndValidate(InvestigationAdviceContract.Serialize(valid12 with
            {
                Findings = [baseFinding with { EvidenceRefs = refs13 }]
            }), [.. ledger, extra13]));
        Assert.Equal("advice-shape", tooManyRefs.ValidationRule);
        Assert.Equal("array-max-items", tooManyRefs.ValidationDetails!.Branch);
        Assert.Equal("$.findings[0].evidenceRefs", tooManyRefs.ValidationDetails.Path);
    }

    [Fact]
    public void ProviderSchemasNeverAttachSiblingKeywordsToRefNodes()
    {
        static void AssertNoRefSiblings(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                if (obj.ContainsKey("$ref"))
                {
                    Assert.Single(obj);
                }
                foreach (var child in obj)
                {
                    AssertNoRefSiblings(child.Value);
                }
            }
            else if (node is JsonArray array)
            {
                foreach (var item in array)
                {
                    AssertNoRefSiblings(item);
                }
            }
        }

        var full = InvestigationAdviceContract.ForModel(Evidence);
        var compact = InvestigationAdviceContract.CompactFrameSchema(full);
        AssertNoRefSiblings(JsonNode.Parse(full.Schema.GetRawText()));
        AssertNoRefSiblings(JsonNode.Parse(compact.Schema.GetRawText()));
    }

    [Fact]
    public async Task TightBudgetEnglishProjectionUsesEnglishExcerptNotice()
    {
        var point2 = Guid.NewGuid();
        var alarmTime = new DateTimeOffset(2026, 10, 5, 0, 0, 0, TimeSpan.Zero);
        var bigPadding = new string('x', 5200);
        var evidence = new InvestigationEvidence[]
        {
            Evidence[0],
            Evidence[1],
            new("T1", "EventDerivedTrend", "Event trend", [], "ht1", alarmTime, Point,
                DerivedTrend: new(InvestigationTrendPolicy.Version, Point, "VIB", "mm/s", Evidence[0].ResourceId, "Event",
                    alarmTime.AddMinutes(-2), alarmTime, alarmTime, alarmTime, [], [], [], null, [], [bigPadding])),
            new("T2", "CurrentDerivedTrend", "Current trend", [], "ht2", alarmTime, point2,
                DerivedTrend: new(InvestigationTrendPolicy.Version, point2, "FLOW", "m3/h", Evidence[0].ResourceId, "Current",
                    alarmTime.AddMinutes(-2), alarmTime, alarmTime, alarmTime, [], [], [], null, [], ["ok"])),
            new("D-en", "Document", "SOP · Version 1 · Section 1 · Page 1",
                ["Section 1 Inspect bearing seal: " + new string('B', 4000) + " TAIL"], "hd", alarmTime, Guid.NewGuid())
        };
        var alias = new InvestigationModelSubjects(evidence).AliasFor(Point)!;
        var gateway = new RecordingScript([new(InvestigationAdviceContract.Serialize(Valid(alias)), [], "fixture", new(100, 50))]);
        using var budget = new LlmBudget(new(MaxInputTokens: 16000));
        await new InvestigationEngine(gateway, Options.Create(new AiOptions())).ExecuteAsync(
            evidence,
            (_, _, _) => throw new InvalidOperationException(),
            _ => Task.CompletedTask,
            budget,
            CancellationToken.None,
            language: "en");

        using var input = JsonDocument.Parse(gateway.Requests.Single().Messages.Single(x => x.Role == LlmRole.User).Content!);
        var docItem = Assert.Single(input.RootElement.GetProperty("evidence").EnumerateArray(), x => x.GetProperty("id").GetString() == "D-en");
        var fact = Assert.Single(docItem.GetProperty("facts").EnumerateArray()).GetString()!;
        Assert.Contains("Section 1 Inspect bearing seal", fact, StringComparison.Ordinal);
        Assert.Contains("expand citation for full paragraph", fact, StringComparison.Ordinal);
        Assert.DoesNotContain("完整段落", fact, StringComparison.Ordinal);
    }
}
