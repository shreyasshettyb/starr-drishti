using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using StarrDrishti.Application.Interfaces;
using StarrDrishti.Domain.Adjudication;
using StarrDrishti.Domain.Fraud;
using StarrDrishti.Domain.Validation;
using StarrDrishti.Infrastructure.Ai;
using StarrDrishti.Infrastructure.Storage;

namespace StarrDrishti.Infrastructure.Workers;

/// <summary>
/// Clean DI hook for deterministic adjudication (implemented in Phase 4).
/// </summary>
public interface IAdjudicationEngine
{
    Task<AdjudicationResult> AdjudicateAndPersistAsync(
        Guid claimId,
        string ruleVersion,
        ClaimExtractionResult extraction,
        PolicyMemberSnapshot policySnapshot,
        IReadOnlyList<ClaimDocumentInput> documents,
        FraudEvaluationResult? fraudResult = null,
        CancellationToken ct = default);
}

/// <summary>
/// Clean DI hook for cross-claim / intra-claim fraud checks (implemented in Phase 4).
/// </summary>
public interface IFraudDetectionService
{
    Task<FraudEvaluationResult> EvaluateAndPersistAsync(
        Guid claimId,
        ClaimExtractionResult extraction,
        PolicyMemberSnapshot policySnapshot,
        IReadOnlyList<ClaimDocumentInput> documents,
        CancellationToken ct = default);
}

public sealed class ClaimIngestionWorker : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(2);
    private const int MaxAttempts = 3;

    private readonly NpgsqlDataSource _dataSource;
    private readonly LocalDocumentStorage _storage;
    private readonly ISoapCoreClient _soapClient;
    private readonly IDocumentIntelligenceProvider _docIntelligence;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<ClaimIngestionWorker> _logger;
    private readonly string _workerId = $"{Environment.MachineName}:{Environment.ProcessId}";

    public ClaimIngestionWorker(
        NpgsqlDataSource dataSource,
        LocalDocumentStorage storage,
        ISoapCoreClient soapClient,
        IDocumentIntelligenceProvider docIntelligence,
        IServiceProvider serviceProvider,
        ILogger<ClaimIngestionWorker> logger)
    {
        _dataSource = dataSource;
        _storage = storage;
        _soapClient = soapClient;
        _docIntelligence = docIntelligence;
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("ClaimIngestionWorker started (workerId={WorkerId}).", _workerId);

        while (!stoppingToken.IsCancellationRequested)
        {
            ClaimLease? lease = null;
            CancellationTokenSource? graceCts = null;
            try
            {
                lease = await TryAcquireNextLeaseAsync(stoppingToken);
                if (lease is null)
                {
                    await Task.Delay(PollInterval, stoppingToken);
                    continue;
                }

                // Use an isolated 40s grace token so SIGTERM lets the in-flight claim drain cleanly.
                graceCts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                await ProcessClaimAsync(lease, graceCts.Token);
            }
            catch (OperationCanceledException) when (lease is not null && graceCts is not null && graceCts.IsCancellationRequested)
            {
                await ReleaseLeaseWithoutPenaltyAsync(lease);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                if (lease is not null)
                {
                    await ReleaseLeaseWithoutPenaltyAsync(lease);
                }
                break;
            }
            catch (GeminiRateLimitException ex) when (lease is not null)
            {
                await RequeueForRateLimitAsync(lease, ex, CancellationToken.None);
            }
            catch (InvalidDocumentException ex) when (lease is not null)
            {
                await MarkPermanentlyFailedAsync(lease, ex, CancellationToken.None);
            }
            catch (Exception ex)
            {
                if (lease is not null)
                {
                    await MarkFailedOrRetryAsync(lease, ex, CancellationToken.None);
                }
                else
                {
                    _logger.LogError(ex, "Unhandled error polling claims queue.");
                    try
                    {
                        await Task.Delay(PollInterval, stoppingToken);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
            finally
            {
                graceCts?.Dispose();
            }
        }
    }

    private async Task<ClaimLease?> TryAcquireNextLeaseAsync(CancellationToken ct)
    {
        await using var cmd = _dataSource.CreateCommand("""
            WITH next_claim AS (
                SELECT id
                FROM claims
                WHERE (status = 'queued' AND next_attempt_at <= now())
                   OR (status = 'processing' AND locked_until < now())
                ORDER BY created_at ASC
                FOR UPDATE SKIP LOCKED
                LIMIT 1
            )
            UPDATE claims c
            SET status = 'processing',
                locked_by = $1,
                locked_until = now() + $2::interval,
                lease_token = gen_random_uuid(),
                attempt_count = c.attempt_count + 1
            FROM next_claim
            WHERE c.id = next_claim.id
            RETURNING c.id, c.lease_token, c.policy_number, c.rule_version, c.attempt_count, c.submission_version
            """);
        cmd.Parameters.AddWithValue(_workerId);
        cmd.Parameters.AddWithValue($"{(int)LeaseDuration.TotalSeconds} seconds");

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        return new ClaimLease(
            ClaimId: reader.GetGuid(0),
            LeaseToken: reader.GetGuid(1),
            PolicyNumber: reader.GetString(2),
            RuleVersion: reader.GetString(3),
            AttemptCount: reader.GetInt32(4),
            SubmissionVersion: reader.GetInt32(5));
    }

    private async Task ProcessClaimAsync(ClaimLease lease, CancellationToken ct)
    {
        var timings = new Dictionary<string, long>();
        var sw = new Stopwatch();

        _logger.LogInformation("Claim {ClaimId} starting ingestion pipeline (attempt={Attempt}, policy={PolicyNumber}, rule={RuleVersion}).",
            lease.ClaimId, lease.AttemptCount, lease.PolicyNumber, lease.RuleVersion);

        // 1. downloading
        _logger.LogInformation("Claim {ClaimId} stage [downloading] started.", lease.ClaimId);
        await SetStageAsync(lease, "downloading", ct);
        sw.Restart();
        var documents = await DownloadClaimDocumentsAsync(lease.ClaimId, lease.SubmissionVersion, ct);
        timings["downloading"] = sw.ElapsedMilliseconds;
        _logger.LogInformation("Claim {ClaimId} stage [downloading] finished in {ElapsedMs} ms ({DocCount} docs).",
            lease.ClaimId, timings["downloading"], documents.Count);

        // 1b. pre-flight integrity validation (never send empty/corrupted files to Gemini)
        if (documents.Count == 0)
            throw new InvalidDocumentException($"Claim {lease.ClaimId} has no documents to process.");

        foreach (var doc in documents)
        {
            var validation = DocumentValidator.ValidateFile(doc.StoragePath, doc.OriginalFilename, maxBytes: 0);
            if (!validation.IsValid)
            {
                await MarkDocumentValidationFailedAsync(doc.DocumentId, validation.ErrorMessage ?? "Invalid or corrupted document.", ct);
                throw new InvalidDocumentException(validation.ErrorMessage ?? $"Document '{doc.OriginalFilename}' is corrupted or unsupported.");
            }
        }

        // 2. fetching_policy
        _logger.LogInformation("Claim {ClaimId} stage [fetching_policy] started (policy={PolicyNumber}).",
            lease.ClaimId, lease.PolicyNumber);
        await SetStageAsync(lease, "fetching_policy", ct);
        sw.Restart();
        var policySnapshot = await _soapClient.GetPolicyAsync(lease.PolicyNumber, ct);
        await PersistPolicySnapshotAsync(lease, policySnapshot, ct);
        timings["fetching_policy"] = sw.ElapsedMilliseconds;
        _logger.LogInformation("Claim {ClaimId} stage [fetching_policy] finished in {ElapsedMs} ms.",
            lease.ClaimId, timings["fetching_policy"]);

        // 3. extracting
        _logger.LogInformation("Claim {ClaimId} stage [extracting] started.", lease.ClaimId);
        await SetStageAsync(lease, "extracting", ct);
        sw.Restart();
        var extraction = await _docIntelligence.ExtractClaimAsync(lease.ClaimId, documents, ct);
        await PersistExtractionAsync(lease, documents, extraction, ct);
        timings["extracting"] = sw.ElapsedMilliseconds;
        _logger.LogInformation("Claim {ClaimId} stage [extracting] finished in {ElapsedMs} ms ({LineItemCount} line items).",
            lease.ClaimId, timings["extracting"], extraction.LineItems?.Count ?? 0);

        // 4. fraud_check (runs before adjudication so query precedence applies)
        _logger.LogInformation("Claim {ClaimId} stage [fraud_check] started.", lease.ClaimId);
        await SetStageAsync(lease, "fraud_check", ct);
        sw.Restart();
        FraudEvaluationResult? fraudResult = null;
        await using var scope = _serviceProvider.CreateAsyncScope();
        var fraudService = scope.ServiceProvider.GetService<IFraudDetectionService>();
        if (fraudService is not null)
        {
            fraudResult = await fraudService.EvaluateAndPersistAsync(lease.ClaimId, extraction, policySnapshot, documents, ct);
        }
        timings["fraud_check"] = sw.ElapsedMilliseconds;
        _logger.LogInformation("Claim {ClaimId} stage [fraud_check] finished in {ElapsedMs} ms.",
            lease.ClaimId, timings["fraud_check"]);

        // 5. adjudicating (pure deterministic C# engine + soap_sync_records outbox enqueue)
        _logger.LogInformation("Claim {ClaimId} stage [adjudicating] started.", lease.ClaimId);
        await SetStageAsync(lease, "adjudicating", ct);
        sw.Restart();
        var adjudicationEngine = scope.ServiceProvider.GetService<IAdjudicationEngine>();
        if (adjudicationEngine is not null)
        {
            await adjudicationEngine.AdjudicateAndPersistAsync(
                lease.ClaimId, lease.RuleVersion, extraction, policySnapshot, documents, fraudResult, ct);
        }
        timings["adjudicating"] = sw.ElapsedMilliseconds;
        _logger.LogInformation("Claim {ClaimId} stage [adjudicating] finished in {ElapsedMs} ms.",
            lease.ClaimId, timings["adjudicating"]);

        // 6. done
        await MarkDoneAsync(lease, timings, ct);
        _logger.LogInformation("Claim {ClaimId} completed ingestion pipeline in {TotalMs} ms.", lease.ClaimId, timings.Values.Sum());
    }

    private async Task<List<ClaimDocumentInput>> DownloadClaimDocumentsAsync(Guid claimId, int submissionVersion, CancellationToken ct)
    {
        var pending = new List<PendingDocument>();
        await using (var cmd = _dataSource.CreateCommand("""
            SELECT id, original_filename, mime_type, source_url, storage_key, file_sha256, file_size_bytes
            FROM claim_documents
            WHERE claim_id = $1 AND submission_version = $2
            ORDER BY created_at ASC
            """))
        {
            cmd.Parameters.AddWithValue(claimId);
            cmd.Parameters.AddWithValue(submissionVersion);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                pending.Add(new PendingDocument(
                    Id: reader.GetGuid(0),
                    OriginalFilename: reader.GetString(1),
                    MimeType: reader.GetString(2),
                    SourceUrl: reader.IsDBNull(3) ? null : reader.GetString(3),
                    StorageKey: reader.GetString(4),
                    FileSha256: reader.GetString(5),
                    FileSizeBytes: reader.GetInt64(6)));
            }
        }

        var result = new List<ClaimDocumentInput>(pending.Count);
        foreach (var doc in pending)
        {
            var resolvedPath = string.IsNullOrWhiteSpace(doc.StorageKey)
                ? string.Empty
                : _storage.ResolveFullPath(doc.StorageKey);

            if (!string.IsNullOrWhiteSpace(doc.SourceUrl) && (string.IsNullOrWhiteSpace(resolvedPath) || !File.Exists(resolvedPath)))
            {
                var stored = await _storage.DownloadAndPersistAsync(
                    claimId,
                    doc.Id,
                    doc.SourceUrl,
                    doc.OriginalFilename,
                    doc.MimeType,
                    ct);

                result.Add(new ClaimDocumentInput(
                    stored.DocumentId,
                    doc.OriginalFilename,
                    stored.MimeType,
                    stored.FullPath,
                    stored.FileSha256,
                    stored.FileSizeBytes));
            }
            else
            {
                result.Add(new ClaimDocumentInput(
                    doc.Id,
                    doc.OriginalFilename,
                    doc.MimeType,
                    resolvedPath,
                    doc.FileSha256,
                    doc.FileSizeBytes));
            }
        }

        return result;
    }

    private async Task SetStageAsync(ClaimLease lease, string stage, CancellationToken ct)
    {
        await using var cmd = _dataSource.CreateCommand("""
            UPDATE claims
            SET stage = $3,
                locked_until = now() + $4::interval
            WHERE id = $1 AND lease_token = $2
            """);
        cmd.Parameters.AddWithValue(lease.ClaimId);
        cmd.Parameters.AddWithValue(lease.LeaseToken);
        cmd.Parameters.AddWithValue(stage);
        cmd.Parameters.AddWithValue($"{(int)LeaseDuration.TotalSeconds} seconds");

        var rows = await cmd.ExecuteNonQueryAsync(ct);
        if (rows == 0)
            throw new InvalidOperationException($"Lost lease for claim {lease.ClaimId} while transitioning to stage '{stage}'.");
    }

    private async Task PersistPolicySnapshotAsync(ClaimLease lease, PolicyMemberSnapshot snapshot, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(snapshot);
        await using var cmd = _dataSource.CreateCommand("""
            UPDATE claims
            SET policy_snapshot = $3::jsonb
            WHERE id = $1 AND lease_token = $2
            """);
        cmd.Parameters.AddWithValue(lease.ClaimId);
        cmd.Parameters.AddWithValue(lease.LeaseToken);
        cmd.Parameters.AddWithValue(json);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task PersistExtractionAsync(
        ClaimLease lease,
        IReadOnlyList<ClaimDocumentInput> documents,
        ClaimExtractionResult extraction,
        CancellationToken ct)
    {
        var docMap = documents
            .GroupBy(d => d.OriginalFilename, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().DocumentId, StringComparer.OrdinalIgnoreCase);

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var extractedJson = JsonSerializer.Serialize(extraction);
        await using (var updateClaim = new NpgsqlCommand("""
            UPDATE claims
            SET extracted_fields = $3::jsonb,
                llm_tokens_in = $4,
                llm_tokens_out = $5
            WHERE id = $1 AND lease_token = $2
            """, conn, tx))
        {
            updateClaim.Parameters.AddWithValue(lease.ClaimId);
            updateClaim.Parameters.AddWithValue(lease.LeaseToken);
            updateClaim.Parameters.AddWithValue(extractedJson);
            updateClaim.Parameters.AddWithValue(extraction.CacheHit ? 0 : extraction.TokensIn);
            updateClaim.Parameters.AddWithValue(extraction.CacheHit ? 0 : extraction.TokensOut);
            var rows = await updateClaim.ExecuteNonQueryAsync(ct);
            if (rows == 0)
                throw new InvalidOperationException($"Lost lease for claim {lease.ClaimId} while persisting extraction.");
        }

        if (extraction.Documents is not null)
        {
            foreach (var doc in extraction.Documents)
            {
                if (!docMap.TryGetValue(doc.DocumentFilename, out var docId) || doc.Pages is null)
                    continue;

                foreach (var page in doc.Pages)
                {
                    var pageType = page.PageType is "bill" or "discharge" or "prescription" or "id_card" or "policy" or "other"
                        ? page.PageType
                        : "other";

                    await using var insertPage = new NpgsqlCommand("""
                        INSERT INTO claim_pages (
                            claim_id, document_id, page_number, page_type,
                            detected_language, is_handwritten, confidence,
                            raw_script_text, english_text, extracted_json
                        )
                        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10::jsonb)
                        ON CONFLICT (document_id, page_number) DO UPDATE SET
                            page_type = EXCLUDED.page_type,
                            detected_language = EXCLUDED.detected_language,
                            is_handwritten = EXCLUDED.is_handwritten,
                            confidence = EXCLUDED.confidence,
                            raw_script_text = EXCLUDED.raw_script_text,
                            english_text = EXCLUDED.english_text,
                            extracted_json = EXCLUDED.extracted_json
                        """, conn, tx);
                    insertPage.Parameters.AddWithValue(lease.ClaimId);
                    insertPage.Parameters.AddWithValue(docId);
                    insertPage.Parameters.AddWithValue(Math.Max(1, page.PageNumber));
                    insertPage.Parameters.AddWithValue(pageType);
                    insertPage.Parameters.AddWithValue(string.IsNullOrWhiteSpace(page.DetectedLanguage) ? "en" : page.DetectedLanguage);
                    insertPage.Parameters.AddWithValue(page.IsHandwritten);
                    insertPage.Parameters.AddWithValue((object?)ClampConfidence(page.Confidence) ?? DBNull.Value);
                    insertPage.Parameters.AddWithValue((object?)page.RawScriptText ?? DBNull.Value);
                    insertPage.Parameters.AddWithValue((object?)page.EnglishText ?? DBNull.Value);
                    insertPage.Parameters.AddWithValue(JsonSerializer.Serialize(page));
                    await insertPage.ExecuteNonQueryAsync(ct);
                }
            }
        }

        await using (var deleteItems = new NpgsqlCommand("DELETE FROM claim_line_items WHERE claim_id = $1", conn, tx))
        {
            deleteItems.Parameters.AddWithValue(lease.ClaimId);
            await deleteItems.ExecuteNonQueryAsync(ct);
        }

        if (extraction.LineItems is not null)
        {
            foreach (var item in extraction.LineItems)
            {
                Guid? docId = docMap.TryGetValue(item.DocumentFilename, out var resolved) ? resolved : null;
                var billed = Math.Max(0m, item.BilledAmount);

                await using var insertItem = new NpgsqlCommand("""
                    INSERT INTO claim_line_items (
                        claim_id, document_id, source_page, bill_key,
                        description, charge_category, billed_amount,
                        deducted_amount, payable_amount, rule_version, confidence
                    )
                    VALUES ($1, $2, $3, $4, $5, $6, $7, 0, $7, $8, $9)
                    """, conn, tx);
                insertItem.Parameters.AddWithValue(lease.ClaimId);
                insertItem.Parameters.AddWithValue((object?)docId ?? DBNull.Value);
                insertItem.Parameters.AddWithValue(Math.Max(1, item.SourcePage));
                insertItem.Parameters.AddWithValue((object?)item.BillKey ?? DBNull.Value);
                insertItem.Parameters.AddWithValue(item.Description);
                insertItem.Parameters.AddWithValue(string.IsNullOrWhiteSpace(item.ChargeCategory) ? "other" : item.ChargeCategory);
                insertItem.Parameters.AddWithValue(billed);
                insertItem.Parameters.AddWithValue(lease.RuleVersion);
                insertItem.Parameters.AddWithValue((object?)ClampConfidence(item.Confidence) ?? DBNull.Value);
                await insertItem.ExecuteNonQueryAsync(ct);
            }
        }

        await tx.CommitAsync(ct);
    }

    private async Task MarkDoneAsync(ClaimLease lease, Dictionary<string, long> timings, CancellationToken ct)
    {
        var timingsJson = JsonSerializer.Serialize(timings);
        await using var cmd = _dataSource.CreateCommand("""
            UPDATE claims
            SET status = 'ready',
                stage = 'done',
                stage_timings_ms = $3::jsonb,
                locked_by = NULL,
                locked_until = NULL,
                lease_token = NULL,
                error_message = NULL,
                last_error_category = NULL,
                completed_at = now()
            WHERE id = $1 AND lease_token = $2
            """);
        cmd.Parameters.AddWithValue(lease.ClaimId);
        cmd.Parameters.AddWithValue(lease.LeaseToken);
        cmd.Parameters.AddWithValue(timingsJson);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task ReleaseLeaseWithoutPenaltyAsync(ClaimLease lease)
    {
        _logger.LogWarning("Claim {ClaimId} interrupted during shutdown drain; releasing lease without incrementing attempt_count.",
            lease.ClaimId);
        try
        {
            await using var cmd = _dataSource.CreateCommand("""
                UPDATE claims
                SET status = 'queued',
                    locked_by = NULL,
                    locked_until = NULL,
                    lease_token = NULL,
                    attempt_count = GREATEST(0, attempt_count - 1)
                WHERE id = $1 AND lease_token = $2
                """);
            cmd.Parameters.AddWithValue(lease.ClaimId);
            cmd.Parameters.AddWithValue(lease.LeaseToken);
            await cmd.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to release lease for claim {ClaimId} during shutdown.", lease.ClaimId);
        }
    }

    private async Task RequeueForRateLimitAsync(ClaimLease lease, GeminiRateLimitException ex, CancellationToken ct)
    {
        var delaySeconds = Math.Max(1, (int)Math.Ceiling(ex.RetryAfter.TotalSeconds));
        _logger.LogWarning(ex, "Claim {ClaimId} hit Gemini rate limit; requeueing in {DelaySeconds}s without incrementing attempt_count.",
            lease.ClaimId, delaySeconds);

        await using var cmd = _dataSource.CreateCommand("""
            UPDATE claims
            SET status = 'queued',
                next_attempt_at = now() + $3::interval,
                attempt_count = GREATEST(0, attempt_count - 1),
                locked_by = NULL,
                locked_until = NULL,
                lease_token = NULL,
                last_error_category = 'rate_limit',
                error_message = $4
            WHERE id = $1 AND lease_token = $2
            """);
        cmd.Parameters.AddWithValue(lease.ClaimId);
        cmd.Parameters.AddWithValue(lease.LeaseToken);
        cmd.Parameters.AddWithValue($"{delaySeconds} seconds");
        cmd.Parameters.AddWithValue(ex.Message);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task MarkDocumentValidationFailedAsync(Guid documentId, string errorMessage, CancellationToken ct)
    {
        await using var cmd = _dataSource.CreateCommand("""
            UPDATE claim_documents
            SET processing_status = 'failed',
                error_message = $2,
                completed_at = now()
            WHERE id = $1
            """);
        cmd.Parameters.AddWithValue(documentId);
        cmd.Parameters.AddWithValue(errorMessage);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task MarkPermanentlyFailedAsync(ClaimLease lease, Exception ex, CancellationToken ct)
    {
        _logger.LogWarning(ex, "Claim {ClaimId} permanently failed validation (skipping retries and Gemini call).", lease.ClaimId);

        await using var cmd = _dataSource.CreateCommand("""
            UPDATE claims
            SET status = 'failed',
                stage = 'failed',
                locked_by = NULL,
                locked_until = NULL,
                lease_token = NULL,
                last_error_category = $3,
                error_message = $4,
                failed_at = now()
            WHERE id = $1 AND lease_token = $2
            """);
        cmd.Parameters.AddWithValue(lease.ClaimId);
        cmd.Parameters.AddWithValue(lease.LeaseToken);
        cmd.Parameters.AddWithValue(ex.GetType().Name);
        cmd.Parameters.AddWithValue(ex.Message);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task MarkFailedOrRetryAsync(ClaimLease lease, Exception ex, CancellationToken ct)
    {
        _logger.LogError(ex, "Claim {ClaimId} failed on attempt {Attempt}.", lease.ClaimId, lease.AttemptCount);

        var isPermanent = lease.AttemptCount >= MaxAttempts;
        var backoffSeconds = Math.Min(300, (int)Math.Pow(2, lease.AttemptCount) * 5);

        await using var cmd = _dataSource.CreateCommand("""
            UPDATE claims
            SET status = CASE WHEN $3 THEN 'failed' ELSE 'queued' END,
                stage = CASE WHEN $3 THEN 'failed' ELSE stage END,
                next_attempt_at = now() + $4::interval,
                locked_by = NULL,
                locked_until = NULL,
                lease_token = NULL,
                last_error_category = $5,
                error_message = $6,
                failed_at = CASE WHEN $3 THEN now() ELSE failed_at END
            WHERE id = $1 AND lease_token = $2
            """);
        cmd.Parameters.AddWithValue(lease.ClaimId);
        cmd.Parameters.AddWithValue(lease.LeaseToken);
        cmd.Parameters.AddWithValue(isPermanent);
        cmd.Parameters.AddWithValue($"{backoffSeconds} seconds");
        cmd.Parameters.AddWithValue(ex.GetType().Name);
        cmd.Parameters.AddWithValue(ex.Message);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static decimal? ClampConfidence(decimal? value) =>
        value is null ? null : Math.Clamp(value.Value, 0m, 1m);

    private sealed record ClaimLease(
        Guid ClaimId,
        Guid LeaseToken,
        string PolicyNumber,
        string RuleVersion,
        int AttemptCount,
        int SubmissionVersion);

    private sealed record PendingDocument(
        Guid Id,
        string OriginalFilename,
        string MimeType,
        string? SourceUrl,
        string StorageKey,
        string FileSha256,
        long FileSizeBytes);
}
