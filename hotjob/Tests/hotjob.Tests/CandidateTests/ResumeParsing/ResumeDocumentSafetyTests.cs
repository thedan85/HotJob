using System.IO.Compression;
using System.Text;
using hotjob.Services.Candidate.ResumeParsing;
using hotjob.Tests.Support.ResumeParsing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Tokens;

namespace hotjob.Tests.CandidateTests.ResumeParsing;

public sealed class ResumeDocumentSafetyTests
{
    [Fact]
    public async Task RealPasswordProtectedAndImageOnlyPdf_AreFriendly()
    {
        var protectedPdf = SpecialPdfFactory.PasswordProtected("fixture-password");
        using (var readable = PdfDocument.Open(protectedPdf, new ParsingOptions { Password = "fixture-password" }))
            Assert.Contains("Skills", readable.GetPage(1).Text);
        var imagePdf = SpecialPdfFactory.ImageOnly();
        using (var readable = PdfDocument.Open(imagePdf))
            Assert.NotEmpty(readable.GetPage(1).GetImages());
        foreach (var bytes in new[] { protectedPdf, imagePdf })
        {
            var result = await new ResumeExtractionRunner(TimeProvider.System)
                .RunAsync(ct => new PdfResumeTextExtractor().Extract(bytes, ct), default);
            Assert.False(result.Success);
            Assert.Contains("manually", string.Join(" ", result.Errors));
        }
    }
    [Fact]
    public async Task PdfCharacterCap()
    {
        var bytes = ResumeDocumentFactory.Pdf(new string('A', 105_000));
        var result = await new ResumeExtractionRunner(TimeProvider.System)
            .RunAsync(ct => new PdfResumeTextExtractor().Extract(bytes, ct), default);
        Assert.True(result.Success);
        Assert.Equal(100_000, result.Data!.Text.Length);
        Assert.NotEmpty(result.Data.Warnings);
    }
    [Theory]
    [InlineData(11, 1)]
    [InlineData(9, 3)]
    public void ExpandedArchiveLimits_AreEnforced(int megabytes, int entries)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("word/document.xml").Open())) writer.Write("<x/>");
            var data = new byte[megabytes * 1024 * 1024];
            // Compressible enough for 5MB input, but not a >200:1 entry: repeated random 8KB blocks.
            var block = new byte[8192]; new Random(123).NextBytes(block);
            for (var offset = 0; offset < data.Length; offset += block.Length)
                block.AsSpan(0, Math.Min(block.Length, data.Length - offset)).CopyTo(data.AsSpan(offset));
            for (var i = 0; i < entries; i++)
            { using var target = zip.CreateEntry($"binary{i}", CompressionLevel.Optimal).Open(); target.Write(data); }
        }
        Assert.Throws<InvalidDataException>(() => new DocxArchiveGuard().Validate(memory.ToArray(), default));
    }
    [Fact]
    public void PdfFlateBomb_SingleStreamDecodingBeyondCap_IsRejected()
    {
        byte[] compressed;
        using (var buffer = new MemoryStream())
        {
            using (var zlib = new ZLibStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
            {
                var plain = new byte[11 * 1024 * 1024];
                Array.Fill(plain, (byte)'A');
                zlib.Write(plain);
            }
            compressed = buffer.ToArray();
        }

        using var output = new MemoryStream();
        void Write(string value) => output.Write(Encoding.ASCII.GetBytes(value));
        var offsets = new List<long> { 0 };
        void Obj(int number, string value)
        {
            offsets.Add(output.Position);
            Write($"{number} 0 obj\n{value}\nendobj\n");
        }
        Write("%PDF-1.4\n");
        Obj(1, "<< /Type /Catalog /Pages 2 0 R >>");
        Obj(2, "<< /Type /Pages /Count 1 /Kids [3 0 R] >>");
        Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>");
        offsets.Add(output.Position);
        Write($"4 0 obj\n<< /Length {compressed.Length} /Filter /FlateDecode >>\nstream\n");
        output.Write(compressed);
        Write("\nendstream\nendobj\n");
        Obj(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        var xref = output.Position;
        Write("xref\n0 6\n0000000000 65535 f \n");
        foreach (var offset in offsets.Skip(1)) Write($"{offset:D10} 00000 n \n");
        Write($"trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");

        Assert.Throws<InvalidDataException>(
            () => new PdfResumeTextExtractor().Extract(output.ToArray(), default));
    }

    [Theory]
    [InlineData("ascii85")]
    [InlineData("rawdeflate")]
    [InlineData("endstream")]
    [InlineData("longdict")]
    [InlineData("objstm")]
    [InlineData("newline-header")]
    [InlineData("tab-header")]
    [InlineData("comment-header")]
    [InlineData("hex-filter")]
    [InlineData("depth4-filter")]
    [InlineData("lzw")]
    public void PdfFlateBomb_BypassVariants_AreRejected(string variant)
    {
        var bombPlain = new byte[11 * 1024 * 1024];
        Array.Fill(bombPlain, (byte)'A');
        byte[] pdf;
        switch (variant)
        {
            case "ascii85":
            {
                var compressed = ZlibCompress(bombPlain);
                var encoded = Ascii85Encode(compressed);
                pdf = BuildPdf(
                    (1, "<< /Type /Catalog /Pages 2 0 R >>"),
                    (2, "<< /Type /Pages /Count 1 /Kids [3 0 R] >>"),
                    (3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>"),
                    (4, StreamBody($"<< /Length {encoded.Length} /Filter [/ASCII85Decode /FlateDecode] >>", System.Text.Encoding.ASCII.GetBytes(encoded))),
                    (5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"));
                break;
            }
            case "rawdeflate":
            {
                var compressed = DeflateCompress(bombPlain);
                pdf = BuildPdf(
                    (1, "<< /Type /Catalog /Pages 2 0 R >>"),
                    (2, "<< /Type /Pages /Count 1 /Kids [3 0 R] >>"),
                    (3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>"),
                    (4, StreamBody($"<< /Length {compressed.Length} /Filter /FlateDecode >>", compressed)),
                    (5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"));
                break;
            }
            case "endstream":
            {
                var payload = (byte[])bombPlain.Clone();
                "endstream"u8.CopyTo(payload.AsSpan(1000));
                var compressed = StoredZlibCompress(payload);
                pdf = BuildPdf(
                    (1, "<< /Type /Catalog /Pages 2 0 R >>"),
                    (2, "<< /Type /Pages /Count 1 /Kids [3 0 R] >>"),
                    (3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>"),
                    (4, StreamBody($"<< /Length {compressed.Length} /Filter /FlateDecode >>", compressed)),
                    (5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"));
                break;
            }
            case "longdict":
            {
                var compressed = ZlibCompress(bombPlain);
                var padding = new string('a', 9000);
                pdf = BuildPdf(
                    (1, "<< /Type /Catalog /Pages 2 0 R >>"),
                    (2, "<< /Type /Pages /Count 1 /Kids [3 0 R] >>"),
                    (3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>"),
                    (4, StreamBody($"<< /Length {compressed.Length} /Filter /FlateDecode /Padding <{padding}> >>", compressed)),
                    (5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"));
                break;
            }
            case "newline-header":
            case "tab-header":
            case "comment-header":
            {
                var compressed = ZlibCompress(bombPlain);
                var separator = variant switch { "newline-header" => "\n", "tab-header" => "\t", _ => " %bomb\n" };
                pdf = BuildPdfWithSeparator(separator,
                    (1, "<< /Type /Catalog /Pages 2 0 R >>"),
                    (2, "<< /Type /Pages /Count 1 /Kids [3 0 R] >>"),
                    (3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>"),
                    (4, StreamBody($"<< /Length {compressed.Length} /Filter /FlateDecode >>", compressed)),
                    (5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"));
                break;
            }
            case "hex-filter":
            {
                var compressed = ZlibCompress(bombPlain);
                pdf = BuildPdf(
                    (1, "<< /Type /Catalog /Pages 2 0 R >>"),
                    (2, "<< /Type /Pages /Count 1 /Kids [3 0 R] >>"),
                    (3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>"),
                    (4, StreamBody($"<< /Length {compressed.Length} /Filter /Flate#44ecode >>", compressed)),
                    (5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"));
                break;
            }
            case "depth4-filter":
            {
                var compressed = ZlibCompress(bombPlain);
                pdf = BuildPdf(
                    (1, "<< /Type /Catalog /Pages 2 0 R >>"),
                    (2, "<< /Type /Pages /Count 1 /Kids [3 0 R] >>"),
                    (3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>"),
                    (4, StreamBody($"<< /Length {compressed.Length} /Filter 6 0 R >>", compressed)),
                    (5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
                    (6, "7 0 R"),
                    (7, "8 0 R"),
                    (8, "9 0 R"),
                    (9, "/FlateDecode"));
                break;
            }
            case "lzw":
            {
                var compressed = LzwCompress(bombPlain);
                pdf = BuildPdf(
                    (1, "<< /Type /Catalog /Pages 2 0 R >>"),
                    (2, "<< /Type /Pages /Count 1 /Kids [3 0 R] >>"),
                    (3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>"),
                    (4, StreamBody($"<< /Length {compressed.Length} /Filter /LZWDecode >>", compressed)),
                    (5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"));
                break;
            }
            default:
            {
                var compressed = ZlibCompress(bombPlain);
                var objStmPlain = System.Text.Encoding.ASCII.GetBytes("7 0 /FlateDecode");
                var objStmData = ZlibCompress(objStmPlain);
                pdf = BuildPdf(
                    (1, "<< /Type /Catalog /Pages 2 0 R >>"),
                    (2, "<< /Type /Pages /Count 1 /Kids [3 0 R] >>"),
                    (3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>"),
                    (4, StreamBody($"<< /Length {compressed.Length} /Filter 7 0 R >>", compressed)),
                    (5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
                    (6, StreamBody($"<< /Type /ObjStm /Length {objStmData.Length} /Filter /FlateDecode /N 1 /First 4 >>", objStmData)));
                break;
            }
        }

        var parsed = PdfStreamScanner.Parse(pdf, default);
        Assert.True(parsed.Streams.Count >= 1, $"streams={parsed.Streams.Count} filters=[{string.Join(",", parsed.Streams.SelectMany(s => s.Filters))}] objects={parsed.ObjectTexts.Count}");

        Assert.Throws<InvalidDataException>(
            () => new PdfResumeTextExtractor().Extract(pdf, default));
    }

    [Fact]
    public void LzwTestEncoder_MatchesPdfPigDecoder()
    {
        var rng = new Random(42);
        var plain = new byte[200_000];
        for (var i = 0; i < plain.Length; i++) plain[i] = (byte)('A' + rng.Next(8));
        var encoded = LzwCompress(plain);
        var decoded = new LzwFilter().Decode(encoded.AsMemory(),
            new DictionaryToken(new Dictionary<NameToken, IToken>()), null!, 0);
        Assert.Equal(plain, decoded.ToArray());
    }

    [Fact]
    public void HexEscapedJavaScriptAction_IsDetected()
    {
        Assert.True(PdfStreamScanner.HasJavaScriptAction(
            ["<< /Open#41ction << /S /Java#53cript /#4AS (app.alert(1)) >> >>"]));
        var pdf = BuildPdf(
            (1, "<< /Type /Catalog /Pages 2 0 R /Open#41ction 6 0 R >>"),
            (2, "<< /Type /Pages /Count 1 /Kids [3 0 R] >>"),
            (3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>"),
            (4, StreamBody("<< /Length 2 >>", System.Text.Encoding.ASCII.GetBytes("BT"))),
            (5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
            (6, "<< /S /Java#53cript /#4AS (app.alert(1)) >>"));
        var result = global::hotjob.Services.Candidate.CvFileValidation.ValidateStructure(pdf, ".pdf", default);
        Assert.False(result.Success);
    }
    [Fact]
    public void PdfDuplicateGenerationFilter_Bypass_IsRejected()
    {
        var pdf = BuildDuplicateGenerationPdf(sameGeneration: false);
        var ex = Assert.Throws<InvalidDataException>(() => new PdfResumeTextExtractor().Extract(pdf, default));
        Assert.Equal(PdfStreamScanner.CapExceededMessage, ex.Message);
    }

    [Fact]
    public void PdfDuplicateObjectSameGeneration_IsRejected()
    {
        var pdf = BuildDuplicateGenerationPdf(sameGeneration: true);
        var ex = Assert.Throws<InvalidDataException>(() => new PdfResumeTextExtractor().Extract(pdf, default));
        Assert.Contains("Duplicate PDF object", ex.Message);
    }

    [Fact]
    public void PdfObjStmMemberShadowingPlainObject_IsRejected()
    {
        var bombPlain = new byte[11 * 1024 * 1024];
        Array.Fill(bombPlain, (byte)'A');
        var compressed = ZlibCompress(bombPlain);
        var objStmPlain = System.Text.Encoding.ASCII.GetBytes("7 0 /RunLengthDecode");
        var objStmData = ZlibCompress(objStmPlain);
        var pdf = BuildPdf(
            (1, "<< /Type /Catalog /Pages 2 0 R >>"),
            (2, "<< /Type /Pages /Count 1 /Kids [3 0 R] >>"),
            (3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>"),
            (4, StreamBody($"<< /Length {compressed.Length} /Filter 7 0 R >>", compressed)),
            (5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
            (6, StreamBody($"<< /Type /ObjStm /Length {objStmData.Length} /Filter /FlateDecode /N 1 /First 4 >>", objStmData)),
            (7, "/FlateDecode"));
        var ex = Assert.Throws<InvalidDataException>(() => new PdfResumeTextExtractor().Extract(pdf, default));
        Assert.Contains("Duplicate PDF object", ex.Message);
    }

    [Fact]
    public void PdfIndirectLengthPhantomDesync_Bypass_IsRejected()
    {
        var pdf = BuildIndirectLengthPhantomPdf();
        var ex = Assert.Throws<InvalidDataException>(() => new PdfResumeTextExtractor().Extract(pdf, default));
        Assert.True(ex.Message == PdfStreamScanner.CapExceededMessage || ex.Message.Contains("Duplicate PDF object"), ex.Message);
    }

    [Fact]
    public void PdfIndirectLengthEndstreamPhantom_Bypass_IsRejected()
    {
        var pdf = BuildIndirectLengthEndstreamPhantomPdf();
        using (var document = PdfDocument.Open(pdf))
        {
            var text = document.GetPage(1).Text;
            Assert.True(text.Length > 10_000_000, $"PdfPig extracted only {text.Length} chars");
        }
        var ex = Assert.Throws<InvalidDataException>(() => new PdfResumeTextExtractor().Extract(pdf, default));
        Assert.True(ex.Message == PdfStreamScanner.CapExceededMessage || ex.Message.Contains("Duplicate PDF object"), ex.Message);
    }

    private static byte[] BuildIndirectLengthEndstreamPhantomPdf()
    {
        var bombPlain = System.Text.Encoding.ASCII.GetBytes("BT /F1 24 Tf 100 700 Td (" + new string('A', 11_500_000) + ") Tj ET");
        var bombCompressed = ZlibCompress(bombPlain);
        var fakeLength = 0;
        byte[]? pdf = null;
        for (var iteration = 0; iteration < 8 && pdf is null; iteration++)
        {
            var phantom = "endstream\nendobj\n" + $"6 0 obj\n<< /Length {fakeLength} /Filter /RunLengthDecode >>\nstream\n" + new string('x', 50);
            var plain = System.Text.Encoding.ASCII.GetBytes(phantom);
            var decoyData = StoredZlibCompress(plain);
            using var output = new MemoryStream();
            void Write(string value) => output.Write(System.Text.Encoding.ASCII.GetBytes(value));
            var offsets = new long[11];
            Write("%PDF-1.4\n");
            offsets[1] = output.Position; Write("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
            offsets[2] = output.Position; Write("2 0 obj\n<< /Type /Pages /Count 1 /Kids [3 0 R] >>\nendobj\n");
            offsets[3] = output.Position; Write("3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 7 0 R >> >> /Contents 5 0 R >>\nendobj\n");
            offsets[4] = output.Position;
            Write("4 0 obj\n<< /Length 10 0 R /Filter /FlateDecode >>\nstream\n");
            output.Write(decoyData);
            Write("\nendstream\nendobj\n");
            offsets[5] = output.Position;
            Write($"5 0 obj\n<< /Length {bombCompressed.Length} /Filter /FlateDecode >>\nstream\n");
            output.Write(bombCompressed);
            output.Write(new byte[300]);
            var bombEnd = output.Position;
            Write("\nendstream\nendobj\n");
            offsets[7] = output.Position; Write("7 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n");
            offsets[10] = output.Position; Write($"10 0 obj\n{decoyData.Length}\nendobj\n");
            var builtText = System.Text.Encoding.Latin1.GetString(output.ToArray());
            var fakeHeader = $"6 0 obj\n<< /Length {fakeLength} /Filter /RunLengthDecode >>\nstream\n";
            var fakeHeaderAt = builtText.IndexOf(fakeHeader, StringComparison.Ordinal);
            Assert.True(fakeHeaderAt >= 0, "stored decoy payload must appear verbatim in the file");
            var required = bombEnd - (fakeHeaderAt + fakeHeader.Length);
            if (required == fakeLength)
            {
                var xref = output.Position;
                Write("xref\n0 11\n0000000000 65535 f \n");
                for (var i = 1; i <= 10; i++)
                    Write(offsets[i] == 0 ? "0000000000 65535 f \n" : $"{offsets[i]:D10} 00000 n \n");
                Write($"trailer\n<< /Size 11 /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
                pdf = output.ToArray();
            }
            else fakeLength = (int)required;
        }
        Assert.True(pdf is not null, "phantom fake length did not converge");
        return pdf!;
    }

    [Fact]
    public void PdfLzwEarlyChangeZeroBomb_IsRejected()
    {
        var bombPlain = new byte[11 * 1024 * 1024];
        Array.Fill(bombPlain, (byte)'A');
        var compressed = LzwCompressEc0(bombPlain);
        var pdf = BuildPdf(
            (1, "<< /Type /Catalog /Pages 2 0 R >>"),
            (2, "<< /Type /Pages /Count 1 /Kids [3 0 R] >>"),
            (3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>"),
            (4, StreamBody($"<< /Length {compressed.Length} /Filter /LZWDecode /DecodeParms << /EarlyChange 0 >> >>", compressed)),
            (5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"));
        var ex = Assert.Throws<InvalidDataException>(() => new PdfResumeTextExtractor().Extract(pdf, default));
        Assert.Equal(PdfStreamScanner.CapExceededMessage, ex.Message);
    }

    [Fact]
    public void LzwEarlyChangeZeroEncoder_MatchesPdfPigDecoder()
    {
        var content = System.Text.Encoding.ASCII.GetBytes("BT /F1 24 Tf 100 700 Td (HelloEC0) Tj ET");
        var encoded = LzwCompressEc0(content);
        var pdf = BuildPdf(
            (1, "<< /Type /Catalog /Pages 2 0 R >>"),
            (2, "<< /Type /Pages /Count 1 /Kids [3 0 R] >>"),
            (3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>"),
            (4, StreamBody($"<< /Length {encoded.Length} /Filter /LZWDecode /DecodeParms << /EarlyChange 0 >> >>", encoded)),
            (5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"));
        var result = new PdfResumeTextExtractor().Extract(pdf, default);
        Assert.Contains("HelloEC0", result.Text);
    }

    [Fact]
    public void PdfXrefStreamBomb_IsRejected()
    {
        var bombPlain = new byte[11 * 1024 * 1024];
        Array.Fill(bombPlain, (byte)'A');
        var compressed = ZlibCompress(bombPlain);
        using var output = new MemoryStream();
        void Write(string value) => output.Write(System.Text.Encoding.ASCII.GetBytes(value));
        void WriteBytes(byte[] value) => output.Write(value);
        var offsets = new long[7];
        Write("%PDF-1.5\n");
        offsets[1] = output.Position; Write("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        offsets[2] = output.Position; Write("2 0 obj\n<< /Type /Pages /Count 1 /Kids [3 0 R] >>\nendobj\n");
        offsets[3] = output.Position; Write("3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>\nendobj\n");
        offsets[4] = output.Position;
        Write($"4 0 obj\n<< /Length {compressed.Length} /Filter /FlateDecode >>\nstream\n");
        WriteBytes(compressed);
        Write("\nendstream\nendobj\n");
        offsets[5] = output.Position; Write("5 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n");
        var xrefEntries = new List<byte> { 0, 0, 0, 0, 0, 0xFF, 0xFF };
        for (var i = 1; i <= 5; i++)
        {
            xrefEntries.Add(1);
            xrefEntries.AddRange(BitConverter.GetBytes((uint)offsets[i]).Reverse());
            xrefEntries.AddRange(BitConverter.GetBytes((ushort)0).Reverse());
        }
        offsets[6] = output.Position;
        xrefEntries.Add(1);
        xrefEntries.AddRange(BitConverter.GetBytes((uint)offsets[6]).Reverse());
        xrefEntries.AddRange(BitConverter.GetBytes((ushort)0).Reverse());
        var xrefData = ZlibCompress(xrefEntries.ToArray());
        Write($"6 0 obj\n<< /Type /XRef /Size 7 /Root 1 0 R /W [1 4 2] /Length {xrefData.Length} /Filter /FlateDecode >>\nstream\n");
        WriteBytes(xrefData);
        Write("\nendstream\nendobj\n");
        Write($"startxref\n{offsets[6]}\n%%EOF\n");
        var ex = Assert.Throws<InvalidDataException>(() => new PdfResumeTextExtractor().Extract(output.ToArray(), default));
        Assert.Equal(PdfStreamScanner.CapExceededMessage, ex.Message);
    }

    [Fact]
    public void PdfChainedImageCodecWithIndirectSubtype_IsExempt()
    {
        var jpegBytes = System.Text.Encoding.ASCII.GetBytes("fake-jpeg-bytes");
        var hex = Convert.ToHexString(jpegBytes).ToLowerInvariant() + ">";
        var pdf = BuildPdf(
            (1, "<< /Type /Catalog /Pages 2 0 R >>"),
            (4, StreamBody($"<< /Length {hex.Length} /Filter [/ASCIIHexDecode /DCTDecode] /Subtype 8 0 R /Width 1 /Height 1 >>", System.Text.Encoding.ASCII.GetBytes(hex))),
            (8, "/Image"));
        PdfStreamScanner.EnforceDecodedCap(pdf, 10 * 1024 * 1024, default);
    }

    [Fact]
    public void PdfChainedImageCodecWithBombPrefix_IsRejected()
    {
        var bombPlain = new byte[11 * 1024 * 1024];
        Array.Fill(bombPlain, (byte)'A');
        var compressed = ZlibCompress(bombPlain);
        var pdf = BuildPdf(
            (1, "<< /Type /Catalog /Pages 2 0 R >>"),
            (4, StreamBody($"<< /Length {compressed.Length} /Filter [/FlateDecode /DCTDecode] /Subtype /Image /Width 1 /Height 1 >>", compressed)));
        var ex = Assert.Throws<InvalidDataException>(
            () => PdfStreamScanner.EnforceDecodedCap(pdf, 10 * 1024 * 1024, default));
        Assert.Equal(PdfStreamScanner.CapExceededMessage, ex.Message);
    }

    private static byte[] BuildDuplicateGenerationPdf(bool sameGeneration)
    {
        var bombPlain = new byte[11 * 1024 * 1024];
        Array.Fill(bombPlain, (byte)'A');
        var compressed = ZlibCompress(bombPlain);
        using var output = new MemoryStream();
        void Write(string value) => output.Write(System.Text.Encoding.ASCII.GetBytes(value));
        var offsets = new long[8];
        Write("%PDF-1.4\n");
        offsets[1] = output.Position; Write("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        offsets[2] = output.Position; Write("2 0 obj\n<< /Type /Pages /Count 1 /Kids [3 0 R] >>\nendobj\n");
        offsets[3] = output.Position; Write("3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>\nendobj\n");
        offsets[4] = output.Position;
        Write($"4 0 obj\n<< /Length {compressed.Length} /Filter 7 0 R >>\nstream\n");
        output.Write(compressed);
        Write("\nendstream\nendobj\n");
        offsets[5] = output.Position; Write("5 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n");
        offsets[7] = output.Position; Write("7 0 obj\n/FlateDecode\nendobj\n");
        Write(sameGeneration ? "7 0 obj\n/RunLengthDecode\nendobj\n" : "7 1 obj\n/RunLengthDecode\nendobj\n");
        var xref = output.Position;
        Write("xref\n0 8\n0000000000 65535 f \n");
        for (var i = 1; i <= 7; i++)
            Write(offsets[i] == 0 ? "0000000000 65535 f \n" : $"{offsets[i]:D10} 00000 n \n");
        Write($"trailer\n<< /Size 8 /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return output.ToArray();
    }

    private static byte[] BuildIndirectLengthPhantomPdf()
    {
        var bombPlain = new byte[11 * 1024 * 1024];
        Array.Fill(bombPlain, (byte)'A');
        var bombCompressed = ZlibCompress(bombPlain);
        var fakeLength = 0;
        byte[]? pdf = null;
        for (var iteration = 0; iteration < 8 && pdf is null; iteration++)
        {
            var phantom = $"5 0 obj\n<< /Length 4 /Filter /RunLengthDecode >>\nstream\nABCD\nendobj\n6 0 obj\n<< /Length {fakeLength} /Filter /RunLengthDecode >>\nstream\n" + new string('x', 50);
            var plain = System.Text.Encoding.ASCII.GetBytes(phantom);
            var decoyData = StoredZlibCompress(plain);
            using var output = new MemoryStream();
            void Write(string value) => output.Write(System.Text.Encoding.ASCII.GetBytes(value));
            var offsets = new long[11];
            Write("%PDF-1.4\n");
            offsets[1] = output.Position; Write("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
            offsets[2] = output.Position; Write("2 0 obj\n<< /Type /Pages /Count 1 /Kids [3 0 R] >>\nendobj\n");
            offsets[3] = output.Position; Write("3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 7 0 R >> >> /Contents 5 0 R >>\nendobj\n");
            offsets[4] = output.Position;
            Write("4 0 obj\n<< /Length 10 0 R /Filter /FlateDecode >>\nstream\n");
            output.Write(decoyData);
            Write("\nendstream\nendobj\n");
            offsets[5] = output.Position;
            Write($"5 0 obj\n<< /Length {bombCompressed.Length} /Filter /FlateDecode >>\nstream\n");
            output.Write(bombCompressed);
            Write("\nendstream\nendobj\n");
            output.Write(new byte[300]);
            var bombEnd = output.Position;
            offsets[7] = output.Position; Write("7 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n");
            offsets[10] = output.Position; Write($"10 0 obj\n{decoyData.Length}\nendobj\n");
            var built = output.ToArray();
            var builtText = System.Text.Encoding.Latin1.GetString(built);
            var fakeHeader = $"6 0 obj\n<< /Length {fakeLength} /Filter /RunLengthDecode >>\nstream\n";
            var fakeHeaderAt = builtText.IndexOf(fakeHeader, StringComparison.Ordinal);
            Assert.True(fakeHeaderAt >= 0, "stored decoy payload must appear verbatim in the file");
            var required = bombEnd - (fakeHeaderAt + fakeHeader.Length);
            if (required == fakeLength)
            {
                var xref = output.Position;
                Write("xref\n0 11\n0000000000 65535 f \n");
                for (var i = 1; i <= 10; i++)
                    Write(offsets[i] == 0 ? "0000000000 65535 f \n" : $"{offsets[i]:D10} 00000 n \n");
                Write($"trailer\n<< /Size 11 /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
                pdf = output.ToArray();
            }
            else fakeLength = (int)required;
        }
        Assert.True(pdf is not null, "phantom fake length did not converge");
        return pdf!;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PdfLiteralObjectSyntaxInsideUncompressedStream_Colliding_IsRejected(bool indirectLength)
    {
        // Intentional fail-closed tradeoff (round-7): literal "7 0 obj" inside
        // stream data colliding with a real 7 0 outside is indistinguishable
        // from a real object hidden in stream data (pocH), so it is rejected.
        var content = System.Text.Encoding.ASCII.GetBytes("BT /F1 24 Tf 100 700 Td (7 0 obj << /Type /Catalog >> endobj) Tj ET");
        var dict = indirectLength ? "<< /Length 9 0 R >>" : $"<< /Length {content.Length} >>";
        var pdf = BuildPdf(
            (1, "<< /Type /Catalog /Pages 2 0 R >>"),
            (2, "<< /Type /Pages /Count 1 /Kids [3 0 R] >>"),
            (3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 7 0 R >> >> /Contents 4 0 R >>"),
            (4, StreamBody(dict, content)),
            (7, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
            (9, content.Length.ToString()));
        var ex = Assert.Throws<InvalidDataException>(() => new PdfResumeTextExtractor().Extract(pdf, default));
        Assert.Contains("Duplicate PDF object", ex.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PdfLiteralObjectSyntaxInsideUncompressedStream_NonColliding_IsAccepted(bool indirectLength)
    {
        var content = System.Text.Encoding.ASCII.GetBytes("BT /F1 24 Tf 100 700 Td (8 0 obj << /Type /Catalog >> endobj) Tj ET");
        var dict = indirectLength ? "<< /Length 9 0 R >>" : $"<< /Length {content.Length} >>";
        var pdf = BuildPdf(
            (1, "<< /Type /Catalog /Pages 2 0 R >>"),
            (2, "<< /Type /Pages /Count 1 /Kids [3 0 R] >>"),
            (3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 7 0 R >> >> /Contents 4 0 R >>"),
            (4, StreamBody(dict, content)),
            (7, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
            (9, content.Length.ToString()));
        var result = new PdfResumeTextExtractor().Extract(pdf, default);
        Assert.Contains("8 0 obj", result.Text);
    }

    [Fact]
    public void PdfHiddenFilterObjectInsideDecoyStream_IsRejected()
    {
        var pdf = BuildHiddenFilterObjectPdf();
        using (var document = PdfDocument.Open(pdf))
        {
            var text = document.GetPage(1).Text;
            Assert.True(text.Length > 10_000_000, $"PdfPig extracted only {text.Length} chars");
        }
        var ex = Assert.Throws<InvalidDataException>(() => new PdfResumeTextExtractor().Extract(pdf, default));
        Assert.Contains("Duplicate PDF object", ex.Message);
    }

    private static byte[] BuildHiddenFilterObjectPdf(string decoyText = "BT ET\n7 0 obj\n/FlateDecode\nendobj\n")
    {
        var bombPlain = System.Text.Encoding.ASCII.GetBytes("BT /F1 24 Tf 100 700 Td (" + new string('A', 11_500_000) + ") Tj ET");
        var bombCompressed = ZlibCompress(bombPlain);
        var decoyData = System.Text.Encoding.ASCII.GetBytes(decoyText);
        using var output = new MemoryStream();
        void Write(string value) => output.Write(System.Text.Encoding.ASCII.GetBytes(value));
        var offsets = new long[8];
        Write("%PDF-1.4\n");
        offsets[1] = output.Position; Write("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        offsets[2] = output.Position; Write("2 0 obj\n<< /Type /Pages /Count 1 /Kids [3 0 R] >>\nendobj\n");
        offsets[3] = output.Position; Write("3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 6 0 R >>\nendobj\n");
        offsets[4] = output.Position;
        Write($"4 0 obj\n<< /Length {decoyData.Length} >>\nstream\n");
        var decoyDataStart = output.Position;
        output.Write(decoyData);
        Write("\nendstream\nendobj\n");
        offsets[5] = output.Position; Write("5 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n");
        offsets[6] = output.Position;
        Write($"6 0 obj\n<< /Length {bombCompressed.Length} /Filter 7 0 R >>\nstream\n");
        output.Write(bombCompressed);
        Write("\nendstream\nendobj\n");
        offsets[7] = decoyDataStart + System.Text.Encoding.Latin1.GetString(decoyData).IndexOf("7 0 obj", StringComparison.Ordinal);
        Write("7 0 obj\n/RunLengthDecode\nendobj\n");
        var xref = output.Position;
        Write("xref\n0 8\n0000000000 65535 f \n");
        for (var i = 1; i <= 7; i++)
            Write(offsets[i] == 0 ? "0000000000 65535 f \n" : $"{offsets[i]:D10} 00000 n \n");
        Write($"trailer\n<< /Size 8 /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return output.ToArray();
    }

    [Fact]
    public void PdfHiddenFilterObjectLetterPrefixed_IsRejected()
    {
        var pdf = BuildHiddenFilterObjectPdf("BT ET\nxxxx7 0 obj\n/FlateDecode\nendobj\n");
        using (var document = PdfDocument.Open(pdf))
        {
            var text = document.GetPage(1).Text;
            Assert.True(text.Length > 10_000_000, $"PdfPig extracted only {text.Length} chars");
        }
        var ex = Assert.Throws<InvalidDataException>(() => new PdfResumeTextExtractor().Extract(pdf, default));
        Assert.Contains("Duplicate PDF object", ex.Message);
    }

    [Fact]
    public void PdfHiddenFilterObjectMidDigitRun_IsRejected()
    {
        var pdf = BuildHiddenFilterObjectPdf("BT ET\n17 0 obj\n/FlateDecode\nendobj\n");
        using (var document = PdfDocument.Open(pdf))
        {
            var text = document.GetPage(1).Text;
            Assert.True(text.Length > 10_000_000, $"PdfPig extracted only {text.Length} chars");
        }
        var ex = Assert.Throws<InvalidDataException>(() => new PdfResumeTextExtractor().Extract(pdf, default));
        Assert.Contains("Duplicate PDF object", ex.Message);
    }

    [Fact]
    public void PdfHiddenFilterObjectVsObjStmMember_IsRejected()
    {
        var pdf = BuildHiddenFilterObjectObjStmPdf("/RunLengthDecode");
        using (var document = PdfDocument.Open(pdf))
        {
            var text = document.GetPage(1).Text;
            Assert.True(text.Length > 10_000_000, $"PdfPig extracted only {text.Length} chars");
        }
        var ex = Assert.Throws<InvalidDataException>(() => new PdfResumeTextExtractor().Extract(pdf, default));
        Assert.Contains("Duplicate PDF object", ex.Message);
    }

    [Fact]
    public void PdfHiddenFilterObjectVsIdenticalObjStmMember_IsCapped()
    {
        var pdf = BuildHiddenFilterObjectObjStmPdf("/FlateDecode");
        var ex = Assert.Throws<InvalidDataException>(() => new PdfResumeTextExtractor().Extract(pdf, default));
        Assert.Equal(PdfStreamScanner.CapExceededMessage, ex.Message);
    }

    private static byte[] BuildHiddenFilterObjectObjStmPdf(string memberBody)
    {
        var bombPlain = System.Text.Encoding.ASCII.GetBytes("BT /F1 24 Tf 100 700 Td (" + new string('A', 11_500_000) + ") Tj ET");
        var bombCompressed = ZlibCompress(bombPlain);
        var decoyData = System.Text.Encoding.ASCII.GetBytes("BT ET\n7 0 obj\n/FlateDecode\nendobj\n");
        var objStmData = ZlibCompress(System.Text.Encoding.ASCII.GetBytes($"7 0 {memberBody}"));
        using var output = new MemoryStream();
        void Write(string value) => output.Write(System.Text.Encoding.ASCII.GetBytes(value));
        var offsets = new long[9];
        Write("%PDF-1.4\n");
        offsets[1] = output.Position; Write("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        offsets[2] = output.Position; Write("2 0 obj\n<< /Type /Pages /Count 1 /Kids [3 0 R] >>\nendobj\n");
        offsets[3] = output.Position; Write("3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 6 0 R >>\nendobj\n");
        offsets[4] = output.Position;
        Write($"4 0 obj\n<< /Length {decoyData.Length} >>\nstream\n");
        var decoyDataStart = output.Position;
        output.Write(decoyData);
        Write("\nendstream\nendobj\n");
        offsets[5] = output.Position; Write("5 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n");
        offsets[6] = output.Position;
        Write($"6 0 obj\n<< /Length {bombCompressed.Length} /Filter 7 0 R >>\nstream\n");
        output.Write(bombCompressed);
        Write("\nendstream\nendobj\n");
        offsets[8] = output.Position;
        Write($"8 0 obj\n<< /Type /ObjStm /Length {objStmData.Length} /Filter /FlateDecode /N 1 /First 4 >>\nstream\n");
        output.Write(objStmData);
        Write("\nendstream\nendobj\n");
        offsets[7] = decoyDataStart + System.Text.Encoding.Latin1.GetString(decoyData).IndexOf("7 0 obj", StringComparison.Ordinal);
        var xref = output.Position;
        Write("xref\n0 9\n0000000000 65535 f \n");
        for (var i = 1; i <= 8; i++)
            Write(offsets[i] == 0 ? "0000000000 65535 f \n" : $"{offsets[i]:D10} 00000 n \n");
        Write($"trailer\n<< /Size 9 /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return output.ToArray();
    }

    [Fact]
    public void PdfObjStmExpansionRetainedCharsCap_FailsFast()
    {
        var objects = new List<(int, object)> { (1, "<< /Type /Catalog >>") };
        for (var i = 0; i < 8; i++)
        {
            var plain = System.Text.Encoding.ASCII.GetBytes($"{10 + i} 0 " + new string('x', 5_000_000));
            var compressed = ZlibCompress(plain);
            var first = $"{10 + i} 0 ".Length;
            objects.Add((20 + i, StreamBody($"<< /Type /ObjStm /Length {compressed.Length} /Filter /FlateDecode /N 1 /First {first} >>", compressed)));
        }
        var pdf = BuildPdf(objects.ToArray());
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Throws<InvalidDataException>(() => PdfStreamScanner.Parse(pdf, default));
        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"scanner took {stopwatch.Elapsed}");
    }

    [Fact]
    public void PdfRepeatingInStreamHeaders_FailsFast()
    {
        var payload = System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("1 0 obj\n", 125_000)));
        var pdf = BuildPdf(
            (1, "<< /Type /Catalog /Pages 2 0 R >>"),
            (2, "<< /Type /Pages /Count 1 /Kids [3 0 R] >>"),
            (3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>"),
            (4, StreamBody($"<< /Length {payload.Length} >>", payload)),
            (5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"));
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Throws<InvalidDataException>(() => new PdfResumeTextExtractor().Extract(pdf, default));
        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"scanner took {stopwatch.Elapsed}");
    }

    private static byte[] StreamBody(string dict, byte[] data)
    {
        using var output = new MemoryStream();
        output.Write(System.Text.Encoding.ASCII.GetBytes(dict + "\nstream\n"));
        output.Write(data);
        output.Write(System.Text.Encoding.ASCII.GetBytes("\nendstream"));
        return output.ToArray();
    }

    private static byte[] BuildPdf(params (int Number, object Body)[] objects) => BuildPdfCore(" ", objects);

    private static byte[] BuildPdfWithSeparator(string headerSeparator, params (int Number, object Body)[] objects) => BuildPdfCore(headerSeparator, objects);

    private static byte[] BuildPdfCore(string headerSeparator, (int Number, object Body)[] objects)
    {
        var sorted = objects.OrderBy(o => o.Number).ToArray();
        var max = sorted.Max(o => o.Number);
        using var output = new MemoryStream();
        void Write(string value) => output.Write(System.Text.Encoding.ASCII.GetBytes(value));
        var offsets = new long[max + 1];
        Write("%PDF-1.4\n");
        foreach (var (number, body) in sorted)
        {
            offsets[number] = output.Position;
            Write($"{number} 0{headerSeparator}obj\n");
            output.Write(body is byte[] bytes ? bytes : System.Text.Encoding.ASCII.GetBytes((string)body));
            Write("\nendobj\n");
        }
        var xref = output.Position;
        Write($"xref\n0 {max + 1}\n0000000000 65535 f \n");
        for (var i = 1; i <= max; i++)
            Write(offsets[i] == 0 ? "0000000000 65535 f \n" : $"{offsets[i]:D10} 00000 n \n");
        Write($"trailer\n<< /Size {max + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return output.ToArray();
    }

    private static byte[] LzwCompress(byte[] plain) => LzwCompressCore(plain, earlyChange: true);

    private static byte[] LzwCompressEc0(byte[] plain) => LzwCompressCore(plain, earlyChange: false);

    private static byte[] LzwCompressCore(byte[] plain, bool earlyChange)
    {
        using var output = new MemoryStream();
        var bitBuffer = 0;
        var bitCount = 0;
        var dictionary = new Dictionary<(int Prefix, byte Next), int>();
        var nextCode = 258;
        var codeLength = 9;
        void Emit(int code)
        {
            bitBuffer = (bitBuffer << codeLength) | code;
            bitCount += codeLength;
            while (bitCount >= 8)
            {
                bitCount -= 8;
                output.WriteByte((byte)(bitBuffer >> bitCount));
                bitBuffer &= (1 << bitCount) - 1;
            }
        }
        void Reset()
        {
            dictionary.Clear();
            nextCode = 258;
            codeLength = 9;
        }
        Reset();
        Emit(256);
        var prefix = (int)plain[0];
        foreach (var b in plain.Skip(1))
        {
            if (dictionary.TryGetValue((prefix, b), out var existing))
            {
                prefix = existing;
                continue;
            }
            Emit(prefix);
            if (nextCode < 4096)
            {
                dictionary[(prefix, b)] = nextCode++;
                if (codeLength < 12 && nextCode == (1 << codeLength) + (earlyChange ? 0 : 1)) codeLength++;
            }
            else
            {
                Emit(256);
                Reset();
            }
            prefix = b;
        }
        Emit(prefix);
        Emit(257);
        if (bitCount > 0) output.WriteByte((byte)(bitBuffer << (8 - bitCount)));
        return output.ToArray();
    }
    private static byte[] ZlibCompress(byte[] plain)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(plain);
        return output.ToArray();
    }

    private static byte[] StoredZlibCompress(byte[] plain)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.NoCompression, leaveOpen: true))
            zlib.Write(plain);
        return output.ToArray();
    }

    private static byte[] DeflateCompress(byte[] plain)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(plain);
        return output.ToArray();
    }

    private static string Ascii85Encode(byte[] data)
    {
        var builder = new StringBuilder();
        for (var i = 0; i < data.Length; i += 4)
        {
            var count = Math.Min(4, data.Length - i);
            uint value = 0;
            for (var k = 0; k < 4; k++)
                value = (value << 8) | (k < count ? data[i + k] : (byte)0);
            Span<char> chars = stackalloc char[5];
            for (var k = 4; k >= 0; k--)
            {
                chars[k] = (char)('!' + value % 85);
                value /= 85;
            }
            builder.Append(chars[..(count + 1)]);
        }
        return builder.ToString();
    }
    [Fact]
    public async Task DocxExternalRelationshipIsNotResolved()
    {
        var bytes = ResumeDocumentFactory.Docx("Skills: C#");
        using var memory = new MemoryStream();
        memory.Write(bytes);
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Update, true))
        {
            using var writer = new StreamWriter(zip.CreateEntry("word/_rels/document.xml.rels").Open());
            writer.Write("""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rExternal" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/hyperlink" Target="https://never-fetch.example.test/private" TargetMode="External"/></Relationships>""");
        }
        var result = await new ResumeExtractionRunner(TimeProvider.System)
            .RunAsync(ct => new DocxResumeTextExtractor().Extract(memory.ToArray(), ct), default);
        Assert.True(result.Success);
        Assert.Contains("C#", result.Data!.Text);
    }
}
