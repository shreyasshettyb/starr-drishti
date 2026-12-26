using System.Text.Json;
using System.Text.Json.Serialization;

namespace StarrDrishti.Application.Contracts;

public sealed record EvalClaimIntakeRequest(
    [property: JsonPropertyName("claim_id")] string ClaimId,
    [property: JsonPropertyName("policy_number")] string PolicyNumber,
    [property: JsonPropertyName("files")] List<string> Files,
    [property: JsonPropertyName("network")] bool? Network = true,
    [property: JsonPropertyName("claim_type")] string ClaimType = "inpatient"
);

public sealed record EvalClaimAcceptedResponse(
    [property: JsonPropertyName("claim_id")] string ClaimId,
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("stage")] string Stage,
    [property: JsonPropertyName("submission_version")] int SubmissionVersion,
    [property: JsonPropertyName("rule_version")] string RuleVersion,
    [property: JsonPropertyName("files_count")] int FilesCount,
    [property: JsonPropertyName("status_url")] string StatusUrl,
    [property: JsonPropertyName("already_queued")] bool AlreadyQueued = false
);

public sealed record EvalClaimFields(
    [property: JsonPropertyName("patient_name")] string? PatientName,
    [property: JsonPropertyName("admission_date")] string? AdmissionDate,
    [property: JsonPropertyName("discharge_date")] string? DischargeDate,
    [property: JsonPropertyName("diagnosis")] string? Diagnosis,
    [property: JsonPropertyName("total_billed")] decimal? TotalBilled
);

public sealed record EvalClaimResult(
    [property: JsonPropertyName("decision")] string? Decision,
    [property: JsonPropertyName("payable_amount")] decimal? PayableAmount,
    [property: JsonPropertyName("fields")] EvalClaimFields Fields,
    [property: JsonPropertyName("fraud_flags")] string[] FraudFlags,
    [property: JsonPropertyName("claim_type")] string ClaimType = "inpatient"
);

public sealed record EvalClaimStatusResponse(
    [property: JsonPropertyName("claim_id")] string ClaimId,
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("policy_number")] string PolicyNumber,
    [property: JsonPropertyName("network")] bool? Network,
    [property: JsonPropertyName("claim_type")] string ClaimType,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("stage")] string Stage,
    [property: JsonPropertyName("submission_version")] int SubmissionVersion,
    [property: JsonPropertyName("rule_version")] string RuleVersion,
    [property: JsonPropertyName("result")] EvalClaimResult? Result,
    [property: JsonPropertyName("decision")] string? Decision,
    [property: JsonPropertyName("billed_amount")] decimal? BilledAmount,
    [property: JsonPropertyName("deducted_amount")] decimal? DeductedAmount,
    [property: JsonPropertyName("payable_amount")] decimal? PayableAmount,
    [property: JsonPropertyName("fraud_flags")] string[] FraudFlags,
    [property: JsonPropertyName("extracted_fields")] JsonElement ExtractedFields,
    [property: JsonPropertyName("error_message")] string? ErrorMessage,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("updated_at")] DateTimeOffset UpdatedAt,
    [property: JsonPropertyName("completed_at")] DateTimeOffset? CompletedAt
);
