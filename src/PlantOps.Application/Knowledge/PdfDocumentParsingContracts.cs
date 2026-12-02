namespace PlantOps.Application.Knowledge;

public static class DocumentParserRegistry
{
    public const string TextV1 = TextDocumentParser.Version;
    public const string PdfV1 = "pdf-v1";

    public static IReadOnlyList<string> EligibleParserVersions { get; } = [TextV1, PdfV1];

    public static string EligibleVersionsSummary => "text-v1,pdf-v1";

    public static bool IsEligible(string? parserVersion) => parserVersion is TextV1 or PdfV1;

    public static int MaximumChunksFor(string? parserVersion) =>
        parserVersion == PdfV1 ? PdfParsingOptions.DefaultMaximumChunks : TextDocumentParser.MaximumChunks;
}

public sealed class PdfParsingOptions
{
    public const string SectionName = "Knowledge:Pdf";
    public const int DefaultMaximumFileBytes = 10 * 1024 * 1024;
    public const int DefaultMaximumPages = 100;
    public const int DefaultMaximumParseDurationSeconds = 30;
    public const int DefaultMaximumExtractedBytes = 1024 * 1024;
    public const int DefaultMaximumChunks = 512;
    public const int DefaultMaximumChunkCharacters = 2000;
    public const int DefaultMaximumAttempts = 3;
    public const int DefaultLeaseDurationSeconds = 60;
    public const int DefaultTransientRetryDelaySeconds = 5;

    public int MaximumFileBytes { get; set; } = DefaultMaximumFileBytes;

    public int MaximumPages { get; set; } = DefaultMaximumPages;

    public int MaximumParseDurationSeconds { get; set; } = DefaultMaximumParseDurationSeconds;

    public int MaximumExtractedBytes { get; set; } = DefaultMaximumExtractedBytes;

    public int MaximumChunks { get; set; } = DefaultMaximumChunks;

    public int MaximumChunkCharacters { get; set; } = DefaultMaximumChunkCharacters;

    public int MaximumAttempts { get; set; } = DefaultMaximumAttempts;

    public int LeaseDurationSeconds { get; set; } = DefaultLeaseDurationSeconds;

    public int TransientRetryDelaySeconds { get; set; } = DefaultTransientRetryDelaySeconds;
}

public interface IPdfDocumentParser
{
    string ParserVersion
    {
        get;
    }

    ParsedDocument Parse(string fileName, string mediaType, byte[] content, CancellationToken cancellationToken = default);
}

public interface IDocumentIndexingService
{
    Task<bool> ProcessNextAsync(CancellationToken cancellationToken = default);
}
