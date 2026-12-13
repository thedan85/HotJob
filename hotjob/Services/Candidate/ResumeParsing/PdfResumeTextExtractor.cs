using System.IO.Compression;
using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace hotjob.Services.Candidate.ResumeParsing;

internal sealed class PdfResumeTextExtractor
{
    private const long MaxDecodedBytes = 10 * 1024 * 1024;

    public ExtractedResumeText Extract(ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RejectOversizedDecodedStreams(bytes.Span, ct);
        ct.ThrowIfCancellationRequested();
        using var document = PdfDocument.Open(bytes.ToArray());
        var output = new StringBuilder();
        var warnings = new List<string>();
        if (document.NumberOfPages > 15) warnings.Add("Only the first 15 PDF pages were parsed.");
        for (var i = 1; i <= Math.Min(15, document.NumberOfPages); i++)
        {
            ct.ThrowIfCancellationRequested();
            var text = ContentOrderTextExtractor.GetText(document.GetPage(i));
            var remaining = 100_000 - output.Length;
            if (text.Length >= remaining)
            {
                output.Append(ResumeTextNormalization.Limit(text, remaining));
                warnings.Add("Extracted text was limited to 100,000 characters.");
                break;
            }
            output.Append(text);
            if (output.Length < 100_000) output.Append('\n');
        }
        return new(output.ToString(), warnings);
    }

    // PdfPig decompresses content streams internally with no size bound before
    // text is materialized. Inflate each flate stream here with a hard cap and
    // reject before PdfDocument.Open; non-flate streams are left to PdfPig.
    private static void RejectOversizedDecodedStreams(ReadOnlySpan<byte> pdf, CancellationToken ct)
    {
        var total = 0L;
        var searchFrom = 0;
        while (true)
        {
            var streamAt = pdf[searchFrom..].IndexOf("stream"u8);
            if (streamAt < 0)
                return;
            streamAt += searchFrom;
            var dataStart = streamAt + 6;
            if (dataStart < pdf.Length && pdf[dataStart] == (byte)'\r') dataStart++;
            if (dataStart < pdf.Length && pdf[dataStart] == (byte)'\n') dataStart++;
            else if (dataStart < pdf.Length && pdf[dataStart] == (byte)'\r') dataStart++;
            var lookbackStart = Math.Max(0, streamAt - 4096);
            if (pdf[lookbackStart..streamAt].IndexOf("FlateDecode"u8) < 0 && pdf[lookbackStart..streamAt].IndexOf("/Fl"u8) < 0)
            {
                searchFrom = streamAt + 6;
                continue;
            }
            var endRelative = pdf[dataStart..].IndexOf("endstream"u8);
            if (endRelative < 0)
                return;
            var dataEnd = dataStart + endRelative;
            // Trim the EOL before endstream.
            var trimmedEnd = dataEnd;
            while (trimmedEnd > dataStart && (pdf[trimmedEnd - 1] is (byte)'\n' or (byte)'\r'))
                trimmedEnd--;
            if (trimmedEnd > dataStart)
                total += CountInflated(pdf[dataStart..trimmedEnd], ct, MaxDecodedBytes - total);
            if (total > MaxDecodedBytes)
                throw new InvalidDataException("Decoded PDF content exceeds the size limit.");
            searchFrom = dataEnd + 9;
            if (searchFrom >= pdf.Length)
                return;
        }
    }

    private static long CountInflated(ReadOnlySpan<byte> compressed, CancellationToken ct, long budget)
    {
        if (budget < 0)
            return long.MaxValue;
        try
        {
            using var input = new MemoryStream(compressed.ToArray());
            using Stream inflated = TryZLib(input) ?? TryDeflate(input);
            if (inflated is null)
                return 0;
            var buffer = new byte[81920];
            long count = 0;
            int read;
            while ((read = inflated.Read(buffer)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                count += read;
                if (count > budget)
                    return count;
            }
            return count;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static Stream? TryZLib(MemoryStream input)
    {
        try
        {
            var stream = new ZLibStream(input, CompressionMode.Decompress, leaveOpen: true);
            // Force header validation on first read by caller; if it fails, CountInflated swallows.
            return stream;
        }
        catch
        {
            return null;
        }
    }

    private static Stream? TryDeflate(MemoryStream input)
    {
        input.Position = 0;
        try { return new DeflateStream(input, CompressionMode.Decompress, leaveOpen: true); }
        catch { return null; }
    }
}
