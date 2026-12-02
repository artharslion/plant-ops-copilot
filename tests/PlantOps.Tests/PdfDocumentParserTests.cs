using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using PlantOps.Application.Knowledge;
using PlantOps.Infrastructure.Knowledge;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace PlantOps.Tests;

public sealed class PdfDocumentParserTests
{
    internal static byte[] BuildMultiPagePdf(params IReadOnlyList<string>[] pages)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var lines in pages)
        {
            var page = builder.AddPage(PageSize.A4);
            double y = 780;
            foreach (var line in lines)
            {
                if (!string.IsNullOrEmpty(line))
                {
                    page.AddText(line, 11, new PdfPoint(50, y), font);
                }

                y -= 18;
            }
        }

        return builder.Build();
    }

    [Fact]
    public void MultiPagePdfExtractsSectionsPhysicalPagesAndDeterministicHashes()
    {
        var pdf = BuildMultiPagePdf(
            [
                "1. Bearing Temperature",
                "Inspect bearing oil level and cooling water flow on page one."
            ],
            [
                "Verify seal flush pressure remains within normal limits on page two.",
                "2. Vibration Check",
                "Measure horizontal and axial vibration RMS after alignment."
            ]);

        var parser = new PdfPigDocumentParser();
        var parsed = parser.Parse("pump-manual.pdf", "application/pdf", pdf);

        Assert.Equal("Ready", parsed.Status);
        Assert.Equal(2, parsed.PageCount);
        Assert.Null(parsed.ErrorCode);
        Assert.Equal(2, parsed.Chunks.Count);

        var first = parsed.Chunks[0];
        Assert.Equal("1. Bearing Temperature", first.Section);
        Assert.Equal(1, first.StartPage);
        Assert.Equal(2, first.EndPage);
        Assert.Contains("page one", first.Text, StringComparison.Ordinal);
        Assert.Contains("page two", first.Text, StringComparison.Ordinal);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(first.Text))), first.Sha256);

        var second = parsed.Chunks[1];
        Assert.Equal("2. Vibration Check", second.Section);
        Assert.Equal(2, second.StartPage);
        Assert.Equal(2, second.EndPage);
        Assert.Contains("vibration RMS", second.Text, StringComparison.Ordinal);

        Assert.Equal(parsed.Chunks.ToArray(), parser.Parse("pump-manual.pdf", "application/pdf", pdf).Chunks.ToArray());
    }

    [Fact]
    public void BlankPagePdfIsMarkedNeedsTextWithNoChunks()
    {
        var pdf = BuildMultiPagePdf(["   "]);
        var parsed = new PdfPigDocumentParser().Parse("scan.pdf", "application/pdf", pdf);

        Assert.Equal("NeedsText", parsed.Status);
        Assert.Equal(1, parsed.PageCount);
        Assert.Equal("NoExtractableText", parsed.ErrorCode);
        Assert.Empty(parsed.Chunks);
    }

    [Theory]
    [InlineData("%PDF-1.4\n%%EOF")]
    [InlineData("%PDF-1.4\n1 0 obj\n<< /Type /Catalog >>\nendobj\nxref\nbad\n%%EOF")]
    public void CorruptedPdfFailsExplicitlyWithZeroChunks(string body)
    {
        var parsed = new PdfPigDocumentParser().Parse("broken.pdf", "application/pdf", Encoding.ASCII.GetBytes(body));

        Assert.Equal("Failed", parsed.Status);
        Assert.Equal("CorruptedPdf", parsed.ErrorCode);
        Assert.Empty(parsed.Chunks);
    }

    [Fact]
    public void UnsupportedSourceOrEmptyBytesReturnNeedsText()
    {
        var parser = new PdfPigDocumentParser();
        var wrongType = parser.Parse("manual.txt", "text/plain", "%PDF-1.4\n%%EOF"u8.ToArray());
        Assert.Equal("NeedsText", wrongType.Status);
        Assert.Equal("UnsupportedMediaType", wrongType.ErrorCode);

        var empty = parser.Parse("empty.pdf", "application/pdf", []);
        Assert.Equal("NeedsText", empty.Status);
        Assert.Equal("NoExtractableText", empty.ErrorCode);
    }

    [Fact]
    public void ExceedingPageTextOrChunkLimitsRejectsWholeVersion()
    {
        var twoPages = BuildMultiPagePdf(["Page 1 line"], ["Page 2 line"]);
        var pageLimited = new PdfPigDocumentParser(Options.Create(new PdfParsingOptions { MaximumPages = 1 }))
            .Parse("pages.pdf", "application/pdf", twoPages);
        Assert.Equal("TooLarge", pageLimited.Status);
        Assert.Equal("PageLimitExceeded", pageLimited.ErrorCode);
        Assert.Empty(pageLimited.Chunks);

        var textLimited = new PdfPigDocumentParser(Options.Create(new PdfParsingOptions { MaximumExtractedBytes = 5 }))
            .Parse("text.pdf", "application/pdf", twoPages);
        Assert.Equal("TooLarge", textLimited.Status);
        Assert.Equal("TextLimitExceeded", textLimited.ErrorCode);
        Assert.Empty(textLimited.Chunks);

        var multiSection = BuildMultiPagePdf(
            ["1. Alpha", "First section body", "2. Beta", "Second section body"]);
        var chunkLimited = new PdfPigDocumentParser(Options.Create(new PdfParsingOptions { MaximumChunks = 1 }))
            .Parse("chunks.pdf", "application/pdf", multiSection);
        Assert.Equal("TooLarge", chunkLimited.Status);
        Assert.Equal("ChunkLimitExceeded", chunkLimited.ErrorCode);
        Assert.Empty(chunkLimited.Chunks);
    }

    [Fact]
    public void SmallChunkLimitClampsAboveSurrogatePairLengthAndHandlesSurrogatePairsWithoutLooping()
    {
        Assert.Equal(PdfPigDocumentParser.MinimumChunkCharacters, PdfPigDocumentParser.ResolveMaximumChunkCharacters(1));
        Assert.Equal(PdfPigDocumentParser.MinimumChunkCharacters, PdfPigDocumentParser.ResolveMaximumChunkCharacters(0));
        Assert.Equal(128, PdfPigDocumentParser.ResolveMaximumChunkCharacters(128));

        var chunks = PdfPigDocumentParser.BuildChunks(
            [(1, 1, "🔧😀🔧😀Pump seal inspection")],
            [],
            PdfPigDocumentParser.ResolveMaximumChunkCharacters(1),
            16,
            out var exceeded);

        Assert.False(exceeded);
        Assert.NotEmpty(chunks);
        Assert.Contains("Pump seal inspection", string.Concat(chunks.Select(x => x.Text)), StringComparison.Ordinal);
    }

    [Fact]
    public void MalformedStreamStructuresFailCleanlyAsCorruptedPdf()
    {
        var malformed = "%PDF-1.4\n1 0 obj << /Length 99999 >> stream\n\x01\x02\x03\nendstream\nendobj\nxref\n0 2\n0000000000 65535 f \n0000000009 00000 n \ntrailer << /Size 2 /Root 99 0 R >>\nstartxref\n80\n%%EOF";
        var parsed = new PdfPigDocumentParser().Parse("malformed-stream.pdf", "application/pdf", Encoding.ASCII.GetBytes(malformed));

        Assert.Equal("Failed", parsed.Status);
        Assert.Equal("CorruptedPdf", parsed.ErrorCode);
        Assert.Empty(parsed.Chunks);
    }
}
