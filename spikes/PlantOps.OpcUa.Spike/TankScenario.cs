using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PlantOps.Application.AI;
using PlantOps.Application.Assets;
using PlantOps.Domain.Assets;
using PlantOps.Infrastructure.Persistence;

namespace PlantOps.OpcUa.Spike;

internal sealed class TankScenario : IProtocolScenario
{
    private readonly string variant;
    private DateTimeOffset start;
    private volatile int lowerAt = int.MaxValue;
    private volatile int comparisonAt = int.MaxValue;
    private readonly Stopwatch elapsed = new();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public ScenarioPoint[] Definitions
    {
        get;
    }

    public TankScenario(string variant)
    {
        this.variant = variant is "filling" or "missing" or "idle" ? variant : throw new ArgumentException("Unknown tank case.");
        ScenarioPoint[] points = [
            new("Tank.AutomaticLevel", "AUTO_LEVEL", "Level", "m", 5067858),
            new("Tank.InletFlow", "INLET_FLOW", "VolumeFlow", "m3/h", 5067080),
            new("Tank.OutletFlow", "OUTLET_FLOW", "VolumeFlow", "m3/h", 5067080)
        ];
        Definitions = variant == "missing" ? [.. points, new("Tank.ManualGaugeLog", "MANUAL_SPOT_LEVEL", "Level", "m", 5067858)] : points;
    }

    public ScenarioObservation Generate(int point)
    {
        if (!elapsed.IsRunning)
        {
            var now = DateTimeOffset.UtcNow;
            start = new DateTimeOffset(now.Ticks / 10 * 10, TimeSpan.Zero);
            elapsed.Start();
        }
        var second = (int)elapsed.Elapsed.TotalSeconds;
        // Advance only after the collector has recorded the common historical alarm and recovery.
        var comparison = comparisonAt;
        var spotDue = second - comparison >= 6;
        var sampleSecond = point switch
        {
            0 when variant == "missing" => Math.Min(second, comparison),
            3 => spotDue ? comparison + 6 : 0,
            _ => second
        };
        var value = point switch
        {
            0 => sampleSecond < lowerAt ? 5.20 : 5.00,
            1 => second >= comparison && variant != "idle" ? 360.0 : 0,
            2 => 0,
            3 => spotDue ? 5.06 : 5.20,
            _ => throw new ArgumentOutOfRangeException(nameof(point))
        };
        return new(Definitions[point].Identifier, sampleSecond, value, start.AddSeconds(sampleSecond), false);
    }

    public void ConfigureInvestigation(IConfigurationBuilder builder)
    {
        var real = Environment.GetEnvironmentVariable("PLANTOPS_TANK_REAL") == "1";
        if (real && !File.Exists(Environment.GetEnvironmentVariable("PLANTOPS_LLM_REQUEST_LEDGER")))
        {
            throw new InvalidOperationException("An authorization ledger is required.");
        }

        var config = new Dictionary<string, string?>();
        if (real)
        {
            foreach (var key in new[] { "BaseUrl", "ApiKey", "Model", "ReasoningEffort" })
            {
                config["AI:" + key] = Environment.GetEnvironmentVariable("AI__" + key);
            }
        }
        var retries = Environment.GetEnvironmentVariable("AI__MaxRetries");
        var stream = Environment.GetEnvironmentVariable("AI__StreamResponses");
        config["AI:Provider"] = real ? "OpenAiCompatible" : "Fake";
        config["AI:MaxRetries"] = retries is "0" or "1" or "2" ? retries : "0";
        config["AI:MaxInputTokens"] = "32000";
        config["AI:MaxOutputTokens"] = "6000";
        config["AI:StreamResponses"] = string.Equals(stream, "false", StringComparison.OrdinalIgnoreCase) ? "false" : "true";
        builder.AddInMemoryCollection(config);
    }

    public async Task<Guid> CreateAssetAsync(PlantOpsDbContext db, Guid templateId, CancellationToken ct)
    {
        var template = await db.Assets.AsNoTracking().SingleAsync(x => x.Id == templateId, ct);
        var tank = new Asset
        {
            Id = Guid.NewGuid(),
            PlantId = template.PlantId,
            LocationId = template.LocationId,
            Code = "T-01",
            AssetType = "Tank",
            Name = "计量储罐（截面积 10 m²，唯一进出口均计量，液位分辨率 0.01 m）"
        };
        db.Assets.Add(tank);
        return tank.Id;
    }

    public async Task ReviewAsync(IServiceProvider provider, string root, Guid[] ids, CancellationToken ct)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlantOpsDbContext>();
        async Task<int> AfterRecordedAsync(string state, int earliest)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(TimeSpan.FromSeconds(60));
            while (!await db.Alarms.AnyAsync(a => a.PointId == ids[0] && a.State == state, wait.Token))
            {
                await Task.Delay(250, wait.Token);
            }
            return Math.Max(earliest, (int)elapsed.Elapsed.TotalSeconds + 1);
        }
        lowerAt = await AfterRecordedAsync("Active", 12);
        comparisonAt = await AfterRecordedAsync("Recovered", 18);
        while (elapsed.Elapsed.TotalSeconds < comparisonAt + 17)
        {
            await Task.Delay(250, ct);
        }
        var rows = await db.MeasurementReadings.AsNoTracking().Where(r => ids.Contains(r.PointId))
            .OrderBy(r => r.EffectiveAt).ToArrayAsync(ct);
        var window = rows.Where(r => r.EffectiveAt >= start.AddSeconds(comparisonAt)).ToArray();
        var capturedAt = DateTimeOffset.UtcNow;
        var source = rows.FirstOrDefault()?.DataSourceId;
        var connected = await db.DataSourceHealth.AnyAsync(h => h.DataSourceId == source && h.State == "Connected", ct);
        var valid = connected && Definitions.Select((p, i) =>
        {
            var samples = window.Where(r => r.PointId == ids[i]).ToArray();
            if (samples.Length == 0 || samples.Any(r => r.Quality != "Good" || r.CanonicalUnit != p.Unit))
            {
                return false;
            }

            var age = capturedAt - samples[^1].EffectiveAt;
            return i switch
            {
                0 when variant == "missing" => age.TotalSeconds > 5 && samples[^1].NumericValue == 5,
                3 => samples.Select(r => r.SourceTimestamp).Distinct().Count() == 1 && samples[^1].NumericValue == 5.06,
                _ => samples.Length >= 8 && age.TotalSeconds < 5 && samples.All(r => r.NumericValue ==
                    (i == 0 ? 5.0 : i == 1 && variant != "idle" ? 360.0 : 0))
            };
        }).All(v => v);
        await File.WriteAllTextAsync(Path.Combine(root, "protocol.json"), JsonSerializer.Serialize(new
        {
            variant,
            start,
            comparisonAt,
            capturedAt,
            connected,
            valid,
            Definitions,
            ids,
            rows
        }, Json), ct);
        if (!valid)
        {
            throw new InvalidOperationException("Tank protocol evidence mismatch.");
        }

        var alarm = await db.Alarms.SingleAsync(a => a.PointId == ids[0] && a.State == "Recovered", ct);
        var actor = new Actor(await db.Users.Where(u => u.UserName == "operator").Select(u => u.Id).SingleAsync(ct), Guid.NewGuid().ToString());
        var service = scope.ServiceProvider.GetRequiredService<IInvestigationService>();
        var run = await service.CreateAsync(actor, alarm.Id, ct);
        await service.ProcessNextAsync(ct);
        run = await service.GetAsync(actor, run.Id, ct);
        await File.WriteAllTextAsync(Path.Combine(root, "investigation.json"), JsonSerializer.Serialize(run, Json), ct);
        Console.WriteLine($"Tank protocol verified. Investigation {run.Id}: {run.Status} {run.FailureCode}");
    }
}
