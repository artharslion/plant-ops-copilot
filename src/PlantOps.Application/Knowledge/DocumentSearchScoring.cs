using System.Text.RegularExpressions;

namespace PlantOps.Application.Knowledge;

public static partial class DocumentSearchScoring
{
    public const int MaxChunksPerDocumentBeforeBackfill = 2;

    private static readonly string[][] SynonymGroups =
    [
        ["温升", "温度升高", "温度过高", "高温", "超温", "过热", "发热", "温度", "temperature", "overheating", "overheat", "heating", "thermal", "temp"],
        ["振动", "震动", "振值", "剧烈振动", "vibration", "vib"],
        ["轴承", "轴瓦", "bearing", "bearings", "journal", "sleeve"],
        ["密封", "机封", "机械密封", "封水", "冲洗", "seal", "seals", "mechanical seal", "flush"],
        ["泄漏", "渗漏", "漏液", "漏油", "leak", "leakage", "leaking"],
        ["联轴器", "对中", "不对中", "松动", "coupling", "alignment", "misalignment", "looseness", "loose"],
        ["润滑", "润滑油", "油位", "油压", "视镜", "lubrication", "lubricant", "oil", "sight glass"],
        ["气蚀", "汽蚀", "空化", "闪蒸", "cavitation", "npsh", "vapor", "flashing"],
        ["憋压", "闷泵", "死点", "关闭排出阀", "shutoff", "dead-head", "deadhead"],
        ["流量", "进料", "出料", "断流", "堵塞", "缺液", "flow", "flowrate", "starvation", "blocked", "plugging"],
        ["液位", "料位", "冒罐", "溢流", "高液位", "level", "tank", "overfill", "overflow"],
        ["压力", "超压", "压差", "安全阀", "泄压", "pressure", "overpressure", "differential pressure", "relief"],
        ["漂移", "零点漂移", "校准", "标定", "卡涩", "卡死", "失准", "变送器", "传感器", "仪表", "drift", "calibration", "stuck", "transmitter", "sensor", "instrument"],
        ["离心泵", "水泵", "冷却泵", "给水泵", "循环泵", "叶轮", "泵壳", "pump", "pumps", "centrifugal", "impeller", "casing"],
        ["风机", "鼓风机", "引风机", "fan", "blower"],
        ["阀门", "调节阀", "切断阀", "排出阀", "吸入阀", "valve", "valves", "isolation valve"],
        ["冷却", "冷却水", "散热", "换热", "cooling", "coolant", "heat transfer", "heat exchanger"],
        ["返修", "复发", "重复故障", "重复告警", "升级", "停机", "隔离", "挂牌", "上锁", "rework", "repeat", "recurring", "recurrence", "escalate", "escalation", "isolation", "loto"],
        ["断线", "断连", "断更", "通信", "陈旧", "坏值", "disconnected", "disconnect", "stale", "quality", "bad"]
    ];

    public sealed record RankedDocumentCandidate(DocumentEvidence Evidence, int TitleSectionHits);

    public sealed record QueryConcept(string RawTerm, int[] GroupIndexes, string[] SubTerms);

    public static string[] ExtractQueryTerms(string query) =>
        QueryTermRegex().Matches(query)
            .Select(x => x.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public static IReadOnlyList<QueryConcept> ExpandQuery(IReadOnlyList<string> terms)
    {
        var concepts = new List<QueryConcept>(terms.Count);
        foreach (var rawTerm in terms)
        {
            var groupIndexes = new List<int>();
            var subTerms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hasNonAscii = rawTerm.Any(ch => ch > 127);

            for (var groupIndex = 0; groupIndex < SynonymGroups.Length; groupIndex++)
            {
                var group = SynonymGroups[groupIndex];
                var matched = false;
                foreach (var entry in group)
                {
                    if (string.Equals(entry, rawTerm, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = true;
                        break;
                    }

                    if (hasNonAscii && rawTerm.Length > 2 && entry.Any(ch => ch > 127)
                        && rawTerm.Contains(entry, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = true;
                        subTerms.Add(entry);
                    }
                }

                if (matched)
                {
                    groupIndexes.Add(groupIndex);
                }
            }

            concepts.Add(new QueryConcept(rawTerm, groupIndexes.Distinct().ToArray(), subTerms.ToArray()));
        }

        return concepts;
    }

    public static (int Score, int TitleSectionHits) ScoreChunk(
        IReadOnlyList<QueryConcept> queryConcepts,
        string documentTitle,
        string chunkSection,
        string chunkText,
        bool isAssetSpecific)
    {
        var lexicalScore = 0;
        var titleSectionHits = 0;

        foreach (var concept in queryConcepts)
        {
            var exactTitle = ContainsVerbatim(documentTitle, concept.RawTerm);
            var exactSection = ContainsVerbatim(chunkSection, concept.RawTerm);
            var exactTextCount = CountVerbatimOccurrences(chunkText, concept.RawTerm, maximum: 2);
            var exactText = exactTextCount > 0;
            var matchedAnyField = exactTitle || exactSection || exactText;

            if (exactTitle)
            {
                lexicalScore += 6;
                titleSectionHits++;
            }

            if (exactSection)
            {
                lexicalScore += 4;
                titleSectionHits++;
            }

            if (exactText)
            {
                lexicalScore += exactTextCount >= 2 ? 3 : 2;
            }

            var isCompound = concept.SubTerms.Length > 0;
            foreach (var groupIndex in concept.GroupIndexes)
            {
                var group = SynonymGroups[groupIndex];
                var groupSubTerms = isCompound
                    ? concept.SubTerms.Where(s => group.Contains(s, StringComparer.OrdinalIgnoreCase)).ToArray()
                    : Array.Empty<string>();

                var hitTitle = ScoreGroupField(documentTitle, exactTitle, isCompound, group, groupSubTerms, 4, 3, ref lexicalScore, ref titleSectionHits);
                var hitSection = ScoreGroupField(chunkSection, exactSection, isCompound, group, groupSubTerms, 3, 2, ref lexicalScore, ref titleSectionHits);
                var noHeadingHit = 0;
                var hitText = ScoreGroupField(chunkText, exactText, isCompound, group, groupSubTerms, 2, 1, ref lexicalScore, ref noHeadingHit);

                if (hitTitle || hitSection || hitText)
                {
                    matchedAnyField = true;
                }
            }

            if (matchedAnyField)
            {
                lexicalScore += 4;
            }
        }

        if (lexicalScore == 0)
        {
            return (0, 0);
        }

        var totalScore = lexicalScore + (isAssetSpecific ? 10 : 0);
        return (totalScore, titleSectionHits);
    }

    public static IReadOnlyList<DocumentEvidence> RankAndDeduplicate(
        IEnumerable<RankedDocumentCandidate> candidates,
        int limit)
    {
        var ordered = candidates
            .OrderByDescending(x => x.Evidence.Score)
            .ThenByDescending(x => x.Evidence.IsAssetSpecific)
            .ThenByDescending(x => x.TitleSectionHits)
            .ThenBy(x => x.Evidence.DocumentId)
            .ThenBy(x => x.Evidence.Ordinal)
            .ToList();

        var seenWithinDoc = new HashSet<(Guid DocumentId, string Sha256)>();
        var deduplicated = new List<DocumentEvidence>(ordered.Count);
        foreach (var candidate in ordered)
        {
            if (seenWithinDoc.Add((candidate.Evidence.DocumentId, candidate.Evidence.Sha256)))
            {
                deduplicated.Add(candidate.Evidence);
            }
        }

        var selected = new List<DocumentEvidence>(Math.Min(limit, deduplicated.Count));
        var overflow = new List<DocumentEvidence>();
        var perDocumentCounts = new Dictionary<Guid, int>();

        foreach (var item in deduplicated)
        {
            perDocumentCounts.TryGetValue(item.DocumentId, out var count);
            if (count < MaxChunksPerDocumentBeforeBackfill)
            {
                perDocumentCounts[item.DocumentId] = count + 1;
                selected.Add(item);
                if (selected.Count >= limit)
                {
                    return selected;
                }
            }
            else
            {
                overflow.Add(item);
            }
        }

        foreach (var item in overflow)
        {
            selected.Add(item);
            if (selected.Count >= limit)
            {
                break;
            }
        }

        return selected;
    }

    private static bool ScoreGroupField(
        string field,
        bool exactHit,
        bool isCompound,
        string[] group,
        string[] groupSubTerms,
        int subTermWeight,
        int synonymWeight,
        ref int lexicalScore,
        ref int headingHits)
    {
        if (exactHit && !isCompound)
        {
            return false;
        }

        if (groupSubTerms.Length > 0 && ContainsAnyVerbatim(field, groupSubTerms))
        {
            lexicalScore += subTermWeight;
            headingHits++;
            return true;
        }

        if (!exactHit && ContainsAnySynonym(field, group))
        {
            lexicalScore += synonymWeight;
            headingHits++;
            return true;
        }

        return false;
    }

    private static bool ContainsAnyVerbatim(string field, string[] terms) =>
        terms.Any(term => ContainsVerbatim(field, term));

    private static bool ContainsVerbatim(string field, string term) =>
        !string.IsNullOrEmpty(field) && field.Contains(term, StringComparison.OrdinalIgnoreCase);

    private static int CountVerbatimOccurrences(string field, string term, int maximum)
    {
        if (string.IsNullOrEmpty(field) || string.IsNullOrEmpty(term))
        {
            return 0;
        }

        var count = 0;
        var index = 0;
        while (count < maximum)
        {
            var found = field.IndexOf(term, index, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                break;
            }

            count++;
            index = found + term.Length;
        }

        return count;
    }

    private static bool ContainsAnySynonym(string field, string[] group)
    {
        if (string.IsNullOrEmpty(field))
        {
            return false;
        }

        foreach (var synonym in group)
        {
            if (ContainsSynonym(field, synonym))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsSynonym(string field, string synonym)
    {
        var isAscii = true;
        foreach (var ch in synonym)
        {
            if (ch > 127)
            {
                isAscii = false;
                break;
            }
        }

        if (!isAscii)
        {
            return field.Contains(synonym, StringComparison.OrdinalIgnoreCase);
        }

        var index = 0;
        while (index <= field.Length - synonym.Length)
        {
            var found = field.IndexOf(synonym, index, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                return false;
            }

            var leftOk = found == 0 || !IsWordChar(field[found - 1]);
            var rightIndex = found + synonym.Length;
            var rightOk = rightIndex >= field.Length || !IsWordChar(field[rightIndex]);
            if (leftOk && rightOk)
            {
                return true;
            }

            index = found + 1;
        }

        return false;
    }

    private static bool IsWordChar(char ch) => char.IsLetterOrDigit(ch);

    [GeneratedRegex(@"[\p{L}\p{N}][\p{L}\p{N}_\-]*", RegexOptions.CultureInvariant, 100)]
    private static partial Regex QueryTermRegex();
}
