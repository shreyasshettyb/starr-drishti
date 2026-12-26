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
        string externalClaimId = req.ClaimId.Trim();
        string policyNumber = req.PolicyNumber.Trim();
        string claimType = string.IsNullOrWhiteSpace(req.ClaimType) ? "inpatient" : req.ClaimType.Trim().ToLowerInvariant();
        string statusUrl = $"/api/eval/claims/{Uri.EscapeDataString(externalClaimId)}";

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // Idempotency check: if claim already exists and is queued/processing/ready with same policy, return it as-is.
        const string existingSql = """
            SELECT id, policy_number, network_hospital, claim_type, submission_version, status, stage, rule_version
            FROM claims
            WHERE external_claim_id = @externalClaimId
            FOR UPDATE;
            """;

        await using (var existingCmd = new NpgsqlCommand(existingSql, conn, tx))
        {
            existingCmd.Parameters.AddWithValue("externalClaimId", externalClaimId);
            await using var existingReader = await existingCmd.ExecuteReaderAsync(ct);
            if (await existingReader.ReadAsync(ct))
            {
                Guid existingId = existingReader.GetGuid(0);
                string existingPolicy = existingReader.GetString(1);
                bool? existingNetwork = existingReader.IsDBNull(2) ? null : existingReader.GetBoolean(2);
                string existingClaimType = existingReader.GetString(3);
                int existingVersion = existingReader.GetInt32(4);
                string existingStatus = existingReader.GetString(5);
                string existingStage = existingReader.GetString(6);
                string existingRuleVersion = existingReader.GetString(7);

                await existingReader.CloseAsync();

                if (existingStatus is "queued" or "processing" or "ready"
                    && string.Equals(existingPolicy, policyNumber, StringComparison.OrdinalIgnoreCase)
                    && existingNetwork == req.Network
                    && string.Equals(existingClaimType, claimType, StringComparison.OrdinalIgnoreCase))
                {
                    await tx.CommitAsync(ct);
                    return new EvalClaimAcceptedResponse(
                        ClaimId: externalClaimId,
                        Id: existingId,
                        Status: existingStatus,
                        Stage: existingStage,
                        SubmissionVersion: existingVersion,
                        RuleVersion: existingRuleVersion,
                        FilesCount: req.Files.Count,
                        StatusUrl: statusUrl,
                        AlreadyQueued: true
                    );
                }
            }
        }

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
            cmd.Parameters.AddWithValue("externalClaimId", externalClaimId);
            cmd.Parameters.AddWithValue("policyNumber", policyNumber);
            cmd.Parameters.AddWithValue("networkHospital", (object?)req.Network ?? DBNull.Value);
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
            external_claim_id = externalClaimId,
            policy_number = policyNumber,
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
            ClaimId: externalClaimId,
            Id: claimId,
            Status: status,
            Stage: stage,
            SubmissionVersion: submissionVersion,
            RuleVersion: ruleVersion,
            FilesCount: req.Files.Count,
            StatusUrl: statusUrl,
            AlreadyQueued: false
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

        string status = reader.GetString(5);
        string? decision = reader.IsDBNull(9) ? null : reader.GetString(9);
        decimal? billedAmount = reader.IsDBNull(10) ? null : reader.GetDecimal(10);
        decimal? deductedAmount = reader.IsDBNull(11) ? null : reader.GetDecimal(11);
        decimal? payableAmount = reader.IsDBNull(12) ? null : reader.GetDecimal(12);
        string[] fraudFlags = reader.GetFieldValue<string[]>(13);
        string extractedJson = reader.GetString(14);
        using var doc = JsonDocument.Parse(extractedJson);
        JsonElement extractedElement = doc.RootElement.Clone();

        EvalClaimResult? result = null;
        string claimType = reader.IsDBNull(4) ? "inpatient" : reader.GetString(4);
        if (string.Equals(status, "ready", StringComparison.OrdinalIgnoreCase) || decision is not null)
        {
            result = new EvalClaimResult(
                Decision: decision,
                PayableAmount: payableAmount,
                Fields: new EvalClaimFields(
                    PatientName: TryGetString(extractedElement, "patient_name"),
                    AdmissionDate: TryGetString(extractedElement, "admission_date"),
                    DischargeDate: TryGetString(extractedElement, "discharge_date"),
                    Diagnosis: TryGetString(extractedElement, "primary_diagnosis", "diagnosis"),
                    TotalBilled: TryGetDecimal(extractedElement, "printed_bill_total", "total_billed") ?? billedAmount
                ),
                FraudFlags: fraudFlags,
                ClaimType: claimType
            );
        }

        return new EvalClaimStatusResponse(
            ClaimId: reader.GetString(1),
            Id: reader.GetGuid(0),
            PolicyNumber: reader.GetString(2),
            Network: reader.IsDBNull(3) ? null : reader.GetBoolean(3),
            ClaimType: claimType,
            Status: status,
            Stage: reader.GetString(6),
            SubmissionVersion: reader.GetInt32(7),
            RuleVersion: reader.GetString(8),
            Result: result,
            Decision: decision,
            BilledAmount: billedAmount,
            DeductedAmount: deductedAmount,
            PayableAmount: payableAmount,
            FraudFlags: fraudFlags,
            ExtractedFields: extractedElement,
            ErrorMessage: reader.IsDBNull(15) ? null : reader.GetString(15),
            CreatedAt: reader.GetFieldValue<DateTimeOffset>(16),
            UpdatedAt: reader.GetFieldValue<DateTimeOffset>(17),
            CompletedAt: reader.IsDBNull(18) ? null : reader.GetFieldValue<DateTimeOffset>(18)
        );
    }

    private static string? TryGetString(JsonElement root, params string[] names)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        foreach (var name in names)
        {
            if (root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
                return prop.GetString();
        }
        return null;
    }

    private static decimal? TryGetDecimal(JsonElement root, params string[] names)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        foreach (var name in names)
        {
            if (root.TryGetProperty(name, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDecimal(out var num))
                    return num;
                if (prop.ValueKind == JsonValueKind.String && decimal.TryParse(prop.GetString(), out var parsed))
                    return parsed;
            }
        }
        return null;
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
