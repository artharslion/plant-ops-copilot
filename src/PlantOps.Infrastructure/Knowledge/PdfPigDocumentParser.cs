using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using PlantOps.Application.Knowledge;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Exceptions;
using UglyToad.PdfPig.Outline;

namespace PlantOps.Infrastructure.Knowledge;

public sealed partial class PdfPigDocumentParser : IPdfDocumentParser
{
    internal const int MinimumChunkCharacters = 16;
    private const int MaximumSectionCharacters = 400;
    private const int PreferredFlushCharacters = 400;
    private readonly PdfParsingOptions _options;

    internal static int ResolveMaximumChunkCharacters(int configured) =>
        Math.Clamp(configured, MinimumChunkCharacters, PdfParsingOptions.DefaultMaximumChunkCharacters);

    public PdfPigDocumentParser(IOptions<PdfParsingOptions>? options = null)
    {
        _options = options?.Value ?? new PdfParsingOptions();
    }

    public string ParserVersion => DocumentParserRegistry.PdfV1;

    public ParsedDocument Parse(string fileName, string mediaType, byte[] content, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        if (extension != ".pdf" || !string.Equals(mediaType, "application/pdf", StringComparison.OrdinalIgnoreCase))
        {
            return new("NeedsText", [], ErrorCode: "UnsupportedMediaType");
        }

        if (content.Length == 0)
        {
            return new("NeedsText", [], ErrorCode: "NoExtractableText");
        }

        if (content.Length > _options.MaximumFileBytes)
        {
            return new("TooLarge", [], ErrorCode: "FileTooLarge");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _options.MaximumParseDurationSeconds)));
        var linkedToken = timeoutCts.Token;

        // Known boundary: PdfDocument.Open and synchronous single-page ContentOrderTextExtractor.GetText
        // do not accept a CancellationToken, so timeout cancellation takes effect between pages.
        try
        {
            using var document = PdfDocument.Open(content, new ParsingOptions { SkipMissingFonts = true });
            var pageCount = document.NumberOfPages;
            if (pageCount <= 0)
            {
                return new("NeedsText", [], PageCount: 0, ErrorCode: "NoExtractableText");
            }

            if (pageCount > _options.MaximumPages)
            {
                return new("TooLarge", [], PageCount: pageCount, ErrorCode: "PageLimitExceeded");
            }

            var bookmarkSections = BuildBookmarkSections(document);
            var lines = new List<(int PhysicalPage, int GlobalLine, string Text)>();
            var globalLine = 0;
            long totalExtractedBytes = 0;

            foreach (var page in document.GetPages())
            {
                linkedToken.ThrowIfCancellationRequested();
                var rawText = ContentOrderTextExtractor.GetText(page) ?? string.Empty;
                var normalized = NormalizeExtractedText(rawText);
                totalExtractedBytes += Encoding.UTF8.GetByteCount(normalized);
                if (totalExtractedBytes > _options.MaximumExtractedBytes)
                {
                    return new("TooLarge", [], PageCount: pageCount, ErrorCode: "TextLimitExceeded");
                }

                var pageLines = normalized.Split('\n');
                foreach (var line in pageLines)
                {
                    globalLine++;
                    lines.Add((page.Number, globalLine, line.TrimEnd()));
                }
            }

            var maxChunkCharacters = ResolveMaximumChunkCharacters(_options.MaximumChunkCharacters);
            var maxChunks = Math.Clamp(_options.MaximumChunks, 1, PdfParsingOptions.DefaultMaximumChunks);
            var chunks = BuildChunks(lines, bookmarkSections, maxChunkCharacters, maxChunks, out var exceededChunks);
            if (exceededChunks)
            {
                return new("TooLarge", [], PageCount: pageCount, ErrorCode: "ChunkLimitExceeded");
            }

            if (chunks.Count == 0 || !chunks.Any(static c => c.Text.Any(char.IsLetterOrDigit)))
            {
                return new("NeedsText", [], PageCount: pageCount, ErrorCode: "NoExtractableText");
            }

            return new("Ready", chunks, PageCount: pageCount, ErrorCode: null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            return new("Failed", [], ErrorCode: "ParseTimeout");
        }
        catch (PdfDocumentEncryptedException)
        {
            return new("NeedsText", [], ErrorCode: "EncryptedPdf");
        }
        catch (Exception ex) when (ex is PdfDocumentFormatException
            or InvalidOperationException
            or ArgumentException
            or FormatException
            or IOException
            or EndOfStreamException
            or NotSupportedException
            or KeyNotFoundException
            or InvalidCastException
            or IndexOutOfRangeException
            or NullReferenceException
            or OverflowException)
        {
            return new("Failed", [], ErrorCode: "CorruptedPdf");
        }
    }

    internal static List<ParsedDocumentChunk> BuildChunks(
        List<(int PhysicalPage, int GlobalLine, string Text)> lines,
        Dictionary<int, string> bookmarkSections,
        int maxChunkCharacters,
        int maxChunks,
        out bool exceededChunks)
    {
        exceededChunks = false;
        var chunks = new List<ParsedDocumentChunk>();
        var buffer = new StringBuilder();
        var currentSection = string.Empty;
        var chunkSection = string.Empty;
        var startLine = 0;
        var endLine = 0;
        var minPage = 0;
        var maxPage = 0;
        var currentPhysicalPage = 0;
        var pendingBlankLine = false;

        bool Flush()
        {
            pendingBlankLine = false;
            var value = buffer.ToString().Trim();
            buffer.Clear();
            if (value.Length == 0)
            {
                return true;
            }

            if (chunks.Count >= maxChunks)
            {
                return false;
            }

            chunks.Add(new ParsedDocumentChunk(
                chunks.Count,
                chunkSection,
                startLine,
                endLine,
                value,
                Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value))),
                minPage,
                maxPage,
                null));
            return true;
        }

        void StartBuffer(int page, int lineNumber)
        {
            chunkSection = currentSection;
            startLine = lineNumber;
            endLine = lineNumber;
            minPage = page;
            maxPage = page;
        }

        void UpdateBounds(int page, int lineNumber)
        {
            if (buffer.Length == 0)
            {
                StartBuffer(page, lineNumber);
            }
            else
            {
                endLine = lineNumber;
                if (page < minPage)
                {
                    minPage = page;
                }

                if (page > maxPage)
                {
                    maxPage = page;
                }
            }
        }

        foreach (var (physicalPage, lineNumber, line) in lines)
        {
            if (physicalPage != currentPhysicalPage)
            {
                currentPhysicalPage = physicalPage;
                if (bookmarkSections.TryGetValue(physicalPage, out var bookmarkSection)
                    && !string.Equals(bookmarkSection, currentSection, StringComparison.Ordinal))
                {
                    if (!Flush())
                    {
                        exceededChunks = true;
                        return [];
                    }

                    currentSection = bookmarkSection;
                }
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                if (buffer.Length >= PreferredFlushCharacters)
                {
                    if (!Flush())
                    {
                        exceededChunks = true;
                        return [];
                    }
                }
                else if (buffer.Length > 0)
                {
                    pendingBlankLine = true;
                }

                continue;
            }

            var trimmed = line.Trim();
            if (IsLikelyHeading(trimmed))
            {
                var nextSection = TruncateSection(trimmed);
                if (!string.Equals(nextSection, currentSection, StringComparison.Ordinal))
                {
                    if (!Flush())
                    {
                        exceededChunks = true;
                        return [];
                    }

                    currentSection = nextSection;
                }
            }

            var offset = 0;
            while (offset < trimmed.Length)
            {
                var separator = buffer.Length == 0 ? string.Empty : (pendingBlankLine ? "\n\n" : "\n");
                var remaining = trimmed.Length - offset;
                if (buffer.Length > 0 && buffer.Length + separator.Length + remaining > maxChunkCharacters)
                {
                    if (!Flush())
                    {
                        exceededChunks = true;
                        return [];
                    }

                    separator = string.Empty;
                }

                if (buffer.Length == 0)
                {
                    StartBuffer(physicalPage, lineNumber);
                }
                else
                {
                    buffer.Append(separator);
                    pendingBlankLine = false;
                    UpdateBounds(physicalPage, lineNumber);
                }

                var take = Math.Min(remaining, maxChunkCharacters - buffer.Length);
                if (offset + take < trimmed.Length && char.IsHighSurrogate(trimmed[offset + take - 1]))
                {
                    take--;
                }

                if (take <= 0)
                {
                    if (!Flush())
                    {
                        exceededChunks = true;
                        return [];
                    }

                    continue;
                }

                buffer.Append(trimmed.AsSpan(offset, take));
                offset += take;
                if (offset < trimmed.Length)
                {
                    if (!Flush())
                    {
                        exceededChunks = true;
                        return [];
                    }
                }
            }
        }

        if (!Flush())
        {
            exceededChunks = true;
            return [];
        }

        return chunks;
    }

    private static Dictionary<int, string> BuildBookmarkSections(PdfDocument document)
    {
        var map = new Dictionary<int, string>();
        if (!document.TryGetBookmarks(out var bookmarks) || bookmarks.Roots.Count == 0)
        {
            return map;
        }

        var path = new List<string>();
        void Visit(IEnumerable<BookmarkNode> nodes)
        {
            foreach (var node in nodes)
            {
                var title = node.Title?.Trim();
                var pushed = !string.IsNullOrEmpty(title);
                if (pushed)
                {
                    path.Add(title!);
                }

                if (node is DocumentBookmarkNode docNode && docNode.PageNumber >= 1 && path.Count > 0 && !map.ContainsKey(docNode.PageNumber))
                {
                    map[docNode.PageNumber] = TruncateSection(string.Join(" / ", path));
                }

                if (node.Children.Count > 0)
                {
                    Visit(node.Children);
                }

                if (pushed)
                {
                    path.RemoveAt(path.Count - 1);
                }
            }
        }

        Visit(bookmarks.Roots);
        return map;
    }

    private static string NormalizeExtractedText(string raw)
    {
        var normalized = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var sb = new StringBuilder(normalized.Length);
        foreach (var ch in normalized)
        {
            if (ch == '\0')
            {
                continue;
            }

            if (char.IsControl(ch) && ch is not ('\n' or '\t'))
            {
                continue;
            }

            sb.Append(ch);
        }

        return sb.ToString();
    }

    private static string TruncateSection(string value)
    {
        if (value.Length <= MaximumSectionCharacters)
        {
            return value;
        }

        var length = char.IsHighSurrogate(value[MaximumSectionCharacters - 1])
            ? MaximumSectionCharacters - 1
            : MaximumSectionCharacters;
        return value[..length];
    }

    private static bool IsLikelyHeading(string line)
    {
        if (line.Length is < 3 or > 120)
        {
            return false;
        }

        if (line.Contains("....", StringComparison.Ordinal) || line.Contains("····", StringComparison.Ordinal))
        {
            return false;
        }

        var last = line[^1];
        if (last is '.' or '。' or ';' or '；' or ',' or '，' or '?' or '？' or '!' or '！' or ':' or '：')
        {
            return false;
        }

        return NumberedHeadingRegex().IsMatch(line)
            || EnglishSectionHeadingRegex().IsMatch(line)
            || ChineseSectionHeadingRegex().IsMatch(line);
    }

    [GeneratedRegex(@"^\d+(?:\.\d+){0,3}[\.\s]+\S", RegexOptions.CultureInvariant, 100)]
    private static partial Regex NumberedHeadingRegex();

    [GeneratedRegex(@"^(?:Chapter|Section|Appendix|Module)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex EnglishSectionHeadingRegex();

    [GeneratedRegex(@"^第[一二三四五六七八九十百\d]+[章节条]", RegexOptions.CultureInvariant, 100)]
    private static partial Regex ChineseSectionHeadingRegex();
}
