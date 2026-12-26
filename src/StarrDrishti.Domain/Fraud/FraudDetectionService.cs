namespace StarrDrishti.Domain.Fraud;

public sealed record FraudDocumentInput(
    string DocumentFilename,
    DateOnly? AdmissionDate,
    DateOnly? DischargeDate,
    string? PatientName,
    int? PatientAge,
    string? BillNumber,
    decimal? PrintedBillTotal,
    IReadOnlyList<decimal>? LineItemAmounts = null);

public sealed record DuplicateFingerprintMatch(
    string FingerprintType,
    string FingerprintHash,
    Guid MatchedClaimId,
    string? MatchedExternalClaimId = null);

public sealed record FraudEvidence(
    string Signal,
    string Clause,
    string Message,
    Dictionary<string, object?> Details);

public sealed record FraudEvaluationInput(
    string? ExtractedPatientName,
    int? ExtractedPatientAge,
    DateOnly? MergedAdmissionDate,
    DateOnly? MergedDischargeDate,
    decimal? ClaimPrintedBillTotal,
    decimal ClaimLineItemsSum,
    string? PolicyPatientName,
    int? PolicyPatientAge,
    IReadOnlyList<FraudDocumentInput> Documents,
    IReadOnlyList<DuplicateFingerprintMatch>? CrossClaimMatches = null,
    decimal TotalMismatchTolerance = 10m,
    int AgeMismatchTolerance = 2);

public sealed record FraudEvaluationResult(
    IReadOnlyList<string> Flags,
    IReadOnlyList<FraudEvidence> Evidence,
    IReadOnlyList<string> Reasons);

public sealed class FraudDetectionService
{
    private const string FraudClause = "7.4";

    private static readonly string[] NameTitles = ["mr.", "mr", "mrs.", "mrs", "ms.", "ms", "dr.", "dr", "shri", "smt.", "smt"];

    public FraudEvaluationResult Evaluate(FraudEvaluationInput input)
    {
        var flags = new List<string>();
        var evidence = new List<FraudEvidence>();
        var reasons = new List<string>();

        // 1. impossible_dates — check PER-DOCUMENT first, then merged claim dates
        var impossibleDocFound = false;
        foreach (var doc in input.Documents)
        {
            if (doc.AdmissionDate.HasValue && doc.DischargeDate.HasValue &&
                doc.DischargeDate.Value < doc.AdmissionDate.Value)
            {
                impossibleDocFound = true;
                evidence.Add(new FraudEvidence(
                    Signal: "impossible_dates",
                    Clause: FraudClause,
                    Message: $"Discharge date {doc.DischargeDate:yyyy-MM-dd} before admission date {doc.AdmissionDate:yyyy-MM-dd} on document '{doc.DocumentFilename}'",
                    Details: new Dictionary<string, object?>
                    {
                        ["document_filename"] = doc.DocumentFilename,
                        ["admission_date"] = doc.AdmissionDate.Value.ToString("yyyy-MM-dd"),
                        ["discharge_date"] = doc.DischargeDate.Value.ToString("yyyy-MM-dd")
                    }));
            }
        }

        if (!impossibleDocFound &&
            input.MergedAdmissionDate.HasValue && input.MergedDischargeDate.HasValue &&
            input.MergedDischargeDate.Value < input.MergedAdmissionDate.Value)
        {
            impossibleDocFound = true;
            evidence.Add(new FraudEvidence(
                Signal: "impossible_dates",
                Clause: FraudClause,
                Message: $"Discharge date {input.MergedDischargeDate:yyyy-MM-dd} before admission date {input.MergedAdmissionDate:yyyy-MM-dd}",
                Details: new Dictionary<string, object?>
                {
                    ["admission_date"] = input.MergedAdmissionDate.Value.ToString("yyyy-MM-dd"),
                    ["discharge_date"] = input.MergedDischargeDate.Value.ToString("yyyy-MM-dd")
                }));
        }

        if (impossibleDocFound)
        {
            flags.Add("impossible_dates");
            reasons.Add($"Discharge date before admission date on documents (clause {FraudClause})");
        }

        // 2. total_mismatch — deduplicate repeated bills within the same claim, then compare
        // per-document line-item sums against each document's own printed_bill_total.
        var mismatchFound = false;
        var checkedAnyDoc = false;
        var seenBillNumbers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var doc in input.Documents)
        {
            var normBill = NormalizeBillNumber(doc.BillNumber);
            if (!string.IsNullOrEmpty(normBill) && !seenBillNumbers.Add(normBill))
                continue;

            if (doc.PrintedBillTotal.HasValue && doc.LineItemAmounts is { Count: > 0 })
            {
                checkedAnyDoc = true;
                var docSum = doc.LineItemAmounts.Sum();
                var diff = Math.Abs(docSum - doc.PrintedBillTotal.Value);
                if (diff > input.TotalMismatchTolerance)
                {
                    mismatchFound = true;
                    evidence.Add(new FraudEvidence(
                        Signal: "total_mismatch",
                        Clause: FraudClause,
                        Message: $"Document '{doc.DocumentFilename}' line items sum ({docSum:0.##}) differs from printed total ({doc.PrintedBillTotal.Value:0.##})",
                        Details: new Dictionary<string, object?>
                        {
                            ["document_filename"] = doc.DocumentFilename,
                            ["bill_number"] = doc.BillNumber,
                            ["line_items_sum"] = docSum,
                            ["printed_bill_total"] = doc.PrintedBillTotal.Value,
                            ["difference"] = diff
                        }));
                }
            }
        }

        if (!mismatchFound && !checkedAnyDoc && input.ClaimPrintedBillTotal.HasValue)
        {
            var diff = Math.Abs(input.ClaimLineItemsSum - input.ClaimPrintedBillTotal.Value);
            if (diff > input.TotalMismatchTolerance)
            {
                mismatchFound = true;
                evidence.Add(new FraudEvidence(
                    Signal: "total_mismatch",
                    Clause: FraudClause,
                    Message: $"Claim line items sum ({input.ClaimLineItemsSum:0.##}) differs from printed bill total ({input.ClaimPrintedBillTotal.Value:0.##})",
                    Details: new Dictionary<string, object?>
                    {
                        ["line_items_sum"] = input.ClaimLineItemsSum,
                        ["printed_bill_total"] = input.ClaimPrintedBillTotal.Value,
                        ["difference"] = diff
                    }));
            }
        }

        if (mismatchFound)
        {
            flags.Add("total_mismatch");
            reasons.Add($"Bill total does not match its line items (clause {FraudClause})");
        }

        // 3. name_age_mismatch — extracted docs vs SOAP GetPolicy snapshot
        var nameAgeMismatch = false;
        var normPolicyName = NormalizePersonName(input.PolicyPatientName);

        void CheckPerson(string source, string? extractedName, int? extractedAge)
        {
            var normExtracted = NormalizePersonName(extractedName);
            if (!string.IsNullOrEmpty(normPolicyName) && !string.IsNullOrEmpty(normExtracted) &&
                !string.Equals(normPolicyName, normExtracted, StringComparison.Ordinal))
            {
                nameAgeMismatch = true;
                evidence.Add(new FraudEvidence(
                    Signal: "name_age_mismatch",
                    Clause: FraudClause,
                    Message: $"Patient name mismatch on {source}: extracted '{extractedName}' vs policy '{input.PolicyPatientName}'",
                    Details: new Dictionary<string, object?>
                    {
                        ["source"] = source,
                        ["extracted_name"] = extractedName,
                        ["policy_name"] = input.PolicyPatientName
                    }));
            }

            if (input.PolicyPatientAge.HasValue && extractedAge.HasValue &&
                Math.Abs(extractedAge.Value - input.PolicyPatientAge.Value) > input.AgeMismatchTolerance)
            {
                nameAgeMismatch = true;
                evidence.Add(new FraudEvidence(
                    Signal: "name_age_mismatch",
                    Clause: FraudClause,
                    Message: $"Patient age mismatch on {source}: extracted {extractedAge.Value} vs policy {input.PolicyPatientAge.Value}",
                    Details: new Dictionary<string, object?>
                    {
                        ["source"] = source,
                        ["extracted_age"] = extractedAge.Value,
                        ["policy_age"] = input.PolicyPatientAge.Value
                    }));
            }
        }

        CheckPerson("claim", input.ExtractedPatientName, input.ExtractedPatientAge);
        foreach (var doc in input.Documents)
        {
            if (!string.IsNullOrWhiteSpace(doc.PatientName) || doc.PatientAge.HasValue)
                CheckPerson($"document '{doc.DocumentFilename}'", doc.PatientName, doc.PatientAge);
        }

        if (nameAgeMismatch)
        {
            flags.Add("name_age_mismatch");
            reasons.Add($"Patient name or age does not match policy record (clause {FraudClause})");
        }

        // 4. duplicate_bill — cross-claim lookup via fraud_fingerprints on normalized bill_number / file_sha256
        if (input.CrossClaimMatches is { Count: > 0 })
        {
            flags.Add("duplicate_bill");
            foreach (var match in input.CrossClaimMatches)
            {
                evidence.Add(new FraudEvidence(
                    Signal: "duplicate_bill",
                    Clause: FraudClause,
                    Message: $"Duplicate {match.FingerprintType} detected matching prior claim {match.MatchedExternalClaimId ?? match.MatchedClaimId.ToString()}",
                    Details: new Dictionary<string, object?>
                    {
                        ["fingerprint_type"] = match.FingerprintType,
                        ["fingerprint_hash"] = match.FingerprintHash,
                        ["matched_claim_id"] = match.MatchedClaimId,
                        ["matched_external_claim_id"] = match.MatchedExternalClaimId
                    }));
            }

            reasons.Add($"Duplicate bill or document detected across claims (clause {FraudClause})");
        }

        return new FraudEvaluationResult(flags, evidence, reasons);
    }

    public static string NormalizeBillNumber(string? billNumber)
    {
        if (string.IsNullOrWhiteSpace(billNumber))
            return string.Empty;

        var chars = billNumber.Trim().ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray();
        return new string(chars);
    }

    public static string NormalizePersonName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;

        var tokens = name
            .Trim()
            .ToLowerInvariant()
            .Split([' ', '\t', ',', '.'], StringSplitOptions.RemoveEmptyEntries)
            .Where(t => !NameTitles.Contains(t))
            .ToArray();

        return string.Join(' ', tokens);
    }
}
