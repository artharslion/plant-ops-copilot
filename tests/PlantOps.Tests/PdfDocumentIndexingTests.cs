using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PlantOps.AI;
using PlantOps.Application.AI;
using PlantOps.Application.Knowledge;
using PlantOps.Infrastructure.Knowledge;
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

    [DatabaseFact]
    public async Task TransientStorageErrorBacksOffAndRetriesBeforeMarkingUnavailable()
    {
        var clock = new AlarmTests.Clock();
        FlakyReadDocumentFileStore? flakyStore = null;
        await using var s = new AssetManagementTests.Session(clock, await TestDatabase.IsolatedConnection(), services =>
        {
            services.AddSingleton<IDocumentFileStore>(sp =>
            {
                flakyStore = new FlakyReadDocumentFileStore(
                    new LocalDocumentFileStore(sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<IHostEnvironment>()),
                    failuresRemaining: 1);
                return flakyStore;
            });
        });
        await s.Initialize();
        await s.Login();

        var pdfBytes = PdfDocumentParserTests.BuildMultiPagePdf(["1. Retry Check", "Recovered after transient IO error."]);
        var transientDoc = (await (await DocumentTests.Upload(s, new(North, Pump, "Transient IO PDF"), "transient.pdf", "application/pdf", pdfBytes))
            .Content.ReadFromJsonAsync<DocumentDto>())!;

        await using (var scope = s.Factory.Services.CreateAsyncScope())
        {
            var indexer = scope.ServiceProvider.GetRequiredService<IDocumentIndexingService>();
            var db = scope.ServiceProvider.GetRequiredService<PlantOpsDbContext>();

            // Attempt 1 hits transient IOException: stays Processing with StorageUnavailable & backoff lease.
            Assert.True(await indexer.ProcessNextAsync());
            var v1 = await db.DocumentVersions.AsNoTracking().SingleAsync(x => x.DocumentId == transientDoc.Id);
            Assert.Equal("Processing", v1.IndexStatus);
            Assert.Equal("StorageUnavailable", v1.IndexErrorCode);
            Assert.Equal(1, v1.IndexAttempts);
            Assert.NotNull(v1.IndexLeaseUntil);
            Assert.True(v1.IndexLeaseUntil > clock.Now);

            // Before backoff elapses, claim SQL does not spin on this version.
            Assert.False(await indexer.ProcessNextAsync());

            // Advance clock past backoff window -> attempt 2 succeeds.
            clock.Now = v1.IndexLeaseUntil!.Value.AddSeconds(1);
            Assert.True(await indexer.ProcessNextAsync());
            v1 = await db.DocumentVersions.AsNoTracking().SingleAsync(x => x.DocumentId == transientDoc.Id);
            Assert.Equal("Ready", v1.IndexStatus);
            Assert.Null(v1.IndexErrorCode);
            Assert.Null(v1.IndexLeaseUntil);
            Assert.Equal(2, v1.IndexAttempts);
        }

        // Persistent IOException across MaximumAttempts ends as Unavailable / StorageUnavailable (never LeaseExpired).
        flakyStore!.SetFailuresRemaining(PdfParsingOptions.DefaultMaximumAttempts + 1);
        var persistentDoc = (await (await DocumentTests.Upload(s, new(North, Pump, "Persistent IO PDF"), "persistent.pdf", "application/pdf", pdfBytes))
            .Content.ReadFromJsonAsync<DocumentDto>())!;

        await using (var scope = s.Factory.Services.CreateAsyncScope())
        {
            var indexer = scope.ServiceProvider.GetRequiredService<IDocumentIndexingService>();
            var db = scope.ServiceProvider.GetRequiredService<PlantOpsDbContext>();

            for (var attempt = 1; attempt <= PdfParsingOptions.DefaultMaximumAttempts; attempt++)
            {
                Assert.True(await indexer.ProcessNextAsync());
                var row = await db.DocumentVersions.AsNoTracking().SingleAsync(x => x.DocumentId == persistentDoc.Id);
                if (attempt < PdfParsingOptions.DefaultMaximumAttempts)
                {
                    Assert.Equal("Processing", row.IndexStatus);
                    clock.Now = row.IndexLeaseUntil!.Value.AddSeconds(1);
                }
                else
                {
                    Assert.Equal("Unavailable", row.IndexStatus);
                    Assert.Equal("StorageUnavailable", row.IndexErrorCode);
                    Assert.Null(row.IndexLeaseUntil);
                }
            }

            Assert.False(await indexer.ProcessNextAsync());
        }
    }

    [DatabaseFact]
    public async Task ManualReindexRequeuesHistoricalNeedsTextPdfAndEnforcesRoleAndStateGuards()
    {
        var connection = await TestDatabase.IsolatedConnection();
        await using var s = new AssetManagementTests.Session(connection: connection);
        await s.Initialize();
        await s.Login();

        var term = "legacybackfill" + Guid.NewGuid().ToString("N");
        var pdfBytes = PdfDocumentParserTests.BuildMultiPagePdf(["1. Backfill", $"Historical PDF contains {term} guidance."]);
        var pdfDoc = (await (await DocumentTests.Upload(s, new(North, Pump, "Historical PDF"), "legacy.pdf", "application/pdf", pdfBytes))
            .Content.ReadFromJsonAsync<DocumentDto>())!;
        pdfDoc = await DocumentTests.Publish(s, pdfDoc, 1);

        var mdDoc = (await (await DocumentTests.Upload(s, new(North, Pump, "Text Manual"), "note.md", "text/markdown",
            Encoding.UTF8.GetBytes($"# Note\nBody with {term}.")))
            .Content.ReadFromJsonAsync<DocumentDto>())!;

        // Simulate a pre-P7.1 PDF left at IndexStatus = NeedsText with ParserVersion = null.
        await using (var scope = s.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PlantOpsDbContext>();
            var v = await db.DocumentVersions.SingleAsync(x => x.DocumentId == pdfDoc.Id);
            v.IndexStatus = "NeedsText";
            v.ParserVersion = null;
            await db.SaveChangesAsync();

            // Worker ignores historical NeedsText rows until requeued.
            Assert.False(await scope.ServiceProvider.GetRequiredService<IDocumentIndexingService>().ProcessNextAsync());
        }

        // Viewer role cannot trigger reindex (403).
        await using var viewer = new AssetManagementTests.Session(connection: connection);
        await viewer.Initialize("Viewer");
        await viewer.Login();
        var viewerResp = await viewer.Client.PostAsJsonAsync($"/api/v1/documents/{pdfDoc.Id}/reindex", new PublishDocument(pdfDoc.Version, 1));
        Assert.Equal(HttpStatusCode.Forbidden, viewerResp.StatusCode);

        // Non-PDF returns 400.
        var nonPdfResp = await s.Client.PostAsJsonAsync($"/api/v1/documents/{mdDoc.Id}/reindex", new PublishDocument(mdDoc.Version, 1));
        Assert.Equal(HttpStatusCode.BadRequest, nonPdfResp.StatusCode);

        // Requeue succeeds -> Pending -> Conflict if called again while Pending -> Worker indexes Ready -> Conflict once Ready.
        var reindexResp = await s.Client.PostAsJsonAsync($"/api/v1/documents/{pdfDoc.Id}/reindex", new PublishDocument(pdfDoc.Version, 1));
        Assert.Equal(HttpStatusCode.OK, reindexResp.StatusCode);
        pdfDoc = (await reindexResp.Content.ReadFromJsonAsync<DocumentDto>())!;

        var duplicatePending = await s.Client.PostAsJsonAsync($"/api/v1/documents/{pdfDoc.Id}/reindex", new PublishDocument(pdfDoc.Version, 1));
        Assert.Equal(HttpStatusCode.Conflict, duplicatePending.StatusCode);

        await using (var scope = s.Factory.Services.CreateAsyncScope())
        {
            Assert.True(await scope.ServiceProvider.GetRequiredService<IDocumentIndexingService>().ProcessNextAsync());
        }

        var versions = (await s.Client.GetFromJsonAsync<DocumentVersionDto[]>($"/api/v1/documents/{pdfDoc.Id}/versions"))!;
        Assert.Equal("Ready", Assert.Single(versions).IndexStatus);

        var search = (await s.Client.GetFromJsonAsync<DocumentSearchResult>(SearchPath(Pump, term)))!;
        Assert.Single(search.Items, x => x.DocumentId == pdfDoc.Id);

        var alreadyReady = await s.Client.PostAsJsonAsync($"/api/v1/documents/{pdfDoc.Id}/reindex", new PublishDocument(pdfDoc.Version, 1));
        Assert.Equal(HttpStatusCode.Conflict, alreadyReady.StatusCode);
    }

    private sealed class FlakyReadDocumentFileStore(IDocumentFileStore inner, int failuresRemaining) : IDocumentFileStore
    {
        private int _failuresRemaining = failuresRemaining;

        public void SetFailuresRemaining(int count) => _failuresRemaining = count;

        public Task<string> PutAsync(byte[] content) => inner.PutAsync(content);

        public Task<byte[]> ReadAsync(string key) => inner.ReadAsync(key);

        public Task<byte[]> ReadBoundedAsync(string key, int maximumBytes, CancellationToken cancellationToken = default)
        {
            if (_failuresRemaining > 0)
            {
                _failuresRemaining--;
                throw new IOException("Simulated transient storage outage.");
            }

            return inner.ReadBoundedAsync(key, maximumBytes, cancellationToken);
        }

        public Task RemoveAsync(string key) => inner.RemoveAsync(key);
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
