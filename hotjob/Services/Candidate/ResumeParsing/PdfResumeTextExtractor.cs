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

    // Fail-closed collection bounds: legit CV PDFs (even 5 MB) sit far
    // below these; crafted repeated-header streams hit them immediately.
    private const int MaxCollectedObjects = 100_000;
    private const long MaxRetainedChars = 32_000_000;

    private const string UnresolvedFilter = "\0unresolved";

    internal sealed class ParsedPdf
    {
        public required List<(string DictionaryText, byte[] Data, IReadOnlyList<string> Filters, bool? LzwEarlyChange)> Streams { get; init; }
        public required List<string> ObjectTexts { get; init; }
        public required IReadOnlyDictionary<(int Number, int Generation), string> ObjectsByKey { get; init; }
    }

    private sealed class RawObject
    {
        public required int Number { get; init; }
        public required int Generation { get; init; }
        public required int HeaderAt { get; init; }
        public required int NumStart { get; init; }
        public required int NumLength { get; init; }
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
            // Only the terminal filter of an image stream (DCT/JPX/CCITT/JBIG2
            // with /Subtype /Image) is exempt: PdfPig never turns pixel data
            // into text. Filters before it (e.g. ASCII85) still decode and
            // count toward the budget. Every other stream must decode within
            // budget; unknown filters and unresolvable references fail closed.
            if (IsTerminalImageCodecStream(stream.DictionaryText, stream.Filters, parsed.ObjectsByKey))
            {
                if (stream.Filters.Count > 1)
                    total += DecodeCapped(stream.Data, stream.Filters.Take(stream.Filters.Count - 1).ToArray(), stream.LzwEarlyChange, maxDecodedBytes - total, ct);
                continue;
            }
            total += DecodeCapped(stream.Data, stream.Filters, stream.LzwEarlyChange, maxDecodedBytes - total, ct);
            if (total > maxDecodedBytes)
                throw new InvalidDataException(CapExceededMessage);
        }
    }

    public static ParsedPdf Parse(ReadOnlySpan<byte> pdf, CancellationToken ct)
    {
        var text = Encoding.Latin1.GetString(pdf);
        var rawObjects = new List<RawObject>();
        var retainedChars = 0L;
        // Monotonic caches: candidate bodyStarts only move forward, so the
        // first "stream"/"endobj" at or after a bodyStart never moves back.
        // Reusing them keeps scan-all linear instead of rescanning per header.
        var nextStreamAt = -1;
        var nextEndObjAt = -1;
        var position = 0;
        while (position < text.Length)
        {
            ct.ThrowIfCancellationRequested();
            var objAt = text.IndexOf("obj", position, StringComparison.Ordinal);
            if (objAt < 0)
                break;
            if (!TryParseHeader(text, objAt, out var number, out var generation, out var bodyStart, out var numStart, out var numLength))
            {
                position = objAt + 3;
                continue;
            }

            if (nextStreamAt < bodyStart)
                nextStreamAt = text.IndexOf("stream", bodyStart, StringComparison.Ordinal);
            var streamAt = nextStreamAt;
            if (nextEndObjAt < bodyStart)
                nextEndObjAt = text.IndexOf("endobj", bodyStart, StringComparison.Ordinal);
            var endObjAt = nextEndObjAt;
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

            retainedChars += dictText.Length + (Math.Min(endObjAt, text.Length) - bodyStart);
            if (rawObjects.Count >= MaxCollectedObjects || retainedChars > MaxRetainedChars)
                throw new InvalidDataException("PDF object count or retained content exceeds the limit.");

            rawObjects.Add(new RawObject
            {
                Number = number,
                Generation = generation,
                HeaderAt = objAt,
                NumStart = numStart,
                NumLength = numLength,
                DictText = dictText,
                BodyText = text[bodyStart..Math.Min(endObjAt, text.Length)],
                DataStart = dataStart,
                DataEnd = dataEnd
            });
            // Never jump over stream data: an object PdfPig reaches via xref
            // may physically sit inside another stream's apparent data
            // (phantom "endstream/endobj" desync). Collect every plausible
            // header; stream boundaries are bounded later by resolved
            // lengths in Slice(). Implausible hits fail TryParseHeader.
            position = objAt + 3;
        }

        // Key by (number, generation): PdfPig resolves references through the
        // xref entry for that exact generation, so a later duplicate object
        // with another generation must never shadow the referenced one.
        // Range-aware dedupe: a candidate whose header lies inside another
        // object's resolved stream data range is stream content (e.g. literal
        // "7 0 obj" text in an uncompressed stream), not a real object, so it
        // must not trigger the duplicate check. Dropped candidates still
        // count as streams below, so a bomb hidden inside apparent stream
        // data stays capped. Two iterations: resolving indirect lengths may
        // need a map already cleaned of in-range candidates.
        var dedupeCandidates = rawObjects;
        for (var iteration = 0; iteration < 2; iteration++)
        {
            var tentative = new Dictionary<(int Number, int Generation), string>();
            foreach (var raw in dedupeCandidates)
                tentative.TryAdd((raw.Number, raw.Generation), raw.BodyText ?? raw.DictText);
            var ranges = new List<(int Start, int End)>();
            foreach (var raw in dedupeCandidates)
            {
                if (raw.DataStart >= 0)
                    ranges.Add((raw.DataStart, ResolveStreamRangeEnd(pdf, raw, tentative)));
            }
            var sortedRanges = ranges.OrderBy(range => range.Start).ToList();
            var inRange = new HashSet<RawObject>();
            var maxEnd = -1;
            var rangeIndex = 0;
            foreach (var raw in dedupeCandidates.OrderBy(candidate => candidate.HeaderAt))
            {
                while (rangeIndex < sortedRanges.Count && sortedRanges[rangeIndex].Start <= raw.HeaderAt)
                {
                    maxEnd = Math.Max(maxEnd, sortedRanges[rangeIndex].End);
                    rangeIndex++;
                }
                if (raw.HeaderAt < maxEnd)
                    inRange.Add(raw);
            }
            if (inRange.Count == 0)
                break;
            dedupeCandidates = dedupeCandidates.Where(raw => !inRange.Contains(raw)).ToList();
        }

        // Fail-closed tradeoff: a dropped in-range candidate colliding with a
        // survivor on (number, generation) with a different body is
        // indistinguishable from a real object hidden in stream data that
        // PdfPig reaches via xref, so reject. This re-rejects literal object
        // syntax in stream data that reuses a real object's key with a
        // different body; non-colliding literal syntax stays accepted.
        var survivorSet = new HashSet<RawObject>(dedupeCandidates);
        var survivorBodies = new Dictionary<(int Number, int Generation), string>();
        foreach (var raw in dedupeCandidates)
            survivorBodies.TryAdd((raw.Number, raw.Generation), (raw.BodyText ?? raw.DictText).Trim());
        // Dropped bodies retained by key, including mid-digit-run suffix
        // aliases an xref offset could target ("17 0 obj" also exposes key 7),
        // for the ObjStm expansion check below.
        var droppedBodies = new Dictionary<(int Number, int Generation), string>();
        foreach (var raw in rawObjects)
        {
            if (survivorSet.Contains(raw))
                continue;
            var body = (raw.BodyText ?? raw.DictText).Trim();
            var keys = new List<(int Number, int Generation)> { (raw.Number, raw.Generation) };
            var digits = text[raw.NumStart..(raw.NumStart + raw.NumLength)];
            for (var split = 1; split < digits.Length; split++)
            {
                if (int.TryParse(digits[split..], out var suffixNumber))
                    keys.Add((suffixNumber, raw.Generation));
            }
            foreach (var key in keys)
            {
                // Dropped-vs-dropped collisions count too: an apparent
                // stream's range can cover both the phantom and the real
                // object (fake-length streams), leaving no survivor.
                if (droppedBodies.TryGetValue(key, out var droppedBody)
                    && !string.Equals(droppedBody, body, StringComparison.Ordinal))
                    throw new InvalidDataException($"Duplicate PDF object {key.Number} {key.Generation} with differing bodies.");
                droppedBodies.TryAdd(key, body);
                if (survivorBodies.TryGetValue(key, out var survivorBody)
                    && !string.Equals(survivorBody, body, StringComparison.Ordinal))
                    throw new InvalidDataException($"Duplicate PDF object {key.Number} {key.Generation} with differing bodies.");
            }
        }

        var objectsByKey = new Dictionary<(int Number, int Generation), string>();
        foreach (var raw in dedupeCandidates)
            AddObjectBody(objectsByKey, (raw.Number, raw.Generation), raw.BodyText ?? raw.DictText);

        var objectTexts = rawObjects.Select(raw => raw.DictText).ToList();

        // Expand object streams so indirect references into them resolve.
        foreach (var raw in rawObjects.Where(raw => raw.DataStart >= 0).ToList())
        {
            ct.ThrowIfCancellationRequested();
            if (!DecodeNameEscapes(raw.DictText).Contains("/ObjStm", StringComparison.Ordinal))
                continue;
            var filters = ResolveFilters(raw.DictText, objectsByKey);
            var data = Slice(pdf, raw, objectsByKey);
            var decoded = DecodeToBytes(data, filters, 10 * 1024 * 1024, ct, ResolveLzwEarlyChange(raw.DictText, objectsByKey));
            if (decoded is null)
                continue;
            ExpandObjectStream(decoded, raw.DictText, objectsByKey, objectTexts, droppedBodies, ref retainedChars);
        }

        var streams = new List<(string, byte[], IReadOnlyList<string>, bool?)>();
        foreach (var raw in rawObjects.Where(raw => raw.DataStart >= 0))
        {
            ct.ThrowIfCancellationRequested();
            var filters = ResolveFilters(raw.DictText, objectsByKey);
            streams.Add((raw.DictText, Slice(pdf, raw, objectsByKey), filters, ResolveLzwEarlyChange(raw.DictText, objectsByKey)));
        }

        return new ParsedPdf { Streams = streams, ObjectTexts = objectTexts, ObjectsByKey = objectsByKey };
    }

    public static bool HasJavaScriptAction(IEnumerable<string> objectTexts)
    {
        foreach (var text in objectTexts)
        {
            // PDF name tokens may hex-escape bytes (#41 = 'A'); PdfPig decodes
            // them, so decode before matching or /Open#41ction slips through.
            var decoded = DecodeNameEscapes(text);
            if (HasNameToken(decoded, "JavaScript") || HasNameToken(decoded, "OpenAction")
                || HasNameToken(decoded, "JS") || HasNameToken(decoded, "AA"))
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

    private static string DecodeNameEscapes(string text)
    {
        if (!text.Contains('#'))
            return text;
        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '#' && i + 2 < text.Length
                && Uri.IsHexDigit(text[i + 1]) && Uri.IsHexDigit(text[i + 2]))
            {
                builder.Append((char)(HexValue(text[i + 1]) * 16 + HexValue(text[i + 2])));
                i += 2;
            }
            else
            {
                builder.Append(text[i]);
            }
        }
        return builder.ToString();
    }

    private static bool TryReadPdfName(string text, int slashIndex, out string name, out int endIndex)
    {
        name = string.Empty;
        endIndex = slashIndex;
        if (slashIndex < 0 || slashIndex >= text.Length || text[slashIndex] != '/')
            return false;
        var builder = new StringBuilder();
        var index = slashIndex + 1;
        while (index < text.Length && !IsPdfNameTerminator(text[index]))
        {
            if (text[index] == '#' && index + 2 < text.Length
                && Uri.IsHexDigit(text[index + 1]) && Uri.IsHexDigit(text[index + 2]))
            {
                builder.Append((char)(HexValue(text[index + 1]) * 16 + HexValue(text[index + 2])));
                index += 3;
            }
            else
            {
                builder.Append(text[index]);
                index++;
            }
        }
        name = builder.ToString();
        endIndex = index;
        return name.Length > 0;
    }

    private static int HexValue(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => 0
    };

    private static bool IsPdfWhitespace(char c) => c is '\t' or '\n' or '\f' or '\r' or ' ' or '\0';

    private static bool IsPdfNameTerminator(char c) =>
        IsPdfWhitespace(c) || c is '(' or ')' or '<' or '>' or '[' or ']' or '{' or '}' or '/' or '%';

    // Same (number, generation) twice with different bodies means the file
    // disagrees with itself about what a reference resolves to; PdfPig picks
    // by xref offset while a linear scan picks by position, so fail closed.
    // This also stops an ObjStm member shadowing a plain object.
    private static void AddObjectBody(
        Dictionary<(int Number, int Generation), string> objectsByKey,
        (int Number, int Generation) key, string body)
    {
        if (objectsByKey.TryGetValue(key, out var existing))
        {
            if (!string.Equals(existing.Trim(), body.Trim(), StringComparison.Ordinal))
                throw new InvalidDataException($"Duplicate PDF object {key.Number} {key.Generation} with differing bodies.");
            return;
        }
        objectsByKey[key] = body;
    }

    // End of a stream's data by resolved /Length (direct, or indirect via
    // the tentative map). Unresolved length means no trustworthy range.
    private static int ResolveStreamRangeEnd(
        ReadOnlySpan<byte> pdf, RawObject raw,
        Dictionary<(int Number, int Generation), string> tentative)
    {
        var length = ParseDirectLongValue(raw.DictText, "Length");
        if (length is null)
        {
            var indirect = ParseIndirectLength(raw.DictText);
            if (indirect is { } key && tentative.TryGetValue(key, out var body)
                && long.TryParse(FirstInteger(body), out var resolved))
                length = resolved;
        }
        if (length is null || length.Value < 0)
            return raw.DataStart;
        var end = (long)raw.DataStart + length.Value;
        return end >= pdf.Length ? pdf.Length : (int)end;
    }

    private static bool IsTerminalImageCodecStream(
        string dictText, IReadOnlyList<string> filters,
        IReadOnlyDictionary<(int Number, int Generation), string> objectsByKey)
    {
        if (filters.Count == 0)
            return false;
        if (filters[^1] is not ("DCTDecode" or "JPXDecode" or "CCITTFaxDecode" or "JBIG2Decode"))
            return false;
        var decoded = DecodeNameEscapes(dictText);
        var index = 0;
        while ((index = decoded.IndexOf("/Subtype", index, StringComparison.Ordinal)) >= 0)
        {
            var after = index + "/Subtype".Length;
            if (after < decoded.Length && !IsPdfNameTerminator(decoded[after]))
            {
                index = after;
                continue;
            }
            var value = decoded[after..].TrimStart();
            if (value.StartsWith('/'))
                return TryReadPdfName(value, 0, out var subtype, out _) && subtype == "Image";
            var (number, generation) = ParseIndirectReference(value);
            return number >= 0 && generation >= 0
                && objectsByKey.TryGetValue((number, generation), out var target)
                && IsImageNameValue(target);
        }
        return false;
    }

    private static bool IsImageNameValue(string text)
    {
        var trimmed = text.TrimStart();
        return trimmed.StartsWith('/') && TryReadPdfName(trimmed, 0, out var name, out _) && name == "Image";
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
        // The first endobj after the header may sit inside stream data
        // (phantom objects), so it cannot bound the endstream search: an
        // indirect-length stream's real endstream can lie past it. Slice()
        // bounds the counted bytes by the resolved indirect length.
        var endstreamAt = text.IndexOf("endstream", dataStart, StringComparison.Ordinal);
        if (endstreamAt >= 0)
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
        // An indirect /Length ("10 0 R") is not a direct length: its leading
        // digits must never position the scan (that desyncs object parsing
        // from the xref view PdfPig uses). Fall back to endstream search;
        // Slice() applies the resolved indirect length afterwards.
        var length = ParseDirectLongValue(dictText, "Length");
        if (length is null || length.Value < 0)
            return null;
        var end = (long)dataStart + length.Value;
        return end <= pdf.Length ? (int)end : pdf.Length;
    }

    private static bool IsIndirectReferenceString(string value)
    {
        var parts = value.TrimStart().Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 3 && parts[2] == "R"
            && int.TryParse(parts[0], out _) && int.TryParse(parts[1], out _);
    }

    private static long? ParseDirectLongValue(string dictText, string key)
    {
        var value = FindValueToken(dictText, key);
        if (value is null || IsIndirectReferenceString(value))
            return null;
        var trimmed = value.TrimStart();
        var end = 0;
        while (end < trimmed.Length && char.IsDigit(trimmed[end])) end++;
        return end > 0 && long.TryParse(trimmed[..end], out var parsed) ? parsed : null;
    }

    private static byte[] Slice(ReadOnlySpan<byte> pdf, RawObject raw, Dictionary<(int Number, int Generation), string> objectsByKey)
    {
        var end = raw.DataEnd;
        var indirectLength = ParseIndirectLength(raw.DictText);
        if (indirectLength is { } length && objectsByKey.TryGetValue(length, out var body)
            && long.TryParse(FirstInteger(body), out var resolvedLength) && resolvedLength >= 0)
        {
            var resolvedEnd = (long)raw.DataStart + resolvedLength;
            end = resolvedEnd >= pdf.Length ? pdf.Length : (int)resolvedEnd;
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
        if (value is null || IsIndirectReferenceString(value))
            return null;
        var trimmed = value.TrimStart();
        var end = 0;
        while (end < trimmed.Length && char.IsDigit(trimmed[end])) end++;
        return end > 0 && int.TryParse(trimmed[..end], out var parsed) ? parsed : null;
    }

    private static (int Number, int Generation)? ParseIndirectLength(string dictText)
    {
        var value = FindValueToken(dictText, "Length");
        if (value is null)
            return null;
        var parts = value.TrimStart().Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 3 && parts[2] == "R" && int.TryParse(parts[0], out var number) && int.TryParse(parts[1], out var generation)
            ? (number, generation) : null;
    }

    private static (int Number, int Generation) ParseIndirectReference(string value)
    {
        var parts = value.TrimStart().Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        return (parts.Length >= 3 && int.TryParse(parts[0], out var n) ? n : -1,
            parts.Length >= 3 && int.TryParse(parts[1], out var g) ? g : -1);
    }

    private static string? FindValueToken(string dictText, string key)
    {
        var index = 0;
        while ((index = dictText.IndexOf('/', index)) >= 0)
        {
            if (TryReadPdfName(dictText, index, out var name, out var endIndex))
            {
                if (string.Equals(name, key, StringComparison.Ordinal))
                    return dictText[endIndex..];
                index = endIndex;
            }
            else
            {
                index++;
            }
        }
        return null;
    }

    private static IReadOnlyList<string> ResolveFilters(string dictText, Dictionary<(int Number, int Generation), string> objectsByKey)
    {
        var value = FindValueToken(dictText, "Filter") ?? FindValueToken(dictText, "F");
        if (value is null)
            return [];
        // null means the reference chain could not be fully resolved; the
        // sentinel makes DecodeCapped fail closed instead of skipping it.
        return ParseFilterValue(value, objectsByKey, new HashSet<(int Number, int Generation)>()) ?? [UnresolvedFilter];
    }

    private static IReadOnlyList<string>? ParseFilterValue(
        string value, Dictionary<(int Number, int Generation), string> objectsByKey, HashSet<(int Number, int Generation)> visited)
    {
        var trimmed = value.TrimStart();
        if (trimmed.StartsWith('['))
        {
            var close = trimmed.IndexOf(']');
            var inside = close >= 0 ? trimmed[1..close] : trimmed[1..];
            return ParseFilterArray(inside, objectsByKey, visited);
        }
        if (trimmed.StartsWith('/'))
        {
            return TryReadPdfName(trimmed, 0, out var name, out _)
                ? [NormalizeFilter(name)]
                : null;
        }
        var (number, generation) = ParseIndirectReference(trimmed);
        if (number < 0 || generation < 0)
            return null;
        var branch = new HashSet<(int Number, int Generation)>(visited);
        if (!branch.Add((number, generation)) || !objectsByKey.TryGetValue((number, generation), out var target))
            return null;
        return ParseFilterValue(target, objectsByKey, branch);
    }

    private static IReadOnlyList<string>? ParseFilterArray(
        string inside, Dictionary<(int Number, int Generation), string> objectsByKey, HashSet<(int Number, int Generation)> visited)
    {
        var filters = new List<string>();
        var index = 0;
        while (index < inside.Length)
        {
            var current = inside[index];
            if (IsPdfWhitespace(current))
            {
                index++;
                continue;
            }
            if (current == '/')
            {
                if (!TryReadPdfName(inside, index, out var name, out var end))
                    return null;
                filters.Add(NormalizeFilter(name));
                index = end;
                continue;
            }
            if (char.IsDigit(current))
            {
                var (number, generation) = ParseIndirectReference(inside[index..]);
                if (number < 0 || generation < 0)
                    return null;
                var branch = new HashSet<(int Number, int Generation)>(visited);
                if (!branch.Add((number, generation)) || !objectsByKey.TryGetValue((number, generation), out var target))
                    return null;
                var resolved = ParseFilterValue(target, objectsByKey, branch);
                if (resolved is null)
                    return null;
                filters.AddRange(resolved);
                var cursor = index;
                while (cursor < inside.Length && char.IsDigit(inside[cursor])) cursor++;
                while (cursor < inside.Length && IsPdfWhitespace(inside[cursor])) cursor++;
                while (cursor < inside.Length && char.IsDigit(inside[cursor])) cursor++;
                while (cursor < inside.Length && IsPdfWhitespace(inside[cursor])) cursor++;
                if (cursor >= inside.Length || inside[cursor] != 'R')
                    return null;
                index = cursor + 1;
                continue;
            }
            return null;
        }
        return filters;
    }

    /// <summary>EarlyChange as PdfPig reads it: default true, 0/1 from DecodeParms (direct or indirect). Null when present but unresolvable.</summary>
    private static bool? ResolveLzwEarlyChange(string dictText, Dictionary<(int Number, int Generation), string> objectsByKey)
    {
        var direct = ParseEarlyChangeValue(FindValueToken(dictText, "EarlyChange"));
        if (direct is not null)
            return direct >= 0 ? direct == 1 : null;
        var parms = FindValueToken(dictText, "DecodeParms") ?? FindValueToken(dictText, "DP");
        if (parms is null)
            return true;
        var trimmed = parms.TrimStart();
        string? parmsText = null;
        if (trimmed.StartsWith('/'))
        {
            return null;
        }
        if (trimmed.Length > 0 && char.IsDigit(trimmed[0]))
        {
            var (number, generation) = ParseIndirectReference(trimmed);
            if (number < 0 || generation < 0 || !objectsByKey.TryGetValue((number, generation), out parmsText))
                return null;
        }
        else
        {
            parmsText = trimmed;
        }
        var nested = ParseEarlyChangeValue(FindValueToken(parmsText, "EarlyChange"));
        return nested is null ? true : nested >= 0 ? nested == 1 : null;
    }

    private static int? ParseEarlyChangeValue(string? value)
    {
        if (value is null || IsIndirectReferenceString(value))
            return -1;
        var trimmed = value.TrimStart();
        var end = 0;
        while (end < trimmed.Length && char.IsDigit(trimmed[end])) end++;
        if (end == 0 || !int.TryParse(trimmed[..end], out var parsed))
            return -1;
        return parsed is 0 or 1 ? parsed : -1;
    }
    private static string NormalizeFilter(string name) => name switch
    {
        "FlateDecode" or "Fl" => "FlateDecode",
        "ASCII85Decode" or "A85" => "ASCII85Decode",
        "ASCIIHexDecode" or "AHx" => "ASCIIHexDecode",
        "RunLengthDecode" or "RL" => "RunLengthDecode",
        "LZWDecode" or "LZW" => "LZWDecode",
        "DCTDecode" or "DCT" => "DCTDecode",
        "CCITTFaxDecode" or "CCF" => "CCITTFaxDecode",
        _ => name
    };

    private static void ExpandObjectStream(
        byte[] decoded, string dictText, Dictionary<(int Number, int Generation), string> objectsByKey, List<string> objectTexts,
        IReadOnlyDictionary<(int Number, int Generation), string> droppedBodies, ref long retainedChars)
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
            // Expanded members retain memory in the map and texts, so they
            // count against the same retained-chars budget as scan candidates.
            retainedChars += body.Length;
            if (retainedChars > MaxRetainedChars)
                throw new InvalidDataException("PDF object count or retained content exceeds the limit.");
            // A member colliding with a dropped in-stream body under a
            // different content is a hidden-object shadow (pocI): fail
            // closed before installing it. Identical trimmed bodies are
            // safe to install (same resolution PdfPig's xref target gives).
            var memberKey = (Number: pairs[i].Number, Generation: 0);
            if (droppedBodies.TryGetValue(memberKey, out var droppedBody)
                && !string.Equals(droppedBody, body.Trim(), StringComparison.Ordinal))
                throw new InvalidDataException($"Duplicate PDF object {memberKey.Number} {memberKey.Generation} with differing bodies.");
            // Compressed objects always carry generation 0. AddObjectBody
            // fails closed if that member shadows a plain object.
            AddObjectBody(objectsByKey, memberKey, body);
            objectTexts.Add(body);
        }
    }

    private static long DecodeCapped(byte[] data, IReadOnlyList<string> filters, bool? earlyChange, long budget, CancellationToken ct)
    {
        if (budget < 0)
            throw new InvalidDataException(CapExceededMessage);
        var decoded = DecodeToBytes(data, filters, budget, ct, earlyChange, out var unsupported);
        // Fail closed: an unknown filter, an unresolvable reference, or a
        // stream our decoders cannot read must not skip the cap silently.
        if (unsupported || decoded is null)
            throw new InvalidDataException("Unsupported or unresolvable PDF stream.");
        return decoded.Length;
    }

    private static byte[]? DecodeToBytes(byte[] data, IReadOnlyList<string> filters, long budget, CancellationToken ct, bool? earlyChange, out bool unsupported)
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
                    case "LZWDecode":
                        if (earlyChange is null)
                        {
                            unsupported = true;
                            return null;
                        }
                        current = DecodeLzw(current, budget, ct, earlyChange.Value);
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

    private static byte[]? DecodeToBytes(byte[] data, IReadOnlyList<string> filters, long budget, CancellationToken ct, bool? earlyChange = null) =>
        DecodeToBytes(data, filters, budget, ct, earlyChange, out _);

    /// <summary>PDF LZWDecode, counting output against the budget. Code length grows at the EarlyChange point PdfPig uses (verified against its LzwFilter).</summary>
    private static byte[] DecodeLzw(byte[] data, long budget, CancellationToken ct, bool earlyChange)
    {
        using var output = new MemoryStream();
        var dictionary = new List<byte[]>(4096);
        void Reset()
        {
            dictionary.Clear();
            for (var i = 0; i < 256; i++)
                dictionary.Add([(byte)i]);
            dictionary.Add([]);
            dictionary.Add([]);
        }
        Reset();
        var codeLength = 9;
        byte[]? previous = null;
        var bitPosition = 0;
        int ReadCode(int length)
        {
            if (bitPosition + length > data.Length * 8)
                return -1;
            var value = 0;
            for (var i = 0; i < length; i++)
            {
                value = (value << 1) | ((data[bitPosition >> 3] >> (7 - (bitPosition & 7))) & 1);
                bitPosition++;
            }
            return value;
        }
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var code = ReadCode(codeLength);
            if (code < 0)
                break;
            if (code == 256)
            {
                Reset();
                codeLength = 9;
                previous = null;
                continue;
            }
            if (code == 257)
                break;
            byte[] entry;
            if (code < dictionary.Count)
                entry = dictionary[code];
            else if (code == dictionary.Count && previous is not null)
                entry = previous.Concat(new[] { previous[0] }).ToArray();
            else
                throw new InvalidDataException();
            if (entry.Length == 0)
                throw new InvalidDataException();
            if (output.Length + entry.Length > budget)
                throw new InvalidDataException(CapExceededMessage);
            output.Write(entry);
            if (previous is not null && dictionary.Count < 4096)
            {
                dictionary.Add(previous.Concat(new[] { entry[0] }).ToArray());
                var threshold = (1 << codeLength) - (earlyChange ? 1 : 0);
                if (codeLength < 12 && dictionary.Count == threshold)
                    codeLength++;
            }
            previous = entry;
        }
        return output.ToArray();
    }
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

    private static bool TryParseHeader(string text, int objAt, out int number, out int generation, out int bodyStart, out int numStart, out int numLength)
    {
        number = -1;
        generation = -1;
        numStart = -1;
        numLength = 0;
        bodyStart = objAt + 3;
        // Scan backwards over PDF whitespace and comments: <num> <gen> obj
        // may be separated by newlines, tabs, or % comments, all of which
        // PdfPig accepts via the xref table.
        var cursor = objAt - 1;
        if (!SkipPdfSpaceBackward(text, ref cursor) || cursor < 0 || !char.IsDigit(text[cursor]))
            return false;
        var genEnd = cursor + 1;
        while (cursor >= 0 && char.IsDigit(text[cursor])) cursor--;
        var genStart = cursor + 1;
        if (genEnd == genStart)
            return false;
        if (!SkipPdfSpaceBackward(text, ref cursor) || cursor < 0 || !char.IsDigit(text[cursor]))
            return false;
        var numEnd = cursor + 1;
        while (cursor >= 0 && char.IsDigit(text[cursor])) cursor--;
        if (numEnd == cursor + 1)
            return false;
        // No letter guard: "xxxx7 0 obj" inside stream data is a header
        // PdfPig can reach via an xref offset at the "7", so it must collect
        // (and then collide-throw) instead of being skipped as junk.
        numStart = cursor + 1;
        numLength = numEnd - numStart;
        return int.TryParse(text[numStart..numEnd], out number)
            && int.TryParse(text[genStart..genEnd], out generation);
    }

    private static bool SkipPdfSpaceBackward(string text, ref int cursor)
    {
        var skipped = false;
        while (true)
        {
            while (cursor >= 0 && IsPdfWhitespace(text[cursor]))
            {
                cursor--;
                skipped = true;
            }
            if (cursor < 0)
                return skipped;
            // A comment runs from % to end-of-line; when scanning backwards
            // the cursor sits at its last char, so jump to just before %.
            var lineStart = cursor;
            while (lineStart >= 0 && text[lineStart] is not ('\r' or '\n')) lineStart--;
            var start = lineStart + 1;
            var percent = text.IndexOf('%', start, cursor - start + 1);
            if (percent < 0)
                return skipped;
            cursor = percent - 1;
            skipped = true;
        }
    }
}
