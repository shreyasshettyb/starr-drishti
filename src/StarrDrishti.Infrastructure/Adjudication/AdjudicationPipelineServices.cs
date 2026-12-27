using System.Globalization;
using System.Text.Json;
using Npgsql;
using StarrDrishti.Application.Interfaces;
using StarrDrishti.Domain.Adjudication;
using StarrDrishti.Domain.Fraud;
using StarrDrishti.Infrastructure.Workers;

namespace StarrDrishti.Infrastructure.Adjudication;

public sealed class PostgresFraudDetectionService : IFraudDetectionService
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly FraudDetectionService _detector;

    public PostgresFraudDetectionService(NpgsqlDataSource dataSource, FraudDetectionService detector)
    {
        _dataSource = dataSource;
        _detector = detector;
    }

    public async Task<FraudEvaluationResult> EvaluateAndPersistAsync(
        Guid claimId,
        ClaimExtractionResult extraction,
        PolicyMemberSnapshot policySnapshot,
        IReadOnlyList<ClaimDocumentInput> documents,
        CancellationToken ct = default)
    {
        var docInputs = new List<FraudDocumentInput>();
        var lineItems = extraction.LineItems ?? [];

        if (extraction.Documents is not null)
        {
            foreach (var doc in extraction.Documents)
            {
                var docLines = doc.LineItems is { Count: > 0 }
                    ? doc.LineItems.Select(li => li.BilledAmount).ToList()
                    : lineItems
                        .Where(li => string.Equals(li.DocumentFilename, doc.DocumentFilename, StringComparison.OrdinalIgnoreCase))
                        .Select(li => li.BilledAmount)
                        .ToList();

                docInputs.Add(new FraudDocumentInput(
                    DocumentFilename: doc.DocumentFilename,
                    AdmissionDate: ParseDate(doc.AdmissionDate),
                    DischargeDate: ParseDate(doc.DischargeDate),
                    PatientName: doc.PatientName,
                    PatientAge: doc.PatientAge,
                    BillNumber: doc.BillNumber,
                    PrintedBillTotal: doc.PrintedBillTotal,
                    LineItemAmounts: docLines));
            }
        }

        // Cross-claim lookup via fraud_fingerprints on normalized bill_number and file_sha256
        var billHashes = new List<(Guid? DocId, string Hash, string BillNumber)>();
        var docIdByName = documents
            .GroupBy(d => d.OriginalFilename, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().DocumentId, StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(extraction.BillNumber))
        {
            var norm = FraudDetectionService.NormalizeBillNumber(extraction.BillNumber);
            if (!string.IsNullOrEmpty(norm))
                billHashes.Add((null, norm, extraction.BillNumber));
        }

        if (extraction.Documents is not null)
        {
            foreach (var doc in extraction.Documents)
            {
                if (string.IsNullOrWhiteSpace(doc.BillNumber))
                    continue;
                var norm = FraudDetectionService.NormalizeBillNumber(doc.BillNumber);
                if (!string.IsNullOrEmpty(norm))
                {
                    Guid? docId = docIdByName.TryGetValue(doc.DocumentFilename, out var resolved) ? resolved : null;
                    billHashes.Add((docId, norm, doc.BillNumber));
                }
            }
        }

        var shaHashes = documents
            .Where(d => !string.IsNullOrWhiteSpace(d.FileSha256))
            .Select(d => (d.DocumentId, Hash: d.FileSha256.Trim().ToLowerInvariant()))
            .Distinct()
            .ToList();

        var crossClaimMatches = await FindCrossClaimDuplicatesAsync(claimId, billHashes, shaHashes, ct);

        var evaluation = _detector.Evaluate(new FraudEvaluationInput(
            ExtractedPatientName: extraction.PatientName,
            ExtractedPatientAge: extraction.PatientAge,
            MergedAdmissionDate: ParseDate(extraction.AdmissionDate),
            MergedDischargeDate: ParseDate(extraction.DischargeDate),
            ClaimPrintedBillTotal: extraction.PrintedBillTotal,
            ClaimLineItemsSum: lineItems.Sum(li => Math.Max(0m, li.BilledAmount)),
            PolicyPatientName: policySnapshot.PatientName,
            PolicyPatientAge: policySnapshot.Age,
            Documents: docInputs,
            CrossClaimMatches: crossClaimMatches));

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // Persist fraud_fingerprints for this claim (idempotent via unique index)
        foreach (var (docId, hash, rawBill) in billHashes.DistinctBy(b => (b.DocId, b.Hash)))
        {
            await using var fpCmd = new NpgsqlCommand("""
                INSERT INTO fraud_fingerprints (claim_id, document_id, fingerprint_type, fingerprint_hash, metadata_json)
                VALUES ($1, $2, 'bill_number', $3, $4::jsonb)
                ON CONFLICT DO NOTHING
                """, conn, tx);
            fpCmd.Parameters.AddWithValue(claimId);
            fpCmd.Parameters.AddWithValue((object?)docId ?? DBNull.Value);
            fpCmd.Parameters.AddWithValue(hash);
            fpCmd.Parameters.AddWithValue(JsonSerializer.Serialize(new { bill_number = rawBill }));
            await fpCmd.ExecuteNonQueryAsync(ct);
        }

        foreach (var (docId, hash) in shaHashes)
        {
            await using var fpCmd = new NpgsqlCommand("""
                INSERT INTO fraud_fingerprints (claim_id, document_id, fingerprint_type, fingerprint_hash, metadata_json)
                VALUES ($1, $2, 'file_sha256', $3, '{}'::jsonb)
                ON CONFLICT DO NOTHING
                """, conn, tx);
            fpCmd.Parameters.AddWithValue(claimId);
            fpCmd.Parameters.AddWithValue(docId);
            fpCmd.Parameters.AddWithValue(hash);
            await fpCmd.ExecuteNonQueryAsync(ct);
        }

        // Persist fraud_flags and fraud_evidence on claims
        await using (var updateClaim = new NpgsqlCommand("""
            UPDATE claims
            SET fraud_flags = $2,
                fraud_evidence = $3::jsonb
            WHERE id = $1
            """, conn, tx))
        {
            updateClaim.Parameters.AddWithValue(claimId);
            updateClaim.Parameters.AddWithValue(evaluation.Flags.ToArray());
            updateClaim.Parameters.AddWithValue(JsonSerializer.Serialize(evaluation.Evidence));
            await updateClaim.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return evaluation;
    }

    private async Task<List<DuplicateFingerprintMatch>> FindCrossClaimDuplicatesAsync(
        Guid claimId,
        List<(Guid? DocId, string Hash, string BillNumber)> billHashes,
        List<(Guid DocumentId, string Hash)> shaHashes,
        CancellationToken ct)
    {
        var matches = new List<DuplicateFingerprintMatch>();
        var distinctBillHashes = billHashes.Select(b => b.Hash).Distinct().ToArray();
        var distinctShaHashes = shaHashes.Select(s => s.Hash).Distinct().ToArray();

        if (distinctBillHashes.Length == 0 && distinctShaHashes.Length == 0)
            return matches;

        await using var cmd = _dataSource.CreateCommand("""
            SELECT DISTINCT fp.fingerprint_type, fp.fingerprint_hash, fp.claim_id, c.external_claim_id
            FROM fraud_fingerprints fp
            JOIN claims c ON c.id = fp.claim_id
            WHERE fp.claim_id <> $1
              AND (
                    (fp.fingerprint_type = 'bill_number' AND fp.fingerprint_hash = ANY($2))
                 OR (fp.fingerprint_type = 'file_sha256' AND fp.fingerprint_hash = ANY($3))
                  )
            """);
        cmd.Parameters.AddWithValue(claimId);
        cmd.Parameters.AddWithValue(distinctBillHashes);
        cmd.Parameters.AddWithValue(distinctShaHashes);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            matches.Add(new DuplicateFingerprintMatch(
                FingerprintType: reader.GetString(0),
                FingerprintHash: reader.GetString(1),
                MatchedClaimId: reader.GetGuid(2),
                MatchedExternalClaimId: reader.GetString(3)));
        }

        return matches;
    }

    internal static DateOnly? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        if (DateOnly.TryParseExact(value.Trim(), ["yyyy-MM-dd", "dd-MM-yyyy", "dd/MM/yyyy", "yyyy/MM/dd"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
            return exact;

        return DateOnly.TryParse(value.Trim(), CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }
}

public sealed class PostgresAdjudicationEngine : IAdjudicationEngine
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly DeterministicAdjudicationEngine _engine;

    public PostgresAdjudicationEngine(NpgsqlDataSource dataSource, DeterministicAdjudicationEngine engine)
    {
        _dataSource = dataSource;
        _engine = engine;
    }

    public async Task<AdjudicationResult> AdjudicateAndPersistAsync(
        Guid claimId,
        string ruleVersion,
        ClaimExtractionResult extraction,
        PolicyMemberSnapshot policySnapshot,
        IReadOnlyList<ClaimDocumentInput> documents,
        FraudEvaluationResult? fraudResult = null,
        CancellationToken ct = default)
    {
        var admissionDate = PostgresFraudDetectionService.ParseDate(extraction.AdmissionDate);
        var rules = await ResolveRulesetForAdmissionDateAsync(admissionDate, ruleVersion, ct);

        var (networkHospital, claimType, decisionVersion) = await LoadClaimMetadataAsync(claimId, ct);
        var docIdByName = documents
            .GroupBy(d => d.OriginalFilename, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().DocumentId, StringComparer.OrdinalIgnoreCase);

        var dischargeSummaryTexts = ExtractPageTexts(extraction);

        var lineInputs = (extraction.LineItems ?? [])
            .Select(li => new AdjudicationLineItemInput(
                Description: li.Description,
                ChargeCategory: li.ChargeCategory,
                BilledAmount: li.BilledAmount,
                IsNonPayable: li.IsNonPayable,
                BillKey: li.BillKey,
                DocumentFilename: li.DocumentFilename,
                SourcePage: li.SourcePage,
                Confidence: li.Confidence))
            .ToList();

        var input = new AdjudicationInput(
            Plan: policySnapshot.Plan ?? string.Empty,
            Age: policySnapshot.Age ?? extraction.PatientAge ?? 0,
            SumInsured: policySnapshot.SumInsured ?? 0m,
            PolicyStartDate: policySnapshot.PolicyStartDate,
            AdmissionDate: admissionDate,
            DischargeDate: PostgresFraudDetectionService.ParseDate(extraction.DischargeDate),
            Diagnosis: extraction.PrimaryDiagnosis,
            LineItems: lineInputs,
            ClaimType: claimType,
            Network: networkHospital,
            RoomCategory: extraction.RoomCategory,
            LengthOfStayDays: extraction.LengthOfStayDays,
            FraudFlags: fraudResult?.Flags,
            FraudReasons: fraudResult?.Reasons,
            ClaimId: claimId.ToString(),
            HospitalName: extraction.HospitalName,
            DischargeSummaryTexts: dischargeSummaryTexts);

        var result = _engine.Adjudicate(input, rules);

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // Replace claim_line_items with adjudicated values and rule_trace_json
        await using (var deleteItems = new NpgsqlCommand("DELETE FROM claim_line_items WHERE claim_id = $1", conn, tx))
        {
            deleteItems.Parameters.AddWithValue(claimId);
            await deleteItems.ExecuteNonQueryAsync(ct);
        }

        foreach (var item in result.LineItems)
        {
            Guid? docId = !string.IsNullOrWhiteSpace(item.DocumentFilename) &&
                          docIdByName.TryGetValue(item.DocumentFilename, out var resolved)
                ? resolved
                : null;

            await using var insertItem = new NpgsqlCommand("""
                INSERT INTO claim_line_items (
                    claim_id, document_id, source_page, bill_key, is_duplicate_within_claim,
                    description, charge_category, billed_amount, deducted_amount, payable_amount,
                    rule_version, deduction_rule_code, rule_trace_json, confidence
                )
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13::jsonb, $14)
                """, conn, tx);
            insertItem.Parameters.AddWithValue(claimId);
            insertItem.Parameters.AddWithValue((object?)docId ?? DBNull.Value);
            insertItem.Parameters.AddWithValue(Math.Max(1, item.SourcePage));
            insertItem.Parameters.AddWithValue((object?)item.BillKey ?? DBNull.Value);
            insertItem.Parameters.AddWithValue(item.IsDuplicateWithinClaim);
            insertItem.Parameters.AddWithValue(item.Description);
            insertItem.Parameters.AddWithValue(item.ChargeCategory);
            insertItem.Parameters.AddWithValue(item.BilledAmount);
            insertItem.Parameters.AddWithValue(item.DeductedAmount);
            insertItem.Parameters.AddWithValue(item.PayableAmount);
            insertItem.Parameters.AddWithValue(result.RuleVersion);
            insertItem.Parameters.AddWithValue((object?)item.DeductionRuleCode ?? DBNull.Value);
            insertItem.Parameters.AddWithValue(item.RuleTraceJson);
            insertItem.Parameters.AddWithValue((object?)(item.Confidence.HasValue ? Math.Clamp(item.Confidence.Value, 0m, 1m) : null) ?? DBNull.Value);
            await insertItem.ExecuteNonQueryAsync(ct);
        }

        // Persist versioned snapshot in claim_adjudications
        var snapshotJson = JsonSerializer.Serialize(new
        {
            reason = result.Reason,
            policy_clauses = result.PolicyClauses,
            room_cap_per_day = result.RoomCapPerDay,
            icu_cap_per_day = result.IcuCapPerDay,
            proportionate_factor = result.ProportionateFactor,
            co_pay_percent = result.CoPayPercentApplied,
            line_items = result.LineItems
        });

        await using (var insertAdj = new NpgsqlCommand("""
            INSERT INTO claim_adjudications (
                claim_id, decision_version, rule_version, decision,
                billed_amount, deducted_amount, payable_amount, line_items_json,
                claim_type, decision_reason
            )
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8::jsonb, $9, $10)
            ON CONFLICT (claim_id, decision_version, rule_version) DO UPDATE SET
                decision = EXCLUDED.decision,
                billed_amount = EXCLUDED.billed_amount,
                deducted_amount = EXCLUDED.deducted_amount,
                payable_amount = EXCLUDED.payable_amount,
                line_items_json = EXCLUDED.line_items_json,
                claim_type = EXCLUDED.claim_type,
                decision_reason = EXCLUDED.decision_reason
            """, conn, tx))
        {
            insertAdj.Parameters.AddWithValue(claimId);
            insertAdj.Parameters.AddWithValue(decisionVersion);
            insertAdj.Parameters.AddWithValue(result.RuleVersion);
            insertAdj.Parameters.AddWithValue(result.Decision);
            insertAdj.Parameters.AddWithValue(result.BilledAmount);
            insertAdj.Parameters.AddWithValue(result.DeductedAmount);
            insertAdj.Parameters.AddWithValue(result.PayableAmount);
            insertAdj.Parameters.AddWithValue(snapshotJson);
            insertAdj.Parameters.AddWithValue(result.ClaimType);
            insertAdj.Parameters.AddWithValue(result.Reason);
            await insertAdj.ExecuteNonQueryAsync(ct);
        }

        // Update authoritative decision columns on claims
        await using (var updateClaim = new NpgsqlCommand("""
            UPDATE claims
            SET decision = $2,
                billed_amount = $3,
                deducted_amount = $4,
                payable_amount = $5,
                rule_version = $6,
                claim_type = $7,
                decision_reason = $8
            WHERE id = $1
            """, conn, tx))
        {
            updateClaim.Parameters.AddWithValue(claimId);
            updateClaim.Parameters.AddWithValue(result.Decision);
            updateClaim.Parameters.AddWithValue(result.BilledAmount);
            updateClaim.Parameters.AddWithValue(result.DeductedAmount);
            updateClaim.Parameters.AddWithValue(result.PayableAmount);
            updateClaim.Parameters.AddWithValue(result.RuleVersion);
            updateClaim.Parameters.AddWithValue(result.ClaimType);
            updateClaim.Parameters.AddWithValue(result.Reason);
            await updateClaim.ExecuteNonQueryAsync(ct);
        }

        // Enqueue transactional SOAP outbox record
        var idempotencyKey = $"{claimId}:v{decisionVersion}";
        await using (var outboxCmd = new NpgsqlCommand("""
            INSERT INTO soap_sync_records (claim_id, decision_version, idempotency_key, soap_status)
            VALUES ($1, $2, $3, 'pending')
            ON CONFLICT (idempotency_key) DO NOTHING
            """, conn, tx))
        {
            outboxCmd.Parameters.AddWithValue(claimId);
            outboxCmd.Parameters.AddWithValue(decisionVersion);
            outboxCmd.Parameters.AddWithValue(idempotencyKey);
            await outboxCmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return result;
    }

    private async Task<RulesetConfig> ResolveRulesetForAdmissionDateAsync(
        DateOnly? admissionDate,
        string fallbackVersion,
        CancellationToken ct)
    {
        var rulesets = new List<RulesetConfig>();
        await using (var cmd = _dataSource.CreateCommand("""
            SELECT rules_json::text
            FROM policy_rulesets
            ORDER BY effective_from ASC, version ASC
            """))
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (!reader.IsDBNull(0))
                    rulesets.Add(RulesetConfig.FromJson(reader.GetString(0)));
            }
        }

        if (rulesets.Count == 0)
            throw new InvalidOperationException($"Policy ruleset '{fallbackVersion}' not found in policy_rulesets.");

        return RulesetConfig.ResolveForAdmissionDate(rulesets, admissionDate);
    }

    internal static List<string> ExtractPageTexts(ClaimExtractionResult extraction)
    {
        var texts = new List<string>();
        if (extraction.Documents is null)
            return texts;

        foreach (var doc in extraction.Documents)
        {
            if (doc.Pages is null)
                continue;
            var isDischargeDoc = string.Equals(doc.DocumentType, "discharge", StringComparison.OrdinalIgnoreCase);
            foreach (var page in doc.Pages)
            {
                if (!isDischargeDoc && !string.Equals(page.PageType, "discharge", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.IsNullOrWhiteSpace(page.EnglishText))
                    texts.Add(page.EnglishText);
                if (!string.IsNullOrWhiteSpace(page.RawScriptText))
                    texts.Add(page.RawScriptText);
            }
        }

        return texts;
    }

    private async Task<(bool? NetworkHospital, string ClaimType, int DecisionVersion)> LoadClaimMetadataAsync(
        Guid claimId,
        CancellationToken ct)
    {
        await using var cmd = _dataSource.CreateCommand("""
            SELECT network_hospital, claim_type, decision_version
            FROM claims
            WHERE id = $1
            """);
        cmd.Parameters.AddWithValue(claimId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new InvalidOperationException($"Claim '{claimId}' not found.");

        bool? network = reader.IsDBNull(0) ? null : reader.GetBoolean(0);
        return (network, reader.GetString(1), reader.GetInt32(2));
    }
}
