using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using PlantOps.AI;
using PlantOps.Application.AI;
using Xunit;

namespace PlantOps.Tests;

public sealed class AiGatewayTests
{
    private const string Secret = "unit-test-private-key";
    private const string Hello = """{"model":"gpt-6.1-sol","choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"Hello."}}],"usage":{"prompt_tokens":20,"completion_tokens":3}}""";
    private static readonly LlmRequest Request = new([new(LlmRole.System, "Read only."), new(LlmRole.User, "Say hello.")]);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResponseEndedBeforeHeadersKeepsUnknownUsageAndNeverRetriesWhenDisabled(bool stream)
    {
        using var handler = new Handler((_, _) => throw new HttpRequestException(HttpRequestError.ResponseEnded, "Synthetic pre-header close"));
        using var client = new HttpClient(handler);
        using var budget = new LlmBudget();
        var options = new AiOptions { Provider = "OpenAiCompatible", ApiKey = Secret, MaxRetries = 0, StreamResponses = stream };
        var error = await Assert.ThrowsAsync<LlmException>(() => Gateway(client, options).CompleteAsync(Request, budget));
        Assert.Equal(LlmFailure.Unavailable, error.Failure);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(1, budget.UnknownUsageAttempts);
        Assert.Equal(0, budget.ReportedUsageAttempts);
        Assert.True(budget.UnknownInputReservation > 0);
        var trace = Assert.Single(budget.Diagnostics, x => x.GetProperty("stage").GetString() == "response-headers");
        Assert.Equal("TransportFailed", trace.GetProperty("outcome").GetString());
        Assert.Equal("ResponseEnded", trace.GetProperty("details").GetProperty("error").GetString());
        Assert.DoesNotContain(budget.Diagnostics, x => x.GetProperty("stage").GetString() == "stream");
    }

    [Theory]
    [InlineData("length", LlmFailure.Truncated)]
    [InlineData("content_filter", LlmFailure.Refused)]
    public async Task FailedAnswerStillPreservesReportedUsage(string finish, LlmFailure failure)
    {
        using var handler = new Handler((_, _) => Task.FromResult(Response(Hello.Replace("\"stop\"", "\"" + finish + "\"", StringComparison.Ordinal))));
        using var client = new HttpClient(handler);
        using var budget = new LlmBudget();
        var exception = await Assert.ThrowsAsync<LlmException>(() => Gateway(client).CompleteAsync(Request, budget));
        Assert.Equal(failure, exception.Failure);
        Assert.Equal(new LlmUsage(20, 3), exception.Usage);
        Assert.Equal(20, budget.ActualInputTokens);
        Assert.Equal(3, budget.ActualOutputTokens);
        Assert.Equal(0, budget.UnknownUsageAttempts);
        Assert.Equal(0, budget.UnknownInputReservation);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task LegacyRunRecordMatchesExactRequestAndCheckpointsUnknownReservationBeforeDispatch(bool serverFacts, bool stream)
    {
        using var budget = new LlmBudget();
        var options = new AiOptions { Provider = "OpenAiCompatible", ApiKey = Secret, ServerRenderedFacts = serverFacts, StreamResponses = stream, MaxRetries = 0 };
        var checkpointed = false;
        budget.CheckpointAsync = _ =>
        {
            checkpointed = budget.Attempts == 1 && budget.UnknownUsageAttempts == 1 && budget.UnknownInputReservation > 0;
            return Task.CompletedTask;
        };
        using var handler = new Handler(async (request, ct) =>
        {
            Assert.True(checkpointed);
            var snapshot = Assert.Single(budget.Requests);
            var body = await request.Content!.ReadAsByteArrayAsync(ct);
            Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(body)), snapshot.GetProperty("requestSha256").GetString());
            Assert.Equal(serverFacts, snapshot.GetProperty("serverRenderedFacts").GetBoolean());
            Assert.Equal(stream, snapshot.GetProperty("streamResponses").GetBoolean());
            Assert.DoesNotContain(Secret, snapshot.GetRawText(), StringComparison.Ordinal);
            return new HttpResponseMessage(HttpStatusCode.BadGateway);
        });
        using var client = new HttpClient(handler);
        var engine = new LegacyInvestigationEngine(Gateway(client, options), Options.Create(options));
        var evidence = new InvestigationEvidence("E1", "Alarm", "告警", ["历史触发值为 12 mm/s。"], new string('a', 64), DateTimeOffset.UtcNow, Guid.NewGuid());
        var exception = await Assert.ThrowsAsync<LlmException>(() => engine.ExecuteAsync([evidence],
            (_, _, _) => throw new InvalidOperationException(), _ => Task.CompletedTask, budget, CancellationToken.None));
        Assert.Equal(LlmFailure.Unavailable, exception.Failure);
        Assert.Equal(1, budget.UnknownUsageAttempts);
        Assert.Equal(0, budget.ReportedUsageAttempts);
    }

    [Fact]
    public async Task ChineseMachineJsonIsCompactAndRoundTripsUntrustedText()
    {
        const string text = "振动证据 <script>不执行</script> \"引用\" \\ 路径";
        using var handler = new Handler(async (request, ct) =>
        {
            var raw = await request.Content!.ReadAsStringAsync(ct);
            Assert.Contains("振动证据", raw, StringComparison.Ordinal);
            Assert.DoesNotContain("\\u632F", raw, StringComparison.OrdinalIgnoreCase);
            using var body = JsonDocument.Parse(raw);
            Assert.Equal(text, body.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
            return Response(Hello);
        });
        using var client = new HttpClient(handler);
        using var budget = new LlmBudget();
        await Gateway(client).CompleteAsync(new([new(LlmRole.User, text)]), budget);
        Assert.Equal(20, budget.ReservedInputTokens);
        Assert.Equal(3, budget.ReservedOutputTokens);
    }

    [Fact]
    public async Task LegacyInvestigationToolThenAnswerFitsOriginalBudgetWithReportedUsage()
    {
        const string fact = "已结束分钟的最小值为 4 mm/s，最大值为 12.6 mm/s，可信样本数为 36；仅代表已入库观测。";
        var evidence = Enumerable.Range(1, 5).Select(i => new InvestigationEvidence("E" + i, i == 1 ? "Trend" : "Document",
            "授权证据", [i == 1 ? fact : string.Concat(Enumerable.Repeat("振动检查必须由维护人员结合授权规程核实。", 6))],
            new string('a', 64), new DateTimeOffset(2026, 10, 12, 0, 0, 0, TimeSpan.Zero), Guid.NewGuid())).ToArray();
        var answer = InvestigationContract.Serialize(new("1", LegacyInvestigationEngine.SafeSummary, [new(fact, ["E1"])], [], [], [], [], ["E1"]));
        var calls = 0;
        using var handler = new Handler(async (request, ct) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            if (++calls == 1)
            {
                Assert.Equal(2000, body.RootElement.GetProperty("max_completion_tokens").GetInt32());
                return Response("""{"model":"gpt-6.1-sol","choices":[{"finish_reason":"tool_calls","message":{"role":"assistant","content":null,"tool_calls":[{"id":"trend","type":"function","function":{"name":"get_recent_measurements","arguments":"{}"}}]}}],"usage":{"prompt_tokens":8036,"completion_tokens":15}}""");
            }
            Assert.Equal(2, calls);
            Assert.Equal(1985, body.RootElement.GetProperty("max_completion_tokens").GetInt32());
            var reply = body.RootElement.GetProperty("messages").EnumerateArray().Single(x => x.GetProperty("role").GetString() == "tool");
            using var content = JsonDocument.Parse(reply.GetProperty("content").GetString()!);
            Assert.Empty(content.RootElement.GetProperty("evidence").EnumerateArray());
            Assert.Equal("E1", content.RootElement.GetProperty("existingEvidenceIds")[0].GetString());
            return Response(JsonSerializer.Serialize(new
            {
                model = "gpt-6.1-sol",
                choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content = answer } } },
                usage = new
                {
                    prompt_tokens = 5200,
                    completion_tokens = 80
                }
            }));
        });
        using var client = new HttpClient(handler);
        using var budget = new LlmBudget();
        budget.RecordToolCalls(5);
        var result = await new LegacyInvestigationEngine(Gateway(client), Options.Create(new AiOptions { Provider = "OpenAiCompatible" }))
            .ExecuteAsync(evidence, (_, _, _) => Task.FromResult(new InvestigationToolResult([evidence[0]], [])),
                _ => Task.CompletedTask, budget, CancellationToken.None);
        Assert.Equal(2, handler.Calls);
        Assert.Equal(13236, budget.ReservedInputTokens);
        Assert.Equal(95, budget.ReservedOutputTokens);
        Assert.Equal(6, budget.ToolCalls);
        Assert.False(result.Simulated);
        Assert.Equal(fact, Assert.Single(LegacyInvestigationEngine.ValidateFacts(result.ResultJson, evidence).Observations).Text);
    }

    [Theory]
    [InlineData(2000, 1775, true)]
    [InlineData(2000, 2000, true)]
    [InlineData(2000, 2001, false)]
    [InlineData(900, 900, true)]
    [InlineData(900, 901, false)]
    [InlineData(6000, 1775, true)]
    [InlineData(6000, 4500, true)]
    [InlineData(6000, 6000, true)]
    [InlineData(6000, 6001, false)]
    public async Task LegacyInvestigationUsesRemainingRunAllowanceAndStillRejectsReportedExcess(int limit, int reported, bool accepted)
    {
        const string fact = "历史告警触发值为 12.6 mm/s。";
        var evidence = new InvestigationEvidence("E1", "Alarm", "历史快照", [fact], new string('a', 64), DateTimeOffset.UtcNow, Guid.NewGuid());
        var answer = InvestigationContract.Serialize(new("1", LegacyInvestigationEngine.SafeSummary, [new(fact, ["E1"])], [], [], [], [], ["E1"]));
        using var handler = new Handler(async (request, ct) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal(limit, body.RootElement.GetProperty("max_completion_tokens").GetInt32());
            return Response(JsonSerializer.Serialize(new
            {
                model = "gpt-6.1-sol",
                choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content = answer } } },
                usage = new
                {
                    prompt_tokens = 7977,
                    completion_tokens = reported
                }
            }));
        });
        using var client = new HttpClient(handler);
        using var budget = new LlmBudget(new(MaxOutputTokens: limit));
        var engine = new LegacyInvestigationEngine(Gateway(client), Options.Create(new AiOptions { Provider = "OpenAiCompatible" }));
        Task<InvestigationExecutionResult> Execute() => engine.ExecuteAsync([evidence], (_, _, _) => throw new InvalidOperationException(),
            _ => Task.CompletedTask, budget, CancellationToken.None);
        if (accepted)
        {
            Assert.NotNull((await Execute()).ResultJson);
        }
        else
        {
            Assert.Equal(LlmFailure.BudgetExceeded, (await Assert.ThrowsAsync<LlmException>(Execute)).Failure);
        }
        Assert.Equal(1, handler.Calls);
        Assert.Equal(1, budget.ModelRounds);
        Assert.Equal(7977, budget.ReservedInputTokens);
        Assert.Equal(reported, budget.ReservedOutputTokens);
    }

    [Fact]
    public async Task SendsCorrectEndpointAuthorizationAndBoundedNonStreamingRequest()
    {
        using var handler = new Handler(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://zzone.cc.cd/v1/chat/completions", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.Equal(Secret, request.Headers.Authorization.Parameter);
            Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
            using var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
            Assert.Equal("gpt-6.2-sol", body.RootElement.GetProperty("model").GetString());
            Assert.False(body.RootElement.GetProperty("stream").GetBoolean());
            Assert.Equal(500, body.RootElement.GetProperty("max_completion_tokens").GetInt32());
            Assert.Equal("low", body.RootElement.GetProperty("reasoning_effort").GetString());
            Assert.False(body.RootElement.TryGetProperty("api_key", out _));
            Assert.Equal("system", body.RootElement.GetProperty("messages")[0].GetProperty("role").GetString());
            return Response(Hello);
        });
        using var client = new HttpClient(handler);
        using var budget = new LlmBudget();
        var completion = await Gateway(client).CompleteAsync(Request, budget);
        Assert.Equal("Hello.", completion.Content);
        Assert.Equal(new LlmUsage(20, 3), completion.Usage);
        Assert.Equal(1, budget.Attempts);
    }

    [Theory]
    [InlineData(401, LlmFailure.Unauthorized)]
    [InlineData(403, LlmFailure.Unauthorized)]
    [InlineData(400, LlmFailure.UnsupportedRequest)]
    [InlineData(404, LlmFailure.UnsupportedRequest)]
    [InlineData(422, LlmFailure.UnsupportedRequest)]
    [InlineData(429, LlmFailure.RateLimited)]
    [InlineData(503, LlmFailure.Unavailable)]
    [InlineData(302, LlmFailure.InvalidResponse)]
    public async Task FailureDoesNotExposeProviderBodyOrCredential(int status, LlmFailure failure)
    {
        using var handler = new Handler((_, _) => Task.FromResult(Response($"SQL and credential {Secret}", (HttpStatusCode)status)));
        using var client = new HttpClient(handler);
        using var budget = new LlmBudget();
        var exception = await Assert.ThrowsAsync<LlmException>(() => Gateway(client).CompleteAsync(Request, budget));
        Assert.Equal(failure, exception.Failure);
        Assert.DoesNotContain(Secret, exception.ToString());
        Assert.Null(exception.InnerException);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task ExplicitHttpErrorReleasesReservationSoFullBudgetRetrySucceeds()
    {
        var count = 0;
        var delays = new List<TimeSpan>();
        using var handler = new Handler((_, _) => Task.FromResult(++count == 1 ? Response("secret response", HttpStatusCode.BadGateway) : Response(Hello)));
        using var client = new HttpClient(handler);
        using var budget = new LlmBudget(new(MaxOutputTokens: 6000));
        var gateway = new OpenAiCompatibleGateway(client, Options.Create(new AiOptions
        {
            Provider = "OpenAiCompatible",
            ApiKey = Secret,
            MaxRetries = 1
        }), delay: (duration, _) =>
        {
            delays.Add(duration);
            return Task.CompletedTask;
        });
        await gateway.CompleteAsync(Request with
        {
            MaxOutputTokens = 6000
        }, budget);
        Assert.Equal(2, handler.Calls);
        Assert.Equal(2, budget.Attempts);
        Assert.Equal(1, budget.ModelRounds);
        Assert.Equal(1, budget.UnknownUsageAttempts);
        Assert.Equal(1, budget.ReportedUsageAttempts);
        Assert.Equal(0, budget.UnknownOutputReservation);
        Assert.Equal(3, budget.ReservedOutputTokens);
        Assert.Equal([TimeSpan.FromSeconds(1)], delays);
        Assert.Contains(budget.Diagnostics, x => x.GetProperty("stage").GetString() == "response-headers"
            && x.GetProperty("outcome").GetString() == "Received"
            && x.GetProperty("details").GetProperty("httpStatus").GetInt32() == 502);
        Assert.Contains(budget.Diagnostics, x => x.GetProperty("stage").GetString() == "response-headers"
            && x.GetProperty("outcome").GetString() == "RetryScheduled");
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, LlmFailure.Unavailable)]
    [InlineData(HttpStatusCode.TooManyRequests, LlmFailure.RateLimited)]
    public async Task RepeatedHttpErrorReturnsOriginalFailureAndRespectsRetryAfter(HttpStatusCode status, LlmFailure failure)
    {
        var delays = new List<TimeSpan>();
        using var handler = new Handler((_, _) =>
        {
            var response = Response("busy", status);
            if (status == HttpStatusCode.TooManyRequests)
            {
                response.Headers.RetryAfter = new(TimeSpan.FromSeconds(3));
            }
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);
        using var budget = new LlmBudget(new(MaxOutputTokens: 500));
        var gateway = new OpenAiCompatibleGateway(client, Options.Create(new AiOptions
        {
            Provider = "OpenAiCompatible",
            ApiKey = Secret,
            MaxRetries = 2
        }), delay: (duration, _) =>
        {
            delays.Add(duration);
            return Task.CompletedTask;
        });
        var exception = await Assert.ThrowsAsync<LlmException>(() => gateway.CompleteAsync(Request, budget));
        Assert.Equal(failure, exception.Failure);
        Assert.Equal(3, handler.Calls);
        Assert.Equal(3, budget.Attempts);
        Assert.Equal(3, budget.UnknownUsageAttempts);
        Assert.Equal(0, budget.ReservedOutputTokens);
        Assert.Equal(
            status == HttpStatusCode.TooManyRequests
                ? [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3)]
                : [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)],
            delays);
    }

    [Fact]
    public async Task ExternalLedgerCapStillBlocksRetryAfterHttpError()
    {
        var temp = Path.Combine(Path.GetTempPath(), "plantops-ledger-retry-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            await File.WriteAllTextAsync(temp, "{\"kind\":\"authorization\",\"limit\":1}\n", Encoding.UTF8);
            using var ledgerScope = ExternalRequestLedger.ScopeForTest(temp);
            using var handler = new Handler((_, _) => Task.FromResult(Response("busy", HttpStatusCode.BadGateway)));
            using var client = new HttpClient(handler);
            using var budget = new LlmBudget();
            var gateway = new OpenAiCompatibleGateway(client, Options.Create(new AiOptions
            {
                Provider = "OpenAiCompatible",
                ApiKey = Secret,
                MaxRetries = 1
            }), delay: (_, _) => Task.CompletedTask);
            var exception = await Assert.ThrowsAsync<LlmException>(() => gateway.CompleteAsync(Request, budget));
            Assert.Equal(LlmFailure.BudgetExceeded, exception.Failure);
            Assert.Equal(1, handler.Calls);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransportFailureWithFullOutputReservationRemainsUnavailable(bool ioFailure)
    {
        using var handler = new Handler((_, _) =>
        {
            if (ioFailure)
            {
                throw new IOException("private transport error");
            }
            throw new HttpRequestException(HttpRequestError.NameResolutionError, "private DNS error");
        });
        using var client = new HttpClient(handler);
        using var budget = new LlmBudget(new(MaxOutputTokens: 6000));
        var exception = await Assert.ThrowsAsync<LlmException>(() => Gateway(client,
            new()
            {
                Provider = "OpenAiCompatible",
                ApiKey = Secret,
                MaxRetries = 1
            })
            .CompleteAsync(Request with
            {
                MaxOutputTokens = 6000
            }, budget));
        Assert.Equal(LlmFailure.Unavailable, exception.Failure);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(1, budget.Attempts);
        Assert.Equal(6000, budget.ReservedOutputTokens);
        Assert.DoesNotContain("private", exception.ToString());
        Assert.Null(exception.InnerException);
    }

    [Fact]
    public async Task CallerCancellationReachesNetworkWithoutBeingReportedAsProviderTimeout()
    {
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new Handler(async (_, ct) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return Response(Hello);
        });
        using var client = new HttpClient(handler);
        using var budget = new LlmBudget();
        var call = Gateway(client).CompleteAsync(Request, budget, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task RequestTimeoutIsSanitizedAndDoesNotRetry()
    {
        using var handler = new Handler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Response(Hello);
        });
        using var client = new HttpClient(handler);
        using var budget = new LlmBudget();
        var exception = await Assert.ThrowsAsync<LlmException>(() => Gateway(client,
            new()
            {
                Provider = "OpenAiCompatible",
                ApiKey = Secret,
                RequestTimeoutSeconds = 1
            }).CompleteAsync(Request, budget));
        Assert.Equal(LlmFailure.Timeout, exception.Failure);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(30, true)]
    [InlineData(55, true)]
    [InlineData(60, true)]
    [InlineData(0, false)]
    [InlineData(120, true)]
    [InlineData(180, true)]
    [InlineData(181, false)]
    public void RequestDeadlineCannotExceedRunMaximum(int seconds, bool valid)
    {
        var options = new AiOptions { Provider = "OpenAiCompatible", ApiKey = Secret, RequestTimeoutSeconds = seconds };
        if (valid)
        {
            Assert.NotNull(options.ValidateEndpoint());
        }
        else
        {
            Assert.Equal(LlmFailure.InvalidConfiguration, Assert.Throws<LlmException>(() => options.ValidateEndpoint()).Failure);
        }
    }

    [Theory]
    [InlineData(600, true)]
    [InlineData(601, false)]
    public void ExtendedRunDeadlineRemainsBounded(int seconds, bool valid)
    {
        var options = new AiOptions { Provider = "OpenAiCompatible", ApiKey = Secret, RunTimeoutSeconds = seconds };
        if (valid)
        {
            Assert.NotNull(options.ValidateEndpoint());
        }
        else
        {
            Assert.Equal(LlmFailure.InvalidConfiguration, Assert.Throws<LlmException>(() => options.ValidateEndpoint()).Failure);
        }
    }

    [Theory]
    [InlineData("http://public.example/v1")]
    [InlineData("https://user:password@example.com/v1")]
    [InlineData("https://example.com/v1?key=secret")]
    [InlineData("https://example.com/v1#secret")]
    [InlineData("https://example.com/v1/chat/completions")]
    [InlineData("file:///tmp/model")]
    public void RejectsUnsafeOrAmbiguousServerConfiguration(string endpoint)
    {
        var options = new AiOptions { Provider = "OpenAiCompatible", ApiKey = Secret, BaseUrl = endpoint };
        Assert.Equal(LlmFailure.InvalidConfiguration, Assert.Throws<LlmException>(() => options.ValidateEndpoint()).Failure);
    }

    [Fact]
    public async Task MissingKeyDoesNotContactNetworkOrBecomeFake()
    {
        using var handler = new Handler((_, _) => throw new InvalidOperationException("Must not send."));
        using var client = new HttpClient(handler);
        using var budget = new LlmBudget();
        var exception = await Assert.ThrowsAsync<LlmException>(() => Gateway(client,
            new()
            {
                Provider = "OpenAiCompatible"
            }).CompleteAsync(Request, budget));
        Assert.Equal(LlmFailure.NotConfigured, exception.Failure);
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("not json", LlmFailure.InvalidResponse)]
    [InlineData("{}", LlmFailure.InvalidResponse)]
    [InlineData("{\"choices\":[]}", LlmFailure.InvalidResponse)]
    [InlineData("{\"choices\":[{\"finish_reason\":\"length\"}]}", LlmFailure.Truncated)]
    [InlineData("{\"choices\":[{\"finish_reason\":\"content_filter\"}]}", LlmFailure.Refused)]
    [InlineData("{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"refusal\":\"cannot\"}}]}", LlmFailure.Refused)]
    public async Task MalformedRefusedAndTruncatedResponsesFailExplicitly(string response, LlmFailure failure)
    {
        using var handler = new Handler((_, _) => Task.FromResult(Response(response)));
        using var client = new HttpClient(handler);
        using var budget = new LlmBudget();
        Assert.Equal(failure, (await Assert.ThrowsAsync<LlmException>(() => Gateway(client).CompleteAsync(Request, budget))).Failure);
    }

    [Fact]
    public async Task OversizedResponseIsRejected()
    {
        using var handler = new Handler((_, _) => Task.FromResult(Response(new string('x', 2048))));
        using var client = new HttpClient(handler);
        using var budget = new LlmBudget();
        Assert.Equal(LlmFailure.InvalidResponse, (await Assert.ThrowsAsync<LlmException>(() => Gateway(client,
            new()
            {
                Provider = "OpenAiCompatible",
                ApiKey = Secret,
                MaxResponseBytes = 1024
            }).CompleteAsync(Request, budget))).Failure);
    }

    [Fact]
    public async Task UsageMissingIsUnknownAndReportedOverBudgetIsRejected()
    {
        var response = Hello.Replace(",\"usage\":{\"prompt_tokens\":20,\"completion_tokens\":3}", string.Empty, StringComparison.Ordinal);
        using var handler = new Handler((_, _) => Task.FromResult(Response(response)));
        using var client = new HttpClient(handler);
        using var budget = new LlmBudget();
        Assert.Null((await Gateway(client).CompleteAsync(Request, budget)).Usage);
        response = Hello.Replace("\"completion_tokens\":3", "\"completion_tokens\":501", StringComparison.Ordinal);
        Assert.Equal(LlmFailure.BudgetExceeded, (await Assert.ThrowsAsync<LlmException>(() => Gateway(client).CompleteAsync(Request, budget))).Failure);
    }

    [Fact]
    public async Task InvalidToolResultConversationCannotBeSent()
    {
        using var handler = new Handler((_, _) => throw new InvalidOperationException("Must not send."));
        using var client = new HttpClient(handler);
        using var budget = new LlmBudget();
        var request = new LlmRequest([new(LlmRole.Tool, "secret", ToolCallId: "unknown-call")]);
        Assert.Equal(LlmFailure.InvalidRequest, (await Assert.ThrowsAsync<LlmException>(() => Gateway(client).CompleteAsync(request, budget))).Failure);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task ModelCannotCallToolsThatWereNotSupplied()
    {
        const string response = """{"model":"model","choices":[{"finish_reason":"tool_calls","message":{"role":"assistant","content":null,"tool_calls":[{"id":"call_1","type":"function","function":{"name":"delete_asset","arguments":"{}"}}]}}]}""";
        using var handler = new Handler((_, _) => Task.FromResult(Response(response)));
        using var client = new HttpClient(handler);
        using var budget = new LlmBudget();
        Assert.Equal(LlmFailure.InvalidResponse, (await Assert.ThrowsAsync<LlmException>(() => Gateway(client).CompleteAsync(Request, budget))).Failure);
        Assert.Equal(0, budget.ToolCalls);
    }

    [Fact]
    public async Task DefaultRegistrationIsOfflineAndFakeCannotClaimRealVerification()
    {
        using var provider = new ServiceCollection().AddLogging().AddPlantOpsAi(new ConfigurationBuilder().Build()).BuildServiceProvider();
        Assert.IsType<FakeLlmGateway>(provider.GetRequiredService<ILlmGateway>());
        var report = await ProviderProbe.RunAsync(ProviderProbe.CreateFake(), new AiOptions(), true);
        Assert.True(report.ChecksPassed);
        Assert.True(report.Simulated);
        Assert.False(report.RealProviderVerified);
        Assert.Equal(4, report.Rounds);
        Assert.Equal(1, report.ToolCalls);
        Assert.Null(report.ReportedInputTokens);
        Assert.Null(report.EstimatedCost);
        Assert.Equal(4, report.Checks.Length);
        Assert.Equal(3, report.CaseBudgets.Length);
        Assert.All(report.CaseBudgets, item => Assert.InRange(item.ReservedInputTokens, 1, 16000));
    }

    [Fact]
    public async Task MissingModelCredentialDoesNotBreakBusinessLiveness()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AI:Provider"] = "OpenAiCompatible",
                ["AI:ApiKey"] = string.Empty,
                ["AI:BaseUrl"] = "https://unavailable.invalid/v1"
            }));
        });
        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().GetAsync("/health/live")).StatusCode);
    }

    [Fact]
    public async Task HttpProtocolRoundTripPreservesToolResultsAndStrictInvestigationSchema()
    {
        var step = 0;
        using var handler = new Handler(async (request, ct) =>
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var body = json.RootElement;
            switch (step++)
            {
                case 0:
                    return Response(Hello);
                case 1:
                    Assert.Equal("get_asset_details", body.GetProperty("tool_choice").GetProperty("function").GetProperty("name").GetString());
                    var function = body.GetProperty("tools")[0].GetProperty("function");
                    Assert.True(function.GetProperty("strict").GetBoolean());
                    Assert.False(function.GetProperty("parameters").GetProperty("additionalProperties").GetBoolean());
                    Assert.False(body.GetProperty("parallel_tool_calls").GetBoolean());
                    return Response("""{"model":"gpt-6.1-sol","choices":[{"finish_reason":"tool_calls","message":{"role":"assistant","content":null,"tool_calls":[{"id":"call_1","type":"function","function":{"name":"get_asset_details","arguments":"{\"assetId\":\"demo-p101\"}"}}]}}],"usage":{"prompt_tokens":20,"completion_tokens":20}}""");
                case 2:
                    Assert.Equal("none", body.GetProperty("tool_choice").GetString());
                    var messages = body.GetProperty("messages");
                    Assert.Equal("call_1", messages[2].GetProperty("tool_calls")[0].GetProperty("id").GetString());
                    Assert.Equal("tool", messages[3].GetProperty("role").GetString());
                    Assert.Equal("call_1", messages[3].GetProperty("tool_call_id").GetString());
                    Assert.Contains("SyntheticProbe", messages[3].GetProperty("content").GetString());
                    return Response(Hello.Replace("Hello.", "E1", StringComparison.Ordinal));
                case 3:
                    var format = body.GetProperty("response_format");
                    Assert.Equal("json_schema", format.GetProperty("type").GetString());
                    Assert.True(format.GetProperty("json_schema").GetProperty("strict").GetBoolean());
                    Assert.Equal("investigation_v2", format.GetProperty("json_schema").GetProperty("name").GetString());
                    var content = InvestigationContract.Serialize(new("1", "Synthetic protocol check.",
                        [new(ProviderProbe.ProbeObservation, ["E1"])], [], [], ["No field data."], [], ["E1"]));
                    return Response(JsonSerializer.Serialize(new
                    {
                        model = "gpt-6.1-sol",
                        choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content } } },
                        usage = new
                        {
                            prompt_tokens = 20,
                            completion_tokens = 100
                        }
                    }));
                default:
                    throw new InvalidOperationException("Unexpected extra call.");
            }
        });
        using var client = new HttpClient(handler);
        var options = new AiOptions { Provider = "OpenAiCompatible", ApiKey = Secret, MaxRetries = 0 };
        var report = await ProviderProbe.RunAsync(Gateway(client, options), options, false);
        Assert.True(report.ChecksPassed);
        Assert.Equal(4, handler.Calls);
        Assert.Equal(1, report.ToolCalls);
        Assert.Equal(80, report.ReportedInputTokens);
        Assert.Equal(126, report.ReportedOutputTokens);
        Assert.Null(report.EstimatedCost);
    }

    private static OpenAiCompatibleGateway Gateway(HttpClient client, AiOptions? options = null) =>
        new(client, Options.Create(options ?? new()
        {
            Provider = "OpenAiCompatible",
            ApiKey = Secret,
            MaxRetries = 0
        }));

    private static HttpResponseMessage Response(string text, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(text, Encoding.UTF8, "application/json")
        };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Calls
        {
            get; private set;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return send(request, cancellationToken);
        }
    }
}
