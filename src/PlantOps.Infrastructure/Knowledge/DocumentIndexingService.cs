using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PlantOps.Application.Knowledge;
using PlantOps.Domain.Knowledge;
using PlantOps.Infrastructure.Persistence;

namespace PlantOps.Infrastructure.Knowledge;

public sealed class DocumentIndexingService : IDocumentIndexingService
{
    private readonly PlantOpsDbContext _db;
    private readonly IDocumentFileStore _files;
    private readonly IPdfDocumentParser _pdfParser;
    private readonly TimeProvider _clock;
    private readonly PdfParsingOptions _options;
    private readonly ILogger<DocumentIndexingService>? _logger;

    public DocumentIndexingService(
        PlantOpsDbContext db,
        IDocumentFileStore files,
        IPdfDocumentParser pdfParser,
        TimeProvider clock,
        IOptions<PdfParsingOptions>? options = null,
        ILogger<DocumentIndexingService>? logger = null)
    {
        _db = db;
        _files = files;
        _pdfParser = pdfParser;
        _clock = clock;
        _options = options?.Value ?? new PdfParsingOptions();
        _logger = logger;
    }

    public async Task<bool> ProcessNextAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Guid versionId;
        Guid documentId;
        string fileName;
        string mediaType;
        string storageKey;
        string expectedSha256;
        long sizeBytes;
        int claimedAttempts;

        await using (var claimTx = await _db.Database.BeginTransactionAsync(cancellationToken))
        {
            var now = _clock.GetUtcNow();
            var version = await _db.DocumentVersions.FromSqlInterpolated(
                $"SELECT * FROM \"DocumentVersions\" WHERE \"MediaType\" = 'application/pdf' AND (\"IndexStatus\" = 'Pending' OR (\"IndexStatus\" = 'Processing' AND \"IndexLeaseUntil\" < {now})) ORDER BY \"UploadedAt\", \"Id\" LIMIT 1 FOR UPDATE SKIP LOCKED")
                .SingleOrDefaultAsync(cancellationToken);

            if (version == null)
            {
                return false;
            }

            if (version.IndexAttempts >= Math.Max(1, _options.MaximumAttempts))
            {
                version.IndexStatus = "Failed";
                version.IndexErrorCode = "LeaseExpired";
                version.IndexLeaseUntil = null;
                version.IndexedAt = now;
                await _db.SaveChangesAsync(cancellationToken);
                await claimTx.CommitAsync(cancellationToken);
                _db.ChangeTracker.Clear();
                _logger?.LogWarning("PDF indexing lease exhausted: versionId={VersionId}; attempts={Attempts}", version.Id, version.IndexAttempts);
                return true;
            }

            version.IndexAttempts++;
            version.IndexStatus = "Processing";
            version.IndexLeaseUntil = now.AddSeconds(Math.Max(1, _options.LeaseDurationSeconds));
            await _db.SaveChangesAsync(cancellationToken);
            await claimTx.CommitAsync(cancellationToken);

            versionId = version.Id;
            documentId = version.DocumentId;
            fileName = version.FileName;
            mediaType = version.MediaType;
            storageKey = version.StorageKey;
            expectedSha256 = version.Sha256;
            sizeBytes = version.SizeBytes;
            claimedAttempts = version.IndexAttempts;
        }

        var parsed = await ParseSourceAsync(fileName, mediaType, storageKey, expectedSha256, sizeBytes, cancellationToken);

        _db.ChangeTracker.Clear();
        await using var finalizeTx = await _db.Database.BeginTransactionAsync(cancellationToken);
        var current = await _db.DocumentVersions.FromSqlInterpolated(
            $"SELECT * FROM \"DocumentVersions\" WHERE \"Id\" = {versionId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);

        if (current == null
            || (current.IndexStatus == "Ready" && current.ParserVersion == _pdfParser.ParserVersion)
            || current.IndexStatus != "Processing"
            || current.IndexAttempts != claimedAttempts)
        {
            _db.ChangeTracker.Clear();
            return true;
        }

        var parserVersion = _pdfParser.ParserVersion;
        if (parsed.Status == "Ready")
        {
            await _db.DocumentChunks
                .Where(x => x.VersionId == current.Id && x.ParserVersion == parserVersion)
                .ExecuteDeleteAsync(cancellationToken);

            foreach (var chunk in parsed.Chunks)
            {
                _db.DocumentChunks.Add(new DocumentChunk
                {
                    DocumentId = documentId,
                    VersionId = current.Id,
                    Ordinal = chunk.Ordinal,
                    Section = chunk.Section,
                    StartLine = chunk.StartLine,
                    EndLine = chunk.EndLine,
                    StartPage = chunk.StartPage,
                    EndPage = chunk.EndPage,
                    PrintedPageLabel = chunk.PrintedPageLabel,
                    Text = chunk.Text,
                    Sha256 = chunk.Sha256,
                    ParserVersion = parserVersion
                });
            }

            current.IndexStatus = "Ready";
            current.ParserVersion = parserVersion;
            current.PageCount = parsed.PageCount;
            current.IndexErrorCode = null;
        }
        else
        {
            current.IndexStatus = parsed.Status;
            current.ParserVersion = parserVersion;
            current.PageCount = parsed.PageCount;
            current.IndexErrorCode = parsed.ErrorCode;
        }

        current.IndexLeaseUntil = null;
        current.IndexedAt = _clock.GetUtcNow();
        await _db.SaveChangesAsync(cancellationToken);
        await finalizeTx.CommitAsync(cancellationToken);
        _db.ChangeTracker.Clear();
        return true;
    }

    private async Task<ParsedDocument> ParseSourceAsync(
        string fileName,
        string mediaType,
        string storageKey,
        string expectedSha256,
        long sizeBytes,
        CancellationToken cancellationToken)
    {
        if (sizeBytes <= 0)
        {
            return new("NeedsText", [], ErrorCode: "NoExtractableText");
        }

        if (sizeBytes > _options.MaximumFileBytes)
        {
            return new("TooLarge", [], ErrorCode: "FileTooLarge");
        }

        byte[] bytes;
        try
        {
            bytes = await _files.ReadBoundedAsync(storageKey, checked((int)sizeBytes), cancellationToken);
        }
        catch (IOException)
        {
            return new("Unavailable", [], ErrorCode: "StorageUnavailable");
        }
        catch (UnauthorizedAccessException)
        {
            return new("Unavailable", [], ErrorCode: "StorageUnavailable");
        }

        if (bytes.LongLength != sizeBytes || !string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), expectedSha256, StringComparison.Ordinal))
        {
            return new("SourceMismatch", [], ErrorCode: "SourceMismatch");
        }

        return _pdfParser.Parse(fileName, mediaType, bytes, cancellationToken);
    }
}
