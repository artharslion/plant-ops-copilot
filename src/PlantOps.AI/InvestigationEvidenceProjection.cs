using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using PlantOps.Application.AI;

namespace PlantOps.AI;

// Text is optional context; typed point/trend metadata is supplied separately by the runner.
internal static class InvestigationEvidenceProjection
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal sealed record Item(string Id, string Kind, string[] Facts, int OmittedFactCount, InvestigationEvidenceState? State);

    public static Item[] Pack(IReadOnlyList<InvestigationEvidence> evidence, int maximumBytes, string language = "zh-CN")
    {
        var latestPoints = evidence.Where(x => x.PointStatus != null).GroupBy(x => x.ResourceId)
            .Select(x => x.Last().Id).ToHashSet(StringComparer.Ordinal);
        var firstDocumentId = evidence.FirstOrDefault(x => x.Kind == "Document")?.Id;
        var items = evidence.Where(x => x.PointStatus == null || latestPoints.Contains(x.Id)).OrderBy(x => x.Kind switch
        {
            "Alarm" => 0,
            "RecoveryReadings" => 1,
            "Asset" => 2,
            "Maintenance" => 3,
            "AlarmHistory" => 4,
            "Document" when x.Id == firstDocumentId => 5,
            "EventReadings" => 6,
            "Document" => 7,
            "DataQuality" => 8,
            "EventDerivedTrend" or "CurrentDerivedTrend" => 9,
            "RelatedComparison" => 10,
            "PointStatus" => 11,
            _ => 12
        }).ToArray();
        var result = items.Select(x =>
        {
            // The selected alarm snapshot carries the trigger, lifecycle and historical rule.
            // The service puts the recovery-anchor excerpt (or availability limitation) first.
            // The event excerpt starts with the anchor and the lowest quality- and time-valid observation.
            var facts = x.Kind switch
            {
                "Alarm" => x.Facts,
                "EventReadings" => x.Facts.Take(2).ToArray(),
                "RecoveryReadings" or "Asset" => x.Facts.Take(1).ToArray(),
                _ => []
            };
            return new Item(x.Id, x.Kind, facts, x.Facts.Length - facts.Length, x.State);
        }).ToArray();
        var candidates = items.SelectMany((item, index) => item.Facts.Select((fact, round) => new { index, fact, round }))
            .OrderBy(x => x.round).ThenBy(x => x.index);
        foreach (var candidate in candidates)
        {
            var before = result[candidate.index];
            if (before.Facts.Contains(candidate.fact, StringComparer.Ordinal))
            {
                continue;
            }

            result[candidate.index] = before with
            {
                Facts = [.. before.Facts, candidate.fact],
                OmittedFactCount = before.OmittedFactCount - 1
            };
            if (ProjectedBytes(result) > maximumBytes)
            {
                if (before.Kind == "Document" && before.Facts.Length == 0
                    && FitBoundedDocumentExcerpt(result, candidate.index, before, candidate.fact, maximumBytes, language) is { } fitted)
                {
                    result[candidate.index] = fitted;
                }
                else
                {
                    result[candidate.index] = before;
                }
            }
        }
        return result;
    }

    // Measure only items with projected text; point/trend-only items are accounted for directly by InvestigationEngine.
    private static int ProjectedBytes(Item[] result) =>
        Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(result.Where(item => item.Facts.Length > 0), Json));

    private static Item? FitBoundedDocumentExcerpt(Item[] result, int index, Item before, string fullText, int maximumBytes, string language)
    {
        var suffix = string.Equals(language, "en", StringComparison.OrdinalIgnoreCase)
            ? "… [expand citation for full paragraph]"
            : "… [完整段落请展开引用]";
        const int minimumChars = 120;
        if (fullText.Length <= minimumChars)
        {
            return null;
        }

        var low = minimumChars;
        var high = fullText.Length - 1;
        Item? best = null;
        while (low <= high)
        {
            var mid = (low + high) / 2;
            var length = mid > 0 && char.IsHighSurrogate(fullText[mid - 1]) ? mid - 1 : mid;
            if (length < minimumChars)
            {
                break;
            }

            var candidate = before with
            {
                Facts = [fullText[..length] + suffix],
                OmittedFactCount = 0
            };
            result[index] = candidate;
            if (ProjectedBytes(result) <= maximumBytes)
            {
                best = candidate;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        result[index] = before;
        return best;
    }
}
