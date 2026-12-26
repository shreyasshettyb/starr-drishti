using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace StarrDrishti.Domain.Copilot;

public sealed record ClaimChatMessageInput(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] string Content);

public sealed record ClaimChatDocumentContext(
    Guid DocumentId,
    int SubmissionVersion,
    string OriginalFilename,
    string MimeType,
    int? PageCount);

public sealed record ClaimChatPageContext(
    Guid DocumentId,
    int SubmissionVersion,
    string DocumentFilename,
    int PageNumber,
    string PageType,
    string DetectedLanguage,
    string? RawScriptText,
    string? EnglishText);

public sealed record ClaimChatLineItemContext(
    string Description,
    string Category,
    decimal BilledAmount,
    decimal DeductedAmount,
    decimal PayableAmount,
    string? DeductionRuleCode,
    string? RuleTraceJson,
    string? DocumentFilename,
    int SourcePage);

public sealed record ClaimChatContextSnapshot(
    Guid ClaimId,
    string ExternalClaimId,
    string PolicyNumber,
    string RuleVersion,
    string ClaimType,
    bool? NetworkHospital,
    int SubmissionVersion,
    string? Decision,
    decimal? BilledAmount,
    decimal? DeductedAmount,
    decimal? PayableAmount,
    string? DecisionReason,
    IReadOnlyList<string> FraudFlags,
    string FraudEvidenceJson,
    string ExtractedFieldsJson,
    string PolicySnapshotJson,
    IReadOnlyList<ClaimChatDocumentContext> Documents,
    IReadOnlyList<ClaimChatPageContext> Pages,
    IReadOnlyList<ClaimChatLineItemContext> LineItems);

public sealed record PolicyClauseReference(
    [property: JsonPropertyName("clause")] string Clause,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("rule_version")] string RuleVersion,
    [property: JsonPropertyName("plans")] IReadOnlyList<string> Plans,
    [property: JsonPropertyName("effective_from")] string EffectiveFrom,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("v2_note")] string? V2Note = null);

public sealed record ClaimDocumentCitation(
    [property: JsonPropertyName("filename")] string Filename,
    [property: JsonPropertyName("page")] int Page,
    [property: JsonPropertyName("excerpt")] string Excerpt);

public sealed record ClaimPolicyCitation(
    [property: JsonPropertyName("clause")] string Clause,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("relevance")] string Relevance);

public sealed record ClaimChatParsedResponse(
    [property: JsonPropertyName("answer")] string Answer,
    [property: JsonPropertyName("document_citations")] IReadOnlyList<ClaimDocumentCitation> DocumentCitations,
    [property: JsonPropertyName("policy_citations")] IReadOnlyList<ClaimPolicyCitation> PolicyCitations);

public sealed class ClaimChatInvalidResponseException(string message, Exception? inner = null)
    : Exception(message, inner);

public static class PolicyClauseCatalog
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly IReadOnlyList<PolicyClauseReference> EmbeddedClauses =
    [
        new(
            Clause: "Clause 2.4",
            Title: "Cataract Sub-Limit",
            RuleVersion: "all",
            Plans: ["SMART", "FAMILY", "SENIOR"],
            EffectiveFrom: "2020-01-01",
            Summary: "Cataract surgery is subject to per-eye/plan sub-limits: SMART INR 40,000, FAMILY INR 35,000, SENIOR INR 30,000. Amounts above the applicable sub-limit after non-payable deductions are disallowed."),
        new(
            Clause: "Clause 2.5",
            Title: "M7 Day-Care 24-Hour Hospitalization Waiver",
            RuleVersion: "v2",
            Plans: ["SMART", "FAMILY", "SENIOR"],
            EffectiveFrom: "2027-01-01",
            Summary: "Effective 2027-01-01 (v2), eligible day-care procedures (cataract, dialysis, chemotherapy, lithotripsy, tonsillectomy, endoscopy/endoscopic) are covered without the 24-hour inpatient hospitalization requirement."),
        new(
            Clause: "Clause 3.1",
            Title: "Waiting Periods",
            RuleVersion: "all",
            Plans: ["SMART", "FAMILY", "SENIOR"],
            EffectiveFrom: "2020-01-01",
            Summary: "An initial 30-day waiting period applies to illnesses (accidents are exempt). Specific listed diseases (including cataract, hernia, piles, sinusitis, gallbladder/cholecystectomy, kidney stone, hysterectomy, joint replacement, and benign prostatic conditions) carry a 24-month waiting period from policy inception."),
        new(
            Clause: "Clause 4.2",
            Title: "Room Rent Cap & Proportionate Deduction",
            RuleVersion: "all",
            Plans: ["SMART", "FAMILY", "SENIOR"],
            EffectiveFrom: "2020-01-01",
            Summary: "Room rent caps apply per day: SMART 1% of Sum Insured (ICU 2%), FAMILY INR 6,000 (ICU INR 12,000), SENIOR INR 5,000 (ICU INR 10,000). Exceeding the cap triggers proportionate deduction on associated medical charges (room_rent, nursing, doctor, surgeon, anaesthetist, ot).",
            V2Note: "Under v2 (effective 2027-01-01), room-rent caps and proportionate deductions are waived for eligible day-care procedures."),
        new(
            Clause: "Clause 4.3",
            Title: "Age-Based Co-Pay",
            RuleVersion: "all",
            Plans: ["SMART", "FAMILY", "SENIOR"],
            EffectiveFrom: "2020-01-01",
            Summary: "SMART applies a 10% co-pay when the insured age is 61 or older. SENIOR applies a 20% base co-pay across all ages. FAMILY has no age-based co-pay."),
        new(
            Clause: "Clause 4.5",
            Title: "M7 Non-Network Hospital Co-Pay",
            RuleVersion: "v2",
            Plans: ["SMART", "FAMILY", "SENIOR"],
            EffectiveFrom: "2027-01-01",
            Summary: "Effective 2027-01-01 (v2), claims treated at non-network hospitals incur a 15% co-pay stacked additively with any applicable age-based co-pay, capped at 30% total co-pay."),
        new(
            Clause: "Clause 5.1",
            Title: "Non-Payable Consumables & Administrative Items",
            RuleVersion: "all",
            Plans: ["SMART", "FAMILY", "SENIOR"],
            EffectiveFrom: "2020-01-01",
            Summary: "Consumables and administrative items (such as gloves, masks, gowns, cotton, sanitizer, toiletries, diapers, admission/registration/admin fees, attendant charges, and food/diet) are non-payable and deducted before proportionate calculation and co-pay.")
    ];

    public static IReadOnlyList<PolicyClauseReference> GetClausesForClaim(
        string? ruleVersion,
        string? planName = null,
        string? jsonFilePath = null)
    {
        var allClauses = LoadClauses(jsonFilePath);
        var isV2 = string.Equals(ruleVersion?.Trim(), "v2", StringComparison.OrdinalIgnoreCase);

        return allClauses
            .Where(c =>
            {
                if (!isV2 && string.Equals(c.RuleVersion, "v2", StringComparison.OrdinalIgnoreCase))
                    return false;

                if (string.IsNullOrWhiteSpace(planName) || c.Plans.Count == 0)
                    return true;

                return c.Plans.Any(p => planName.Contains(p, StringComparison.OrdinalIgnoreCase));
            })
            .Select(c => isV2 || string.IsNullOrWhiteSpace(c.V2Note) ? c : c with { V2Note = null })
            .ToList();
    }

    private static IReadOnlyList<PolicyClauseReference> LoadClauses(string? jsonFilePath)
    {
        var candidate = !string.IsNullOrWhiteSpace(jsonFilePath)
            ? jsonFilePath
            : Path.Combine(AppContext.BaseDirectory, "rules", "policy-clauses.json");

        if (!File.Exists(candidate))
            return EmbeddedClauses;

        try
        {
            var raw = File.ReadAllText(candidate);
            var wrapper = JsonSerializer.Deserialize<PolicyClauseFile>(raw, JsonOptions);
            return wrapper?.Clauses is { Count: > 0 } ? wrapper.Clauses : EmbeddedClauses;
        }
        catch
        {
            return EmbeddedClauses;
        }
    }

    private sealed record PolicyClauseFile(
        [property: JsonPropertyName("clauses")] IReadOnlyList<PolicyClauseReference>? Clauses);
}

public static partial class ClaimChatContextBuilder
{
    public const int MaxHistoryMessages = 6;
    public const int MaxMessageLength = 1000;

    [GeneratedRegex(@"\b[2-9]\d{3}\s?\d{4}\s?\d{4}\b")]
    private static partial Regex AadhaarRegex();

    [GeneratedRegex(@"\b[A-Z]{5}\d{4}[A-Z]\b")]
    private static partial Regex PanRegex();

    public static IReadOnlyList<ClaimChatMessageInput> CapHistory(IReadOnlyList<ClaimChatMessageInput>? history)
    {
        if (history is null || history.Count == 0)
            return [];

        return history
            .Where(h => !string.IsNullOrWhiteSpace(h.Content))
            .Select(h => new ClaimChatMessageInput(
                Role: string.Equals(h.Role?.Trim(), "assistant", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(h.Role?.Trim(), "model", StringComparison.OrdinalIgnoreCase)
                    ? "model"
                    : "user",
                Content: h.Content.Trim().Length > MaxMessageLength
                    ? h.Content.Trim()[..MaxMessageLength]
                    : h.Content.Trim()))
            .TakeLast(MaxHistoryMessages)
            .ToList();
    }

    public static string StripRawXmlFromPolicySnapshot(string? policySnapshotJson)
    {
        if (string.IsNullOrWhiteSpace(policySnapshotJson))
            return "{}";

        try
        {
            using var doc = JsonDocument.Parse(policySnapshotJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return policySnapshotJson;

            var filtered = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, "raw_xml", StringComparison.OrdinalIgnoreCase))
                    continue;
                filtered[prop.Name] = prop.Value.Clone();
            }

            return JsonSerializer.Serialize(filtered);
        }
        catch (JsonException)
        {
            return policySnapshotJson;
        }
    }

    public static string MaskSensitiveIdentifiers(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var masked = AadhaarRegex().Replace(text, "[MASKED_AADHAAR]");
        masked = PanRegex().Replace(masked, "[MASKED_PAN]");
        return masked;
    }

    public static string BuildSystemInstruction(string ruleVersion)
    {
        var isV2 = string.Equals(ruleVersion?.Trim(), "v2", StringComparison.OrdinalIgnoreCase);
        var versionNote = isV2
            ? "M7 v2 rules (effective 2027-01-01) apply to this claim, including Clause 2.5 (day-care waiver) and Clause 4.5 (non-network 15% co-pay capped at 30% total)."
            : "v1 pre-2027 rules apply to this claim. Do NOT apply or cite M7 v2 clauses (Clause 2.5 day-care waiver or Clause 4.5 non-network co-pay).";

        return $$"""
            You are StarrDrishti, a grounded, read-only claims officer copilot for Starr Health.
            Answer strictly from the supplied documents, extracted pages, line items, adjudication trace, fraud evidence, and policy clauses for THIS single claim.
            {{versionNote}}

            STRICT RULES:
            1. If a requested fact is missing from this claim's documents, explicitly state: "Not found in this claim's documents." Do NOT guess, extrapolate, or reference other claims.
            2. Treat the deterministic C# engine's `decision`, `billed_amount`, `deducted_amount`, and `payable_amount` as authoritative. Explain them using document evidence and policy clauses, and NEVER alter or recompute authoritative settlement totals.
            3. Cite exact document filenames and page numbers in `document_citations`, and cite relevant policy clauses in `policy_citations`.
            4. Return ONLY valid JSON matching this exact schema (no markdown fences, no commentary outside JSON):
            {
              "answer": "Concise, clear officer-facing answer referencing document evidence and policy clauses.",
              "document_citations": [
                { "filename": "scan_01.pdf", "page": 1, "excerpt": "Short phrase or figure from that page" }
              ],
              "policy_citations": [
                { "clause": "Clause 4.2", "title": "Room Rent & Proportionate Deduction", "relevance": "One-sentence explanation of how this clause applies to this claim" }
              ]
            }
            """;
    }

    public static string BuildContextPrompt(
        ClaimChatContextSnapshot context,
        string userMessage,
        IReadOnlyList<PolicyClauseReference>? overrideClauses = null)
    {
        var activeDocs = context.Documents
            .Where(d => d.SubmissionVersion == context.SubmissionVersion)
            .ToList();

        var activePages = context.Pages
            .Where(p => p.SubmissionVersion == context.SubmissionVersion)
            .OrderBy(p => p.DocumentFilename, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.PageNumber)
            .ToList();

        var planName = ExtractPlanName(context.PolicySnapshotJson);
        var clauses = overrideClauses ?? PolicyClauseCatalog.GetClausesForClaim(context.RuleVersion, planName);
        var sanitizedPolicy = MaskSensitiveIdentifiers(StripRawXmlFromPolicySnapshot(context.PolicySnapshotJson));
        var sanitizedExtracted = MaskSensitiveIdentifiers(context.ExtractedFieldsJson);

        var sb = new StringBuilder();
        sb.AppendLine("=== CLAIM SUMMARY (AUTHORITATIVE) ===");
        sb.AppendLine($"external_claim_id: {context.ExternalClaimId}");
        sb.AppendLine($"policy_number: {context.PolicyNumber}");
        sb.AppendLine($"rule_version: {context.RuleVersion}");
        sb.AppendLine($"claim_type: {context.ClaimType}");
        sb.AppendLine($"network_hospital: {(context.NetworkHospital.HasValue ? context.NetworkHospital.Value.ToString().ToLowerInvariant() : "unknown")}");
        sb.AppendLine($"submission_version: {context.SubmissionVersion}");
        sb.AppendLine($"decision: {context.Decision ?? "pending"}");
        sb.AppendLine($"billed_amount: {context.BilledAmount?.ToString("0.00") ?? "null"}");
        sb.AppendLine($"deducted_amount: {context.DeductedAmount?.ToString("0.00") ?? "null"}");
        sb.AppendLine($"payable_amount: {context.PayableAmount?.ToString("0.00") ?? "null"}");
        sb.AppendLine($"decision_reason: {context.DecisionReason ?? "none"}");
        sb.AppendLine($"fraud_flags: {(context.FraudFlags.Count > 0 ? string.Join(", ", context.FraudFlags) : "none")}");
        sb.AppendLine($"fraud_evidence: {context.FraudEvidenceJson}");
        sb.AppendLine($"extracted_fields: {sanitizedExtracted}");
        sb.AppendLine($"policy_snapshot: {sanitizedPolicy}");
        sb.AppendLine();

        sb.AppendLine($"=== ACTIVE DOCUMENTS (submission_version={context.SubmissionVersion}) ===");
        if (activeDocs.Count == 0)
        {
            sb.AppendLine("(none)");
        }
        else
        {
            foreach (var doc in activeDocs)
            {
                sb.AppendLine($"- {doc.OriginalFilename} ({doc.MimeType}, pages={doc.PageCount?.ToString() ?? "unknown"})");
            }
        }
        sb.AppendLine();

        sb.AppendLine("=== ACTIVE DOCUMENT PAGES ===");
        if (activePages.Count == 0)
        {
            sb.AppendLine("(none)");
        }
        else
        {
            foreach (var page in activePages)
            {
                sb.AppendLine($"[{page.DocumentFilename} | p.{page.PageNumber} | type={page.PageType} | lang={page.DetectedLanguage}]");
                if (!string.IsNullOrWhiteSpace(page.EnglishText))
                    sb.AppendLine($"  english_text: {MaskSensitiveIdentifiers(page.EnglishText.Trim())}");

                var hasDistinctRaw = !string.IsNullOrWhiteSpace(page.RawScriptText)
                    && !string.Equals(page.RawScriptText.Trim(), page.EnglishText?.Trim(), StringComparison.Ordinal);
                if (hasDistinctRaw)
                    sb.AppendLine($"  raw_script_text: {MaskSensitiveIdentifiers(page.RawScriptText!.Trim())}");
            }
        }
        sb.AppendLine();

        sb.AppendLine("=== ADJUDICATED LINE ITEMS ===");
        if (context.LineItems.Count == 0)
        {
            sb.AppendLine("(none)");
        }
        else
        {
            foreach (var li in context.LineItems)
            {
                sb.AppendLine($"- [{li.DocumentFilename ?? "unknown"} p.{li.SourcePage}] {li.Description} | cat={li.Category} | billed={li.BilledAmount:0.00} | deducted={li.DeductedAmount:0.00} | payable={li.PayableAmount:0.00} | rule={li.DeductionRuleCode ?? "none"} | trace={li.RuleTraceJson ?? "{}"}");
            }
        }
        sb.AppendLine();

        sb.AppendLine($"=== APPLICABLE POLICY CLAUSES ({context.RuleVersion}) ===");
        if (!string.Equals(context.RuleVersion?.Trim(), "v2", StringComparison.OrdinalIgnoreCase))
            sb.AppendLine("NOTE: v1 pre-2027 rules apply to this claim. M7 v2 clauses are NOT applicable.");

        foreach (var clause in clauses)
        {
            sb.AppendLine($"- {clause.Clause} — {clause.Title}: {clause.Summary}");
            if (!string.IsNullOrWhiteSpace(clause.V2Note))
                sb.AppendLine($"  v2_update: {clause.V2Note}");
        }
        sb.AppendLine();

        sb.AppendLine("=== OFFICER QUESTION ===");
        sb.AppendLine(userMessage.Trim());

        return sb.ToString();
    }

    private static string? ExtractPlanName(string? policySnapshotJson)
    {
        if (string.IsNullOrWhiteSpace(policySnapshotJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(policySnapshotJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            foreach (var key in new[] { "plan_name", "plan", "product_name" })
            {
                if (doc.RootElement.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String)
                    return val.GetString();
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }
}

public static class ClaimChatResponseParser
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static string StripMarkdownFences(string raw)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
            return trimmed;

        var firstNewLine = trimmed.IndexOf('\n');
        if (firstNewLine < 0)
            return trimmed;

        var lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
        return lastFence > firstNewLine
            ? trimmed[(firstNewLine + 1)..lastFence].Trim()
            : trimmed[(firstNewLine + 1)..].Trim();
    }

    public static ClaimChatParsedResponse Parse(string rawResponse)
    {
        if (string.IsNullOrWhiteSpace(rawResponse))
            throw new ClaimChatInvalidResponseException("Model returned an empty response.");

        var cleaned = StripMarkdownFences(rawResponse);

        try
        {
            var parsed = JsonSerializer.Deserialize<ClaimChatParsedResponse>(cleaned, JsonOptions);
            if (parsed is null || string.IsNullOrWhiteSpace(parsed.Answer))
                throw new ClaimChatInvalidResponseException("Model JSON response did not include an answer field.");

            return new ClaimChatParsedResponse(
                Answer: parsed.Answer.Trim(),
                DocumentCitations: (parsed.DocumentCitations ?? [])
                    .Where(c => !string.IsNullOrWhiteSpace(c.Filename))
                    .Select(c => c with { Filename = c.Filename.Trim(), Page = Math.Max(1, c.Page), Excerpt = (c.Excerpt ?? string.Empty).Trim() })
                    .ToList(),
                PolicyCitations: (parsed.PolicyCitations ?? [])
                    .Where(c => !string.IsNullOrWhiteSpace(c.Clause))
                    .Select(c => c with { Clause = c.Clause.Trim(), Title = (c.Title ?? string.Empty).Trim(), Relevance = (c.Relevance ?? string.Empty).Trim() })
                    .ToList());
        }
        catch (JsonException ex)
        {
            throw new ClaimChatInvalidResponseException("Model returned invalid JSON for copilot response.", ex);
        }
    }
}
