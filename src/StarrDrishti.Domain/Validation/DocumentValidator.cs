using System.Buffers.Binary;
using System.Text;

namespace StarrDrishti.Domain.Validation;

public sealed record DocumentValidationResult(
    bool IsValid,
    string? DetectedMimeType,
    string? ErrorMessage)
{
    public static DocumentValidationResult Ok(string detectedMimeType) =>
        new(true, detectedMimeType, null);

    public static DocumentValidationResult Fail(string errorMessage) =>
        new(false, null, errorMessage);
}

/// <summary>
/// Pure, zero-dependency validator for uploaded/downloaded claim documents (PDF, JPEG, PNG).
/// Verifies non-empty size bounds, extension allowlist, magic-byte signatures,
/// extension-to-content consistency, and basic structural integrity to catch
/// truncated or corrupted files before persisting or sending to Gemini.
/// </summary>
public static class DocumentValidator
{
    public const int MinPdfBytes = 64;
    public const int MinJpegBytes = 64;
    public const int MinPngBytes = 57; // 8 sig + 25 IHDR + 12 IDAT(0) + 12 IEND

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] PdfHeader = "%PDF-"u8.ToArray();
    private static readonly byte[] PdfEof = "%%EOF"u8.ToArray();
    private static readonly byte[] PdfObj = "obj"u8.ToArray();

    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".jpg", ".jpeg", ".png"
    };

    public static DocumentValidationResult ValidateFile(string filePath, string originalFilename, long maxBytes)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return DocumentValidationResult.Fail($"Document file '{originalFilename}' was not found.");

        var info = new FileInfo(filePath);
        if (info.Length <= 0)
            return DocumentValidationResult.Fail($"Document '{originalFilename}' is empty (0 bytes).");

        if (maxBytes > 0 && info.Length > maxBytes)
            return DocumentValidationResult.Fail($"Document '{originalFilename}' exceeds the maximum allowed size.");

        var ext = Path.GetExtension(originalFilename);
        if (!string.IsNullOrWhiteSpace(ext) && !AllowedExtensions.Contains(ext))
            return DocumentValidationResult.Fail($"Document '{originalFilename}' has unsupported file extension '{ext}'. Only PDF, JPG, and PNG are allowed.");

        var bytes = File.ReadAllBytes(filePath);
        return ValidateBytes(bytes, originalFilename, maxBytes);
    }

    public static DocumentValidationResult ValidateBytes(ReadOnlySpan<byte> bytes, string originalFilename, long maxBytes)
    {
        if (bytes.Length <= 0)
            return DocumentValidationResult.Fail($"Document '{originalFilename}' is empty (0 bytes).");

        if (maxBytes > 0 && bytes.Length > maxBytes)
            return DocumentValidationResult.Fail($"Document '{originalFilename}' exceeds the maximum allowed size.");

        var ext = Path.GetExtension(originalFilename)?.ToLowerInvariant() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(ext) && !AllowedExtensions.Contains(ext))
            return DocumentValidationResult.Fail($"Document '{originalFilename}' has unsupported file extension '{ext}'. Only PDF, JPG, and PNG are allowed.");

        var detectedMime = DetectMimeBySignature(bytes);
        if (detectedMime is null)
            return DocumentValidationResult.Fail($"Document '{originalFilename}' is corrupted or not a valid PDF, JPEG, or PNG file.");

        if (!string.IsNullOrWhiteSpace(ext) && !ExtensionMatchesMime(ext, detectedMime))
            return DocumentValidationResult.Fail($"Document '{originalFilename}' extension '{ext}' does not match its actual content type '{detectedMime}'.");

        return detectedMime switch
        {
            "application/pdf" => ValidatePdf(bytes, originalFilename),
            "image/jpeg" => ValidateJpeg(bytes, originalFilename),
            "image/png" => ValidatePng(bytes, originalFilename),
            _ => DocumentValidationResult.Fail($"Unsupported detected MIME type '{detectedMime}' for '{originalFilename}'.")
        };
    }

    public static string? DetectMimeBySignature(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 5 && bytes[..5].SequenceEqual(PdfHeader))
            return "application/pdf";

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "image/jpeg";

        if (bytes.Length >= 8 && bytes[..8].SequenceEqual(PngSignature))
            return "image/png";

        return null;
    }

    private static bool ExtensionMatchesMime(string ext, string mime) => ext switch
    {
        ".pdf" => mime == "application/pdf",
        ".jpg" or ".jpeg" => mime == "image/jpeg",
        ".png" => mime == "image/png",
        _ => false
    };

    private static DocumentValidationResult ValidatePdf(ReadOnlySpan<byte> bytes, string filename)
    {
        if (bytes.Length < MinPdfBytes)
            return DocumentValidationResult.Fail($"PDF '{filename}' is too small ({bytes.Length} bytes) to be a valid document.");

        // Validate PDF version digits after "%PDF-" (e.g., 1.4, 1.7, 2.0)
        if (bytes.Length < 8 ||
            !IsAsciiDigit(bytes[5]) ||
            bytes[6] != (byte)'.' ||
            !IsAsciiDigit(bytes[7]))
        {
            return DocumentValidationResult.Fail($"PDF '{filename}' has an invalid or corrupted header.");
        }

        // Check for %%EOF marker near the end of the file (last 1024 bytes per PDF spec).
        var tailStart = Math.Max(0, bytes.Length - 1024);
        var tail = bytes[tailStart..];
        if (tail.IndexOf(PdfEof) < 0)
            return DocumentValidationResult.Fail($"PDF '{filename}' appears truncated or corrupted (missing %%EOF trailer).");

        // Ensure the PDF contains at least one object definition marker.
        if (bytes.IndexOf(PdfObj) < 0)
            return DocumentValidationResult.Fail($"PDF '{filename}' appears corrupted (no PDF objects found).");

        return DocumentValidationResult.Ok("application/pdf");
    }

    private static DocumentValidationResult ValidateJpeg(ReadOnlySpan<byte> bytes, string filename)
    {
        if (bytes.Length < MinJpegBytes)
            return DocumentValidationResult.Fail($"JPEG '{filename}' is too small ({bytes.Length} bytes) to be a valid image.");

        // Verify EOI (FF D9) near the end (allowing minor trailing null/whitespace padding).
        var trimmedEnd = bytes.Length;
        var maxTrailingSkip = Math.Min(16, bytes.Length);
        for (var i = 0; i < maxTrailingSkip && trimmedEnd > 2; i++)
        {
            var last = bytes[trimmedEnd - 1];
            if (last is 0x00 or 0x20 or 0x0A or 0x0D)
                trimmedEnd--;
            else
                break;
        }

        if (trimmedEnd < 4 || bytes[trimmedEnd - 2] != 0xFF || bytes[trimmedEnd - 1] != 0xD9)
            return DocumentValidationResult.Fail($"JPEG '{filename}' appears truncated or corrupted (missing EOI marker).");

        // Walk JPEG segments to ensure valid marker framing and presence of Start of Scan (0xDA).
        var pos = 2; // Skip SOI (FF D8)
        var hasSos = false;
        while (pos + 1 < trimmedEnd)
        {
            if (bytes[pos] != 0xFF)
                return DocumentValidationResult.Fail($"JPEG '{filename}' has corrupted segment markers.");

            while (pos < trimmedEnd && bytes[pos] == 0xFF)
                pos++;

            if (pos >= trimmedEnd)
                break;

            var marker = bytes[pos++];
            if (marker == 0xD9) // EOI
                break;

            if (marker is 0x01 or (>= 0xD0 and <= 0xD7)) // Standalone markers without length
                continue;

            if (marker == 0xDA) // Start of Scan (image entropy data follows)
            {
                hasSos = true;
                break;
            }

            if (pos + 1 >= trimmedEnd)
                return DocumentValidationResult.Fail($"JPEG '{filename}' is truncated inside marker 0x{marker:X2}.");

            var segLen = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(pos, 2));
            if (segLen < 2 || pos + segLen > trimmedEnd)
                return DocumentValidationResult.Fail($"JPEG '{filename}' has an invalid segment length (0x{marker:X2}).");

            pos += segLen;
        }

        if (!hasSos)
            return DocumentValidationResult.Fail($"JPEG '{filename}' appears corrupted (missing image scan data).");

        return DocumentValidationResult.Ok("image/jpeg");
    }

    private static DocumentValidationResult ValidatePng(ReadOnlySpan<byte> bytes, string filename)
    {
        if (bytes.Length < MinPngBytes)
            return DocumentValidationResult.Fail($"PNG '{filename}' is too small ({bytes.Length} bytes) to be a valid image.");

        var pos = 8; // After 8-byte PNG signature
        var hasIhdr = false;
        var hasIdat = false;
        var hasIend = false;

        while (pos + 12 <= bytes.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(pos, 4));
            var chunkType = Encoding.ASCII.GetString(bytes.Slice(pos + 4, 4));

            long nextPos = pos + 12L + length;
            if (nextPos > bytes.Length)
                return DocumentValidationResult.Fail($"PNG '{filename}' is truncated inside chunk '{chunkType}'.");

            if (!hasIhdr)
            {
                if (chunkType != "IHDR" || length != 13)
                    return DocumentValidationResult.Fail($"PNG '{filename}' has an invalid or missing IHDR header.");

                var width = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(pos + 8, 4));
                var height = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(pos + 12, 4));
                if (width == 0 || height == 0)
                    return DocumentValidationResult.Fail($"PNG '{filename}' has invalid dimensions ({width}x{height}).");

                hasIhdr = true;
            }
            else if (chunkType == "IDAT")
            {
                hasIdat = true;
            }
            else if (chunkType == "IEND")
            {
                if (length != 0)
                    return DocumentValidationResult.Fail($"PNG '{filename}' has a corrupted IEND chunk.");

                hasIend = true;
                break;
            }

            pos = (int)nextPos;
        }

        if (!hasIhdr || !hasIdat || !hasIend)
            return DocumentValidationResult.Fail($"PNG '{filename}' appears truncated or corrupted (missing required PNG chunks).");

        return DocumentValidationResult.Ok("image/png");
    }

    private static bool IsAsciiDigit(byte b) => b is >= (byte)'0' and <= (byte)'9';
}
