using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PlantOps.AI;
using PlantOps.Application.AI;
using PlantOps.Application.Knowledge;
using PlantOps.Infrastructure.Persistence;
using Xunit;

namespace PlantOps.Tests;

[Collection("Database")]
public sealed class PdfDocumentIndexingTests
{
    private static readonly Guid North = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid Pump = Guid.Parse("30000000-0000-0000-0000-000000000001");

    private static string SearchPath(Guid asset, string query, int limit = 6) =>
        $"/api/v1/assets/{asset}/document-evidence?query={Uri.EscapeDataString(query)}&limit={limit}";

    [DatabaseFact]
    public async Task PdfUploadWorkerIndexPublishSearchExpandWithdrawAndAclLifecycle()
    {
        var connection = await TestDatabase.IsolatedConnection();
        await using var s = new AssetManagementTests.Session(connection: connection);
        await s.Initialize();
        await s.Login();

        var term = "impeller" + Guid.NewGuid().ToString("N");
        var pdfBytes = PdfDocumentParserTests.BuildMultiPagePdf(
            ["1. Pump Inspection", $"Check {term} clearance on page one."],
            ["2. Seal Inspection", $"Verify mechanical seal flush near {term} on page two."]);

        var upload = await DocumentTests.Upload(s, new(North, Pump, "Pump PDF Manual"), "pump.pdf", "application/pdf", pdfBytes);
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
        var doc = (await upload.Content.ReadFromJsonAsync<DocumentDto>())!;

        var versions = (await s.Client.GetFromJsonAsync<DocumentVersionDto[]>($"/api/v1/documents/{doc.Id}/versions"))!;
        var v1 = Assert.Single(versions);
        Assert.Equal("Pending", v1.IndexStatus);
        Assert.Null(v1.ParserVersion);

        // Publish while Pending: downloadable, not yet searchable, explicit pending warning.
        doc = await DocumentTests.Publish(s, doc, 1);
        Assert.Equal(pdfBytes, await s.Client.GetByteArrayAsync($"/api/v1/documents/{doc.Id}/versions/1/download"));
        var pendingSearch = (await s.Client.GetFromJsonAsync<DocumentSearchResult>(SearchPath(Pump, term)))!;
        Assert.Empty(pendingSearch.Items);
        Assert.Contains(pendingSearch.Warnings, x => x.Contains("PDF", StringComparison.Ordinal));

        // Run Worker indexer once.
        await using (var scope = s.Factory.Services.CreateAsyncScope())
        {
            var indexer = scope.ServiceProvider.GetRequiredService<IDocumentIndexingService>();
            Assert.True(await indexer.ProcessNextAsync());
            Assert.False(await indexer.ProcessNextAsync());
        }

        versions = (await s.Client.GetFromJsonAsync<DocumentVersionDto[]>($"/api/v1/documents/{doc.Id}/versions"))!;
        v1 = Assert.Single(versions);
        Assert.Equal("Ready", v1.IndexStatus);
        Assert.Equal(DocumentParserRegistry.PdfV1, v1.ParserVersion);
        Assert.Equal(2, v1.PageCount);
        Assert.Null(v1.IndexErrorCode);

        // Search returns physical page numbers and ExpandAsync verifies full text.
        var search = (await s.Client.GetFromJsonAsync<DocumentSearchResult>(SearchPath(Pump, term)))!;
        Assert.Equal(2, search.Items.Count);
        var page1Item = Assert.Single(search.Items, x => x.StartPage == 1);
        Assert.Equal(1, page1Item.EndPage);
        Assert.Equal("1. Pump Inspection", page1Item.Section);
        Assert.Equal(DocumentParserRegistry.PdfV1, page1Item.ParserVersion);

        var expanded = (await s.Client.GetFromJsonAsync<DocumentEvidence>(page1Item.CitationPath))!;
        Assert.Equal(page1Item.Text, expanded.Text);
        Assert.Equal(1, expanded.StartPage);

        // ACL restriction blocks Viewer immediately while Admin can still access.
        await using var viewer = new AssetManagementTests.Session(connection: connection);
        await viewer.Initialize("Viewer");
        await viewer.Login();
        Assert.NotEmpty((await viewer.Client.GetFromJsonAsync<DocumentSearchResult>(SearchPath(Pump, term)))!.Items);

        var restricted = await s.Client.PatchAsJsonAsync($"/api/v1/documents/{doc.Id}", DocumentTests.Metadata(doc) with
        {
            Visibility = "RestrictedRoles",
            AllowedRoles = ["Admin"]
        });
        Assert.Equal(HttpStatusCode.OK, restricted.StatusCode);
        doc = (await restricted.Content.ReadFromJsonAsync<DocumentDto>())!;
        Assert.Empty((await viewer.Client.GetFromJsonAsync<DocumentSearchResult>(SearchPath(Pump, term)))!.Items);
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.Client.GetAsync(page1Item.CitationPath)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await s.Client.GetAsync(page1Item.CitationPath)).StatusCode);

        // New draft version does not affect published v1 until published; publishing v2 invalidates v1 citation.
        var v2Bytes = PdfDocumentParserTests.BuildMultiPagePdf(["1. Revised", $"Updated {term} guide v2."]);
        var up2 = await DocumentTests.Upload(s, DocumentTests.Metadata(doc), "pump-v2.pdf", "application/pdf", v2Bytes, doc.Id);
        Assert.Equal(HttpStatusCode.Created, up2.StatusCode);
        doc = (await up2.Content.ReadFromJsonAsync<DocumentDto>())!;
        await using (var scope = s.Factory.Services.CreateAsyncScope())
        {
            Assert.True(await scope.ServiceProvider.GetRequiredService<IDocumentIndexingService>().ProcessNextAsync());
        }
        Assert.Equal(1, (await s.Client.GetFromJsonAsync<DocumentSearchResult>(SearchPath(Pump, term)))!.Items.First().VersionNumber);

        doc = await DocumentTests.Publish(s, doc, 2);
        Assert.Equal(HttpStatusCode.NotFound, (await s.Client.GetAsync(page1Item.CitationPath)).StatusCode);
        Assert.Equal(2, Assert.Single((await s.Client.GetFromJsonAsync<DocumentSearchResult>(SearchPath(Pump, term)))!.Items).VersionNumber);

        // Withdraw removes searchability while preserving chunks in DB.
        await DocumentTests.Publish(s, doc, 2, withdraw: true);
        Assert.Empty((await s.Client.GetFromJsonAsync<DocumentSearchResult>(SearchPath(Pump, term)))!.Items);
        await using (var scope = s.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PlantOpsDbContext>();
            Assert.True(await db.DocumentChunks.AnyAsync(x => x.DocumentId == doc.Id && x.ParserVersion == DocumentParserRegistry.PdfV1));
        }
    }

    [DatabaseFact]
    public async Task ScannedAndCorruptedPdfsTransitionExplicitlyAndRemainDownloadable()
    {
        await using var s = new AssetManagementTests.Session(connection: await TestDatabase.IsolatedConnection());
        await s.Initialize();
        await s.Login();

        var term = "nontext" + Guid.NewGuid().ToString("N");
        var scannedBytes = PdfDocumentParserTests.BuildMultiPagePdf(["   "]);
        var scannedDoc = (await (await DocumentTests.Upload(s, new(North, Pump, $"{term} Scanned"), "scan.pdf", "application/pdf", scannedBytes))
            .Content.ReadFromJsonAsync<DocumentDto>())!;
        scannedDoc = await DocumentTests.Publish(s, scannedDoc, 1);

        var corruptBytes = "%PDF-1.4\n%%EOF"u8.ToArray();
        var corruptDoc = (await (await DocumentTests.Upload(s, new(North, Pump, $"{term} Corrupt"), "corrupt.pdf", "application/pdf", corruptBytes))
            .Content.ReadFromJsonAsync<DocumentDto>())!;
        corruptDoc = await DocumentTests.Publish(s, corruptDoc, 1);

        await using (var scope = s.Factory.Services.CreateAsyncScope())
        {
            var indexer = scope.ServiceProvider.GetRequiredService<IDocumentIndexingService>();
            Assert.True(await indexer.ProcessNextAsync());
            Assert.True(await indexer.ProcessNextAsync());
            Assert.False(await indexer.ProcessNextAsync());

            var db = scope.ServiceProvider.GetRequiredService<PlantOpsDbContext>();
            Assert.False(await db.DocumentChunks.AnyAsync(x => x.DocumentId == scannedDoc.Id || x.DocumentId == corruptDoc.Id));
        }

        var scannedMeta = Assert.Single((await s.Client.GetFromJsonAsync<DocumentVersionDto[]>($"/api/v1/documents/{scannedDoc.Id}/versions"))!);
        Assert.Equal("NeedsText", scannedMeta.IndexStatus);
        Assert.Equal("NoExtractableText", scannedMeta.IndexErrorCode);
        Assert.Equal(scannedBytes, await s.Client.GetByteArrayAsync($"/api/v1/documents/{scannedDoc.Id}/versions/1/download"));

        var corruptMeta = Assert.Single((await s.Client.GetFromJsonAsync<DocumentVersionDto[]>($"/api/v1/documents/{corruptDoc.Id}/versions"))!);
        Assert.Equal("Failed", corruptMeta.IndexStatus);
        Assert.Equal("CorruptedPdf", corruptMeta.IndexErrorCode);
        Assert.Equal(corruptBytes, await s.Client.GetByteArrayAsync($"/api/v1/documents/{corruptDoc.Id}/versions/1/download"));

        var search = (await s.Client.GetFromJsonAsync<DocumentSearchResult>(SearchPath(Pump, term)))!;
        Assert.Empty(search.Items);
        Assert.Contains(search.Warnings, x => x.Contains("PDF", StringComparison.Ordinal));
    }

    [DatabaseFact]
    public async Task WorkerIndexingHandlesExpiredLeaseMaxAttemptsAndSourceMismatch()
    {
        var clock = new AlarmTests.Clock();
        await using var s = new AssetManagementTests.Session(clock, await TestDatabase.IsolatedConnection());
        await s.Initialize();
        await s.Login();

        var pdfBytes = PdfDocumentParserTests.BuildMultiPagePdf(["1. Reclaim", "Recovered after expired lease."]);
        var doc1 = (await (await DocumentTests.Upload(s, new(North, Pump, "Lease reclaim"), "reclaim.pdf", "application/pdf", pdfBytes))
            .Content.ReadFromJsonAsync<DocumentDto>())!;
        var doc2 = (await (await DocumentTests.Upload(s, new(North, Pump, "Lease max"), "max.pdf", "application/pdf", pdfBytes))
            .Content.ReadFromJsonAsync<DocumentDto>())!;
        var doc3 = (await (await DocumentTests.Upload(s, new(North, Pump, "Hash mismatch"), "tamper.pdf", "application/pdf", pdfBytes))
            .Content.ReadFromJsonAsync<DocumentDto>())!;

        await using (var scope = s.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PlantOpsDbContext>();
            var v1 = await db.DocumentVersions.SingleAsync(x => x.DocumentId == doc1.Id);
            v1.IndexStatus = "Processing";
            v1.IndexAttempts = 1;
            v1.IndexLeaseUntil = clock.Now.AddMinutes(-5);

            var v2 = await db.DocumentVersions.SingleAsync(x => x.DocumentId == doc2.Id);
            v2.IndexStatus = "Processing";
            v2.IndexAttempts = PdfParsingOptions.DefaultMaximumAttempts;
            v2.IndexLeaseUntil = clock.Now.AddMinutes(-5);

            var v3 = await db.DocumentVersions.SingleAsync(x => x.DocumentId == doc3.Id);
            v3.Sha256 = new string('0', 64);

            await db.SaveChangesAsync();

            var indexer = scope.ServiceProvider.GetRequiredService<IDocumentIndexingService>();
            while (await indexer.ProcessNextAsync())
            {
            }

            await db.Entry(v1).ReloadAsync();
            await db.Entry(v2).ReloadAsync();
            await db.Entry(v3).ReloadAsync();

            Assert.Equal("Ready", v1.IndexStatus);
            Assert.Equal(2, v1.IndexAttempts);
            Assert.Null(v1.IndexLeaseUntil);

            Assert.Equal("Failed", v2.IndexStatus);
            Assert.Equal("LeaseExpired", v2.IndexErrorCode);

            Assert.Equal("SourceMismatch", v3.IndexStatus);
            Assert.Equal("SourceMismatch", v3.IndexErrorCode);
        }
    }

    [DatabaseFact]
    public async Task PdfCoexistsWithTextV1AndInvestigationFormatsPhysicalPageCitations()
    {
        var clock = new AlarmTests.Clock();
        var term = "bearingoil" + Guid.NewGuid().ToString("N");
        var gateway = new ScriptedLlmGateway([
            new(null, [new("doc-1", "search_documents", JsonSerializer.Serialize(new { query = term, limit = 4 }))], "fake-pdf-tool", new(120, 20)),
            new(null, [], "fake-pdf-final", new(120, 20))
        ]);
        var fallback = new FakeLlmGateway();

        await using var s = new AssetManagementTests.Session(clock, await TestDatabase.IsolatedConnection(), services =>
            services.AddSingleton<ILlmGateway>(new SequentialFakeGateway(gateway, fallback)));
        await s.Initialize();
        await s.Login();

        var fixture = await AlarmTests.Configure(s);

        // Publish both a Markdown (text-v1) and a PDF (pdf-v1) manual on the alarmed asset.
        var mdDoc = (await (await DocumentTests.Upload(s, new(North, fixture.Asset.Id, "MD Manual"), "note.md", "text/markdown",
            Encoding.UTF8.GetBytes($"# Oil Check\nCheck {term} in markdown.")))
            .Content.ReadFromJsonAsync<DocumentDto>())!;
        await DocumentTests.Publish(s, mdDoc, 1);

        var pdfBytes = PdfDocumentParserTests.BuildMultiPagePdf(
            ["1. Lubrication", $"Inspect {term} sight glass at pump bearing housing."],
            ["2. Alignment", "Check coupling alignment when temperature exceeds 90 C."]);
        var pdfDoc = (await (await DocumentTests.Upload(s, new(North, fixture.Asset.Id, "Pump OEM PDF"), "oem.pdf", "application/pdf", pdfBytes))
            .Content.ReadFromJsonAsync<DocumentDto>())!;
        await DocumentTests.Publish(s, pdfDoc, 1);

        await using (var scope = s.Factory.Services.CreateAsyncScope())
        {
            Assert.True(await scope.ServiceProvider.GetRequiredService<IDocumentIndexingService>().ProcessNextAsync());
        }

        var search = (await s.Client.GetFromJsonAsync<DocumentSearchResult>(SearchPath(fixture.Asset.Id, term)))!;
        Assert.Equal(2, search.Items.Count);
        Assert.Contains(search.Items, x => x.ParserVersion == DocumentParserRegistry.TextV1 && x.StartPage == null);
        Assert.Contains(search.Items, x => x.ParserVersion == DocumentParserRegistry.PdfV1 && x.StartPage == 1);

        var alarm = await AlarmTests.Raise(s, fixture, clock);
        var created = await s.Client.PostAsync($"/api/v1/alarms/{alarm.Id}/investigations", null);
        Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
        var run = (await created.Content.ReadFromJsonAsync<InvestigationRunDto>())!;

        await using (var scope = s.Factory.Services.CreateAsyncScope())
        {
            Assert.True(await scope.ServiceProvider.GetRequiredService<IInvestigationService>().ProcessNextAsync());
        }

        run = (await s.Client.GetFromJsonAsync<InvestigationRunDto>($"/api/v1/investigations/{run.Id}"))!;
        Assert.Equal("Succeeded", run.Status);
        var pdfEvidence = Assert.Single(run.Evidence, x => x.Kind == "Document" && x.ResourceId == pdfDoc.Id);
        Assert.Contains("页 1", pdfEvidence.Title, StringComparison.Ordinal);

        var expanded = (await s.Client.GetFromJsonAsync<InvestigationEvidence>($"/api/v1/investigations/{run.Id}/evidence/{pdfEvidence.Id}"))!;
        Assert.Contains("页 1", expanded.Title, StringComparison.Ordinal);
        Assert.Contains(term, Assert.Single(expanded.Facts), StringComparison.Ordinal);
    }

    private sealed class SequentialFakeGateway(ScriptedLlmGateway first, FakeLlmGateway rest) : ILlmGateway
    {
        private int _round;

        public Task<LlmCompletion> CompleteAsync(LlmRequest request, LlmBudget budget, CancellationToken cancellationToken = default) =>
            _round++ == 0
                ? first.CompleteAsync(request, budget, cancellationToken)
                : rest.CompleteAsync(request with
                {
                    DisableToolCalls = true
                }, budget, cancellationToken);
    }
}
