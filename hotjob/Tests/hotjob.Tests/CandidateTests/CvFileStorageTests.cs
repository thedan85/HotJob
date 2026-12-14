using hotjob.Services.Candidate;
using hotjob.Services.Common;
using hotjob.Tests.Support.ResumeParsing;
using Microsoft.Extensions.Logging.Abstractions;

namespace hotjob.Tests.CandidateTests;

/// <summary>
/// CV upload validation and safe storage: extension allow-list, 5 MB limit,
/// path-traversal rejection, generated names, and deletion inside the root only.
/// </summary>
public sealed class CvFileStorageTests
{
    private static string NewRoot() =>
        Path.Combine(Path.GetTempPath(), "hotjob-cv-tests", Guid.NewGuid().ToString("N"));

    private static CvFileStorage NewStorage(string root) =>
        new(root, NullLogger<CvFileStorage>.Instance);

    private static MemoryStream PdfContent(string text = "CV test") =>
        new(ResumeDocumentFactory.Pdf(text));

    [Fact]
    public async Task SaveAsync_ValidPdf_StoresGeneratedFileAndReturnsRelativeUrl()
    {
        var root = NewRoot();
        try
        {
            var storage = NewStorage(root);
            await using var content = PdfContent();

            var result = await storage.SaveAsync(7, "Alex Nguyen CV.pdf", content.Length, content);

            Assert.True(result.Success, string.Join("; ", result.Errors));
            Assert.StartsWith("/uploads/cv/7/", result.Data);
            Assert.EndsWith(".pdf", result.Data);
            Assert.DoesNotContain("Alex", result.Data, StringComparison.OrdinalIgnoreCase);

            var stored = Path.Combine(root, result.Data!["/uploads/cv/".Length..]);
            Assert.True(File.Exists(stored));
            Assert.StartsWith("%PDF-", await File.ReadAllTextAsync(stored));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SaveAsync_RejectsPdfExtensionWithNonPdfContent()
    {
        var root = NewRoot();
        try
        {
            await using var content = new MemoryStream("MZ not a pdf"u8.ToArray());
            var result = await NewStorage(root).SaveAsync(1, "cv.pdf", content.Length, content);

            Assert.False(result.Success);
            Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
            Assert.Contains("not a valid", Assert.Single(result.Errors));
            Assert.False(Directory.Exists(root));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("cv.exe")]
    [InlineData("cv.doc")]
    [InlineData("cv.txt")]
    [InlineData("cv")]
    [InlineData("cv.pdf.exe")]
    public async Task SaveAsync_RejectsUnsupportedExtensions(string fileName)
    {
        var root = NewRoot();
        try
        {
            await using var content = PdfContent();
            var result = await NewStorage(root).SaveAsync(1, fileName, content.Length, content);

            Assert.False(result.Success);
            Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
            Assert.Contains("Only PDF and DOCX", Assert.Single(result.Errors));
            Assert.False(Directory.Exists(root));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("../evil.pdf")]
    [InlineData("..\\evil.pdf")]
    [InlineData("/etc/passwd.pdf")]
    [InlineData("nested/evil.pdf")]
    public async Task SaveAsync_RejectsPathTraversalNames(string fileName)
    {
        var root = NewRoot();
        var outside = Path.Combine(Path.GetDirectoryName(root)!, "escaped.pdf");
        try
        {
            await using var content = PdfContent();
            var result = await NewStorage(root).SaveAsync(1, fileName, content.Length, content);

            Assert.False(result.Success);
            Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
            Assert.Contains("file name is invalid", string.Join(" ", result.Errors));
            Assert.False(File.Exists(outside));
        }
        finally
        {
            if (File.Exists(outside)) File.Delete(outside);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SaveAsync_RejectsFilesOverFiveMegabytes()
    {
        var root = NewRoot();
        try
        {
            await using var content = PdfContent();
            var result = await NewStorage(root).SaveAsync(
                1, "cv.pdf", CvFileStorage.MaxFileSizeBytes + 1, content);

            Assert.False(result.Success);
            Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
            Assert.Contains("5 MB", Assert.Single(result.Errors));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SaveAsync_RejectsStreamThatExceedsLimitDespiteSmallReportedLength()
    {
        var root = NewRoot();
        try
        {
            await using var content = new MemoryStream(new byte[CvFileStorage.MaxFileSizeBytes + 1]);
            var result = await NewStorage(root).SaveAsync(1, "cv.pdf", 1024, content);

            Assert.False(result.Success);
            Assert.Equal(ServiceErrorType.Validation, result.ErrorType);
            var files = Directory.Exists(Path.Combine(root, "1"))
                ? Directory.GetFiles(Path.Combine(root, "1"))
                : Array.Empty<string>();
            Assert.Empty(files);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DeleteAsync_RemovesStoredFile()
    {
        var root = NewRoot();
        try
        {
            var storage = NewStorage(root);
            await using (var content = PdfContent())
            {
                var saved = await storage.SaveAsync(2, "cv.pdf", content.Length, content);
                Assert.True(saved.Success);
                var stored = Path.Combine(root, saved.Data!["/uploads/cv/".Length..]);
                Assert.True(File.Exists(stored));

                await storage.DeleteAsync(saved.Data);
                Assert.False(File.Exists(stored));
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DeleteAsync_IgnoresUrlsThatEscapeTheUploadRoot()
    {
        var root = NewRoot();
        var outside = Path.Combine(Path.GetDirectoryName(root)!, $"escaped-{Guid.NewGuid():N}.pdf");
        try
        {
            Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(outside, "keep me");

            await NewStorage(root).DeleteAsync(
                $"/uploads/cv/../{Path.GetFileName(outside)}");

            Assert.True(File.Exists(outside));
        }
        finally
        {
            if (File.Exists(outside)) File.Delete(outside);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SaveAsync_RejectsGarbageAfterPdfMagicAndMacroDocx()
    {
        var root = NewRoot();
        try
        {
            var storage = NewStorage(root);
            await using var garbage = new MemoryStream("%PDF-1.4 not a real pdf at all"u8.ToArray());
            var pdfResult = await storage.SaveAsync(1, "cv.pdf", garbage.Length, garbage);
            Assert.False(pdfResult.Success);
            Assert.Equal(ServiceErrorType.Validation, pdfResult.ErrorType);

            byte[] macroDocx;
            using (var zipStream = new MemoryStream())
            {
                using (var zip = new System.IO.Compression.ZipArchive(zipStream, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
                {
                    WriteZipEntry(zip, "word/document.xml", "<w:document/>");
                    WriteZipEntry(zip, "word/vbaProject.bin", "macro");
                }
                macroDocx = zipStream.ToArray();
            }
            await using var docx = new MemoryStream(macroDocx);
            var docxResult = await storage.SaveAsync(1, "cv.docx", docx.Length, docx);
            Assert.False(docxResult.Success);
            Assert.Equal(ServiceErrorType.Validation, docxResult.ErrorType);

            Assert.False(Directory.Exists(Path.Combine(root, "1")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SaveAsync_SlowDripStream_TimesOutAndLeavesNoPartialFile()
    {
        var root = NewRoot();
        try
        {
            var storage = NewStorage(root);
            await using var content = new SlowDripStream();
            var save = storage.SaveAsync(1, "cv.pdf", 1024, content, CancellationToken.None);
            var winner = await Task.WhenAny(save, Task.Delay(TimeSpan.FromSeconds(20)));
            Assert.Same(save, winner);
            var result = await save;
            Assert.False(result.Success);
            Assert.False(Directory.Exists(Path.Combine(root, "1")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DeleteAsync_FailedDelete_IsRecordedPendingAndRetriedOnNextSave()
    {
        var root = NewRoot();
        try
        {
            var storage = NewStorage(root);
            string url;
            await using (var content = PdfContent())
            {
                var saved = await storage.SaveAsync(3, "cv.pdf", content.Length, content);
                Assert.True(saved.Success);
                url = saved.Data!;
            }
            var stored = Path.Combine(root, url["/uploads/cv/".Length..]);
            Assert.True(File.Exists(stored));

            await using (new FileStream(stored, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var deleted = await storage.DeleteAsync(url);
                Assert.False(deleted);
                Assert.True(File.Exists(stored));
                Assert.Contains(url, await File.ReadAllTextAsync(Path.Combine(root, ".pending-delete.txt")));
            }

            await using var next = PdfContent();
            var nextSaved = await storage.SaveAsync(3, "cv.pdf", next.Length, next);
            Assert.True(nextSaved.Success);
            Assert.False(File.Exists(stored));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }


    [Fact]
    public async Task SaveAsync_RejectsDocxWithEmbeddingsAndPdfWithJavaScript()
    {
        var root = NewRoot();
        try
        {
            var storage = NewStorage(root);

            byte[] embeddingsDocx;
            using (var zipStream = new MemoryStream())
            {
                using (var zip = new System.IO.Compression.ZipArchive(zipStream, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
                {
                    WriteZipEntry(zip, "word/document.xml", "<w:document/>");
                    WriteZipEntry(zip, "word/embeddings/oleObject1.bin", "ole");
                }
                embeddingsDocx = zipStream.ToArray();
            }
            await using var docx = new MemoryStream(embeddingsDocx);
            var docxResult = await storage.SaveAsync(1, "cv.docx", docx.Length, docx);
            Assert.False(docxResult.Success);
            Assert.Equal(ServiceErrorType.Validation, docxResult.ErrorType);

            var jsPdf = BuildPdfWithJavaScript();
            await using var pdf = new MemoryStream(jsPdf);
            var pdfResult = await storage.SaveAsync(1, "cv.pdf", pdf.Length, pdf);
            Assert.False(pdfResult.Success);
            Assert.Equal(ServiceErrorType.Validation, pdfResult.ErrorType);

            Assert.False(Directory.Exists(Path.Combine(root, "1")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static byte[] BuildPdfWithJavaScript()
    {
        var objects = new[]
        {
            "<< /Type /Catalog /Pages 2 0 R /OpenAction << /S /JavaScript /JS (app.alert(1)) >> >>",
            "<< /Type /Pages /Count 1 /Kids [3 0 R] >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>",
            null as string,
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"
        };
        var content = System.Text.Encoding.ASCII.GetBytes("BT /F1 12 Tf 30 700 Td (CV) Tj ET");
        using var output = new MemoryStream();
        void Write(string value) => output.Write(System.Text.Encoding.ASCII.GetBytes(value));
        var offsets = new List<long> { 0 };
        Write("%PDF-1.4\n");
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(output.Position);
            if (objects[i] is null)
            {
                Write($"4 0 obj\n<< /Length {content.Length} >>\nstream\n");
                output.Write(content);
                Write("\nendstream\nendobj\n");
            }
            else
            {
                Write($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
            }
        }
        var xref = output.Position;
        Write($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets.Skip(1)) Write($"{offset:D10} 00000 n \n");
        Write($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return output.ToArray();
    }
    private static void WriteZipEntry(System.IO.Compression.ZipArchive zip, string name, string text)
    {
        var entry = zip.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open());
        writer.Write(text);
    }

    private sealed class SlowDripStream : Stream
    {
        private int calls;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                "%PDF-"u8.CopyTo(buffer.Span);
                return ValueTask.FromResult(5);
            }

            return Slow();
            static async ValueTask<int> Slow()
            {
                await Task.Delay(TimeSpan.FromSeconds(60), CancellationToken.None);
                return 0;
            }
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
