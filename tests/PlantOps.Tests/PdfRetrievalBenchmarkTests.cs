using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PlantOps.AI;
using PlantOps.Application.AI;
using PlantOps.Application.Knowledge;
using PlantOps.Infrastructure.Knowledge;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace PlantOps.Tests;

[Collection("Database")]
public sealed class PdfRetrievalBenchmarkTests
{
    private static readonly Guid North = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid Pump = Guid.Parse("30000000-0000-0000-0000-000000000001");

    private static string CorpusDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "PlantOps.sln")))
            {
                return Path.Combine(dir.FullName, "tests", "fixtures", "p7-knowledge");
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate PlantOps.sln from test base directory.");
    }

    private static string SearchPath(Guid asset, string query, int limit = 6) =>
        $"/api/v1/assets/{asset}/document-evidence?query={Uri.EscapeDataString(query)}&limit={limit}";

    [Fact]
    public void ScoringPrioritizesAssetAffinityTitleSectionChineseSynonymsAndDeduplication()
    {
        var assetDocId = Guid.NewGuid();
        var generalDocId = Guid.NewGuid();
        var versionId = Guid.NewGuid();

        var concepts = DocumentSearchScoring.ExpandQuery(DocumentSearchScoring.ExtractQueryTerms("离心泵轴承温升"));
        var assetScore = DocumentSearchScoring.ScoreChunk(
            concepts,
            "P-101 Cooling Pump Bearing Temperature SOP",
            "1. Bearing Temperature",
            "Inspect bearing oil level when temperature rises.",
            isAssetSpecific: true);
        var generalScore = DocumentSearchScoring.ScoreChunk(
            concepts,
            "Plant Cooling Pump Bearing Temperature Guide",
            "1. Bearing Temperature",
            "Inspect bearing oil level when temperature rises.",
            isAssetSpecific: false);

        Assert.True(assetScore.Score > generalScore.Score);
        Assert.Equal(10, assetScore.Score - generalScore.Score);

        // Short ASCII synonyms must respect word boundaries so "oil" does not hit "boiler".
        var oilConcepts = DocumentSearchScoring.ExpandQuery(DocumentSearchScoring.ExtractQueryTerms("润滑油"));
        var boilerScore = DocumentSearchScoring.ScoreChunk(
            oilConcepts,
            "Boiler Operating Guide",
            "1. Boiler Drum",
            "Check boiler coil water feed.",
            isAssetSpecific: false);
        Assert.Equal(0, boilerScore.Score);

        var oilHit = DocumentSearchScoring.ScoreChunk(
            oilConcepts,
            "Pump Lubrication",
            "1. Sight Glass",
            "Verify bearing oil sight glass level.",
            isAssetSpecific: true);
        Assert.True(oilHit.Score > 0);

        // Deduplication removes identical Sha256 within the same document and caps per-doc crowding when other docs match.
        var duplicateHash = "same-sha";
        var candidates = new DocumentSearchScoring.RankedDocumentCandidate[]
        {
            new(new(assetDocId, versionId, 1, Guid.NewGuid(), 0, "Pump Manual", "1. A", 1, 5, "chunk 0", duplicateHash, "pdf-v1", 30, "/c/0", 1, 1, null, true, "/d/1"), 2),
            new(new(assetDocId, versionId, 1, Guid.NewGuid(), 1, "Pump Manual", "1. B", 6, 10, "chunk 1", duplicateHash, "pdf-v1", 28, "/c/1", 2, 2, null, true, "/d/1"), 2),
            new(new(assetDocId, versionId, 1, Guid.NewGuid(), 2, "Pump Manual", "2. C", 11, 15, "chunk 2", "sha-2", "pdf-v1", 26, "/c/2", 3, 3, null, true, "/d/1"), 1),
            new(new(assetDocId, versionId, 1, Guid.NewGuid(), 3, "Pump Manual", "3. D", 16, 20, "chunk 3", "sha-3", "pdf-v1", 24, "/c/3", 4, 4, null, true, "/d/1"), 1),
            new(new(generalDocId, Guid.NewGuid(), 1, Guid.NewGuid(), 0, "Plant SOP", "1. G", 1, 5, "general", "sha-g", "pdf-v1", 18, "/c/g", 1, 1, null, false, "/d/2"), 1)
        };

        var ranked = DocumentSearchScoring.RankAndDeduplicate(candidates, limit: 3);
        Assert.Equal(3, ranked.Count);
        Assert.DoesNotContain(ranked, x => x.Ordinal == 1);
        Assert.Contains(ranked, x => x.DocumentId == generalDocId);
        Assert.Equal(2, ranked.Count(x => x.DocumentId == assetDocId));

        // CJK compound SubTerms reward verbatim subterm splits above synonym-only matches while exact compound remains highest.
        var compoundConcepts = DocumentSearchScoring.ExpandQuery(DocumentSearchScoring.ExtractQueryTerms("轴承温升"));
        var exactCompound = DocumentSearchScoring.ScoreChunk(compoundConcepts, "Manual", "Check", "排查轴承温升异常。", isAssetSpecific: false).Score;
        var splitVerbatim = DocumentSearchScoring.ScoreChunk(compoundConcepts, "Manual", "Check", "检查轴承状态，关注温升趋势。", isAssetSpecific: false).Score;
        var mixedSubTerm = DocumentSearchScoring.ScoreChunk(compoundConcepts, "Manual", "Check", "检查轴承状态，关注温度升高。", isAssetSpecific: false).Score;
        var pureSynonym = DocumentSearchScoring.ScoreChunk(compoundConcepts, "Manual", "Check", "检查轴瓦状态，关注温度升高。", isAssetSpecific: false).Score;
        Assert.True(exactCompound > splitVerbatim);
        Assert.True(splitVerbatim > mixedSubTerm);
        Assert.True(mixedSubTerm > pureSynonym);
        Assert.True(pureSynonym > 0);

        // Removing overly broad single-char "泵" avoids false hits for unrelated pumps when querying centrifugal pumps.
        var centrifugalConcepts = DocumentSearchScoring.ExpandQuery(DocumentSearchScoring.ExtractQueryTerms("离心泵"));
        Assert.Equal(0, DocumentSearchScoring.ScoreChunk(centrifugalConcepts, "Vacuum SOP", "1. Vacuum", "检查真空泵密封与润滑油泵压力。", isAssetSpecific: false).Score);
        Assert.True(DocumentSearchScoring.ScoreChunk(centrifugalConcepts, "Pump SOP", "1. Centrifugal", "Inspect centrifugal casing.", isAssetSpecific: false).Score > 0);
    }

    [Fact]
    public void EvidenceProjectionRetainsFullDocumentParagraphUnderBudgetAndTruncatesOnlyUnderPressure()
    {
        var alarmId = Guid.NewGuid();
        var docId = Guid.NewGuid();
        var fullParagraph = "Section 3 Repeat Repair Escalation: " + new string('A', 1500) + " END_OF_PARAGRAPH";
        var evidence = new InvestigationEvidence[]
        {
            new("E1", "Alarm", "Historical alarm", ["Triggered at 12.6 mm/s."], "h1", DateTimeOffset.UtcNow, alarmId),
            new("E2", "Document", "Pump SOP · 版本 1 · 3. Repeat Repair · 页 3", [fullParagraph], "h2", DateTimeOffset.UtcNow, docId)
        };

        var normalPack = InvestigationEvidenceProjection.Pack(evidence, 8000);
        var normalDoc = Assert.Single(normalPack, x => x.Id == "E2");
        Assert.Equal(fullParagraph, Assert.Single(normalDoc.Facts));
        Assert.Equal(0, normalDoc.OmittedFactCount);

        var tightPackZh = InvestigationEvidenceProjection.Pack(evidence, 700, "zh-CN");
        var tightDocZh = Assert.Single(tightPackZh, x => x.Id == "E2");
        var tightTextZh = Assert.Single(tightDocZh.Facts);
        Assert.Contains("Section 3 Repeat Repair Escalation", tightTextZh, StringComparison.Ordinal);
        Assert.Contains("完整段落请展开引用", tightTextZh, StringComparison.Ordinal);

        var tightPackEn = InvestigationEvidenceProjection.Pack(evidence, 700, "en");
        var tightDocEn = Assert.Single(tightPackEn, x => x.Id == "E2");
        var tightTextEn = Assert.Single(tightDocEn.Facts);
        Assert.Contains("expand citation for full paragraph", tightTextEn, StringComparison.Ordinal);
        Assert.DoesNotContain("完整段落", tightTextEn, StringComparison.Ordinal);
    }

    [Fact]
    public void PdfParserRecognizesModuleHeadingsAndIgnoresTableOfContentsDotLeaders()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page1 = builder.AddPage(PageSize.A4);
        page1.AddText("Table of Contents", 12, new PdfPoint(48, 780), font);
        page1.AddText("1.2 Cavitation ........................ 14", 10, new PdfPoint(48, 760), font);
        page1.AddText("Module 2 Centrifugal Pump Maintenance", 11, new PdfPoint(48, 730), font);
        page1.AddText("Verify suction pressure and NPSH margin.", 10, new PdfPoint(48, 710), font);

        var parsed = new PdfPigDocumentParser(Options.Create(new PdfParsingOptions()))
            .Parse("doe-module.pdf", "application/pdf", builder.Build());

        Assert.Equal("Ready", parsed.Status);
        Assert.Contains(parsed.Chunks, x => x.Section == "Module 2 Centrifugal Pump Maintenance");
        Assert.DoesNotContain(parsed.Chunks, x => x.Section.Contains("........", StringComparison.Ordinal));
    }

    [DatabaseFact]
    public async Task PublicDomainAndCsbCorpusMeetsTop3RetrievalPageAccuracyAndAclIsolationBaseline()
    {
        var corpusDir = CorpusDirectory();
        using var manifestDoc = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(corpusDir, "manifest.json")));
        var root = manifestDoc.RootElement;

        var clock = new AlarmTests.Clock();
        var connection = await TestDatabase.IsolatedConnection();
        await using var admin = new AssetManagementTests.Session(clock, connection);
        await admin.Initialize();
        await admin.Login();

        // Provision Tank asset alongside Pump for cross-asset benchmarking.
        var tankAsset = await admin.Create("assets", North);
        var otherAsset = await admin.Create("assets", North);
        var docMap = new Dictionary<string, (DocumentDto Doc, string Sha256, byte[] Bytes)>(StringComparer.Ordinal);

        foreach (var item in root.GetProperty("documents").EnumerateArray())
        {
            var fileName = item.GetProperty("fileName").GetString()!;
            var title = item.GetProperty("title").GetString()!;
            var scope = item.GetProperty("scope").GetString()!;
            var expectedSha = item.GetProperty("sha256").GetString()!;
            var expectedPages = item.GetProperty("pages").GetInt32();

            var bytes = await File.ReadAllBytesAsync(Path.Combine(corpusDir, fileName));
            Assert.Equal(expectedSha, Convert.ToHexStringLower(SHA256.HashData(bytes)));

            Guid? assetId = scope switch
            {
                "Pump" => Pump,
                "Tank" => tankAsset.Id,
                "PlantGeneral" => null,
                _ => throw new InvalidOperationException("Unexpected scope: " + scope)
            };

            var uploaded = await DocumentTests.Upload(admin, new(North, assetId, title), fileName, "application/pdf", bytes);
            Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
            var doc = await DocumentTests.Publish(admin, (await uploaded.Content.ReadFromJsonAsync<DocumentDto>())!, 1);
            docMap[fileName] = (doc, expectedSha, bytes);

            var parserCheck = new PdfPigDocumentParser().Parse(fileName, "application/pdf", bytes);
            Assert.Equal("Ready", parserCheck.Status);
            Assert.Equal(expectedPages, parserCheck.PageCount);
        }

        // Upload coexisting text-v1 Markdown manual and negative PDFs (scanned, corrupted, restricted, withdrawn).
        var mdUpload = await DocumentTests.Upload(admin, new(North, Pump, "Legacy Pump Note"), "pump-note.md", "text/markdown",
            Encoding.UTF8.GetBytes("# Legacy Pump Check\nCheck impeller coupling alignment."));
        Assert.Equal(HttpStatusCode.Created, mdUpload.StatusCode);
        var mdDoc = await DocumentTests.Publish(admin, (await mdUpload.Content.ReadFromJsonAsync<DocumentDto>())!, 1);

        var scannedPdf = PdfDocumentParserTests.BuildMultiPagePdf(["   "]);
        var scannedUpload = await DocumentTests.Upload(admin, new(North, Pump, "Scanned Pump Sheet"), "scan-only.pdf", "application/pdf", scannedPdf);
        var scannedDoc = await DocumentTests.Publish(admin, (await scannedUpload.Content.ReadFromJsonAsync<DocumentDto>())!, 1);

        var corruptPdf = "%PDF-1.4\n%%EOF"u8.ToArray();
        var corruptUpload = await DocumentTests.Upload(admin, new(North, Pump, "Corrupted Pump PDF"), "broken.pdf", "application/pdf", corruptPdf);
        var corruptDoc = await DocumentTests.Publish(admin, (await corruptUpload.Content.ReadFromJsonAsync<DocumentDto>())!, 1);

        var restrictedBytes = PdfDocumentParserTests.BuildMultiPagePdf(["1. Admin Only", "Confidential pump cavitation threshold override 999."]);
        var restrictedUpload = await DocumentTests.Upload(admin,
            new(North, Pump, "Restricted Pump Cavitation Notice", Visibility: "RestrictedRoles", AllowedRoles: ["Admin"]),
            "restricted.pdf", "application/pdf", restrictedBytes);
        var restrictedDoc = await DocumentTests.Publish(admin, (await restrictedUpload.Content.ReadFromJsonAsync<DocumentDto>())!, 1);

        var withdrawnBytes = PdfDocumentParserTests.BuildMultiPagePdf(["1. Obsolete", "Obsolete pump bearing cavitation instructions."]);
        var withdrawnUpload = await DocumentTests.Upload(admin, new(North, Pump, "Withdrawn Pump Guide"), "withdrawn.pdf", "application/pdf", withdrawnBytes);
        var withdrawnDoc = await DocumentTests.Publish(admin, (await withdrawnUpload.Content.ReadFromJsonAsync<DocumentDto>())!, 1);
        await DocumentTests.Publish(admin, withdrawnDoc, 1, withdraw: true);

        var otherAssetPdf = PdfDocumentParserTests.BuildMultiPagePdf(["1. Other Asset", "Foreign asset bearing vibration procedure."]);
        var otherAssetUpload = await DocumentTests.Upload(admin, new(North, otherAsset.Id, "Other Asset Procedure"), "other-asset.pdf", "application/pdf", otherAssetPdf);
        var otherAssetDoc = await DocumentTests.Publish(admin, (await otherAssetUpload.Content.ReadFromJsonAsync<DocumentDto>())!, 1);

        await using (var scope = admin.Factory.Services.CreateAsyncScope())
        {
            var indexer = scope.ServiceProvider.GetRequiredService<IDocumentIndexingService>();
            var processedCount = 0;
            while (await indexer.ProcessNextAsync())
            {
                processedCount++;
            }

            Assert.Equal(10, processedCount);
        }

        // Verify negative statuses remain explicit and downloadable.
        var scannedMeta = Assert.Single((await admin.Client.GetFromJsonAsync<DocumentVersionDto[]>($"/api/v1/documents/{scannedDoc.Id}/versions"))!);
        Assert.Equal("NeedsText", scannedMeta.IndexStatus);
        var corruptMeta = Assert.Single((await admin.Client.GetFromJsonAsync<DocumentVersionDto[]>($"/api/v1/documents/{corruptDoc.Id}/versions"))!);
        Assert.Equal("Failed", corruptMeta.IndexStatus);

        // Execute the 12 labeled benchmark queries as a Viewer user to enforce ACL and cross-asset isolation simultaneously.
        await using var viewer = new AssetManagementTests.Session(clock, connection);
        await viewer.Initialize("Viewer");
        await viewer.Login();

        var top3Hits = 0;
        var top1Hits = 0;
        var totalQueries = 0;
        foreach (var q in root.GetProperty("queries").EnumerateArray())
        {
            totalQueries++;
            var assetScope = q.GetProperty("assetScope").GetString()!;
            var queryText = q.GetProperty("query").GetString()!;
            var expectedFile = q.GetProperty("expectedFileName").GetString()!;
            var expectedPage = q.GetProperty("expectedPage").GetInt32();
            var expectedSection = q.GetProperty("expectedSectionContains").GetString()!;
            var targetAssetId = assetScope == "Pump" ? Pump : tankAsset.Id;
            var expectedDoc = docMap[expectedFile].Doc;

            var result = (await viewer.Client.GetFromJsonAsync<DocumentSearchResult>(SearchPath(targetAssetId, queryText, 6)))!;
            Assert.DoesNotContain(result.Items, x => x.DocumentId == restrictedDoc.Id || x.DocumentId == withdrawnDoc.Id || x.DocumentId == otherAssetDoc.Id);
            if (assetScope == "Pump")
            {
                Assert.Contains(result.Warnings, x => x.Contains("PDF", StringComparison.Ordinal));
            }

            var top3 = result.Items.Take(3).ToArray();
            var matched = top3.FirstOrDefault(x => x.DocumentId == expectedDoc.Id && x.StartPage == expectedPage);
            if (matched != null)
            {
                top3Hits++;
                if (result.Items[0].ChunkId == matched.ChunkId)
                {
                    top1Hits++;
                }

                Assert.Equal(DocumentParserRegistry.PdfV1, matched.ParserVersion);
                Assert.Contains(expectedSection, matched.Section, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(expectedDoc.AssetId == targetAssetId, matched.IsAssetSpecific);
                Assert.NotNull(matched.DownloadPath);

                var expanded = (await viewer.Client.GetFromJsonAsync<DocumentEvidence>(matched.CitationPath))!;
                Assert.Equal(matched.Sha256, expanded.Sha256);
                Assert.Equal(expectedPage, expanded.StartPage);
                var downloaded = await viewer.Client.GetByteArrayAsync(matched.DownloadPath);
                Assert.Equal(docMap[expectedFile].Bytes, downloaded);
            }
        }

        Assert.Equal(12, totalQueries);
        Assert.True(top3Hits >= 10, $"Expected Top-3 >= 10/12, got {top3Hits}/{totalQueries}.");
        Assert.True(top1Hits >= 9, $"Expected Top-1 >= 9/12, got {top1Hits}/{totalQueries}.");

        // Cross-asset isolation: Tank search cannot return Pump-specific cavitation PDF; Pump search cannot return Tank-specific CAPECO PDF.
        var tankSearchForCavitation = (await viewer.Client.GetFromJsonAsync<DocumentSearchResult>(SearchPath(tankAsset.Id, "cavitation impeller")))!;
        Assert.DoesNotContain(tankSearchForCavitation.Items, x => x.DocumentId == docMap["doe-hdbk-1018-pump-cavitation-and-shutoff.pdf"].Doc.Id);

        var pumpSearchForCapeco = (await viewer.Client.GetFromJsonAsync<DocumentSearchResult>(SearchPath(Pump, "capeco float gauge")))!;
        Assert.DoesNotContain(pumpSearchForCapeco.Items, x => x.DocumentId == docMap["csb-capeco-tank-level-instrumentation-sop.pdf"].Doc.Id);

        // Existing text-v1 Markdown manual remains searchable alongside PDFs.
        var mdSearch = (await viewer.Client.GetFromJsonAsync<DocumentSearchResult>(SearchPath(Pump, "impeller coupling")))!;
        Assert.Contains(mdSearch.Items, x => x.DocumentId == mdDoc.Id && x.ParserVersion == DocumentParserRegistry.TextV1);

        // No-match query returns empty items with explicit warnings and never fabricates matches.
        var unmatched = (await viewer.Client.GetFromJsonAsync<DocumentSearchResult>(SearchPath(Pump, "zxqvnonexistent")))!;
        Assert.Empty(unmatched.Items);
        Assert.NotEmpty(unmatched.Warnings);

        // Admin can still access the restricted PDF while Viewer cannot.
        var adminRestricted = (await admin.Client.GetFromJsonAsync<DocumentSearchResult>(SearchPath(Pump, "threshold override 999")))!;
        var restrictedHit = Assert.Single(adminRestricted.Items, x => x.DocumentId == restrictedDoc.Id);
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.Client.GetAsync(restrictedHit.CitationPath)).StatusCode);
    }
}
