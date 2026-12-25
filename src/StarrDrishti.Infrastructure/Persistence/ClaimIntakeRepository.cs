using System.Text.Json;
using Npgsql;
using StarrDrishti.Application.Contracts;

namespace StarrDrishti.Infrastructure.Persistence;

public sealed class ClaimIntakeRepository(NpgsqlDataSource dataSource)
{
    public async Task<EvalClaimAcceptedResponse> EnqueueEvalClaimAsync(
        EvalClaimIntakeRequest req,
        string ruleVersion,
        CancellationToken ct = default)
    {
        string claimType = string.IsNullOrWhiteSpace(req.ClaimType) ? "inpatient" : req.ClaimType.Trim().ToLowerInvariant();

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        Guid claimId;
        int submissionVersion;
        string status;
        string stage;

        const string upsertClaimSql = """
            INSERT INTO claims (
                external_claim_id, source, policy_number, network_hospital, claim_type,
                submission_version, status, stage, rule_version
            )
            VALUES (
                @externalClaimId, 'eval_hook', @policyNumber, @networkHospital, @claimType,
                1, 'queued', 'queued', @ruleVersion
            )
            ON CONFLICT (external_claim_id) DO UPDATE
            SET policy_number = EXCLUDED.policy_number,
                network_hospital = EXCLUDED.network_hospital,
                claim_type = EXCLUDED.claim_type,
                submission_version = claims.submission_version + 1,
                status = 'queued',
                stage = 'queued',
                rule_version = EXCLUDED.rule_version,
                locked_by = NULL,
                locked_until = NULL,
                lease_token = NULL,
                attempt_count = 0,
                next_attempt_at = now(),
                last_error_category = NULL,
                error_message = NULL,
                failed_at = NULL,
                completed_at = NULL
            RETURNING id, submission_version, status, stage;
            """;

        await using (var cmd = new NpgsqlCommand(upsertClaimSql, conn, tx))
        {
            cmd.Parameters.AddWithValue("externalClaimId", req.ClaimId.Trim());
            cmd.Parameters.AddWithValue("policyNumber", req.PolicyNumber.Trim());
            cmd.Parameters.AddWithValue("networkHospital", req.Network);
            cmd.Parameters.AddWithValue("claimType", claimType);
            cmd.Parameters.AddWithValue("ruleVersion", ruleVersion);

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            claimId = reader.GetGuid(0);
            submissionVersion = reader.GetInt32(1);
            status = reader.GetString(2);
            stage = reader.GetString(3);
        }

        const string insertDocSql = """
            INSERT INTO claim_documents (
                claim_id, submission_version, source_url, original_filename,
                mime_type, file_size_bytes, file_sha256, storage_key, processing_status
            )
            VALUES (
                @claimId, @submissionVersion, @sourceUrl, @originalFilename,
                'application/octet-stream', 0, @placeholderSha, '', 'pending'
            );
            """;

        string placeholderSha = new('0', 64);
        foreach (string fileUrl in req.Files)
        {
            string filename = ExtractFilename(fileUrl);
            await using var docCmd = new NpgsqlCommand(insertDocSql, conn, tx);
            docCmd.Parameters.AddWithValue("claimId", claimId);
            docCmd.Parameters.AddWithValue("submissionVersion", submissionVersion);
            docCmd.Parameters.AddWithValue("sourceUrl", fileUrl);
            docCmd.Parameters.AddWithValue("originalFilename", filename);
            docCmd.Parameters.AddWithValue("placeholderSha", placeholderSha);
            await docCmd.ExecuteNonQueryAsync(ct);
        }

        string auditPayload = JsonSerializer.Serialize(new
        {
            external_claim_id = req.ClaimId.Trim(),
            policy_number = req.PolicyNumber.Trim(),
            network = req.Network,
            claim_type = claimType,
            submission_version = submissionVersion,
            files_count = req.Files.Count,
            rule_version = ruleVersion
        });

        const string insertAuditSql = """
            INSERT INTO audit_events (claim_id, actor_type, actor_label, event_type, payload_json)
            VALUES (@claimId, 'eval_hook', 'eval_hook', 'claim_received', CAST(@payload AS jsonb));
            """;

        await using (var auditCmd = new NpgsqlCommand(insertAuditSql, conn, tx))
        {
            auditCmd.Parameters.AddWithValue("claimId", claimId);
            auditCmd.Parameters.AddWithValue("payload", auditPayload);
            await auditCmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);

        return new EvalClaimAcceptedResponse(
            ClaimId: req.ClaimId.Trim(),
            Id: claimId,
            Status: status,
            Stage: stage,
            SubmissionVersion: submissionVersion,
            RuleVersion: ruleVersion,
            FilesCount: req.Files.Count
        );
    }

    public async Task<EvalClaimStatusResponse?> GetEvalClaimStatusAsync(
        string externalClaimId,
        CancellationToken ct = default)
    {
        const string sql = """
            SELECT id, external_claim_id, policy_number, network_hospital, claim_type,
                   status, stage, submission_version, rule_version, decision,
                   billed_amount, deducted_amount, payable_amount,
                   fraud_flags, extracted_fields::text, error_message,
                   created_at, updated_at, completed_at
            FROM claims
            WHERE external_claim_id = @externalClaimId;
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("externalClaimId", externalClaimId.Trim());

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        string extractedJson = reader.GetString(14);
        using var doc = JsonDocument.Parse(extractedJson);
        JsonElement extractedElement = doc.RootElement.Clone();

        return new EvalClaimStatusResponse(
            ClaimId: reader.GetString(1),
            Id: reader.GetGuid(0),
            PolicyNumber: reader.GetString(2),
            Network: reader.GetBoolean(3),
            ClaimType: reader.GetString(4),
            Status: reader.GetString(5),
            Stage: reader.GetString(6),
            SubmissionVersion: reader.GetInt32(7),
            RuleVersion: reader.GetString(8),
            Decision: reader.IsDBNull(9) ? null : reader.GetString(9),
            BilledAmount: reader.IsDBNull(10) ? null : reader.GetDecimal(10),
            DeductedAmount: reader.IsDBNull(11) ? null : reader.GetDecimal(11),
            PayableAmount: reader.IsDBNull(12) ? null : reader.GetDecimal(12),
            FraudFlags: reader.GetFieldValue<string[]>(13),
            ExtractedFields: extractedElement,
            ErrorMessage: reader.IsDBNull(15) ? null : reader.GetString(15),
            CreatedAt: reader.GetFieldValue<DateTimeOffset>(16),
            UpdatedAt: reader.GetFieldValue<DateTimeOffset>(17),
            CompletedAt: reader.IsDBNull(18) ? null : reader.GetFieldValue<DateTimeOffset>(18)
        );
    }

    private static string ExtractFilename(string fileUrl)
    {
        if (Uri.TryCreate(fileUrl, UriKind.Absolute, out var uri))
        {
            string name = Path.GetFileName(uri.LocalPath);
            if (!string.IsNullOrWhiteSpace(name))
                return name;
        }
        return "document.pdf";
    }
}
