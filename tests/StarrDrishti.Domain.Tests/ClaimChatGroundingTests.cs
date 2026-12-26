using StarrDrishti.Domain.Copilot;
using Xunit;

namespace StarrDrishti.Domain.Tests;

public sealed class ClaimChatGroundingTests
{
    private static ClaimChatContextSnapshot BuildSnapshot(string ruleVersion)
    {
        var claimId = Guid.NewGuid();
        var oldDocId = Guid.NewGuid();
        var activeDocId = Guid.NewGuid();

        return new ClaimChatContextSnapshot(
            ClaimId: claimId,
            ExternalClaimId: "CLM-TEST-001",
            PolicyNumber: "STH2400074",
            RuleVersion: ruleVersion,
            ClaimType: "daycare",
            NetworkHospital: false,
            SubmissionVersion: 2,
            Decision: "partial",
            BilledAmount: 50000m,
            DeductedAmount: 10000m,
            PayableAmount: 40000m,
            DecisionReason: "Cataract sub-limit applied.",
            FraudFlags: [],
            FraudEvidenceJson: "[]",
            ExtractedFieldsJson: """{"patient_name":"Asha Rao","bill_number":"B-100"}""",
            PolicySnapshotJson: """{"plan_name":"SMART","sum_insured":500000,"raw_xml":"<soap:Envelope>HUGE</soap:Envelope>"}""",
            Documents:
            [
                new ClaimChatDocumentContext(oldDocId, 1, "stale_v1.pdf", "application/pdf", 2),
                new ClaimChatDocumentContext(activeDocId, 2, "active_bill.pdf", "application/pdf", 1)
            ],
            Pages:
            [
                new ClaimChatPageContext(oldDocId, 1, "stale_v1.pdf", 1, "bill", "en", null, "STALE_PAGE_TEXT"),
                new ClaimChatPageContext(activeDocId, 2, "active_bill.pdf", 1, "bill", "hi", "अस्पताल बिल", "Hospital Bill"),
                new ClaimChatPageContext(activeDocId, 2, "active_bill.pdf", 2, "discharge", "en", "Same English", "Same English")
            ],
            LineItems:
            [
                new ClaimChatLineItemContext("Cataract surgery", "ot", 50000m, 10000m, 40000m, "CATARACT_CAP", """{"cap":40000}""", "active_bill.pdf", 1)
            ]);
    }

    [Fact]
    public void BuildContextPrompt_IncludesOnlyActiveSubmissionVersionAndStripsRawXml()
    {
        var snapshot = BuildSnapshot("v1");
        var prompt = ClaimChatContextBuilder.BuildContextPrompt(snapshot, "Explain the deduction.");

        Assert.Contains("active_bill.pdf", prompt);
        Assert.Contains("Hospital Bill", prompt);
        Assert.Contains("raw_script_text: अस्पताल बिल", prompt);
        Assert.DoesNotContain("stale_v1.pdf", prompt);
        Assert.DoesNotContain("STALE_PAGE_TEXT", prompt);
        Assert.DoesNotContain("raw_xml", prompt);
        Assert.DoesNotContain("<soap:Envelope>", prompt);
        Assert.DoesNotContain("raw_script_text: Same English", prompt);
    }

    [Fact]
    public void PolicyClauseRouting_ExcludesM7ClausesForV1_AndIncludesForV2()
    {
        var v1Clauses = PolicyClauseCatalog.GetClausesForClaim("v1", "SMART");
        Assert.DoesNotContain(v1Clauses, c => c.Clause == "Clause 2.5");
        Assert.DoesNotContain(v1Clauses, c => c.Clause == "Clause 4.5");
        Assert.Contains(v1Clauses, c => c.Clause == "Clause 4.2" && c.V2Note is null);

        var v2Clauses = PolicyClauseCatalog.GetClausesForClaim("v2", "SMART");
        Assert.Contains(v2Clauses, c => c.Clause == "Clause 2.5");
        Assert.Contains(v2Clauses, c => c.Clause == "Clause 4.5");
        Assert.Contains(v2Clauses, c => c.Clause == "Clause 4.2" && c.V2Note is not null);

        var v1Prompt = ClaimChatContextBuilder.BuildContextPrompt(BuildSnapshot("v1"), "Why?");
        Assert.Contains("v1 pre-2027 rules apply", v1Prompt);
        Assert.DoesNotContain("Clause 4.5", v1Prompt);

        var v2Prompt = ClaimChatContextBuilder.BuildContextPrompt(BuildSnapshot("v2"), "Why?");
        Assert.Contains("Clause 4.5", v2Prompt);
        Assert.Contains("Clause 2.5", v2Prompt);
    }

    [Fact]
    public void CapHistory_LimitsToLastSixMessages()
    {
        var history = Enumerable.Range(1, 10)
            .Select(i => new ClaimChatMessageInput(i % 2 == 0 ? "assistant" : "user", $"msg-{i}"))
            .ToList();

        var capped = ClaimChatContextBuilder.CapHistory(history);

        Assert.Equal(6, capped.Count);
        Assert.Equal("msg-5", capped[0].Content);
        Assert.Equal("msg-10", capped[^1].Content);
        Assert.Equal("model", capped[^1].Role);
    }

    [Fact]
    public void ResponseParser_HandlesMarkdownFencedJsonAndRejectsInvalidJson()
    {
        const string fenced = """
            ```json
            {
              "answer": "Cataract cap of INR 40,000 applies under Clause 2.4.",
              "document_citations": [
                { "filename": "active_bill.pdf", "page": 1, "excerpt": "Cataract surgery 50000" }
              ],
              "policy_citations": [
                { "clause": "Clause 2.4", "title": "Cataract Sub-Limit", "relevance": "Caps SMART cataract payout at INR 40,000." }
              ]
            }
            ```
            """;

        var parsed = ClaimChatResponseParser.Parse(fenced);

        Assert.Equal("Cataract cap of INR 40,000 applies under Clause 2.4.", parsed.Answer);
        Assert.Single(parsed.DocumentCitations);
        Assert.Equal("active_bill.pdf", parsed.DocumentCitations[0].Filename);
        Assert.Equal(1, parsed.DocumentCitations[0].Page);
        Assert.Single(parsed.PolicyCitations);
        Assert.Equal("Clause 2.4", parsed.PolicyCitations[0].Clause);

        Assert.Throws<ClaimChatInvalidResponseException>(() => ClaimChatResponseParser.Parse("not valid json"));
    }
}
