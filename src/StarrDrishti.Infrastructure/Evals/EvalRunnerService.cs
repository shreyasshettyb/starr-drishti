using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Npgsql;
using StarrDrishti.Application.Interfaces;
using StarrDrishti.Domain.Adjudication;
using StarrDrishti.Domain.Fraud;
using StarrDrishti.Infrastructure.Adjudication;

namespace StarrDrishti.Infrastructure.Evals;

public sealed record GoldClaimEntry(
    [property: JsonPropertyName("claim_id")] string ClaimId,
    [property: JsonPropertyName("decision")] string Decision,
    [property: JsonPropertyName("payable_amount")] decimal PayableAmount,
    [property: JsonPropertyName("reason")] string? Reason,
    [property: JsonPropertyName("policy_clauses")] List<string>? PolicyClauses,
    [property: JsonPropertyName("patient_name")] string? PatientName,
    [property: JsonPropertyName("admission_date")] string? AdmissionDate,
    [property: JsonPropertyName("discharge_date")] string? DischargeDate,
    [property: JsonPropertyName("diagnosis")] string? Diagnosis,
    [property: JsonPropertyName("total_billed")] decimal? TotalBilled);

public sealed record ClaimIndexEntry(
    [property: JsonPropertyName("claim_id")] string ClaimId,
    [property: JsonPropertyName("policy_number")] string PolicyNumber,
    [property: JsonPropertyName("files")] List<string>? Files);

public sealed record EvalRunSummary(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("rule_version")] string RuleVersion,
    [property: JsonPropertyName("dataset_name")] string DatasetName,
    [property: JsonPropertyName("model_name")] string ModelName,
    [property: JsonPropertyName("prompt_version")] string PromptVersion,
    [property: JsonPropertyName("schema_version")] string SchemaVersion,
    [property: JsonPropertyName("claim_count")] int ClaimCount,
    [property: JsonPropertyName("field_f1")] decimal FieldF1,
    [property: JsonPropertyName("payable_mae")] decimal PayableMae,
    [property: JsonPropertyName("exact_match_pct")] decimal ExactMatchPct,
    [property: JsonPropertyName("decision_accuracy")] decimal DecisionAccuracy,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("per_claim_results")] IReadOnlyList<EvalClaimComparison> PerClaimResults);

public sealed record EvalClaimComparison(
    [property: JsonPropertyName("claim_id")] string ClaimId,
    [property: JsonPropertyName("found")] bool Found,
    [property: JsonPropertyName("expected_decision")] string ExpectedDecision,
    [property: JsonPropertyName("actual_decision")] string? ActualDecision,
    [property: JsonPropertyName("decision_match")] bool DecisionMatch,
    [property: JsonPropertyName("expected_payable")] decimal ExpectedPayable,
    [property: JsonPropertyName("actual_payable")] decimal? ActualPayable,
    [property: JsonPropertyName("abs_error")] decimal AbsError,
    [property: JsonPropertyName("exact_match")] bool ExactMatch,
    [property: JsonPropertyName("fields_matched")] int FieldsMatched,
    [property: JsonPropertyName("fields_total")] int FieldsTotal);

public sealed class EvalRunnerService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly NpgsqlDataSource _dataSource;
    private readonly IConfiguration _config;
    private readonly FraudDetectionService _fraudDetector;
    private readonly DeterministicAdjudicationEngine _adjudicationEngine;

    public EvalRunnerService(
        NpgsqlDataSource dataSource,
        IConfiguration config,
        FraudDetectionService fraudDetector,
        DeterministicAdjudicationEngine adjudicationEngine)
    {
        _dataSource = dataSource;
        _config = config;
        _fraudDetector = fraudDetector;
        _adjudicationEngine = adjudicationEngine;
    }

    public async Task<EvalRunSummary> RunAsync(string? ruleVersion = null, string? notes = null, CancellationToken ct = default)
    {
        var activeRuleVersion = string.IsNullOrWhiteSpace(ruleVersion)
            ? (_config["ACTIVE_RULE_VERSION"] ?? "v1")
            : ruleVersion.Trim();

        var evalsRoot = ResolveEvalsExpectedDir();
        var indexPath = Path.Combine(evalsRoot, "claims_index.json");
        var goldPath = Path.Combine(evalsRoot, "gold_set_20.json");

        var indexJson = await File.ReadAllTextAsync(indexPath, ct);
        var goldJson = await File.ReadAllTextAsync(goldPath, ct);

        var indexEntries = (JsonSerializer.Deserialize<List<ClaimIndexEntry>>(indexJson, JsonOptions) ?? [])
            .Take(20)
            .ToList();
        var goldEntries = (JsonSerializer.Deserialize<List<GoldClaimEntry>>(goldJson, JsonOptions) ?? [])
            .ToDictionary(g => g.ClaimId, StringComparer.OrdinalIgnoreCase);

        var datasetHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(goldJson))).ToLowerInvariant();

        var claimIds = indexEntries.Select(e => e.ClaimId).ToArray();
        var rules = await LoadRulesetAsync(activeRuleVersion, ct);
        var actualMap = await LoadActualClaimsAsync(claimIds, rules, ct);

        var comparisons = new List<EvalClaimComparison>(indexEntries.Count);
        var decisionMatches = 0;
        var exactMatches = 0;
        var totalAbsError = 0m;
        var totalFieldsMatched = 0;
        var totalFieldsCount = 0;

        foreach (var entry in indexEntries)
        {
            if (!goldEntries.TryGetValue(entry.ClaimId, out var gold))
                continue;

            var found = actualMap.TryGetValue(entry.ClaimId, out var actual);
            var actualDecision = found ? actual!.Decision : null;
            var actualPayable = found ? actual!.PayableAmount : null;

            var decisionMatch = found &&
                                string.Equals(gold.Decision, actualDecision, StringComparison.OrdinalIgnoreCase);
            var absError = actualPayable.HasValue
                ? Math.Abs(gold.PayableAmount - actualPayable.Value)
                : gold.PayableAmount;
            var exactMatch = decisionMatch && actualPayable.HasValue && absError == 0m;

            var (matched, total) = CompareFields(gold, actual);
            totalFieldsMatched += matched;
            totalFieldsCount += total;

            if (decisionMatch) decisionMatches++;
            if (exactMatch) exactMatches++;
            totalAbsError += absError;

            comparisons.Add(new EvalClaimComparison(
                ClaimId: entry.ClaimId,
                Found: found,
                ExpectedDecision: gold.Decision,
                ActualDecision: actualDecision,
                DecisionMatch: decisionMatch,
                ExpectedPayable: gold.PayableAmount,
                ActualPayable: actualPayable,
                AbsError: absError,
                ExactMatch: exactMatch,
                FieldsMatched: matched,
                FieldsTotal: total));
        }

        var count = comparisons.Count;
        var decisionAccuracy = count > 0 ? Math.Round((decimal)decisionMatches / count, 4) : 0m;
        var payableMae = count > 0 ? Math.Round(totalAbsError / count, 2) : 0m;
        var exactMatchPct = count > 0 ? Math.Round((decimal)exactMatches * 100m / count, 2) : 0m;
        var fieldF1 = totalFieldsCount > 0 ? Math.Round((decimal)totalFieldsMatched / totalFieldsCount, 4) : 0m;

        var modelName = _config["GEMINI_PRIMARY_MODEL"] ?? _config["GEMINI_MODEL"] ?? "gemini-3.5-flash-lite";
        var promptVersion = _config["PROMPT_VERSION"] ?? "v1";
        var schemaVersion = "v1";
        var perClaimJson = JsonSerializer.Serialize(comparisons);

        Guid runId;
        DateTimeOffset createdAt;
        await using (var cmd = _dataSource.CreateCommand("""
            INSERT INTO eval_runs (
                rule_version, dataset_name, dataset_hash, model_name, prompt_version, schema_version,
                claim_count, field_f1, payable_mae, exact_match_pct, decision_accuracy,
                per_claim_results, notes
            )
            VALUES ($1, 'gold_set_20', $2, $3, $4, $5, $6, $7, $8, $9, $10, $11::jsonb, $12)
            RETURNING id, created_at
            """))
        {
            cmd.Parameters.AddWithValue(activeRuleVersion);
            cmd.Parameters.AddWithValue(datasetHash);
            cmd.Parameters.AddWithValue(modelName);
            cmd.Parameters.AddWithValue(promptVersion);
            cmd.Parameters.AddWithValue(schemaVersion);
            cmd.Parameters.AddWithValue(count);
            cmd.Parameters.AddWithValue(fieldF1);
            cmd.Parameters.AddWithValue(payableMae);
            cmd.Parameters.AddWithValue(exactMatchPct);
            cmd.Parameters.AddWithValue(decisionAccuracy);
            cmd.Parameters.AddWithValue(perClaimJson);
            cmd.Parameters.AddWithValue((object?)notes ?? DBNull.Value);

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            runId = reader.GetGuid(0);
            createdAt = reader.GetFieldValue<DateTimeOffset>(1);
        }

        return new EvalRunSummary(
            Id: runId,
            RuleVersion: activeRuleVersion,
            DatasetName: "gold_set_20",
            ModelName: modelName,
            PromptVersion: promptVersion,
            SchemaVersion: schemaVersion,
            ClaimCount: count,
            FieldF1: fieldF1,
            PayableMae: payableMae,
            ExactMatchPct: exactMatchPct,
            DecisionAccuracy: decisionAccuracy,
            CreatedAt: createdAt,
            PerClaimResults: comparisons);
    }

    public async Task<IReadOnlyList<EvalRunSummary>> ListRunsAsync(int limit = 20, CancellationToken ct = default)
    {
        var results = new List<EvalRunSummary>();
        await using var cmd = _dataSource.CreateCommand("""
            SELECT id, rule_version, dataset_name, model_name, prompt_version, schema_version,
                   claim_count, field_f1, payable_mae, exact_match_pct, decision_accuracy,
                   created_at, per_claim_results::text
            FROM eval_runs
            ORDER BY created_at DESC
            LIMIT $1
            """);
        cmd.Parameters.AddWithValue(Math.Clamp(limit, 1, 100));

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var perClaimJson = reader.IsDBNull(12) ? "[]" : reader.GetString(12);
            var perClaim = JsonSerializer.Deserialize<List<EvalClaimComparison>>(perClaimJson, JsonOptions) ?? [];

            results.Add(new EvalRunSummary(
                Id: reader.GetGuid(0),
                RuleVersion: reader.GetString(1),
                DatasetName: reader.GetString(2),
                ModelName: reader.GetString(3),
                PromptVersion: reader.GetString(4),
                SchemaVersion: reader.GetString(5),
                ClaimCount: reader.GetInt32(6),
                FieldF1: reader.IsDBNull(7) ? 0m : reader.GetDecimal(7),
                PayableMae: reader.IsDBNull(8) ? 0m : reader.GetDecimal(8),
                ExactMatchPct: reader.IsDBNull(9) ? 0m : reader.GetDecimal(9),
                DecisionAccuracy: reader.IsDBNull(10) ? 0m : reader.GetDecimal(10),
                CreatedAt: reader.GetFieldValue<DateTimeOffset>(11),
                PerClaimResults: perClaim));
        }

        return results;
    }

    private async Task<RulesetConfig> LoadRulesetAsync(string ruleVersion, CancellationToken ct)
    {
        await using var cmd = _dataSource.CreateCommand("""
            SELECT rules_json::text
            FROM policy_rulesets
            WHERE version = $1
            """);
        cmd.Parameters.AddWithValue(ruleVersion);
        var json = await cmd.ExecuteScalarAsync(ct) as string
            ?? throw new InvalidOperationException($"Policy ruleset '{ruleVersion}' not found in policy_rulesets.");
        return RulesetConfig.FromJson(json);
    }

    private async Task<Dictionary<string, ActualClaimRow>> LoadActualClaimsAsync(
        string[] claimIds,
        RulesetConfig rules,
        CancellationToken ct)
    {
        var map = new Dictionary<string, ActualClaimRow>(StringComparer.OrdinalIgnoreCase);
        if (claimIds.Length == 0)
            return map;

        await using var cmd = _dataSource.CreateCommand("""
            SELECT id, external_claim_id, decision, payable_amount, billed_amount,
                   extracted_fields::text, policy_snapshot::text, network_hospital, claim_type,
                   fraud_evidence::text
            FROM claims
            WHERE external_claim_id = ANY($1)
            """);
        cmd.Parameters.AddWithValue(claimIds);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var claimId = reader.GetGuid(0);
            var externalId = reader.GetString(1);
            var decision = reader.IsDBNull(2) ? null : reader.GetString(2);
            var payable = reader.IsDBNull(3) ? (decimal?)null : reader.GetDecimal(3);
            var billed = reader.IsDBNull(4) ? (decimal?)null : reader.GetDecimal(4);
            var extractedJson = reader.IsDBNull(5) ? "{}" : reader.GetString(5);
            var policyJson = reader.IsDBNull(6) ? null : reader.GetString(6);
            var networkHospital = !reader.IsDBNull(7) && reader.GetBoolean(7);
            var claimType = reader.IsDBNull(8) ? "inpatient" : reader.GetString(8);
            var fraudEvidenceJson = reader.IsDBNull(9) ? null : reader.GetString(9);

            string? patientName = null, admissionDate = null, dischargeDate = null, diagnosis = null;
            using (var doc = JsonDocument.Parse(extractedJson))
            {
                var root = doc.RootElement;
                if (root.TryGetProperty("patient_name", out var pn) && pn.ValueKind == JsonValueKind.String)
                    patientName = pn.GetString();
                if (root.TryGetProperty("admission_date", out var ad) && ad.ValueKind == JsonValueKind.String)
                    admissionDate = ad.GetString();
                if (root.TryGetProperty("discharge_date", out var dd) && dd.ValueKind == JsonValueKind.String)
                    dischargeDate = dd.GetString();
                if (root.TryGetProperty("primary_diagnosis", out var dx) && dx.ValueKind == JsonValueKind.String)
                    diagnosis = dx.GetString();
            }

            // Re-run fraud detection & deterministic adjudication in-memory from stored extraction + policy snapshot.
            // Never mutates claims, claim_adjudications, claim_line_items, or soap_sync_records.
            if (!string.IsNullOrWhiteSpace(policyJson))
            {
                var extraction = JsonSerializer.Deserialize<ClaimExtractionResult>(extractedJson, JsonOptions);
                var policySnapshot = JsonSerializer.Deserialize<PolicyMemberSnapshot>(policyJson, JsonOptions);

                if (extraction is not null && policySnapshot is not null)
                {
                    var lineItems = extraction.LineItems ?? [];
                    var docInputs = new List<FraudDocumentInput>();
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
                                AdmissionDate: PostgresFraudDetectionService.ParseDate(doc.AdmissionDate),
                                DischargeDate: PostgresFraudDetectionService.ParseDate(doc.DischargeDate),
                                PatientName: doc.PatientName,
                                PatientAge: doc.PatientAge,
                                BillNumber: doc.BillNumber,
                                PrintedBillTotal: doc.PrintedBillTotal,
                                LineItemAmounts: docLines));
                        }
                    }

                    var crossClaimMatches = ExtractDuplicateBillMatches(fraudEvidenceJson);
                    var fraudResult = _fraudDetector.Evaluate(new FraudEvaluationInput(
                        ExtractedPatientName: extraction.PatientName,
                        ExtractedPatientAge: extraction.PatientAge,
                        MergedAdmissionDate: PostgresFraudDetectionService.ParseDate(extraction.AdmissionDate),
                        MergedDischargeDate: PostgresFraudDetectionService.ParseDate(extraction.DischargeDate),
                        ClaimPrintedBillTotal: extraction.PrintedBillTotal,
                        ClaimLineItemsSum: lineItems.Sum(li => Math.Max(0m, li.BilledAmount)),
                        PolicyPatientName: policySnapshot.PatientName,
                        PolicyPatientAge: policySnapshot.Age,
                        Documents: docInputs,
                        CrossClaimMatches: crossClaimMatches));

                    var lineInputs = lineItems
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

                    var adjResult = _adjudicationEngine.Adjudicate(new AdjudicationInput(
                        Plan: policySnapshot.Plan ?? string.Empty,
                        Age: policySnapshot.Age ?? extraction.PatientAge ?? 0,
                        SumInsured: policySnapshot.SumInsured ?? 0m,
                        PolicyStartDate: policySnapshot.PolicyStartDate,
                        AdmissionDate: PostgresFraudDetectionService.ParseDate(extraction.AdmissionDate),
                        DischargeDate: PostgresFraudDetectionService.ParseDate(extraction.DischargeDate),
                        Diagnosis: extraction.PrimaryDiagnosis,
                        LineItems: lineInputs,
                        ClaimType: claimType,
                        Network: networkHospital,
                        RoomCategory: extraction.RoomCategory,
                        LengthOfStayDays: extraction.LengthOfStayDays,
                        FraudFlags: fraudResult.Flags,
                        FraudReasons: fraudResult.Reasons,
                        ClaimId: claimId.ToString()), rules);

                    decision = adjResult.Decision;
                    payable = adjResult.PayableAmount;
                    billed = adjResult.BilledAmount;
                }
            }

            map[externalId] = new ActualClaimRow(decision, payable, billed, patientName, admissionDate, dischargeDate, diagnosis);
        }

        return map;
    }

    private static List<DuplicateFingerprintMatch>? ExtractDuplicateBillMatches(string? fraudEvidenceJson)
    {
        if (string.IsNullOrWhiteSpace(fraudEvidenceJson))
            return null;

        List<DuplicateFingerprintMatch>? matches = null;
        using var doc = JsonDocument.Parse(fraudEvidenceJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (!item.TryGetProperty("Signal", out var sigProp) && !item.TryGetProperty("signal", out sigProp))
                continue;
            if (!string.Equals(sigProp.GetString(), "duplicate_bill", StringComparison.OrdinalIgnoreCase))
                continue;

            var fpType = "bill_number";
            var fpHash = string.Empty;
            var matchedClaimId = Guid.Empty;
            string? matchedExternalClaimId = null;

            if (item.TryGetProperty("Details", out var details) || item.TryGetProperty("details", out details))
            {
                if (details.TryGetProperty("fingerprint_type", out var t) && t.ValueKind == JsonValueKind.String)
                    fpType = t.GetString() ?? fpType;
                if (details.TryGetProperty("fingerprint_hash", out var h) && h.ValueKind == JsonValueKind.String)
                    fpHash = h.GetString() ?? string.Empty;
                if (details.TryGetProperty("matched_claim_id", out var cid) && cid.ValueKind == JsonValueKind.String)
                    Guid.TryParse(cid.GetString(), out matchedClaimId);
                if (details.TryGetProperty("matched_external_claim_id", out var ecid) && ecid.ValueKind == JsonValueKind.String)
                    matchedExternalClaimId = ecid.GetString();
            }

            matches ??= [];
            matches.Add(new DuplicateFingerprintMatch(fpType, fpHash, matchedClaimId, matchedExternalClaimId));
        }

        return matches;
    }

    private static (int Matched, int Total) CompareFields(GoldClaimEntry gold, ActualClaimRow? actual)
    {
        var total = 5;
        if (actual is null)
            return (0, total);

        var matched = 0;
        if (EqualsNormalized(gold.PatientName, actual.PatientName)) matched++;
        if (EqualsNormalized(gold.AdmissionDate, actual.AdmissionDate)) matched++;
        if (EqualsNormalized(gold.DischargeDate, actual.DischargeDate)) matched++;
        if (EqualsNormalized(NormalizeDiagnosis(gold.Diagnosis), NormalizeDiagnosis(actual.Diagnosis))) matched++;
        if (gold.TotalBilled.HasValue && actual.BilledAmount.HasValue &&
            Math.Abs(gold.TotalBilled.Value - actual.BilledAmount.Value) <= 1m)
            matched++;

        return (matched, total);
    }

    private static string? NormalizeDiagnosis(string? diagnosis)
    {
        if (string.IsNullOrWhiteSpace(diagnosis))
            return diagnosis;

        var stripped = Regex.Replace(diagnosis, @"\s*\([^)]*\)", string.Empty);
        return string.Join(' ', stripped.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static bool EqualsNormalized(string? expected, string? actual)
    {
        if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(actual))
            return false;

        return string.Equals(expected.Trim(), actual.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private string ResolveEvalsExpectedDir()
    {
        var configured = _config["EVALS_EXPECTED_DIR"];
        if (!string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured))
            return configured;

        foreach (var startDir in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(startDir);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, "evals", "expected");
                if (Directory.Exists(candidate))
                    return candidate;

                dir = dir.Parent;
            }
        }

        throw new DirectoryNotFoundException(
            $"Could not locate evals/expected directory from '{AppContext.BaseDirectory}' or '{Directory.GetCurrentDirectory()}'.");
    }

    private sealed record ActualClaimRow(
        string? Decision,
        decimal? PayableAmount,
        decimal? BilledAmount,
        string? PatientName,
        string? AdmissionDate,
        string? DischargeDate,
        string? Diagnosis);
}
