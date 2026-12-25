using System.Text.Json.Serialization;

namespace StarrDrishti.Application.Interfaces;

public sealed record PolicyMemberSnapshot(
    [property: JsonPropertyName("policy_number")] string PolicyNumber,
    [property: JsonPropertyName("plan")] string? Plan,
    [property: JsonPropertyName("age")] int? Age,
    [property: JsonPropertyName("sum_insured")] decimal? SumInsured,
    [property: JsonPropertyName("policy_start_date")] DateOnly? PolicyStartDate,
    [property: JsonPropertyName("patient_name")] string? PatientName,
    [property: JsonPropertyName("raw_xml")] string RawXml);

public sealed record SoapDecisionRequest(
    string ClaimId,
    string PolicyNumber,
    string Decision,
    decimal ApprovedAmount,
    decimal DeductedAmount,
    string RequestId,
    string? Remarks = null);

public sealed record SoapDecisionResult(
    bool Success,
    string? CoreReferenceId,
    string? CoreStatusRaw,
    string? ErrorMessage,
    int LatencyMs);

public sealed record SoapStatusResult(
    string ClaimId,
    string? CoreReferenceId,
    string? CoreStatusRaw,
    string RawXml,
    int LatencyMs);

public interface ISoapCoreClient
{
    Task<PolicyMemberSnapshot> GetPolicyAsync(string policyNumber, CancellationToken ct = default);
    Task<SoapDecisionResult> SubmitClaimDecisionAsync(SoapDecisionRequest request, CancellationToken ct = default);
    Task<SoapStatusResult> GetClaimStatusAsync(string claimId, CancellationToken ct = default);
}
