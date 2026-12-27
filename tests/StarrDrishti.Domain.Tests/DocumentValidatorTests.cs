using System.Buffers.Binary;
using System.Text;
using StarrDrishti.Domain.Validation;
using Xunit;

namespace StarrDrishti.Domain.Tests;

public sealed class DocumentValidatorTests
{
    private const long MaxBytes = 5 * 1024 * 1024;

    private static byte[] BuildMinimalValidPdf() =>
        Encoding.ASCII.GetBytes(
            "%PDF-1.4\n" +
            "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n" +
            "2 0 obj\n<< /Type /Pages /Kids [] /Count 0 >>\nendobj\n" +
            "trailer\n<< /Root 1 0 R >>\n%%EOF\n");

    private static byte[] BuildMinimalValidPng(uint width = 1, uint height = 1, bool includeIdat = true, bool includeIend = true)
    {
        using var ms = new MemoryStream();
        // PNG signature
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        void WriteChunk(string type, byte[] data)
        {
            var lenBuf = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(lenBuf, (uint)data.Length);
            ms.Write(lenBuf);
            ms.Write(Encoding.ASCII.GetBytes(type));
            ms.Write(data);
            ms.Write([0x00, 0x00, 0x00, 0x00]); // placeholder CRC
        }

        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // RGB
        WriteChunk("IHDR", ihdr);

        if (includeIdat)
            WriteChunk("IDAT", [0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00, 0x05, 0x00, 0x01]);

        if (includeIend)
            WriteChunk("IEND", []);

        return ms.ToArray();
    }

    private static byte[] BuildMinimalValidJpeg(bool includeSos = true, bool includeEoi = true)
    {
        using var ms = new MemoryStream();
        // SOI
        ms.Write([0xFF, 0xD8]);
        // APP0 segment (JFIF header, length = 16)
        ms.Write([0xFF, 0xE0, 0x00, 0x10]);
        ms.Write(Encoding.ASCII.GetBytes("JFIF\0"));
        ms.Write([0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00]);
        // DQT/padding segment (length = 32) so total >= MinJpegBytes
        ms.Write([0xFF, 0xDB, 0x00, 0x22]);
        ms.Write(new byte[32]);

        if (includeSos)
        {
            ms.Write([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00]);
            ms.Write([0x12, 0x34, 0x56, 0x78, 0x9A, 0xBC, 0xDE, 0xF0]);
        }

        if (includeEoi)
            ms.Write([0xFF, 0xD9]);

        return ms.ToArray();
    }

    [Fact]
    public void ValidateBytes_ValidPdf_ReturnsOk()
    {
        var result = DocumentValidator.ValidateBytes(BuildMinimalValidPdf(), "bill.pdf", MaxBytes);
        Assert.True(result.IsValid);
        Assert.Equal("application/pdf", result.DetectedMimeType);
    }

    [Fact]
    public void ValidateBytes_ValidPng_ReturnsOk()
    {
        var result = DocumentValidator.ValidateBytes(BuildMinimalValidPng(), "scan.png", MaxBytes);
        Assert.True(result.IsValid);
        Assert.Equal("image/png", result.DetectedMimeType);
    }

    [Fact]
    public void ValidateBytes_ValidJpeg_ReturnsOk()
    {
        var result = DocumentValidator.ValidateBytes(BuildMinimalValidJpeg(), "photo.jpg", MaxBytes);
        Assert.True(result.IsValid);
        Assert.Equal("image/jpeg", result.DetectedMimeType);
    }

    [Fact]
    public void ValidateBytes_EmptyFile_Fails()
    {
        var result = DocumentValidator.ValidateBytes([], "empty.pdf", MaxBytes);
        Assert.False(result.IsValid);
        Assert.Contains("empty", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateBytes_OversizedFile_Fails()
    {
        var pdf = BuildMinimalValidPdf();
        var result = DocumentValidator.ValidateBytes(pdf, "big.pdf", maxBytes: 10);
        Assert.False(result.IsValid);
        Assert.Contains("maximum", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("notes.txt")]
    [InlineData("payload.exe")]
    public void ValidateBytes_DisallowedExtension_Fails(string filename)
    {
        var result = DocumentValidator.ValidateBytes(BuildMinimalValidPdf(), filename, MaxBytes);
        Assert.False(result.IsValid);
        Assert.Contains("unsupported", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateBytes_ExtensionMismatch_Fails()
    {
        var result = DocumentValidator.ValidateBytes(BuildMinimalValidJpeg(), "spoofed.pdf", MaxBytes);
        Assert.False(result.IsValid);
        Assert.Contains("does not match", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateBytes_RandomCorruptBytesRenamedToPdf_Fails()
    {
        var garbage = Encoding.ASCII.GetBytes(new string('X', 200));
        var result = DocumentValidator.ValidateBytes(garbage, "corrupt.pdf", MaxBytes);
        Assert.False(result.IsValid);
    }

    [Fact]
    public void ValidateBytes_PdfMissingEof_Fails()
    {
        var truncated = Encoding.ASCII.GetBytes(
            "%PDF-1.7\n1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n" +
            new string(' ', 40));
        var result = DocumentValidator.ValidateBytes(truncated, "truncated.pdf", MaxBytes);
        Assert.False(result.IsValid);
        Assert.Contains("%%EOF", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateBytes_PdfMissingObjects_Fails()
    {
        var noObjs = Encoding.ASCII.GetBytes("%PDF-1.7\n" + new string(' ', 60) + "\n%%EOF\n");
        var result = DocumentValidator.ValidateBytes(noObjs, "empty-body.pdf", MaxBytes);
        Assert.False(result.IsValid);
        Assert.Contains("objects", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateBytes_PngMissingIend_Fails()
    {
        var bad = BuildMinimalValidPng(includeIend: false);
        var result = DocumentValidator.ValidateBytes(bad, "truncated.png", MaxBytes);
        Assert.False(result.IsValid);
    }

    [Fact]
    public void ValidateBytes_PngZeroDimensions_Fails()
    {
        var bad = BuildMinimalValidPng(width: 0, height: 10);
        var result = DocumentValidator.ValidateBytes(bad, "zero.png", MaxBytes);
        Assert.False(result.IsValid);
        Assert.Contains("dimensions", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateBytes_JpegMissingEoi_Fails()
    {
        var bad = BuildMinimalValidJpeg(includeEoi: false);
        var result = DocumentValidator.ValidateBytes(bad, "truncated.jpg", MaxBytes);
        Assert.False(result.IsValid);
        Assert.Contains("EOI", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateBytes_JpegMissingSos_Fails()
    {
        var bad = BuildMinimalValidJpeg(includeSos: false);
        var result = DocumentValidator.ValidateBytes(bad, "no-scan.jpeg", MaxBytes);
        Assert.False(result.IsValid);
        Assert.Contains("scan", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateFile_MissingFile_Fails()
    {
        var result = DocumentValidator.ValidateFile(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.pdf"), "missing.pdf", MaxBytes);
        Assert.False(result.IsValid);
    }

    [Fact]
    public void ValidateFile_ValidPdfOnDisk_ReturnsOk()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.pdf");
        try
        {
            File.WriteAllBytes(tempPath, BuildMinimalValidPdf());
            var result = DocumentValidator.ValidateFile(tempPath, "bill.pdf", MaxBytes);
            Assert.True(result.IsValid);
            Assert.Equal("application/pdf", result.DetectedMimeType);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }
}
