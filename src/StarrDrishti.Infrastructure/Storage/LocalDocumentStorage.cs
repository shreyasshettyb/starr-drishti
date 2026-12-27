using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Npgsql;

using StarrDrishti.Domain.Validation;

namespace StarrDrishti.Infrastructure.Storage;

/// <summary>
/// Thrown when a document fails size, signature, or structural integrity validation.
/// Treated as a permanent (non-retryable) failure so corrupted files are never sent to Gemini.
/// </summary>
public sealed class InvalidDocumentException(string message) : Exception(message);

public sealed class LocalDocumentStorageOptions
{
    public string LocalStoragePath { get; set; } = Environment.GetEnvironmentVariable("LOCAL_STORAGE_PATH") ?? "/data/files";
    public int MaxUploadMb { get; set; } = int.TryParse(Environment.GetEnvironmentVariable("MAX_UPLOAD_MB"), out var mb) && mb > 0 ? mb : 25;
    public bool AllowLocalFileUrls { get; set; } = string.Equals(Environment.GetEnvironmentVariable("ALLOW_LOCAL_FILE_URLS"), "true", StringComparison.OrdinalIgnoreCase);
    public int DownloadTimeoutSeconds { get; set; } = 60;
    public int MaxRedirects { get; set; } = 3;
}

public sealed record StoredDocumentResult(
    Guid DocumentId,
    string StorageKey,
    string FullPath,
    string FileSha256,
    long FileSizeBytes,
    string MimeType);

public sealed class LocalDocumentStorage : IDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly LocalDocumentStorageOptions _options;
    private readonly ILogger<LocalDocumentStorage> _logger;
    private readonly HttpClient _httpClient;
    private readonly long _maxBytes;


    public LocalDocumentStorage(
        NpgsqlDataSource dataSource,
        LocalDocumentStorageOptions options,
        ILogger<LocalDocumentStorage> logger)
    {
        _dataSource = dataSource;
        _options = options;
        _logger = logger;
        _maxBytes = (long)_options.MaxUploadMb * 1024 * 1024;

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectCallback = SsrfSafeConnectAsync
        };

        _httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(_options.DownloadTimeoutSeconds)
        };
    }

    public async Task<StoredDocumentResult> DownloadAndPersistAsync(
        Guid claimId,
        Guid documentId,
        string sourceUrl,
        string originalFilename,
        string? declaredMimeType,
        CancellationToken ct = default)
    {
        await UpdateDocumentStatusAsync(documentId, "processing", null, ct);

        try
        {
            if (!Uri.TryCreate(sourceUrl, UriKind.Absolute, out var uri))
                throw new InvalidOperationException($"Invalid source URL for document {documentId}.");

            var safeName = SanitizeFilename(originalFilename);
            var relativeKey = Path.Combine(claimId.ToString("D"), $"{documentId:D}_{safeName}").Replace('\\', '/');
            var fullPath = Path.Combine(_options.LocalStoragePath, claimId.ToString("D"), $"{documentId:D}_{safeName}");
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

            string sha256Hex;
            long totalBytes;
            string mimeType = NormalizeMimeType(declaredMimeType, safeName);

            if (string.Equals(uri.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase))
            {
                if (!_options.AllowLocalFileUrls)
                    throw new InvalidOperationException("file:// URLs are disabled unless AllowLocalFileUrls is explicitly enabled for eval runs.");

                var localPath = uri.LocalPath;
                if (!File.Exists(localPath))
                    throw new FileNotFoundException($"Local eval document not found: {localPath}", localPath);

                var info = new FileInfo(localPath);
                if (info.Length <= 0)
                    throw new InvalidDocumentException($"Local document '{originalFilename}' is empty (0 bytes).");
                if (info.Length > _maxBytes)
                    throw new InvalidDocumentException($"File exceeds MAX_UPLOAD_MB ({_options.MaxUploadMb} MB).");

                await using var input = File.OpenRead(localPath);
                (sha256Hex, totalBytes) = await CopyWithHashAndLimitAsync(input, fullPath, ct);
            }
            else if (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                using var response = await SendWithValidatedRedirectsAsync(uri, ct);
                response.EnsureSuccessStatusCode();

                if (response.Content.Headers.ContentLength is long contentLength && contentLength > _maxBytes)
                    throw new InvalidOperationException($"Remote file Content-Length ({contentLength}) exceeds MAX_UPLOAD_MB ({_options.MaxUploadMb} MB).");

                var responseMime = response.Content.Headers.ContentType?.MediaType;
                if (!string.IsNullOrWhiteSpace(responseMime) && !string.Equals(responseMime, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
                    mimeType = responseMime;

                await using var responseStream = await response.Content.ReadAsStreamAsync(ct);
                (sha256Hex, totalBytes) = await CopyWithHashAndLimitAsync(responseStream, fullPath, ct);
            }
            else
            {
                throw new InvalidOperationException($"Unsupported URL scheme '{uri.Scheme}' for document download.");
            }

            if (totalBytes <= 0)
            {
                TryDeleteFile(fullPath);
                throw new InvalidDocumentException($"Document '{originalFilename}' is empty (0 bytes).");
            }

            var validation = DocumentValidator.ValidateFile(fullPath, originalFilename, _maxBytes);
            if (!validation.IsValid)
            {
                TryDeleteFile(fullPath);
                throw new InvalidDocumentException(validation.ErrorMessage ?? $"Document '{originalFilename}' is corrupted or unsupported.");
            }

            mimeType = validation.DetectedMimeType ?? mimeType;

            await UpdateDocumentPersistedAsync(documentId, relativeKey, totalBytes, sha256Hex, mimeType, ct);

            _logger.LogInformation(
                "Persisted document {DocumentId} for claim {ClaimId} ({Bytes} bytes, sha256={ShaPrefix}...)",
                documentId, claimId, totalBytes, sha256Hex[..12]);

            return new StoredDocumentResult(documentId, relativeKey, fullPath, sha256Hex, totalBytes, mimeType);
        }
        catch (Exception ex)
        {
            await UpdateDocumentStatusAsync(documentId, "failed", ex.Message, ct);
            throw;
        }
    }

    public string ResolveFullPath(string storageKey)
    {
        var normalized = storageKey.Replace('/', Path.DirectorySeparatorChar);
        var root = Path.GetFullPath(_options.LocalStoragePath);
        var combined = Path.GetFullPath(Path.Combine(root, normalized));
        if (!combined.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Storage key resolves outside LOCAL_STORAGE_PATH.");
        return combined;
    }

    private async Task<HttpResponseMessage> SendWithValidatedRedirectsAsync(Uri initialUri, CancellationToken ct)
    {
        var currentUri = initialUri;
        for (var i = 0; i <= _options.MaxRedirects; i++)
        {
            await EnsureHostIsPublicAsync(currentUri, ct);

            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is Uri location)
            {
                response.Dispose();
                if (i == _options.MaxRedirects)
                    throw new InvalidOperationException($"Exceeded max redirects ({_options.MaxRedirects}) downloading document.");

                currentUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                if (!string.Equals(currentUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(currentUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Redirect to disallowed scheme '{currentUri.Scheme}'.");

                continue;
            }

            return response;
        }

        throw new InvalidOperationException("Unable to follow redirect chain.");
    }

    private static async ValueTask<Stream> SsrfSafeConnectAsync(
        SocketsHttpConnectionContext context,
        CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = await Dns.GetHostAddressesAsync(host, ct);
        if (addresses.Length == 0)
            throw new InvalidOperationException($"Unable to resolve host '{host}'.");
        foreach (var addr in addresses)
        {
            if (IsBlockedIpAddress(addr))
                throw new InvalidOperationException($"SSRF protection blocked connection to private/loopback/link-local IP '{addr}' for host '{host}'.");
        }
        Exception? lastError = null;
        foreach (var addr in addresses)
        {
            var socket = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };
            try
            {
                await socket.ConnectAsync(addr, context.DnsEndPoint.Port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex)
            {
                socket.Dispose();
                lastError = ex;
            }
        }

        throw lastError ?? new SocketException((int)SocketError.HostNotFound);
    }

    private static async Task EnsureHostIsPublicAsync(Uri uri, CancellationToken ct)
    {

        var host = uri.DnsSafeHost;
        if (IPAddress.TryParse(host, out var literalIp))
        {
            if (IsBlockedIpAddress(literalIp))
                throw new InvalidOperationException($"SSRF protection blocked literal IP '{literalIp}'.");
            return;
        }

#if !DEBUG
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("SSRF protection blocked localhost URL.");

#endif
        var addresses = await Dns.GetHostAddressesAsync(host, ct);
        foreach (var addr in addresses)
        {
            if (IsBlockedIpAddress(addr))
                throw new InvalidOperationException($"SSRF protection blocked resolved IP '{addr}' for host '{host}'.");
        }

    }

    public static bool IsBlockedIpAddress(IPAddress ip)
    {
#if !DEBUG
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (IPAddress.IsLoopback(ip) ||
            ip.Equals(IPAddress.Any) ||
            ip.Equals(IPAddress.IPv6Any) ||
            ip.Equals(IPAddress.IPv6None) ||
            ip.Equals(IPAddress.Broadcast))
            return true;

        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            return bytes[0] switch
            {
                0 => true,                                    // 0.0.0.0/8
                10 => true,                                   // 10.0.0.0/8
                100 => bytes[1] is >= 64 and <= 127,          // 100.64.0.0/10 CGNAT
                127 => true,                                  // 127.0.0.0/8 loopback
                169 => bytes[1] == 254,                       // 169.254.0.0/16 link-local / metadata
                172 => bytes[1] is >= 16 and <= 31,           // 172.16.0.0/12
                192 => bytes[1] == 168 || (bytes[1] == 0 && bytes[2] == 0), // 192.168.0.0/16, 192.0.0.0/24
                >= 224 => true,                               // multicast / reserved
                _ => false
            };
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || ip.IsIPv6SiteLocal)
                return true;

            // fc00::/7 unique local addresses
            if ((bytes[0] & 0xFE) == 0xFC)
                return true;
        }
#endif
        return false;
    }

    private async Task<(string Sha256Hex, long TotalBytes)> CopyWithHashAndLimitAsync(
        Stream source,
        string destinationPath,
        CancellationToken ct)
    {
        var tempPath = $"{destinationPath}.tmp";
        long totalBytes = 0;

        try
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var target = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    totalBytes += read;
                    if (totalBytes > _maxBytes)
                        throw new InvalidOperationException($"Document exceeded MAX_UPLOAD_MB ({_options.MaxUploadMb} MB) during download.");

                    hasher.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                }

                await target.FlushAsync(ct);
            }

            File.Move(tempPath, destinationPath, overwrite: true);
            var shaHex = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            return (shaHex, totalBytes);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    private static void TryDeleteFile(string path)
    {
        if (File.Exists(path))
        {
            try { File.Delete(path); } catch { /* ignore cleanup failure */ }
        }
    }

    private async Task UpdateDocumentStatusAsync(Guid documentId, string status, string? errorMessage, CancellationToken ct)
    {
        await using var cmd = _dataSource.CreateCommand("""
            UPDATE claim_documents
            SET processing_status = $2,
                error_message = $3,
                completed_at = CASE WHEN $2 IN ('ready', 'failed') THEN now() ELSE completed_at END
            WHERE id = $1
            """);
        cmd.Parameters.AddWithValue(documentId);
        cmd.Parameters.AddWithValue(status);
        cmd.Parameters.AddWithValue((object?)errorMessage ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task UpdateDocumentPersistedAsync(
        Guid documentId,
        string storageKey,
        long fileSizeBytes,
        string fileSha256,
        string mimeType,
        CancellationToken ct)
    {
        await using var cmd = _dataSource.CreateCommand("""
            UPDATE claim_documents
            SET storage_key = $2,
                file_size_bytes = $3,
                file_sha256 = $4,
                mime_type = $5,
                processing_status = 'ready',
                error_message = NULL,
                completed_at = now()
            WHERE id = $1
            """);
        cmd.Parameters.AddWithValue(documentId);
        cmd.Parameters.AddWithValue(storageKey);
        cmd.Parameters.AddWithValue(fileSizeBytes);
        cmd.Parameters.AddWithValue(fileSha256);
        cmd.Parameters.AddWithValue(mimeType);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static string SanitizeFilename(string filename)
    {
        var leaf = Path.GetFileName(filename);
        if (string.IsNullOrWhiteSpace(leaf))
            return "document.bin";

        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(leaf.Select(c => invalid.Contains(c) || c == ' ' ? '_' : c).ToArray());
        return cleaned.Length > 120 ? cleaned[^120..] : cleaned;
    }

    private static string NormalizeMimeType(string? declared, string filename)
    {
        if (!string.IsNullOrWhiteSpace(declared) && !string.Equals(declared, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
            return declared.Trim();

        return Path.GetExtension(filename).ToLowerInvariant() switch
        {
            ".pdf" => "application/pdf",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            _ => "application/octet-stream"
        };
    }

    public void Dispose() => _httpClient.Dispose();
}
