using System.Text.Json.Serialization;

namespace StarrDrishti.Application.Interfaces;

public sealed record ClaimDocumentInput(
    Guid DocumentId,
    string OriginalFilename,
    string MimeType,
    string StoragePath,
    string FileSha256,
    long FileSizeBytes);

public sealed record ExtractedLineItem(
    [property: JsonPropertyName("document_filename")] string DocumentFilename,
    [property: JsonPropertyName("source_page")] int SourcePage,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("charge_category")] string ChargeCategory,
    [property: JsonPropertyName("billed_amount")] decimal BilledAmount,
    [property: JsonPropertyName("is_non_payable")] bool IsNonPayable = false,
    [property: JsonPropertyName("bill_key")] string? BillKey = null,
    [property: JsonPropertyName("confidence")] decimal? Confidence = null);

public sealed record ExtractedPageResult(
    [property: JsonPropertyName("page_number")] int PageNumber,
    [property: JsonPropertyName("page_type")] string PageType = "other",
    [property: JsonPropertyName("detected_language")] string DetectedLanguage = "en",
    [property: JsonPropertyName("is_handwritten")] bool IsHandwritten = false,
    [property: JsonPropertyName("confidence")] decimal? Confidence = null,
    [property: JsonPropertyName("raw_script_text")] string? RawScriptText = null,
    [property: JsonPropertyName("english_text")] string? EnglishText = null);

public sealed record ExtractedDocumentResult(
    [property: JsonPropertyName("document_filename")] string DocumentFilename,
    [property: JsonPropertyName("document_type")] string? DocumentType = null,
    [property: JsonPropertyName("admission_date")] string? AdmissionDate = null,
    [property: JsonPropertyName("discharge_date")] string? DischargeDate = null,
    [property: JsonPropertyName("patient_name")] string? PatientName = null,
    [property: JsonPropertyName("patient_age")] int? PatientAge = null,
    [property: JsonPropertyName("bill_number")] string? BillNumber = null,
    [property: JsonPropertyName("hospital_name")] string? HospitalName = null,
    [property: JsonPropertyName("printed_bill_total")] decimal? PrintedBillTotal = null,
    [property: JsonPropertyName("primary_diagnosis")] string? PrimaryDiagnosis = null,
    [property: JsonPropertyName("pages")] IReadOnlyList<ExtractedPageResult>? Pages = null,
    [property: JsonPropertyName("line_items")] IReadOnlyList<ExtractedLineItem>? LineItems = null);

public sealed record ClaimExtractionResult(
    [property: JsonPropertyName("patient_name")] string? PatientName = null,
    [property: JsonPropertyName("patient_age")] int? PatientAge = null,
    [property: JsonPropertyName("admission_date")] string? AdmissionDate = null,
    [property: JsonPropertyName("discharge_date")] string? DischargeDate = null,
    [property: JsonPropertyName("hospital_name")] string? HospitalName = null,
    [property: JsonPropertyName("bill_number")] string? BillNumber = null,
    [property: JsonPropertyName("printed_bill_total")] decimal? PrintedBillTotal = null,
    [property: JsonPropertyName("primary_diagnosis")] string? PrimaryDiagnosis = null,
    [property: JsonPropertyName("room_category")] string? RoomCategory = null,
    [property: JsonPropertyName("length_of_stay_days")] int? LengthOfStayDays = null,
    [property: JsonPropertyName("has_discharge_summary")] bool HasDischargeSummary = false,
    [property: JsonPropertyName("has_handwritten_pages")] bool HasHandwrittenPages = false,
    [property: JsonPropertyName("has_hindi_pages")] bool HasHindiPages = false,
    [property: JsonPropertyName("documents")] IReadOnlyList<ExtractedDocumentResult>? Documents = null,
    [property: JsonPropertyName("line_items")] IReadOnlyList<ExtractedLineItem>? LineItems = null,
    [property: JsonPropertyName("model_name")] string? ModelName = null,
    [property: JsonPropertyName("prompt_version")] string? PromptVersion = null,
    [property: JsonPropertyName("tokens_in")] int TokensIn = 0,
    [property: JsonPropertyName("tokens_out")] int TokensOut = 0,
    [property: JsonPropertyName("cache_hit")] bool CacheHit = false);

public sealed record ClaimChatTurn(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] string Content);

public sealed record ClaimChatCompletionRequest(
    string SystemInstruction,
    string ContextPrompt,
    IReadOnlyList<ClaimChatTurn> History);

public sealed record ClaimChatCompletionResult(
    string RawJson,
    int TokensIn,
    int TokensOut,
    string ModelName);

public interface IDocumentIntelligenceProvider
{
    Task<ClaimExtractionResult> ExtractClaimAsync(
        Guid claimId,
        IReadOnlyList<ClaimDocumentInput> documents,
        CancellationToken ct = default);

    Task<ClaimChatCompletionResult> ChatWithClaimAsync(
        ClaimChatCompletionRequest request,
        CancellationToken ct = default);
}
