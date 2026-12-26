using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using StarrDrishti.Application.Interfaces;

namespace StarrDrishti.Infrastructure.Workers;

public sealed class SoapOutboxWorker : BackgroundService
{
    private static readonly TimeSpan IdlePollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ErrorPollInterval = TimeSpan.FromSeconds(10);

    private readonly NpgsqlDataSource _dataSource;
    private readonly ISoapCoreClient _soapClient;
    private readonly ILogger<SoapOutboxWorker> _logger;

    public SoapOutboxWorker(
        NpgsqlDataSource dataSource,
        ISoapCoreClient soapClient,
        ILogger<SoapOutboxWorker> logger)
    {
        _dataSource = dataSource;
        _soapClient = soapClient;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("SoapOutboxWorker started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var processed = await ProcessNextOutboxItemAsync(stoppingToken);
                if (!processed)
                {
                    await Task.Delay(IdlePollInterval, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error in SoapOutboxWorker loop.");
                try
                {
                    await Task.Delay(ErrorPollInterval, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        _logger.LogInformation("SoapOutboxWorker stopped.");
    }

    private async Task<bool> ProcessNextOutboxItemAsync(CancellationToken ct)
    {
        OutboxItem? item;

        await using (var conn = await _dataSource.OpenConnectionAsync(ct))
        {
            await using var tx = await conn.BeginTransactionAsync(ct);

            const string claimSql = """
                WITH next_row AS (
                    SELECT s.id
                    FROM soap_sync_records s
                    WHERE s.soap_status IN ('pending', 'failed')
                      AND s.next_attempt_at <= now()
                    ORDER BY s.next_attempt_at ASC, s.created_at ASC
                    LIMIT 1
                    FOR UPDATE SKIP LOCKED
                )
                UPDATE soap_sync_records s
                SET next_attempt_at = now() + interval '60 seconds'
                FROM next_row, claims c
                WHERE s.id = next_row.id
                  AND c.id = s.claim_id
                RETURNING
                    s.id,
                    s.claim_id,
                    s.decision_version,
                    s.idempotency_key,
                    s.attempt_count,
                    c.external_claim_id,
                    c.policy_number,
                    COALESCE(c.decision, 'query'),
                    COALESCE(c.payable_amount, 0),
                    COALESCE(c.deducted_amount, 0),
                    c.override_reason;
                """;

            item = null;
            await using (var cmd = new NpgsqlCommand(claimSql, conn, tx))
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
            {
                if (await reader.ReadAsync(ct))
                {
                    item = new OutboxItem(
                        Id: reader.GetGuid(0),
                        ClaimId: reader.GetGuid(1),
                        DecisionVersion: reader.GetInt32(2),
                        IdempotencyKey: reader.GetString(3),
                        AttemptCount: reader.GetInt32(4),
                        ExternalClaimId: reader.GetString(5),
                        PolicyNumber: reader.GetString(6),
                        Decision: reader.GetString(7),
                        ApprovedAmount: reader.GetDecimal(8),
                        DeductedAmount: reader.GetDecimal(9),
                        Remarks: reader.IsDBNull(10) ? null : reader.GetString(10));
                }
            }

            await tx.CommitAsync(ct);

            if (item is null)
                return false;
        }

        // Use an isolated 40s grace token so SIGTERM lets the in-flight SOAP submission finish cleanly.
        using var graceCts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var graceToken = graceCts.Token;

        var result = await _soapClient.SubmitClaimDecisionAsync(
            new SoapDecisionRequest(
                ClaimId: item.ExternalClaimId,
                PolicyNumber: item.PolicyNumber,
                Decision: item.Decision,
                ApprovedAmount: item.ApprovedAmount,
                DeductedAmount: item.DeductedAmount,
                RequestId: item.IdempotencyKey,
                Remarks: item.Remarks),
            graceToken);

        await RecordOutcomeAsync(item, result, graceToken);
        return true;
    }

    private async Task RecordOutcomeAsync(OutboxItem item, SoapDecisionResult result, CancellationToken ct)
    {
        var nextAttemptCount = item.AttemptCount + 1;

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        if (result.Success)
        {
            const string updateSuccessSql = """
                UPDATE soap_sync_records
                SET soap_status = 'synced',
                    core_reference_id = @core_ref,
                    core_status_raw = @core_status,
                    attempt_count = @attempt_count,
                    last_latency_ms = @latency_ms,
                    last_error = NULL,
                    synced_at = now()
                WHERE id = @id;
                """;

            await using (var cmd = new NpgsqlCommand(updateSuccessSql, conn, tx))
            {
                cmd.Parameters.AddWithValue("id", item.Id);
                cmd.Parameters.AddWithValue("core_ref", (object?)result.CoreReferenceId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("core_status", (object?)result.CoreStatusRaw ?? DBNull.Value);
                cmd.Parameters.AddWithValue("attempt_count", nextAttemptCount);
                cmd.Parameters.AddWithValue("latency_ms", result.LatencyMs);
                await cmd.ExecuteNonQueryAsync(ct);
            }

            await InsertAuditEventAsync(conn, tx, item.ClaimId, "soap_synced", new
            {
                soap_sync_id = item.Id,
                idempotency_key = item.IdempotencyKey,
                decision_version = item.DecisionVersion,
                core_reference_id = result.CoreReferenceId,
                core_status_raw = result.CoreStatusRaw,
                attempt_count = nextAttemptCount,
                latency_ms = result.LatencyMs
            }, ct);
        }
        else
        {
            var backoffSeconds = Math.Min(3600, 15 * (int)Math.Pow(2, Math.Min(8, Math.Max(0, nextAttemptCount - 1))));

            const string updateFailSql = """
                UPDATE soap_sync_records
                SET soap_status = 'failed',
                    core_status_raw = @core_status,
                    attempt_count = @attempt_count,
                    next_attempt_at = now() + make_interval(secs => @backoff_secs),
                    last_latency_ms = @latency_ms,
                    last_error = @last_error
                WHERE id = @id;
                """;

            await using (var cmd = new NpgsqlCommand(updateFailSql, conn, tx))
            {
                cmd.Parameters.AddWithValue("id", item.Id);
                cmd.Parameters.AddWithValue("core_status", (object?)result.CoreStatusRaw ?? DBNull.Value);
                cmd.Parameters.AddWithValue("attempt_count", nextAttemptCount);
                cmd.Parameters.AddWithValue("backoff_secs", backoffSeconds);
                cmd.Parameters.AddWithValue("latency_ms", result.LatencyMs);
                cmd.Parameters.AddWithValue("last_error", (object?)result.ErrorMessage ?? "Unknown SOAP error");
                await cmd.ExecuteNonQueryAsync(ct);
            }

            await InsertAuditEventAsync(conn, tx, item.ClaimId, "soap_failed", new
            {
                soap_sync_id = item.Id,
                idempotency_key = item.IdempotencyKey,
                decision_version = item.DecisionVersion,
                attempt_count = nextAttemptCount,
                backoff_seconds = backoffSeconds,
                latency_ms = result.LatencyMs,
                error = result.ErrorMessage
            }, ct);
        }

        await tx.CommitAsync(ct);
    }

    private static async Task InsertAuditEventAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid claimId,
        string eventType,
        object payload,
        CancellationToken ct)
    {
        const string auditSql = """
            INSERT INTO audit_events (claim_id, actor_type, actor_label, event_type, payload_json)
            VALUES (@claim_id, 'system', 'SoapOutboxWorker', @event_type, @payload_json);
            """;

        await using var cmd = new NpgsqlCommand(auditSql, conn, tx);
        cmd.Parameters.AddWithValue("claim_id", claimId);
        cmd.Parameters.AddWithValue("event_type", eventType);
        cmd.Parameters.Add(new NpgsqlParameter("payload_json", NpgsqlDbType.Jsonb)
        {
            Value = JsonSerializer.Serialize(payload)
        });
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private sealed record OutboxItem(
        Guid Id,
        Guid ClaimId,
        int DecisionVersion,
        string IdempotencyKey,
        int AttemptCount,
        string ExternalClaimId,
        string PolicyNumber,
        string Decision,
        decimal ApprovedAmount,
        decimal DeductedAmount,
        string? Remarks);
}
