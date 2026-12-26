using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Npgsql;
using StarrDrishti.Application.Interfaces;
using StarrDrishti.Domain.Copilot;

namespace StarrDrishti.Infrastructure.Ai;

public sealed record ClaimChatReply(
    [property: JsonPropertyName("answer")] string Answer,
    [property: JsonPropertyName("document_citations")] IReadOnlyList<ClaimDocumentCitation> DocumentCitations,
    [property: JsonPropertyName("policy_citations")] IReadOnlyList<ClaimPolicyCitation> PolicyCitations,
    [property: JsonPropertyName("tokens_in")] int TokensIn,
    [property: JsonPropertyName("tokens_out")] int TokensOut,
    [property: JsonPropertyName("estimated_cost_inr")] decimal EstimatedCostInr,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("rule_version")] string RuleVersion);

public sealed class ClaimChatService(
    NpgsqlDataSource dataSource,
    IDocumentIntelligenceProvider llmProvider,
    IConfiguration configuration)
{
    public async Task<ClaimChatReply> AskAsync(
        Guid claimId,
        string message,
        IReadOnlyList<ClaimChatMessageInput>? history,
        Guid? actorUserId,
        string actorLabel,
        CancellationToken ct = default)
    {
        var context = await LoadClaimContextAsync(claimId, ct)
            ?? throw new KeyNotFoundException($"Claim '{claimId}' not found.");

        var cappedHistory = ClaimChatContextBuilder.CapHistory(history)
            .Select(h => new ClaimChatTurn(h.Role, h.Content))
            .ToList();

        var systemInstruction = ClaimChatContextBuilder.BuildSystemInstruction(context.RuleVersion);
        var contextPrompt = ClaimChatContextBuilder.BuildContextPrompt(context, message);

        var completion = await llmProvider.ChatWithClaimAsync(
            new ClaimChatCompletionRequest(systemInstruction, contextPrompt, cappedHistory),
            ct);

        var parsed = ClaimChatResponseParser.Parse(completion.RawJson);
        var estimatedCostInr = ComputeEstimatedCostInr(completion.TokensIn, completion.TokensOut);

        await WriteAuditEventAsync(
            claimId,
            actorUserId,
            actorLabel,
            context.RuleVersion,
            completion.TokensIn,
            completion.TokensOut,
            parsed.DocumentCitations.Count + parsed.PolicyCitations.Count,
            ct);

        return new ClaimChatReply(
            Answer: parsed.Answer,
            DocumentCitations: parsed.DocumentCitations,
            PolicyCitations: parsed.PolicyCitations,
            TokensIn: completion.TokensIn,
            TokensOut: completion.TokensOut,
            EstimatedCostInr: estimatedCostInr,
            Model: completion.ModelName,
            RuleVersion: context.RuleVersion);
    }

    private decimal ComputeEstimatedCostInr(int tokensIn, int tokensOut)
    {
        var inCostPer1MUsd = decimal.TryParse(configuration["LLM_INPUT_COST_PER_1M_USD"], out var ic) && ic >= 0m ? ic : 0.10m;
        var outCostPer1MUsd = decimal.TryParse(configuration["LLM_OUTPUT_COST_PER_1M_USD"], out var oc) && oc >= 0m ? oc : 0.40m;
        var usdToInrRate = decimal.TryParse(configuration["USD_TO_INR_RATE"], out var fx) && fx > 0m ? fx : 92.86m;

        var costUsd = (tokensIn / 1_000_000m) * inCostPer1MUsd + (tokensOut / 1_000_000m) * outCostPer1MUsd;
        return Math.Round(costUsd * usdToInrRate, 4);
    }

    private async Task<ClaimChatContextSnapshot?> LoadClaimContextAsync(Guid claimId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);

        string externalClaimId;
        string policyNumber;
        string ruleVersion;
        string claimType;
        bool? networkHospital;
        int submissionVersion;
        string? decision;
        decimal? billedAmount;
        decimal? deductedAmount;
        decimal? payableAmount;
        string? decisionReason;
        string[] fraudFlags;
        string fraudEvidenceJson;
        string extractedFieldsJson;
        string policySnapshotJson;

        await using (var cmd = new NpgsqlCommand("""
            SELECT
                external_claim_id,
                policy_number,
                rule_version,
                claim_type,
                network_hospital,
                submission_version,
                decision,
                billed_amount,
                deducted_amount,
                payable_amount,
                decision_reason,
                fraud_flags,
                fraud_evidence::text,
                extracted_fields::text,
                policy_snapshot::text
            FROM claims
            WHERE id = @id;
            """, conn))
        {
            cmd.Parameters.AddWithValue("id", claimId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct))
                return null;

            externalClaimId = r.GetString(0);
            policyNumber = r.GetString(1);
            ruleVersion = r.GetString(2);
            claimType = r.IsDBNull(3) ? "inpatient" : r.GetString(3);
            networkHospital = r.IsDBNull(4) ? null : r.GetBoolean(4);
            submissionVersion = r.GetInt32(5);
            decision = r.IsDBNull(6) ? null : r.GetString(6);
            billedAmount = r.IsDBNull(7) ? null : r.GetDecimal(7);
            deductedAmount = r.IsDBNull(8) ? null : r.GetDecimal(8);
            payableAmount = r.IsDBNull(9) ? null : r.GetDecimal(9);
            decisionReason = r.IsDBNull(10) ? null : r.GetString(10);
            fraudFlags = r.IsDBNull(11) ? [] : r.GetFieldValue<string[]>(11);
            fraudEvidenceJson = r.IsDBNull(12) ? "[]" : r.GetString(12);
            extractedFieldsJson = r.IsDBNull(13) ? "{}" : r.GetString(13);
            policySnapshotJson = r.IsDBNull(14) ? "{}" : r.GetString(14);
        }

        var documents = new List<ClaimChatDocumentContext>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT id, submission_version, original_filename, mime_type, page_count
            FROM claim_documents
            WHERE claim_id = @id AND submission_version = @submissionVersion
            ORDER BY created_at ASC;
            """, conn))
        {
            cmd.Parameters.AddWithValue("id", claimId);
            cmd.Parameters.AddWithValue("submissionVersion", submissionVersion);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                documents.Add(new ClaimChatDocumentContext(
                    DocumentId: r.GetGuid(0),
                    SubmissionVersion: r.GetInt32(1),
                    OriginalFilename: r.GetString(2),
                    MimeType: r.GetString(3),
                    PageCount: r.IsDBNull(4) ? null : r.GetInt32(4)));
            }
        }

        var pages = new List<ClaimChatPageContext>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT p.document_id, d.submission_version, d.original_filename, p.page_number, p.page_type, p.detected_language, p.raw_script_text, p.english_text
            FROM claim_pages p
            INNER JOIN claim_documents d ON d.id = p.document_id AND d.claim_id = p.claim_id
            WHERE p.claim_id = @id AND d.submission_version = @submissionVersion
            ORDER BY d.original_filename ASC, p.page_number ASC;
            """, conn))
        {
            cmd.Parameters.AddWithValue("id", claimId);
            cmd.Parameters.AddWithValue("submissionVersion", submissionVersion);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                pages.Add(new ClaimChatPageContext(
                    DocumentId: r.GetGuid(0),
                    SubmissionVersion: r.GetInt32(1),
                    DocumentFilename: r.GetString(2),
                    PageNumber: r.GetInt32(3),
                    PageType: r.GetString(4),
                    DetectedLanguage: r.GetString(5),
                    RawScriptText: r.IsDBNull(6) ? null : r.GetString(6),
                    EnglishText: r.IsDBNull(7) ? null : r.GetString(7)));
            }
        }

        var lineItems = new List<ClaimChatLineItemContext>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT li.description, li.charge_category, li.billed_amount, li.deducted_amount, li.payable_amount,
                   li.deduction_rule_code, li.rule_trace_json::text, d.original_filename, li.source_page
            FROM claim_line_items li
            LEFT JOIN claim_documents d ON d.id = li.document_id AND d.claim_id = li.claim_id
            WHERE li.claim_id = @id
            ORDER BY li.source_page ASC, li.id ASC;
            """, conn))
        {
            cmd.Parameters.AddWithValue("id", claimId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                lineItems.Add(new ClaimChatLineItemContext(
                    Description: r.GetString(0),
                    Category: r.GetString(1),
                    BilledAmount: r.GetDecimal(2),
                    DeductedAmount: r.GetDecimal(3),
                    PayableAmount: r.GetDecimal(4),
                    DeductionRuleCode: r.IsDBNull(5) ? null : r.GetString(5),
                    RuleTraceJson: r.IsDBNull(6) ? "{}" : r.GetString(6),
                    DocumentFilename: r.IsDBNull(7) ? null : r.GetString(7),
                    SourcePage: r.GetInt32(8)));
            }
        }

        return new ClaimChatContextSnapshot(
            ClaimId: claimId,
            ExternalClaimId: externalClaimId,
            PolicyNumber: policyNumber,
            RuleVersion: ruleVersion,
            ClaimType: claimType,
            NetworkHospital: networkHospital,
            SubmissionVersion: submissionVersion,
            Decision: decision,
            BilledAmount: billedAmount,
            DeductedAmount: deductedAmount,
            PayableAmount: payableAmount,
            DecisionReason: decisionReason,
            FraudFlags: fraudFlags,
            FraudEvidenceJson: fraudEvidenceJson,
            ExtractedFieldsJson: extractedFieldsJson,
            PolicySnapshotJson: policySnapshotJson,
            Documents: documents,
            Pages: pages,
            LineItems: lineItems);
    }

    private async Task WriteAuditEventAsync(
        Guid claimId,
        Guid? actorUserId,
        string actorLabel,
        string ruleVersion,
        int tokensIn,
        int tokensOut,
        int citationCount,
        CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            claim_id = claimId,
            actor_user_id = actorUserId,
            rule_version = ruleVersion,
            tokens_in = tokensIn,
            tokens_out = tokensOut,
            citation_count = citationCount
        });

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO audit_events (claim_id, actor_type, actor_user_id, actor_label, event_type, payload_json)
            VALUES (@id, 'user', @userId, @actorLabel, 'officer_chat_queried', @payload::jsonb);
            """, conn);
        cmd.Parameters.AddWithValue("id", claimId);
        cmd.Parameters.AddWithValue("userId", (object?)actorUserId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("actorLabel", actorLabel);
        cmd.Parameters.AddWithValue("payload", payload);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
