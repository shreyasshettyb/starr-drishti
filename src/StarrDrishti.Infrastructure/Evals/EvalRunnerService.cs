using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Npgsql;
using StarrDrishti.Application.Interfaces;
using StarrDrishti.Domain.Adjudication;
using StarrDrishti.Domain.Evals;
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
    [property: JsonPropertyName("total_billed")] decimal? TotalBilled,
    [property: JsonPropertyName("expected_claim_type")] string? ExpectedClaimType = null);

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
    [property: JsonPropertyName("per_claim_results")] IReadOnlyList<EvalClaimComparison> PerClaimResults,
    [property: JsonPropertyName("avg_cost_inr")] decimal AvgCostInr = 0m,
    [property: JsonPropertyName("total_cost_inr")] decimal TotalCostInr = 0m,
    [property: JsonPropertyName("avg_stage_timings_ms")] IReadOnlyDictionary<string, decimal>? AvgStageTimingsMs = null,
    [property: JsonPropertyName("p95_total_ms")] decimal P95TotalMs = 0m);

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
    [property: JsonPropertyName("fields_total")] int FieldsTotal,
    [property: JsonPropertyName("expected_claim_type")] string? ExpectedClaimType = null,
    [property: JsonPropertyName("actual_claim_type")] string? ActualClaimType = null,
    [property: JsonPropertyName("claim_type_match")] bool? ClaimTypeMatch = null,
    [property: JsonPropertyName("rule_version")] string? RuleVersion = null,
    [property: JsonPropertyName("llm_tokens_in")] int? LlmTokensIn = null,
    [property: JsonPropertyName("llm_tokens_out")] int? LlmTokensOut = null,
    [property: JsonPropertyName("cost_inr")] decimal? CostInr = null,
    [property: JsonPropertyName("stage_timings_ms")] Dictionary<string, decimal>? StageTimingsMs = null,
    [property: JsonPropertyName("total_latency_ms")] decimal? TotalLatencyMs = null);

public sealed class ReAdjudicateConflictException(string message) : Exception(message);

public sealed record ReAdjudicateResult(
    [property: JsonPropertyName("claim_id")] Guid ClaimId,
    [property: JsonPropertyName("external_claim_id")] string ExternalClaimId,
    [property: JsonPropertyName("updated")] bool Updated,
    [property: JsonPropertyName("skipped_manual_override")] bool SkippedManualOverride,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("previous_decision_version")] int PreviousDecisionVersion,
    [property: JsonPropertyName("decision_version")] int DecisionVersion,
    [property: JsonPropertyName("previous_decision")] string? PreviousDecision,
    [property: JsonPropertyName("decision")] string? Decision,
    [property: JsonPropertyName("previous_payable")] decimal? PreviousPayable,
    [property: JsonPropertyName("payable_amount")] decimal? PayableAmount,
    [property: JsonPropertyName("previous_fraud_flags")] IReadOnlyList<string> PreviousFraudFlags,
    [property: JsonPropertyName("fraud_flags")] IReadOnlyList<string> FraudFlags,
    [property: JsonPropertyName("rule_version")] string RuleVersion,
    [property: JsonPropertyName("mode")] string Mode = "recalculated",
    [property: JsonPropertyName("requeued")] bool Requeued = false);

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

    public async Task<EvalRunSummary> RunAsync(
        string? ruleVersion = null,
        string? notes = null,
        bool persist = false,
        string? dataset = null,
        string? forceRuleVersion = null,
        CancellationToken ct = default)
    {
        var datasetName = string.IsNullOrWhiteSpace(dataset) ? "gold_set_20" : dataset.Trim();
        if (datasetName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            datasetName = datasetName[..^5];

        var effectiveForceRule = !string.IsNullOrWhiteSpace(forceRuleVersion) &&
                                 !string.Equals(forceRuleVersion.Trim(), "auto", StringComparison.OrdinalIgnoreCase)
            ? forceRuleVersion.Trim()
            : (!string.IsNullOrWhiteSpace(ruleVersion) &&
               !string.Equals(ruleVersion.Trim(), "auto", StringComparison.OrdinalIgnoreCase)
                ? ruleVersion.Trim()
                : null);

        var runRuleLabel = effectiveForceRule ?? "auto";

        var evalsRoot = ResolveEvalsExpectedDir();
        var goldPath = Path.Combine(evalsRoot, $"{datasetName}.json");
        var goldJson = await File.ReadAllTextAsync(goldPath, ct);
        var goldList = JsonSerializer.Deserialize<List<GoldClaimEntry>>(goldJson, JsonOptions) ?? [];
        var goldEntries = goldList.ToDictionary(g => g.ClaimId, StringComparer.OrdinalIgnoreCase);

        List<string> orderedClaimIds;
        var indexPath = Path.Combine(evalsRoot, "claims_index.json");
        if (string.Equals(datasetName, "gold_set_20", StringComparison.OrdinalIgnoreCase) && File.Exists(indexPath))
        {
            var indexJson = await File.ReadAllTextAsync(indexPath, ct);
            orderedClaimIds = (JsonSerializer.Deserialize<List<ClaimIndexEntry>>(indexJson, JsonOptions) ?? [])
                .Take(20)
                .Select(e => e.ClaimId)
                .ToList();
        }
        else
        {
            orderedClaimIds = goldList.Select(g => g.ClaimId).ToList();
        }

        var datasetHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(goldJson))).ToLowerInvariant();
        var claimIds = orderedClaimIds.ToArray();
        var allRulesets = await LoadAllRulesetsAsync(ct);
        RulesetConfig? forcedRules = effectiveForceRule is not null
            ? allRulesets.FirstOrDefault(r => string.Equals(r.Version, effectiveForceRule, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Policy ruleset '{effectiveForceRule}' not found in policy_rulesets.")
            : null;

        if (persist && claimIds.Length > 0)
        {
            var claimDbIds = new List<Guid>();
            await using (var cmd = _dataSource.CreateCommand("""
                SELECT id FROM claims WHERE external_claim_id = ANY($1)
                """))
            {
                cmd.Parameters.AddWithValue(claimIds);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    claimDbIds.Add(reader.GetGuid(0));
                }
            }

            foreach (var claimDbId in claimDbIds)
            {
                await ReAdjudicateClaimAsync(claimDbId, effectiveForceRule, forceOverride: false, force: false, allowRequeue: false, ct);
            }
        }

        var actualMap = await LoadActualClaimsAsync(claimIds, allRulesets, forcedRules, ct);

        var comparisons = new List<EvalClaimComparison>(orderedClaimIds.Count);
        var decisionMatches = 0;
        var exactMatches = 0;
        var totalFieldsMatched = 0;
        var totalFieldsCount = 0;
        var totalTp = 0;
        var totalFp = 0;
        var totalFn = 0;

        foreach (var entryClaimId in orderedClaimIds)
        {
            if (!goldEntries.TryGetValue(entryClaimId, out var gold))
                continue;

            var found = actualMap.TryGetValue(entryClaimId, out var actual);
            var actualDecision = found ? actual!.Decision : null;
            var actualPayable = found ? actual!.PayableAmount : null;
            var actualClaimType = found ? actual!.ClaimType : null;
            var actualRuleVersion = found ? actual!.RuleVersion : null;

            var decisionMatch = found &&
                                string.Equals(gold.Decision, actualDecision, StringComparison.OrdinalIgnoreCase);
            var absError = actualPayable.HasValue
                ? Math.Abs(gold.PayableAmount - actualPayable.Value)
                : 0m;
            bool? claimTypeMatch = !string.IsNullOrWhiteSpace(gold.ExpectedClaimType)
                ? (found && string.Equals(gold.ExpectedClaimType, actualClaimType, StringComparison.OrdinalIgnoreCase))
                : null;
            var exactMatch = decisionMatch &&
                             actualPayable.HasValue &&
                             absError == 0m &&
                             (claimTypeMatch ?? true);

            var (matched, total, fp, fn) = CompareFields(gold, actual);
            if (!string.IsNullOrWhiteSpace(gold.ExpectedClaimType))
            {
                total++;
                if (claimTypeMatch == true)
                {
                    matched++;
                }
                else
                {
                    fn++;
                    if (found && !string.IsNullOrWhiteSpace(actualClaimType))
                        fp++;
                }
            }

            totalFieldsMatched += matched;
            totalFieldsCount += total;
            totalTp += matched;
            totalFp += fp;
            totalFn += fn;

            if (decisionMatch) decisionMatches++;
            if (exactMatch) exactMatches++;

            var claimCostInr = found
                ? ComputeCostInr(actual!.LlmTokensIn, actual.LlmTokensOut)
                : (decimal?)null;

            comparisons.Add(new EvalClaimComparison(
                ClaimId: entryClaimId,
                Found: found,
                ExpectedDecision: gold.Decision,
                ActualDecision: actualDecision,
                DecisionMatch: decisionMatch,
                ExpectedPayable: gold.PayableAmount,
                ActualPayable: actualPayable,
                AbsError: absError,
                ExactMatch: exactMatch,
                FieldsMatched: matched,
                FieldsTotal: total,
                ExpectedClaimType: gold.ExpectedClaimType,
                ActualClaimType: actualClaimType,
                ClaimTypeMatch: claimTypeMatch,
                RuleVersion: actualRuleVersion,
                LlmTokensIn: found ? actual!.LlmTokensIn : null,
                LlmTokensOut: found ? actual!.LlmTokensOut : null,
                CostInr: claimCostInr,
                StageTimingsMs: found ? actual!.StageTimingsMs : null,
                TotalLatencyMs: found ? actual!.TotalLatencyMs : null));
        }

        var (avgCostInr, totalCostInr, avgStageTimingsMs, p95TotalMs) = AggregateCostAndLatency(comparisons);

        var count = comparisons.Count;
        var decisionAccuracy = count > 0 ? Math.Round((decimal)decisionMatches / count, 4) : 0m;
        var payableMae = EvalMetricsCalculator.ComputePayableMae(comparisons.Select(c => (c.Found, c.AbsError)));
        var exactMatchPct = count > 0 ? Math.Round((decimal)exactMatches * 100m / count, 2) : 0m;
        var fieldF1 = EvalMetricsCalculator.ComputeMicroF1(totalTp, totalFp, totalFn);

        var modelName = _config["GEMINI_PRIMARY_MODEL"] ?? _config["GEMINI_MODEL"] ?? "gemini-3.5-flash-lite";
        var promptVersion = _config["PROMPT_VERSION"] ?? "v1";
        var schemaVersion = "v1";
        var perClaimJson = JsonSerializer.Serialize(comparisons);

        var dbRuleVersion = effectiveForceRule
            ?? allRulesets.OrderByDescending(r => r.EffectiveFromDate).FirstOrDefault()?.Version
            ?? (_config["ACTIVE_RULE_VERSION"] ?? "v1");

        Guid runId;
        DateTimeOffset createdAt;
        await using (var cmd = _dataSource.CreateCommand("""
            INSERT INTO eval_runs (
                rule_version, dataset_name, dataset_hash, model_name, prompt_version, schema_version,
                claim_count, field_f1, payable_mae, exact_match_pct, decision_accuracy,
                per_claim_results, notes
            )
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12::jsonb, $13)
            RETURNING id, created_at
            """))
        {
            cmd.Parameters.AddWithValue(dbRuleVersion);
            cmd.Parameters.AddWithValue(datasetName);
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
            RuleVersion: dbRuleVersion,
            DatasetName: datasetName,
            ModelName: modelName,
            PromptVersion: promptVersion,
            SchemaVersion: schemaVersion,
            ClaimCount: count,
            FieldF1: fieldF1,
            PayableMae: payableMae,
            ExactMatchPct: exactMatchPct,
            DecisionAccuracy: decisionAccuracy,
            CreatedAt: createdAt,
            PerClaimResults: comparisons,
            AvgCostInr: avgCostInr,
            TotalCostInr: totalCostInr,
            AvgStageTimingsMs: avgStageTimingsMs,
            P95TotalMs: p95TotalMs);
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
            var (avgCostInr, totalCostInr, avgStageTimingsMs, p95TotalMs) = AggregateCostAndLatency(perClaim);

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
                PerClaimResults: perClaim,
                AvgCostInr: avgCostInr,
                TotalCostInr: totalCostInr,
                AvgStageTimingsMs: avgStageTimingsMs,
                P95TotalMs: p95TotalMs));
        }

        return results;
    }

    public async Task<ReAdjudicateResult> ReAdjudicateClaimAsync(
        Guid claimId,
        string? ruleVersion = null,
        bool forceOverride = false,
        bool force = false,
        bool allowRequeue = true,
        CancellationToken ct = default)
    {
        var allRulesets = await LoadAllRulesetsAsync(ct);
        var explicitRuleVersion = !string.IsNullOrWhiteSpace(ruleVersion) &&
                                  !string.Equals(ruleVersion.Trim(), "auto", StringComparison.OrdinalIgnoreCase)
            ? ruleVersion.Trim()
            : null;
        RulesetConfig? forcedRules = explicitRuleVersion is not null
            ? allRulesets.FirstOrDefault(r => string.Equals(r.Version, explicitRuleVersion, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Policy ruleset '{explicitRuleVersion}' not found in policy_rulesets.")
            : null;

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        string externalClaimId;
        string currentStatus;
        int currentVersion;
        string prevRuleVersion;
        string? prevDecision;
        decimal? prevPayable;
        decimal? prevBilled;
        string[] prevFraudFlags;
        string extractedJson;
        string? policyJson;
        bool? networkHospital;
        string claimType;
        string? fraudEvidenceJson;
        string? overrideReason;
        Guid? reviewedByUserId;
        string? prevDecisionReason;

        await using (var cmd = new NpgsqlCommand("""
            SELECT external_claim_id, status, decision_version, rule_version, decision,
                   billed_amount, payable_amount, fraud_flags,
                   extracted_fields::text, policy_snapshot::text,
                   network_hospital, claim_type, fraud_evidence::text,
                   override_reason, reviewed_by_user_id, decision_reason
            FROM claims
            WHERE id = @id
            FOR UPDATE;
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("id", claimId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct))
                throw new KeyNotFoundException($"Claim '{claimId}' not found.");

            externalClaimId = r.GetString(0);
            currentStatus = r.GetString(1);
            currentVersion = r.GetInt32(2);
            prevRuleVersion = r.GetString(3);
            prevDecision = r.IsDBNull(4) ? null : r.GetString(4);
            prevBilled = r.IsDBNull(5) ? (decimal?)null : r.GetDecimal(5);
            prevPayable = r.IsDBNull(6) ? (decimal?)null : r.GetDecimal(6);
            prevFraudFlags = r.IsDBNull(7) ? [] : r.GetFieldValue<string[]>(7);
            extractedJson = r.IsDBNull(8) ? "{}" : r.GetString(8);
            policyJson = r.IsDBNull(9) ? null : r.GetString(9);
            networkHospital = r.IsDBNull(10) ? null : r.GetBoolean(10);
            claimType = r.IsDBNull(11) ? "inpatient" : r.GetString(11);
            fraudEvidenceJson = r.IsDBNull(12) ? null : r.GetString(12);
            overrideReason = r.IsDBNull(13) ? null : r.GetString(13);
            reviewedByUserId = r.IsDBNull(14) ? null : r.GetGuid(14);
            prevDecisionReason = r.IsDBNull(15) ? null : r.GetString(15);
        }

        var admissionDateForRouting = ExtractAdmissionDate(extractedJson);
        var rules = forcedRules ?? RulesetConfig.ResolveForAdmissionDate(allRulesets, admissionDateForRouting);
        var activeRuleVersion = rules.Version;

        Guid? latestCreatedBy = null;
        await using (var cmd = new NpgsqlCommand("""
            SELECT created_by
            FROM claim_adjudications
            WHERE claim_id = @id
            ORDER BY decision_version DESC, created_at DESC
            LIMIT 1;
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("id", claimId);
            var scalar = await cmd.ExecuteScalarAsync(ct);
            if (scalar is Guid g)
                latestCreatedBy = g;
        }

        var isManualOverride = latestCreatedBy.HasValue
                               || reviewedByUserId.HasValue
                               || !string.IsNullOrWhiteSpace(overrideReason);

        if (string.Equals(currentStatus, "processing", StringComparison.OrdinalIgnoreCase))
        {
            if (allowRequeue)
                throw new ReAdjudicateConflictException("Claim is currently processing; wait for it to finish before retrying.");

            await tx.CommitAsync(ct);
            return new ReAdjudicateResult(
                ClaimId: claimId,
                ExternalClaimId: externalClaimId,
                Updated: false,
                SkippedManualOverride: false,
                Reason: "Skipped: claim is currently processing.",
                PreviousDecisionVersion: currentVersion,
                DecisionVersion: currentVersion,
                PreviousDecision: prevDecision,
                Decision: prevDecision,
                PreviousPayable: prevPayable,
                PayableAmount: prevPayable,
                PreviousFraudFlags: prevFraudFlags,
                FraudFlags: prevFraudFlags,
                RuleVersion: prevRuleVersion,
                Mode: "skipped",
                Requeued: false);
        }

        var shouldRequeueFromStart = allowRequeue &&
            (force || string.Equals(currentStatus, "failed", StringComparison.OrdinalIgnoreCase));

        if (shouldRequeueFromStart)
        {
            if (force && isManualOverride)
                throw new ReAdjudicateConflictException("Cannot force full reprocessing after manual officer intervention.");

            await using (var cmd = new NpgsqlCommand("""
                UPDATE claims
                SET status = 'queued',
                    stage = 'queued',
                    rule_version = @ruleVersion,
                    attempt_count = 0,
                    next_attempt_at = now(),
                    locked_by = NULL,
                    locked_until = NULL,
                    lease_token = NULL,
                    error_message = NULL,
                    last_error_category = NULL,
                    failed_at = NULL,
                    policy_snapshot = '{}'::jsonb,
                    extracted_fields = '{}'::jsonb
                WHERE id = @id;
                """, conn, tx))
            {
                cmd.Parameters.AddWithValue("id", claimId);
                cmd.Parameters.AddWithValue("ruleVersion", activeRuleVersion);
                await cmd.ExecuteNonQueryAsync(ct);
            }

            var requeueReason = force ? "force" : "failed_retry";
            var requeuePayload = JsonSerializer.Serialize(new
            {
                reason = requeueReason,
                previous_status = currentStatus,
                rule_version = activeRuleVersion,
                force
            });

            await using (var cmd = new NpgsqlCommand("""
                INSERT INTO audit_events (claim_id, actor_type, actor_label, event_type, payload_json)
                VALUES (@id, 'system', 'readjudication', 'claim_requeued', @payload::jsonb);
                """, conn, tx))
            {
                cmd.Parameters.AddWithValue("id", claimId);
                cmd.Parameters.AddWithValue("payload", requeuePayload);
                await cmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
            return new ReAdjudicateResult(
                ClaimId: claimId,
                ExternalClaimId: externalClaimId,
                Updated: true,
                SkippedManualOverride: false,
                Reason: force
                    ? "Re-queued for full reprocessing from the beginning (forced)."
                    : "Failed claim re-queued for reprocessing from the beginning.",
                PreviousDecisionVersion: currentVersion,
                DecisionVersion: currentVersion,
                PreviousDecision: prevDecision,
                Decision: prevDecision,
                PreviousPayable: prevPayable,
                PayableAmount: prevPayable,
                PreviousFraudFlags: prevFraudFlags,
                FraudFlags: prevFraudFlags,
                RuleVersion: activeRuleVersion,
                Mode: "queued",
                Requeued: true);
        }

        if (isManualOverride && !forceOverride)
        {
            await tx.CommitAsync(ct);
            return new ReAdjudicateResult(
                ClaimId: claimId,
                ExternalClaimId: externalClaimId,
                Updated: false,
                SkippedManualOverride: true,
                Reason: "Skipped: latest adjudication is a manual officer override.",
                PreviousDecisionVersion: currentVersion,
                DecisionVersion: currentVersion,
                PreviousDecision: prevDecision,
                Decision: prevDecision,
                PreviousPayable: prevPayable,
                PayableAmount: prevPayable,
                PreviousFraudFlags: prevFraudFlags,
                FraudFlags: prevFraudFlags,
                RuleVersion: prevRuleVersion,
                Mode: "skipped",
                Requeued: false);
        }

        var evalOutcome = EvaluateInMemory(claimId, extractedJson, policyJson, networkHospital, claimType, fraudEvidenceJson, rules);
        if (evalOutcome is null)
        {
            await tx.CommitAsync(ct);
            return new ReAdjudicateResult(
                ClaimId: claimId,
                ExternalClaimId: externalClaimId,
                Updated: false,
                SkippedManualOverride: false,
                Reason: "Skipped: missing extracted_fields or policy_snapshot.",
                PreviousDecisionVersion: currentVersion,
                DecisionVersion: currentVersion,
                PreviousDecision: prevDecision,
                Decision: prevDecision,
                PreviousPayable: prevPayable,
                PayableAmount: prevPayable,
                PreviousFraudFlags: prevFraudFlags,
                FraudFlags: prevFraudFlags,
                RuleVersion: prevRuleVersion,
                Mode: "skipped",
                Requeued: false);
        }

        var (fraudResult, adjResult) = evalOutcome.Value;
        var newFraudFlags = (fraudResult.Flags ?? [])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var prevFraudNorm = prevFraudFlags
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var changed =
            !string.Equals(prevDecision, adjResult.Decision, StringComparison.OrdinalIgnoreCase) ||
            prevPayable != adjResult.PayableAmount ||
            !prevFraudNorm.SequenceEqual(newFraudFlags, StringComparer.OrdinalIgnoreCase) ||
            !string.Equals(prevRuleVersion, activeRuleVersion, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(claimType, adjResult.ClaimType, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(prevDecisionReason, adjResult.Reason, StringComparison.Ordinal);

        if (!changed && !forceOverride)
        {
            await tx.CommitAsync(ct);
            return new ReAdjudicateResult(
                ClaimId: claimId,
                ExternalClaimId: externalClaimId,
                Updated: false,
                SkippedManualOverride: false,
                Reason: "Unchanged: decision, payable_amount, fraud_flags, and rule_version match.",
                PreviousDecisionVersion: currentVersion,
                DecisionVersion: currentVersion,
                PreviousDecision: prevDecision,
                Decision: adjResult.Decision,
                PreviousPayable: prevPayable,
                PayableAmount: adjResult.PayableAmount,
                PreviousFraudFlags: prevFraudFlags,
                FraudFlags: newFraudFlags,
                RuleVersion: activeRuleVersion);
        }

        var nextVersion = currentVersion + 1;
        var newFraudEvidenceJson = JsonSerializer.Serialize(fraudResult.Evidence);

        await using (var cmd = new NpgsqlCommand("""
            UPDATE claims
            SET decision = @decision,
                billed_amount = @billed,
                deducted_amount = @deducted,
                payable_amount = @payable,
                fraud_flags = @fraudFlags,
                fraud_evidence = @fraudEvidence::jsonb,
                rule_version = @ruleVersion,
                claim_type = @claimType,
                decision_reason = @decisionReason,
                decision_version = @version,
                override_reason = NULL,
                reviewed_by_user_id = NULL,
                reviewed_at = NULL,
                updated_at = now()
            WHERE id = @id;
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("id", claimId);
            cmd.Parameters.AddWithValue("decision", adjResult.Decision);
            cmd.Parameters.AddWithValue("billed", adjResult.BilledAmount);
            cmd.Parameters.AddWithValue("deducted", adjResult.DeductedAmount);
            cmd.Parameters.AddWithValue("payable", adjResult.PayableAmount);
            cmd.Parameters.AddWithValue("fraudFlags", newFraudFlags);
            cmd.Parameters.AddWithValue("fraudEvidence", newFraudEvidenceJson);
            cmd.Parameters.AddWithValue("ruleVersion", activeRuleVersion);
            cmd.Parameters.AddWithValue("claimType", adjResult.ClaimType);
            cmd.Parameters.AddWithValue("decisionReason", adjResult.Reason);
            cmd.Parameters.AddWithValue("version", nextVersion);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        var docMap = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        await using (var cmd = new NpgsqlCommand("""
            SELECT id, original_filename FROM claim_documents WHERE claim_id = @id;
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("id", claimId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                docMap[r.GetString(1)] = r.GetGuid(0);
            }
        }

        await using (var delCmd = new NpgsqlCommand("DELETE FROM claim_line_items WHERE claim_id = @id;", conn, tx))
        {
            delCmd.Parameters.AddWithValue("id", claimId);
            await delCmd.ExecuteNonQueryAsync(ct);
        }

        var snapshotItems = new List<object>(adjResult.LineItems.Count);
        foreach (var li in adjResult.LineItems)
        {
            Guid? docId = null;
            if (!string.IsNullOrWhiteSpace(li.DocumentFilename) && docMap.TryGetValue(li.DocumentFilename, out var mappedDocId))
            {
                docId = mappedDocId;
            }

            var ruleTraceJson = string.IsNullOrWhiteSpace(li.RuleTraceJson) ? "{}" : li.RuleTraceJson;
            await using (var insCmd = new NpgsqlCommand("""
                INSERT INTO claim_line_items (
                    claim_id, document_id, source_page, bill_key,
                    description, charge_category, billed_amount, deducted_amount, payable_amount,
                    rule_version, deduction_rule_code, rule_trace_json,
                    is_duplicate_within_claim, confidence
                )
                VALUES (
                    @claimId, @docId, @sourcePage, @billKey,
                    @description, @category, @billed, @deducted, @payable,
                    @ruleVersion, @ruleCode, @ruleTrace::jsonb,
                    @isDuplicate, @confidence
                );
                """, conn, tx))
            {
                insCmd.Parameters.AddWithValue("claimId", claimId);
                insCmd.Parameters.AddWithValue("docId", (object?)docId ?? DBNull.Value);
                insCmd.Parameters.AddWithValue("sourcePage", Math.Max(1, li.SourcePage));
                insCmd.Parameters.AddWithValue("billKey", (object?)li.BillKey ?? DBNull.Value);
                insCmd.Parameters.AddWithValue("description", li.Description);
                insCmd.Parameters.AddWithValue("category", li.ChargeCategory);
                insCmd.Parameters.AddWithValue("billed", li.BilledAmount);
                insCmd.Parameters.AddWithValue("deducted", li.DeductedAmount);
                insCmd.Parameters.AddWithValue("payable", li.PayableAmount);
                insCmd.Parameters.AddWithValue("ruleVersion", activeRuleVersion);
                insCmd.Parameters.AddWithValue("ruleCode", (object?)li.DeductionRuleCode ?? DBNull.Value);
                insCmd.Parameters.AddWithValue("ruleTrace", ruleTraceJson);
                insCmd.Parameters.AddWithValue("isDuplicate", li.IsDuplicateWithinClaim);
                insCmd.Parameters.AddWithValue("confidence", (object?)li.Confidence ?? DBNull.Value);
                await insCmd.ExecuteNonQueryAsync(ct);
            }

            snapshotItems.Add(new
            {
                description = li.Description,
                charge_category = li.ChargeCategory,
                billed_amount = li.BilledAmount,
                deducted_amount = li.DeductedAmount,
                payable_amount = li.PayableAmount,
                deduction_rule_code = li.DeductionRuleCode
            });
        }

        var lineItemsJson = JsonSerializer.Serialize(snapshotItems);
        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO claim_adjudications (
                claim_id, decision_version, rule_version, decision,
                billed_amount, deducted_amount, payable_amount, line_items_json,
                claim_type, decision_reason
            )
            VALUES (
                @id, @version, @ruleVersion, @decision,
                @billed, @deducted, @payable, @lineItemsJson::jsonb,
                @claimType, @decisionReason
            );
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("id", claimId);
            cmd.Parameters.AddWithValue("version", nextVersion);
            cmd.Parameters.AddWithValue("ruleVersion", activeRuleVersion);
            cmd.Parameters.AddWithValue("decision", adjResult.Decision);
            cmd.Parameters.AddWithValue("billed", adjResult.BilledAmount);
            cmd.Parameters.AddWithValue("deducted", adjResult.DeductedAmount);
            cmd.Parameters.AddWithValue("payable", adjResult.PayableAmount);
            cmd.Parameters.AddWithValue("lineItemsJson", lineItemsJson);
            cmd.Parameters.AddWithValue("claimType", adjResult.ClaimType);
            cmd.Parameters.AddWithValue("decisionReason", adjResult.Reason);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        var auditPayload = JsonSerializer.Serialize(new
        {
            previous_decision_version = currentVersion,
            decision_version = nextVersion,
            previous_rule_version = prevRuleVersion,
            new_rule_version = activeRuleVersion,
            previous_decision = prevDecision,
            new_decision = adjResult.Decision,
            previous_payable = prevPayable,
            new_payable = adjResult.PayableAmount,
            previous_billed = prevBilled,
            new_billed = adjResult.BilledAmount,
            previous_fraud_flags = prevFraudFlags,
            new_fraud_flags = newFraudFlags,
            force_override = forceOverride
        });

        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO audit_events (claim_id, actor_type, actor_label, event_type, payload_json)
            VALUES (@id, 'system', 'readjudication', 'claim_readjudicated', @payload::jsonb);
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("id", claimId);
            cmd.Parameters.AddWithValue("payload", auditPayload);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        var idempotencyKey = $"{claimId:N}:v{nextVersion}";
        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO soap_sync_records (claim_id, decision_version, idempotency_key, soap_status, next_attempt_at)
            VALUES (@id, @version, @idemKey, 'pending', now());
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("id", claimId);
            cmd.Parameters.AddWithValue("version", nextVersion);
            cmd.Parameters.AddWithValue("idemKey", idempotencyKey);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);

        return new ReAdjudicateResult(
            ClaimId: claimId,
            ExternalClaimId: externalClaimId,
            Updated: true,
            SkippedManualOverride: false,
            Reason: forceOverride ? "Re-adjudicated (forced)." : "Re-adjudicated with updated results.",
            PreviousDecisionVersion: currentVersion,
            DecisionVersion: nextVersion,
            PreviousDecision: prevDecision,
            Decision: adjResult.Decision,
            PreviousPayable: prevPayable,
            PayableAmount: adjResult.PayableAmount,
            PreviousFraudFlags: prevFraudFlags,
            FraudFlags: newFraudFlags,
            RuleVersion: activeRuleVersion);
    }

    private (FraudEvaluationResult Fraud, AdjudicationResult Adjudication)? EvaluateInMemory(
        Guid claimId,
        string extractedJson,
        string? policyJson,
        bool? networkHospital,
        string claimType,
        string? fraudEvidenceJson,
        RulesetConfig rules)
    {
        if (string.IsNullOrWhiteSpace(policyJson))
            return null;

        var extraction = JsonSerializer.Deserialize<ClaimExtractionResult>(extractedJson, JsonOptions);
        var policySnapshot = JsonSerializer.Deserialize<PolicyMemberSnapshot>(policyJson, JsonOptions);
        if (extraction is null || policySnapshot is null)
            return null;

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
            ClaimId: claimId.ToString(),
            HospitalName: extraction.HospitalName,
            DischargeSummaryTexts: PostgresAdjudicationEngine.ExtractPageTexts(extraction)), rules);

        return (fraudResult, adjResult);
    }

    private async Task<List<RulesetConfig>> LoadAllRulesetsAsync(CancellationToken ct)
    {
        var rulesets = new List<RulesetConfig>();
        await using var cmd = _dataSource.CreateCommand("""
            SELECT rules_json::text
            FROM policy_rulesets
            ORDER BY effective_from ASC, version ASC
            """);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (!reader.IsDBNull(0))
                rulesets.Add(RulesetConfig.FromJson(reader.GetString(0)));
        }

        if (rulesets.Count == 0)
            throw new InvalidOperationException("No policy rulesets found in policy_rulesets.");

        return rulesets;
    }

    private static DateOnly? ExtractAdmissionDate(string extractedJson)
    {
        if (string.IsNullOrWhiteSpace(extractedJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(extractedJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("admission_date", out var ad) &&
                ad.ValueKind == JsonValueKind.String)
            {
                return PostgresFraudDetectionService.ParseDate(ad.GetString());
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    private async Task<Dictionary<string, ActualClaimRow>> LoadActualClaimsAsync(
        string[] claimIds,
        IReadOnlyList<RulesetConfig> allRulesets,
        RulesetConfig? forcedRules,
        CancellationToken ct)
    {
        var map = new Dictionary<string, ActualClaimRow>(StringComparer.OrdinalIgnoreCase);
        if (claimIds.Length == 0)
            return map;

        await using var cmd = _dataSource.CreateCommand("""
            SELECT id, external_claim_id, decision, payable_amount, billed_amount,
                   extracted_fields::text, policy_snapshot::text, network_hospital, claim_type,
                   fraud_evidence::text, rule_version,
                   COALESCE(llm_tokens_in, 0), COALESCE(llm_tokens_out, 0),
                   stage_timings_ms::text,
                   CASE WHEN completed_at IS NOT NULL THEN EXTRACT(EPOCH FROM (completed_at - created_at)) * 1000.0 ELSE NULL END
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
            bool? networkHospital = reader.IsDBNull(7) ? null : reader.GetBoolean(7);
            var claimType = reader.IsDBNull(8) ? "inpatient" : reader.GetString(8);
            var fraudEvidenceJson = reader.IsDBNull(9) ? null : reader.GetString(9);
            var ruleVersion = reader.IsDBNull(10) ? null : reader.GetString(10);
            var tokensIn = reader.IsDBNull(11) ? 0 : reader.GetInt32(11);
            var tokensOut = reader.IsDBNull(12) ? 0 : reader.GetInt32(12);
            var stageTimingsJson = reader.IsDBNull(13) ? null : reader.GetString(13);
            var fallbackLatencyMs = reader.IsDBNull(14) ? (decimal?)null : Math.Round((decimal)reader.GetDouble(14), 1);
            var stageTimings = ParseStageTimings(stageTimingsJson);
            var totalLatencyMs = EvalMetricsCalculator.ComputeTotalStageLatencyMs(stageTimings) ?? fallbackLatencyMs;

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

            var rules = forcedRules ?? RulesetConfig.ResolveForAdmissionDate(
                allRulesets,
                PostgresFraudDetectionService.ParseDate(admissionDate));
            ruleVersion = rules.Version;

            // Re-run fraud detection & deterministic adjudication in-memory from stored extraction + policy snapshot.
            // Never mutates claims, claim_adjudications, claim_line_items, or soap_sync_records.
            var evalOutcome = EvaluateInMemory(claimId, extractedJson, policyJson, networkHospital, claimType, fraudEvidenceJson, rules);
            if (evalOutcome is not null)
            {
                decision = evalOutcome.Value.Adjudication.Decision;
                payable = evalOutcome.Value.Adjudication.PayableAmount;
                billed = evalOutcome.Value.Adjudication.BilledAmount;
                claimType = evalOutcome.Value.Adjudication.ClaimType;
            }

            map[externalId] = new ActualClaimRow(
                decision, payable, billed, patientName, admissionDate, dischargeDate, diagnosis, claimType, ruleVersion,
                tokensIn, tokensOut, stageTimings, totalLatencyMs);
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

    private static (int Matched, int Total, int FalsePositives, int FalseNegatives) CompareFields(GoldClaimEntry gold, ActualClaimRow? actual)
    {
        var total = 5;
        if (actual is null)
            return (0, total, 0, total);

        var matched = 0;
        var fp = 0;
        var fn = 0;

        void ScoreString(string? expected, string? pred)
        {
            if (EqualsNormalized(expected, pred))
            {
                matched++;
            }
            else
            {
                fn++;
                if (!string.IsNullOrWhiteSpace(pred))
                    fp++;
            }
        }

        ScoreString(gold.PatientName, actual.PatientName);
        ScoreString(gold.AdmissionDate, actual.AdmissionDate);
        ScoreString(gold.DischargeDate, actual.DischargeDate);
        ScoreString(NormalizeDiagnosis(gold.Diagnosis), NormalizeDiagnosis(actual.Diagnosis));

        if (gold.TotalBilled.HasValue && actual.BilledAmount.HasValue &&
            Math.Abs(gold.TotalBilled.Value - actual.BilledAmount.Value) <= 1m)
        {
            matched++;
        }
        else
        {
            fn++;
            if (actual.BilledAmount.HasValue)
                fp++;
        }

        return (matched, total, fp, fn);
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

    private decimal ComputeCostInr(int tokensIn, int tokensOut)
    {
        var inRate = decimal.TryParse(_config["LLM_INPUT_COST_PER_1M_USD"], out var ir) && ir >= 0m ? ir : 0.10m;
        var outRate = decimal.TryParse(_config["LLM_OUTPUT_COST_PER_1M_USD"], out var or) && or >= 0m ? or : 0.40m;
        var usdToInr = decimal.TryParse(_config["USD_TO_INR_RATE"], out var fx) && fx > 0m ? fx : 92.86m;
        var costUsd = (tokensIn / 1_000_000m) * inRate + (tokensOut / 1_000_000m) * outRate;
        return Math.Round(costUsd * usdToInr, 4);
    }

    private static Dictionary<string, decimal>? ParseStageTimings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            var dict = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDecimal(out var val))
                    dict[prop.Name] = Math.Round(val, 1);
            }
            return dict.Count > 0 ? dict : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static (decimal AvgCostInr, decimal TotalCostInr, Dictionary<string, decimal> AvgStageTimingsMs, decimal P95TotalMs)
        AggregateCostAndLatency(IReadOnlyList<EvalClaimComparison> comparisons)
    {
        var found = comparisons.Where(c => c.Found).ToList();
        var costs = found.Where(c => c.CostInr.HasValue).Select(c => c.CostInr!.Value).ToList();
        var totalCost = Math.Round(costs.Sum(), 4);
        var avgCost = costs.Count > 0 ? Math.Round(totalCost / costs.Count, 4) : 0m;

        var stageSums = new Dictionary<string, (decimal Sum, int Count)>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in found)
        {
            if (c.StageTimingsMs is null) continue;
            foreach (var (stage, ms) in c.StageTimingsMs)
            {
                var cur = stageSums.TryGetValue(stage, out var s) ? s : (Sum: 0m, Count: 0);
                stageSums[stage] = (cur.Sum + ms, cur.Count + 1);
            }
        }

        var avgStages = stageSums.ToDictionary(
            kv => kv.Key,
            kv => Math.Round(kv.Value.Sum / kv.Value.Count, 1),
            StringComparer.OrdinalIgnoreCase);

        var totals = found
            .Where(c => c.TotalLatencyMs.HasValue)
            .Select(c => c.TotalLatencyMs!.Value)
            .OrderBy(v => v)
            .ToList();

        decimal p95Total = 0m;
        if (totals.Count > 0)
        {
            var idx = (int)Math.Ceiling(totals.Count * 0.95) - 1;
            p95Total = Math.Round(totals[Math.Clamp(idx, 0, totals.Count - 1)], 1);
        }

        return (avgCost, totalCost, avgStages, p95Total);
    }

    private sealed record ActualClaimRow(
        string? Decision,
        decimal? PayableAmount,
        decimal? BilledAmount,
        string? PatientName,
        string? AdmissionDate,
        string? DischargeDate,
        string? Diagnosis,
        string? ClaimType = null,
        string? RuleVersion = null,
        int LlmTokensIn = 0,
        int LlmTokensOut = 0,
        Dictionary<string, decimal>? StageTimingsMs = null,
        decimal? TotalLatencyMs = null);
}
