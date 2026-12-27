using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Npgsql;
using StarrDrishti.Application.Interfaces;

namespace StarrDrishti.Infrastructure.Ai;

public sealed class GeminiRateLimitException(TimeSpan retryAfter, string message) : Exception(message)
{
    public TimeSpan RetryAfter { get; } = retryAfter;
}

public sealed class GeminiOptions
{
    public string ApiKey { get; set; } = Environment.GetEnvironmentVariable("GEMINI_API_KEY") ?? string.Empty;
    public string PrimaryModel { get; set; } = Environment.GetEnvironmentVariable("GEMINI_PRIMARY_MODEL") ?? "gemini-3.5-flash-lite";
    public string FallbackModel { get; set; } = Environment.GetEnvironmentVariable("GEMINI_FALLBACK_MODEL") ?? "gemini-3.1-flash-lite";
    public int RpmLimit { get; set; } = int.TryParse(Environment.GetEnvironmentVariable("GEMINI_RPM_LIMIT"), out var rpm) && rpm > 0 ? Math.Min(10, rpm) : 10;
    public string PromptVersion { get; set; } = "v1.0.0";
    public long MaxSingleCallBytes { get; set; } = 15L * 1024 * 1024;
    public string BaseUrl { get; set; } = "https://generativelanguage.googleapis.com/v1beta";
}

public sealed class GeminiDocumentIntelligenceProvider : IDocumentIntelligenceProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private const string ExtractionPrompt = """
        You are an expert medical insurance claim document extractor for Indian health insurance claims (StarrDrishti).
        You are given one or more claim documents (PDFs and/or JPG/PNG images). Each file is preceded by a label indicating its exact `document_filename`.

        CRITICAL INSTRUCTIONS:
        1. Extract fields PER DOCUMENT inside `documents[]`, keeping every document's own:
           - `document_filename` (exact match to the label)
           - `document_type` (bill | discharge | prescription | id_card | policy | other)
           - `admission_date` (YYYY-MM-DD if present, else null)
           - `discharge_date` (YYYY-MM-DD if present, else null)
           - `patient_name`
           - `patient_age` (integer or null)
           - `bill_number`
           - `hospital_name`
           - `printed_bill_total` (numeric or null)
           - `primary_diagnosis`
           - `pages[]` with `page_number` (1-based within that document), `page_type`, `detected_language` (e.g. "en", "hi", "hi-en"), `is_handwritten` (boolean), `confidence` (0..1), `raw_script_text` (preserve original Hindi/Devanagari or handwritten text verbatim ONLY when non-English or handwritten, else null), and `english_text` (concise English summary/transcription of key clinical or billing facts only; do NOT copy full verbatim text of printed English pages).
           - Do NOT populate `line_items[]` inside `documents[]`; put all line items ONLY in the flat root `line_items[]`.
        2. Also provide canonical claim-level fields at the root object (`patient_name`, `patient_age`, `admission_date`, `discharge_date`, `hospital_name`, `bill_number`, `printed_bill_total`, `primary_diagnosis`, `room_category`, `length_of_stay_days`, `has_discharge_summary`, `has_handwritten_pages`, `has_hindi_pages`).
        3. Populate the flat root `line_items[]` containing EVERY billed line item across all documents (do NOT double-count summary/total lines). Each item must include:
           - `document_filename`
           - `source_page` (1-based page number)
           - `description` (in English; if original is Hindi/handwritten, translate cleanly to English)
           - `charge_category`: strictly one of `room_rent|icu|nursing|doctor|surgeon|anaesthetist|ot|pharmacy|diagnostic|consumable|other`
           - `billed_amount` (numeric >= 0)
           - `is_non_payable` (boolean: true for toiletries, gloves, diapers, masks, gowns, cotton, sanitizer, admission/registration/admin fees, attendant charges, food/diet, etc.)
           - `bill_key` (optional bill number/key for that line item)
           - `confidence` (0..1)
        4. For handwritten or Hindi text, ALWAYS transcribe/translate extracted structured fields into English while preserving the raw Hindi/script text in `pages[].raw_script_text`.
        5. Return ONLY valid JSON matching the requested schema. No markdown fences or commentary.
        """;

    private readonly HttpClient _httpClient;
    private readonly NpgsqlDataSource _dataSource;
    private readonly GeminiOptions _options;
    private readonly ILogger<GeminiDocumentIntelligenceProvider> _logger;
    private readonly TokenBucketRateLimiter _rateLimiter;

    public GeminiDocumentIntelligenceProvider(
        HttpClient httpClient,
        NpgsqlDataSource dataSource,
        GeminiOptions options,
        ILogger<GeminiDocumentIntelligenceProvider> logger)
    {
        _httpClient = httpClient;
        _dataSource = dataSource;
        _options = options;
        _logger = logger;
        _rateLimiter = new TokenBucketRateLimiter(options.RpmLimit);
    }

    public async Task<ClaimExtractionResult> ExtractClaimAsync(
        Guid claimId,
        IReadOnlyList<ClaimDocumentInput> documents,
        CancellationToken ct = default)
    {
        if (documents.Count == 0)
            return new ClaimExtractionResult(
                Documents: [],
                LineItems: [],
                ModelName: _options.PrimaryModel,
                PromptVersion: _options.PromptVersion);

        var cacheKey = ComputeCacheKey(documents, _options.PrimaryModel, _options.PromptVersion);
        var cached = await TryGetCacheAsync(cacheKey, ct);
        if (cached is not null)
        {
            _logger.LogInformation("LLM cache hit for claim {ClaimId} (key={KeyPrefix}...)", claimId, cacheKey[..12]);
            return cached with { CacheHit = true };
        }

        if (string.IsNullOrWhiteSpace(_options.ApiKey))
            throw new InvalidOperationException("GEMINI_API_KEY is not configured.");

        var totalBytes = documents.Sum(d => d.FileSizeBytes);
        ClaimExtractionResult result;

        if (totalBytes <= _options.MaxSingleCallBytes || documents.Count == 1)
        {
            result = await ExtractChunkWithFallbackAsync(claimId, documents, cacheKey, ct);
        }
        else
        {
            _logger.LogInformation(
                "Claim {ClaimId} payload ({TotalMb:F2} MB) exceeds 15 MB threshold; splitting into 2 chunks.",
                claimId, totalBytes / (1024.0 * 1024.0));

            var (chunk1, chunk2) = SplitIntoTwoChunks(documents);
            var res1 = await ExtractChunkWithFallbackAsync(claimId, chunk1, null, ct);
            var res2 = await ExtractChunkWithFallbackAsync(claimId, chunk2, null, ct);
            result = MergeResults(res1, res2);
            await SaveCacheAsync(cacheKey, result.ModelName ?? _options.PrimaryModel, _options.PromptVersion, JsonSerializer.Serialize(result, JsonOptions), result.TokensIn, result.TokensOut, ct);
        }

        return result;
    }

    public async Task<ClaimChatCompletionResult> ChatWithClaimAsync(
        ClaimChatCompletionRequest request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
            throw new InvalidOperationException("GEMINI_API_KEY is not configured.");

        try
        {
            return await CallGeminiChatAsync(request, _options.PrimaryModel, ct);
        }
        catch (GeminiTransientException ex)
        {
            _logger.LogWarning(
                ex,
                "Primary Gemini model {Primary} returned {StatusCode} for officer chat; falling back to {Fallback}.",
                _options.PrimaryModel, (int?)ex.StatusCode, _options.FallbackModel);

            try
            {
                return await CallGeminiChatAsync(request, _options.FallbackModel, ct);
            }
            catch (GeminiTransientException fallbackEx) when (fallbackEx.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new GeminiRateLimitException(
                    fallbackEx.RetryAfter ?? TimeSpan.FromSeconds(45),
                    $"Both {_options.PrimaryModel} and {_options.FallbackModel} returned rate limits for officer chat: {fallbackEx.Message}");
            }
        }
    }

    private async Task<ClaimChatCompletionResult> CallGeminiChatAsync(
        ClaimChatCompletionRequest chatRequest,
        string model,
        CancellationToken ct)
    {
        await _rateLimiter.WaitAsync(ct);

        var contents = new List<object>();
        foreach (var turn in chatRequest.History.TakeLast(6))
        {
            var role = string.Equals(turn.Role, "model", StringComparison.OrdinalIgnoreCase)
                || string.Equals(turn.Role, "assistant", StringComparison.OrdinalIgnoreCase)
                ? "model"
                : "user";
            contents.Add(new
            {
                role,
                parts = new[] { new { text = turn.Content } }
            });
        }

        contents.Add(new
        {
            role = "user",
            parts = new[] { new { text = chatRequest.ContextPrompt } }
        });

        var payload = new
        {
            systemInstruction = new
            {
                parts = new[] { new { text = chatRequest.SystemInstruction } }
            },
            contents,
            generationConfig = new
            {
                responseMimeType = "application/json",
                temperature = 0.1
            }
        };

        var url = $"{_options.BaseUrl.TrimEnd('/')}/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(_options.ApiKey)}";
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

        using var response = await _httpClient.SendAsync(httpRequest, ct);
        var responseBody = await response.Content.ReadAsStringAsync(ct);

        if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
        {
            var retryAfter = ParseRetryAfter(response, responseBody);
            throw new GeminiTransientException(
                response.StatusCode,
                retryAfter,
                $"Gemini API {model} chat failed with {(int)response.StatusCode}: {Truncate(responseBody, 400)}");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Gemini API {model} chat failed with {(int)response.StatusCode}: {Truncate(responseBody, 400)}");
        }

        using var docJson = JsonDocument.Parse(responseBody);
        var root = docJson.RootElement;

        var tokensIn = root.TryGetProperty("usageMetadata", out var usage) && usage.TryGetProperty("promptTokenCount", out var p)
            ? p.GetInt32()
            : 0;
        var tokensOut = root.TryGetProperty("usageMetadata", out var usage2) && usage2.TryGetProperty("candidatesTokenCount", out var c)
            ? c.GetInt32()
            : 0;

        var text = root.GetProperty("candidates")[0]
            .GetProperty("content")
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString() ?? "{}";

        return new ClaimChatCompletionResult(
            RawJson: StripMarkdownFences(text),
            TokensIn: tokensIn,
            TokensOut: tokensOut,
            ModelName: model);
    }

    private async Task<ClaimExtractionResult> ExtractChunkWithFallbackAsync(
        Guid claimId,
        IReadOnlyList<ClaimDocumentInput> chunk,
        string? rawCacheKey,
        CancellationToken ct)
    {
        try
        {
            return await CallGeminiAsync(claimId, chunk, _options.PrimaryModel, rawCacheKey, ct);
        }
        catch (GeminiTransientException ex)
        {
            _logger.LogWarning(
                ex,
                "Primary Gemini model {Primary} returned {StatusCode} for claim {ClaimId}; falling back to {Fallback}.",
                _options.PrimaryModel, (int?)ex.StatusCode, claimId, _options.FallbackModel);

            try
            {
                return await CallGeminiAsync(claimId, chunk, _options.FallbackModel, rawCacheKey, ct);
            }
            catch (GeminiTransientException fallbackEx) when (fallbackEx.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new GeminiRateLimitException(
                    fallbackEx.RetryAfter ?? TimeSpan.FromSeconds(45),
                    $"Both {_options.PrimaryModel} and {_options.FallbackModel} returned rate limits for claim {claimId}: {fallbackEx.Message}");
            }
        }
    }

    private async Task<ClaimExtractionResult> CallGeminiAsync(
        Guid claimId,
        IReadOnlyList<ClaimDocumentInput> documents,
        string model,
        string? rawCacheKey,
        CancellationToken ct)
    {
        await _rateLimiter.WaitAsync(ct);

        var parts = new List<object>(documents.Count * 2 + 1)
        {
            new { text = ExtractionPrompt }
        };

        foreach (var doc in documents)
        {
            if (string.IsNullOrWhiteSpace(doc.StoragePath) || !File.Exists(doc.StoragePath))
                throw new InvalidOperationException($"Document '{doc.OriginalFilename}' is missing on disk; aborting Gemini call.");

            var bytes = await File.ReadAllBytesAsync(doc.StoragePath, ct);
            if (bytes.Length == 0)
                throw new InvalidOperationException($"Document '{doc.OriginalFilename}' is empty (0 bytes); aborting Gemini call.");

            parts.Add(new { text = $"=== DOCUMENT: {doc.OriginalFilename} (mime: {doc.MimeType}) ===" });
            parts.Add(new
            {
                inlineData = new
                {
                    mimeType = doc.MimeType,
                    data = Convert.ToBase64String(bytes)
                }
            });
        }

        var payload = new
        {
            contents = new[] { new { parts } },
            generationConfig = new
            {
                responseMimeType = "application/json",
                temperature = 0.0,
                mediaResolution = "MEDIA_RESOLUTION_MEDIUM",
                thinkingConfig = new
                {
                    thinkingLevel = "MINIMAL"
                }
            }
        };

        var url = $"{_options.BaseUrl.TrimEnd('/')}/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(_options.ApiKey)}";
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

        using var response = await _httpClient.SendAsync(request, ct);
        var responseBody = await response.Content.ReadAsStringAsync(ct);

        if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
        {
            var retryAfter = ParseRetryAfter(response, responseBody);
            throw new GeminiTransientException(
                response.StatusCode,
                retryAfter,
                $"Gemini API {model} failed with {(int)response.StatusCode}: {Truncate(responseBody, 400)}");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Gemini API {model} failed with {(int)response.StatusCode} for claim {claimId}: {Truncate(responseBody, 400)}");
        }

        using var docJson = JsonDocument.Parse(responseBody);
        var root = docJson.RootElement;

        var tokensIn = root.TryGetProperty("usageMetadata", out var usage) && usage.TryGetProperty("promptTokenCount", out var p)
            ? p.GetInt32()
            : 0;
        var tokensOut = root.TryGetProperty("usageMetadata", out var usage2) && usage2.TryGetProperty("candidatesTokenCount", out var c)
            ? c.GetInt32()
            : 0;

        var text = root.GetProperty("candidates")[0]
            .GetProperty("content")
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString() ?? "{}";

        var cleaned = StripMarkdownFences(text);

        if (rawCacheKey is not null)
        {
            await SaveCacheAsync(rawCacheKey, model, _options.PromptVersion, cleaned, tokensIn, tokensOut, ct);
        }

        var parsed = JsonSerializer.Deserialize<ClaimExtractionResult>(cleaned, JsonOptions)
            ?? throw new InvalidOperationException($"Gemini returned null/unparseable extraction JSON for claim {claimId}.");

        return parsed with
        {
            Documents = parsed.Documents ?? [],
            LineItems = parsed.LineItems ?? [],
            ModelName = model,
            PromptVersion = _options.PromptVersion,
            TokensIn = tokensIn,
            TokensOut = tokensOut,
            CacheHit = false
        };
    }

    private async Task<ClaimExtractionResult?> TryGetCacheAsync(string cacheKey, CancellationToken ct)
    {
        await using var cmd = _dataSource.CreateCommand("""
            UPDATE llm_cache
            SET hit_count = hit_count + 1
            WHERE content_hash = $1
            RETURNING response_json::text, tokens_in, tokens_out, model_name, prompt_version
            """);
        cmd.Parameters.AddWithValue(cacheKey);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        var json = reader.GetString(0);
        var tokensIn = reader.GetInt32(1);
        var tokensOut = reader.GetInt32(2);
        var modelName = reader.GetString(3);
        var promptVersion = reader.GetString(4);

        var parsed = JsonSerializer.Deserialize<ClaimExtractionResult>(json, JsonOptions);
        return parsed is null
            ? null
            : parsed with
            {
                ModelName = modelName,
                PromptVersion = promptVersion,
                TokensIn = tokensIn,
                TokensOut = tokensOut,
                CacheHit = true
            };
    }

    private async Task SaveCacheAsync(
        string cacheKey,
        string modelName,
        string promptVersion,
        string rawJson,
        int tokensIn,
        int tokensOut,
        CancellationToken ct)
    {
        await using var cmd = _dataSource.CreateCommand("""
            INSERT INTO llm_cache (content_hash, model_name, prompt_version, response_json, tokens_in, tokens_out, hit_count)
            VALUES ($1, $2, $3, $4::jsonb, $5, $6, 0)
            ON CONFLICT (content_hash) DO NOTHING
            """);
        cmd.Parameters.AddWithValue(cacheKey);
        cmd.Parameters.AddWithValue(modelName);
        cmd.Parameters.AddWithValue(promptVersion);
        cmd.Parameters.AddWithValue(rawJson);
        cmd.Parameters.AddWithValue(tokensIn);
        cmd.Parameters.AddWithValue(tokensOut);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static string ComputeCacheKey(
        IReadOnlyList<ClaimDocumentInput> documents,
        string model,
        string promptVersion)
    {
        var sortedHashes = documents
            .Select(d => d.FileSha256.ToLowerInvariant())
            .OrderBy(h => h, StringComparer.Ordinal);

        var rawKey = $"{string.Join("|", sortedHashes)}|{model}|{promptVersion}";
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(rawKey));
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    private static (IReadOnlyList<ClaimDocumentInput>, IReadOnlyList<ClaimDocumentInput>) SplitIntoTwoChunks(
        IReadOnlyList<ClaimDocumentInput> documents)
    {
        var chunk1 = new List<ClaimDocumentInput>();
        var chunk2 = new List<ClaimDocumentInput>();
        long size1 = 0, size2 = 0;

        foreach (var doc in documents.OrderByDescending(d => d.FileSizeBytes))
        {
            if (size1 <= size2)
            {
                chunk1.Add(doc);
                size1 += doc.FileSizeBytes;
            }
            else
            {
                chunk2.Add(doc);
                size2 += doc.FileSizeBytes;
            }
        }

        return (chunk1, chunk2);
    }

    private static ClaimExtractionResult MergeResults(ClaimExtractionResult a, ClaimExtractionResult b)
    {
        var docs = new List<ExtractedDocumentResult>();
        if (a.Documents is not null) docs.AddRange(a.Documents);
        if (b.Documents is not null) docs.AddRange(b.Documents);

        var items = new List<ExtractedLineItem>();
        if (a.LineItems is not null) items.AddRange(a.LineItems);
        if (b.LineItems is not null) items.AddRange(b.LineItems);

        return new ClaimExtractionResult(
            PatientName: a.PatientName ?? b.PatientName,
            PatientAge: a.PatientAge ?? b.PatientAge,
            AdmissionDate: a.AdmissionDate ?? b.AdmissionDate,
            DischargeDate: a.DischargeDate ?? b.DischargeDate,
            HospitalName: a.HospitalName ?? b.HospitalName,
            BillNumber: a.BillNumber ?? b.BillNumber,
            PrintedBillTotal: a.PrintedBillTotal ?? b.PrintedBillTotal,
            PrimaryDiagnosis: a.PrimaryDiagnosis ?? b.PrimaryDiagnosis,
            RoomCategory: a.RoomCategory ?? b.RoomCategory,
            LengthOfStayDays: a.LengthOfStayDays ?? b.LengthOfStayDays,
            HasDischargeSummary: a.HasDischargeSummary || b.HasDischargeSummary,
            HasHandwrittenPages: a.HasHandwrittenPages || b.HasHandwrittenPages,
            HasHindiPages: a.HasHindiPages || b.HasHindiPages,
            Documents: docs,
            LineItems: items,
            ModelName: a.ModelName ?? b.ModelName,
            PromptVersion: a.PromptVersion ?? b.PromptVersion,
            TokensIn: a.TokensIn + b.TokensIn,
            TokensOut: a.TokensOut + b.TokensOut,
            CacheHit: a.CacheHit && b.CacheHit);
    }

    private static string StripMarkdownFences(string raw)
    {
        var trimmed = raw.Trim();
        if (!trimmed.StartsWith("```"))
            return trimmed;

        var firstNewLine = trimmed.IndexOf('\n');
        if (firstNewLine < 0)
            return trimmed;

        var lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
        return lastFence > firstNewLine
            ? trimmed[(firstNewLine + 1)..lastFence].Trim()
            : trimmed[(firstNewLine + 1)..].Trim();
    }

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen];

    private static TimeSpan? ParseRetryAfter(HttpResponseMessage response, string responseBody)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
            return delta;
        if (response.Headers.RetryAfter?.Date is { } date)
        {
            var diff = date - DateTimeOffset.UtcNow;
            if (diff > TimeSpan.Zero) return diff;
        }

        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.TryGetProperty("error", out var error) &&
                error.TryGetProperty("details", out var details) &&
                details.ValueKind == JsonValueKind.Array)
            {
                foreach (var detail in details.EnumerateArray())
                {
                    if (detail.TryGetProperty("retryDelay", out var delayEl) &&
                        delayEl.GetString() is { } delayStr &&
                        delayStr.EndsWith('s') &&
                        double.TryParse(delayStr.TrimEnd('s'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds) &&
                        seconds > 0)
                    {
                        return TimeSpan.FromSeconds(seconds);
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Ignore unparseable error bodies and fall back to default.
        }

        return null;
    }

    private sealed class GeminiTransientException(HttpStatusCode statusCode, TimeSpan? retryAfter, string message) : Exception(message)
    {
        public HttpStatusCode StatusCode { get; } = statusCode;
        public TimeSpan? RetryAfter { get; } = retryAfter;
    }

    private sealed class TokenBucketRateLimiter
    {
        private readonly TimeSpan _minInterval;
        private readonly SemaphoreSlim _mutex = new(1, 1);
        private DateTimeOffset _lastCallUtc = DateTimeOffset.MinValue;

        public TokenBucketRateLimiter(int rpmLimit)
        {
            var effective = Math.Clamp(rpmLimit, 1, 10);
            _minInterval = TimeSpan.FromSeconds(Math.Max(6.0, 60.0 / effective));
        }

        public async Task WaitAsync(CancellationToken ct)
        {
            await _mutex.WaitAsync(ct);
            try
            {
                var elapsed = DateTimeOffset.UtcNow - _lastCallUtc;
                if (elapsed < _minInterval)
                {
                    await Task.Delay(_minInterval - elapsed, ct);
                }
                _lastCallUtc = DateTimeOffset.UtcNow;
            }
            finally
            {
                _mutex.Release();
            }
        }
    }
}
