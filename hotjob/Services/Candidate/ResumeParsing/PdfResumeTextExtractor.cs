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
        PdfStreamScanner.EnforceDecodedCap(bytes.Span, MaxDecodedBytes, ct);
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
}

/// <summary>Object-aware PDF stream scanner used to bound decompression before PdfPig runs.</summary>
internal static class PdfStreamScanner
{
    internal const string CapExceededMessage = "Decoded PDF content exceeds the size limit.";

    internal sealed class ParsedPdf
    {
        public required List<(string DictionaryText, byte[] Data, IReadOnlyList<string> Filters)> Streams { get; init; }
        public required List<string> ObjectTexts { get; init; }
    }

    private sealed class RawObject
    {
        public required int Number { get; init; }
        public required string DictText { get; init; }
        public string? BodyText { get; init; }
        public int DataStart { get; init; } = -1;
        public int DataEnd { get; init; } = -1;
    }

    public static void EnforceDecodedCap(ReadOnlySpan<byte> pdf, long maxDecodedBytes, CancellationToken ct)
    {
        var parsed = Parse(pdf, ct);
        var total = 0L;
        foreach (var stream in parsed.Streams)
        {
            var decoded = DecodeCapped(stream.Data, stream.Filters, maxDecodedBytes - total, ct);
            if (decoded is null)
                continue;
            total += decoded.Value;
            if (total > maxDecodedBytes)
                throw new InvalidDataException(CapExceededMessage);
        }
    }

    public static ParsedPdf Parse(ReadOnlySpan<byte> pdf, CancellationToken ct)
    {
        var text = Encoding.Latin1.GetString(pdf);
        var rawObjects = new List<RawObject>();
        var position = 0;
        while (position < text.Length)
        {
            ct.ThrowIfCancellationRequested();
            var objAt = text.IndexOf("obj", position, StringComparison.Ordinal);
            if (objAt < 0)
                break;
            if (!TryParseHeader(text, objAt, out var number, out var bodyStart))
            {
                position = objAt + 3;
                continue;
            }

            var streamAt = text.IndexOf("stream", bodyStart, StringComparison.Ordinal);
            var endObjAt = text.IndexOf("endobj", bodyStart, StringComparison.Ordinal);
            if (endObjAt < 0)
                break;

            string dictText;
            var dataStart = -1;
            var dataEnd = -1;
            if (streamAt >= 0 && streamAt < endObjAt && IsStreamKeyword(text, streamAt))
            {
                dictText = text[bodyStart..streamAt];
                dataStart = SkipStreamEol(text, streamAt + 6);
                dataEnd = ResolveDataEndByDirectLength(pdf, text, dictText, dataStart)
                    ?? FallbackDataEnd(text, dataStart, endObjAt);
                var afterData = text.IndexOf("endobj", Math.Min(dataEnd, text.Length), StringComparison.Ordinal);
                if (afterData >= 0)
                    endObjAt = afterData;
            }
            else
            {
                dictText = text[bodyStart..endObjAt];
            }

            rawObjects.Add(new RawObject
            {
                Number = number,
                DictText = dictText,
                BodyText = text[bodyStart..Math.Min(endObjAt, text.Length)],
                DataStart = dataStart,
                DataEnd = dataEnd
            });
            position = Math.Min(endObjAt + 6, text.Length);
        }

        var objectsByNumber = new Dictionary<int, string>();
        foreach (var raw in rawObjects)
            objectsByNumber[raw.Number] = raw.BodyText ?? raw.DictText;

        var objectTexts = rawObjects.Select(raw => raw.DictText).ToList();

        // Expand object streams so indirect references into them resolve.
        foreach (var raw in rawObjects.Where(raw => raw.DataStart >= 0).ToList())
        {
            ct.ThrowIfCancellationRequested();
            if (!raw.DictText.Contains("/ObjStm", StringComparison.Ordinal))
                continue;
            var filters = ResolveFilters(raw.DictText, objectsByNumber);
            var data = Slice(pdf, raw, objectsByNumber);
            var decoded = DecodeToBytes(data, filters, 10 * 1024 * 1024, ct);
            if (decoded is null)
                continue;
            ExpandObjectStream(decoded, raw.DictText, objectsByNumber, objectTexts);
        }

        var streams = new List<(string, byte[], IReadOnlyList<string>)>();
        foreach (var raw in rawObjects.Where(raw => raw.DataStart >= 0))
        {
            ct.ThrowIfCancellationRequested();
            var filters = ResolveFilters(raw.DictText, objectsByNumber);
            streams.Add((raw.DictText, Slice(pdf, raw, objectsByNumber), filters));
        }

        return new ParsedPdf { Streams = streams, ObjectTexts = objectTexts };
    }

    public static bool HasJavaScriptAction(IEnumerable<string> objectTexts)
    {
        foreach (var text in objectTexts)
        {
            if (HasNameToken(text, "JavaScript") || HasNameToken(text, "OpenAction")
                || HasNameToken(text, "JS") || HasNameToken(text, "AA"))
                return true;
        }
        return false;
    }

    private static bool HasNameToken(string text, string name)
    {
        var needle = "/" + name;
        var index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            var after = index + needle.Length;
            if (after >= text.Length || !char.IsLetterOrDigit(text[after]))
                return true;
            index = after;
        }
        return false;
    }

    private static bool IsStreamKeyword(string text, int streamAt)
    {
        var next = streamAt + 6;
        return next >= text.Length || text[next] is '\r' or '\n';
    }

    private static int SkipStreamEol(string text, int index)
    {
        if (index < text.Length && text[index] == '\r') index++;
        if (index < text.Length && text[index] == '\n') index++;
        return index;
    }

    private static int FallbackDataEnd(string text, int dataStart, int endObjAt)
    {
        var endstreamAt = text.IndexOf("endstream", dataStart, StringComparison.Ordinal);
        if (endstreamAt >= 0 && endstreamAt <= endObjAt)
        {
            var end = endstreamAt;
            while (end > dataStart && text[end - 1] is '\n' or '\r') end--;
            return end;
        }
        return Math.Max(dataStart, endObjAt);
    }

    private static int? ResolveDataEndByDirectLength(
        ReadOnlySpan<byte> pdf, string text, string dictText, int dataStart)
    {
        var length = ParseDirectIntValue(dictText, "Length");
        if (length is null || length < 0)
            return null;
        var end = dataStart + length.Value;
        return end <= pdf.Length ? end : pdf.Length;
    }

    private static byte[] Slice(ReadOnlySpan<byte> pdf, RawObject raw, Dictionary<int, string> objectsByNumber)
    {
        var end = raw.DataEnd;
        var indirectLength = ParseIndirectLength(raw.DictText);
        if (indirectLength is { } length && objectsByNumber.TryGetValue(length, out var body)
            && int.TryParse(FirstInteger(body), out var resolvedLength) && resolvedLength >= 0)
        {
            end = Math.Min(pdf.Length, raw.DataStart + resolvedLength);
        }
        if (end < raw.DataStart)
            end = raw.DataStart;
        return pdf[raw.DataStart..end].ToArray();
    }

    private static string? FirstInteger(string text)
    {
        var start = text.IndexOfAny(['0', '1', '2', '3', '4', '5', '6', '7', '8', '9']);
        if (start < 0)
            return null;
        var end = start;
        while (end < text.Length && char.IsDigit(text[end])) end++;
        return text[start..end];
    }

    private static int? ParseDirectIntValue(string dictText, string key)
    {
        var value = FindValueToken(dictText, key);
        if (value is null)
            return null;
        var trimmed = value.TrimStart();
        var end = 0;
        while (end < trimmed.Length && char.IsDigit(trimmed[end])) end++;
        return end > 0 && int.TryParse(trimmed[..end], out var parsed) ? parsed : null;
    }

    private static int? ParseIndirectLength(string dictText)
    {
        var value = FindValueToken(dictText, "Length");
        if (value is null)
            return null;
        var parts = value.TrimStart().Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 3 && parts[2] == "R" && int.TryParse(parts[0], out var number) ? number : null;
    }

    private static (int Number, int Generation) ParseIndirectReference(string value)
    {
        var parts = value.TrimStart().Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        return (parts.Length >= 3 && int.TryParse(parts[0], out var n) ? n : -1,
            parts.Length >= 3 && int.TryParse(parts[1], out var g) ? g : -1);
    }

    private static string? FindValueToken(string dictText, string key)
    {
        var needle = "/" + key;
        var index = 0;
        while ((index = dictText.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            var after = index + needle.Length;
            if (after < dictText.Length && char.IsLetterOrDigit(dictText[after]))
            {
                index = after;
                continue;
            }
            return dictText[(after)..];
        }
        return null;
    }

    private static IReadOnlyList<string> ResolveFilters(string dictText, Dictionary<int, string> objectsByNumber)
    {
        var value = FindValueToken(dictText, "Filter") ?? FindValueToken(dictText, "F");
        if (value is null)
            return [];
        return ParseFilterValue(value, objectsByNumber, depth: 0);
    }

    private static IReadOnlyList<string> ParseFilterValue(string value, Dictionary<int, string> objectsByNumber, int depth)
    {
        if (depth > 3)
            return [];
        var trimmed = value.TrimStart();
        if (trimmed.StartsWith('['))
        {
            var close = trimmed.IndexOf(']');
            var inside = close >= 0 ? trimmed[1..close] : trimmed[1..];
            return ParseNames(inside);
        }
        if (trimmed.StartsWith('/'))
        {
            var end = 1;
            while (end < trimmed.Length && char.IsLetterOrDigit(trimmed[end])) end++;
            return end > 1 ? [NormalizeFilter(trimmed[1..end])] : [];
        }
        var (number, _) = ParseIndirectReference(trimmed);
        if (number >= 0 && objectsByNumber.TryGetValue(number, out var target))
            return ParseFilterValue(target, objectsByNumber, depth + 1);
        return [];
    }

    private static List<string> ParseNames(string text)
    {
        var names = new List<string>();
        var index = 0;
        while (index < text.Length)
        {
            var slash = text.IndexOf('/', index);
            if (slash < 0)
                break;
            var end = slash + 1;
            while (end < text.Length && char.IsLetterOrDigit(text[end])) end++;
            if (end > slash + 1)
                names.Add(NormalizeFilter(text[(slash + 1)..end]));
            index = Math.Max(end, slash + 1);
        }
        return names;
    }

    private static string NormalizeFilter(string name) => name switch
    {
        "FlateDecode" or "Fl" => "FlateDecode",
        "ASCII85Decode" or "A85" => "ASCII85Decode",
        "ASCIIHexDecode" or "AHx" => "ASCIIHexDecode",
        "RunLengthDecode" or "RL" => "RunLengthDecode",
        "LZWDecode" or "LZW" => "LZWDecode",
        _ => name
    };

    private static void ExpandObjectStream(
        byte[] decoded, string dictText, Dictionary<int, string> objectsByNumber, List<string> objectTexts)
    {
        var first = ParseDirectIntValue(dictText, "First") ?? -1;
        var count = ParseDirectIntValue(dictText, "N") ?? 0;
        if (first < 0 || first > decoded.Length || count <= 0)
            return;
        var header = Encoding.Latin1.GetString(decoded, 0, first);
        var numbers = header.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var pairs = new List<(int Number, int Offset)>();
        for (var i = 0; i + 1 < numbers.Length && pairs.Count < count; i += 2)
        {
            if (int.TryParse(numbers[i], out var number) && int.TryParse(numbers[i + 1], out var offset))
                pairs.Add((number, offset));
        }
        for (var i = 0; i < pairs.Count; i++)
        {
            var start = first + pairs[i].Offset;
            var end = i + 1 < pairs.Count ? first + pairs[i + 1].Offset : decoded.Length;
            if (start < 0 || start > decoded.Length || end < start || end > decoded.Length)
                continue;
            var body = Encoding.Latin1.GetString(decoded, start, end - start);
            objectsByNumber[pairs[i].Number] = body;
            objectTexts.Add(body);
        }
    }

    private static long? DecodeCapped(byte[] data, IReadOnlyList<string> filters, long budget, CancellationToken ct)
    {
        if (budget < 0)
            throw new InvalidDataException(CapExceededMessage);
        var decoded = DecodeToBytes(data, filters, budget, ct, out var unsupported);
        if (unsupported)
            return null;
        return decoded?.Length ?? 0;
    }

    private static byte[]? DecodeToBytes(byte[] data, IReadOnlyList<string> filters, long budget, CancellationToken ct, out bool unsupported)
    {
        unsupported = false;
        try
        {
            var current = data;
            foreach (var filter in filters)
            {
                ct.ThrowIfCancellationRequested();
                switch (filter)
                {
                    case "FlateDecode":
                        current = InflateCapped(current, budget, ct);
                        break;
                    case "ASCII85Decode":
                        current = DecodeAscii85(current, budget, ct);
                        break;
                    case "ASCIIHexDecode":
                        current = DecodeAsciiHex(current, budget, ct);
                        break;
                    case "RunLengthDecode":
                        current = DecodeRunLength(current, budget, ct);
                        break;
                    default:
                        unsupported = true;
                        return null;
                }
            }
            return current;
        }
        catch (InvalidDataException exception) when (exception.Message == CapExceededMessage)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static byte[]? DecodeToBytes(byte[] data, IReadOnlyList<string> filters, long budget, CancellationToken ct) =>
        DecodeToBytes(data, filters, budget, ct, out _);

    /// <summary>Decodes a filter chain counting output bytes; throws the cap exception past budget. Null on corrupt/unsupported data.</summary>
    private static byte[] InflateCapped(byte[] data, long budget, CancellationToken ct)
    {
        using var input = new MemoryStream(data);
        using Stream inflated = IsZlibHeader(data)
            ? new ZLibStream(input, CompressionMode.Decompress, leaveOpen: true)
            : new DeflateStream(input, CompressionMode.Decompress, leaveOpen: true);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = inflated.Read(buffer)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            if (output.Length + read > budget)
                throw new InvalidDataException(CapExceededMessage);
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static bool IsZlibHeader(byte[] data) =>
        data.Length >= 2 && (data[0] & 0x0f) == 8 && (((data[0] << 8) | data[1]) % 31) == 0;

    private static byte[] DecodeAscii85(byte[] data, long budget, CancellationToken ct)
    {
        var text = Encoding.Latin1.GetString(data);
        using var output = new MemoryStream();
        var digits = new byte[5];
        var count = 0;
        void Emit(byte b)
        {
            ct.ThrowIfCancellationRequested();
            if (output.Length + 1 > budget)
                throw new InvalidDataException(CapExceededMessage);
            output.WriteByte(b);
        }
        void EmitGroup(int emitCount)
        {
            uint value = digits[0];
            value = value * 85 + digits[1];
            value = value * 85 + digits[2];
            value = value * 85 + digits[3];
            value = value * 85 + digits[4];
            for (var i = 0; i < emitCount; i++)
                Emit((byte)(value >> (24 - i * 8)));
        }
        var i = text.StartsWith("<~", StringComparison.Ordinal) ? 2 : 0;
        for (; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '~')
                break;
            if (char.IsWhiteSpace(c))
                continue;
            if (c == 'z' && count == 0)
            {
                for (var k = 0; k < 4; k++) Emit(0);
                continue;
            }
            if (c < '!' || c > 'u')
                throw new InvalidDataException();
            digits[count++] = (byte)(c - '!');
            if (count == 5)
            {
                EmitGroup(4);
                count = 0;
            }
        }
        if (count == 1)
            throw new InvalidDataException();
        if (count > 1)
        {
            for (var k = count; k < 5; k++)
                digits[k] = 84;
            EmitGroup(count - 1);
        }
        return output.ToArray();
    }
    private static byte[] DecodeAsciiHex(byte[] data, long budget, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var nibble = -1;
        foreach (var b in data)
        {
            ct.ThrowIfCancellationRequested();
            if (b == (byte)'>')
                break;
            var value = b switch
            {
                >= (byte)'0' and <= (byte)'9' => b - (byte)'0',
                >= (byte)'a' and <= (byte)'f' => b - (byte)'a' + 10,
                >= (byte)'A' and <= (byte)'F' => b - (byte)'A' + 10,
                _ when char.IsWhiteSpace((char)b) => -1,
                _ => throw new InvalidDataException()
            };
            if (value < 0)
                continue;
            if (nibble < 0)
            {
                nibble = value;
                continue;
            }
            if (output.Length + 1 > budget)
                throw new InvalidDataException(CapExceededMessage);
            output.WriteByte((byte)((nibble << 4) | value));
            nibble = -1;
        }
        if (nibble >= 0)
        {
            if (output.Length + 1 > budget)
                throw new InvalidDataException(CapExceededMessage);
            output.WriteByte((byte)(nibble << 4));
        }
        return output.ToArray();
    }

    private static byte[] DecodeRunLength(byte[] data, long budget, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var i = 0;
        while (i < data.Length)
        {
            ct.ThrowIfCancellationRequested();
            var length = data[i++];
            if (length == 128)
                break;
            if (length < 128)
            {
                var count = length + 1;
                if (i + count > data.Length)
                    throw new InvalidDataException();
                if (output.Length + count > budget)
                    throw new InvalidDataException(CapExceededMessage);
                output.Write(data, i, count);
                i += count;
            }
            else
            {
                if (i >= data.Length)
                    throw new InvalidDataException();
                var count = 257 - length;
                if (output.Length + count > budget)
                    throw new InvalidDataException(CapExceededMessage);
                for (var k = 0; k < count; k++)
                    output.WriteByte(data[i]);
                i++;
            }
        }
        return output.ToArray();
    }

    private static bool TryParseHeader(string text, int objAt, out int number, out int bodyStart)
    {
        number = -1;
        bodyStart = objAt + 3;
        // Scan backwards: <num> <gen> obj
        var cursor = objAt - 1;
        while (cursor >= 0 && text[cursor] == ' ') cursor--;
        var genEnd = cursor + 1;
        while (cursor >= 0 && char.IsDigit(text[cursor])) cursor--;
        if (genEnd == cursor + 1)
            return false;
        if (cursor < 0 || text[cursor] is not (' ' or '\t' or '\r' or '\n'))
            return false;
        while (cursor >= 0 && char.IsWhiteSpace(text[cursor])) cursor--;
        var numEnd = cursor + 1;
        while (cursor >= 0 && char.IsDigit(text[cursor])) cursor--;
        if (numEnd == cursor + 1)
            return false;
        return int.TryParse(text[(cursor + 1)..numEnd], out number);
    }
}