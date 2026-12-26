using StarrDrishti.Domain.Adjudication;
using StarrDrishti.Domain.Fraud;
using Xunit;

namespace StarrDrishti.Domain.Tests;

public sealed class AdjudicationEngineTests
{
    private static readonly RulesetConfig Rules = LoadV1Rules();
    private static readonly RulesetConfig RulesV2 = LoadV2Rules();
    private readonly DeterministicAdjudicationEngine _engine = new();
    private readonly FraudDetectionService _fraud = new();

    private static RulesetConfig LoadV1Rules()
    {
        var path = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "rules", "starr-rules-v1.json"));
        return RulesetConfig.FromJson(File.ReadAllText(path));
    }

    private static RulesetConfig LoadV2Rules()
    {
        var path = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "rules", "starr-rules-v2.json"));
        return RulesetConfig.FromJson(File.ReadAllText(path));
    }

    [Fact]
    public void FamilyPlan_MinorNonPayablesOnly_Approves()
    {
        var input = new AdjudicationInput(
            Plan: "Family",
            Age: 35,
            SumInsured: 500000m,
            PolicyStartDate: new DateOnly(2024, 1, 1),
            AdmissionDate: new DateOnly(2026, 11, 1),
            DischargeDate: new DateOnly(2026, 11, 4),
            Diagnosis: "Dengue fever",
            LineItems:
            [
                new("Room rent", "room_rent", 15000m), // 5000/day <= 6000 cap
                new("Pharmacy", "pharmacy", 25000m),
                new("Diagnostics", "diagnostic", 10000m),
                new("Admission kit", "non_payable", 500m, IsNonPayable: true)
            ]);

        var result = _engine.Adjudicate(input, Rules);

        Assert.Equal("approve", result.Decision);
        Assert.Equal(50500m, result.BilledAmount);
        Assert.Equal(50000m, result.PayableAmount);
        Assert.Equal(500m, result.DeductedAmount);
        Assert.Contains("5.1", result.PolicyClauses);
    }

    [Fact]
    public void ProportionateDeduction_ReducesLinkedCategoriesOnly()
    {
        // Family cap: 6000/day * 2 days = 12000 allowed. Billed room: 24000 -> factor 0.5
        var input = new AdjudicationInput(
            Plan: "Family",
            Age: 40,
            SumInsured: 500000m,
            PolicyStartDate: new DateOnly(2024, 1, 1),
            AdmissionDate: new DateOnly(2026, 10, 1),
            DischargeDate: new DateOnly(2026, 10, 3),
            Diagnosis: "Pneumonia",
            LineItems:
            [
                new("Room rent", "room_rent", 24000m),
                new("Nursing charges", "nursing", 4000m),
                new("Doctor fee", "doctor", 6000m),
                new("Surgeon fee", "surgeon", 10000m),
                new("Anaesthetist fee", "anaesthetist", 4000m),
                new("OT charges", "ot", 8000m),
                new("Pharmacy", "pharmacy", 5000m),
                new("Diagnostic tests", "diagnostic", 3000m),
                new("Consumables", "consumable", 2000m),
                new("Implant", "implant", 10000m),
                new("Toiletries", "other", 1000m)
            ]);

        var result = _engine.Adjudicate(input, Rules);

        // Proportionate group: 24000+4000+6000+10000+4000+8000 = 56000 * 0.5 = 28000
        // Untouched group: 5000+3000+2000+10000 = 20000
        // Non-payable removed: 1000
        // Total payable = 48000
        Assert.Equal("partial", result.Decision);
        Assert.Equal(0.5m, result.ProportionateFactor);
        Assert.Equal(48000m, result.PayableAmount);
        Assert.Contains("4.1", result.PolicyClauses);
        Assert.Contains("4.2", result.PolicyClauses);
        Assert.Contains("5.1", result.PolicyClauses);
        Assert.Equal(5000m, result.LineItems.Single(l => l.ChargeCategory == "pharmacy").PayableAmount);
        Assert.Equal(3000m, result.LineItems.Single(l => l.ChargeCategory == "diagnostic").PayableAmount);
        Assert.Equal(2000m, result.LineItems.Single(l => l.ChargeCategory == "consumable").PayableAmount);
        Assert.Equal(10000m, result.LineItems.Single(l => l.ChargeCategory == "implant").PayableAmount);
    }

    [Fact]
    public void SeniorPlan_CataractSubLimitThen20PercentCoPay_Returns24000()
    {
        var input = new AdjudicationInput(
            Plan: "Senior",
            Age: 68,
            SumInsured: 500000m,
            PolicyStartDate: new DateOnly(2023, 1, 1),
            AdmissionDate: new DateOnly(2026, 11, 15),
            DischargeDate: new DateOnly(2026, 11, 16),
            Diagnosis: "Cataract",
            LineItems:
            [
                new("Room rent", "room_rent", 4500m),
                new("Surgeon fee", "surgeon", 40000m),
                new("IOL Implant", "implant", 35000m),
                new("Attendant diet", "other", 500m)
            ]);

        var result = _engine.Adjudicate(input, Rules);

        Assert.Equal("partial", result.Decision);
        Assert.Equal(24000m, result.PayableAmount);
        Assert.Equal(20m, result.CoPayPercentApplied);
        Assert.Contains("4.3", result.PolicyClauses);
        Assert.Contains("5.1", result.PolicyClauses);
        Assert.Contains("6.1", result.PolicyClauses);
    }

    [Fact]
    public void SmartPlan_Age61Plus_Applies10PercentCoPayAndPercentRoomCap()
    {
        // Sum insured 400,000 -> room cap 1% = 4000/day, ICU cap 2% = 8000/day
        var input61 = new AdjudicationInput(
            Plan: "Smart",
            Age: 61,
            SumInsured: 400000m,
            PolicyStartDate: new DateOnly(2023, 1, 1),
            AdmissionDate: new DateOnly(2026, 10, 1),
            DischargeDate: new DateOnly(2026, 10, 3),
            Diagnosis: "Pneumonia",
            LineItems:
            [
                new("Room rent", "room_rent", 8000m), // 4000/day == 1% cap
                new("Pharmacy", "pharmacy", 12000m)
            ]);

        var result61 = _engine.Adjudicate(input61, Rules);
        Assert.Equal(4000m, result61.RoomCapPerDay);
        Assert.Equal(8000m, result61.IcuCapPerDay);
        Assert.Equal(10m, result61.CoPayPercentApplied);
        Assert.Equal(18000m, result61.PayableAmount);
        Assert.Contains("6.1", result61.PolicyClauses);

        var result60 = _engine.Adjudicate(input61 with { Age = 60 }, Rules);
        Assert.Equal(0m, result60.CoPayPercentApplied);
        Assert.Equal(20000m, result60.PayableAmount);
        Assert.Equal("approve", result60.Decision);
    }

    [Fact]
    public void InitialWaitingPeriod_30Days_RejectsIllnessButExemptsAccident()
    {
        var illness = new AdjudicationInput(
            Plan: "Family",
            Age: 30,
            SumInsured: 500000m,
            PolicyStartDate: new DateOnly(2026, 10, 1),
            AdmissionDate: new DateOnly(2026, 10, 15),
            DischargeDate: new DateOnly(2026, 10, 18),
            Diagnosis: "Dengue fever",
            LineItems: [new("Room rent", "room_rent", 10000m)]);

        var rejected = _engine.Adjudicate(illness, Rules);
        Assert.Equal("reject", rejected.Decision);
        Assert.Equal(0m, rejected.PayableAmount);
        Assert.Contains("3.1", rejected.PolicyClauses);

        var accident = illness with { Diagnosis = "Fracture of radius (accident)" };
        var approved = _engine.Adjudicate(accident, Rules);
        Assert.Equal("approve", approved.Decision);
        Assert.Equal(10000m, approved.PayableAmount);
    }

    [Theory]
    [InlineData("Cataract")]
    [InlineData("Inguinal hernia")]
    [InlineData("Knee replacement")]
    [InlineData("Hysterectomy")]
    [InlineData("Kidney stones")]
    public void SpecificConditionWaitingPeriod_24Months_Rejects(string diagnosis)
    {
        var input = new AdjudicationInput(
            Plan: "Family",
            Age: 50,
            SumInsured: 500000m,
            PolicyStartDate: new DateOnly(2025, 1, 1),
            AdmissionDate: new DateOnly(2026, 6, 1), // 17 months < 24 months
            DischargeDate: new DateOnly(2026, 6, 3),
            Diagnosis: diagnosis,
            LineItems: [new("Surgeon fee", "surgeon", 50000m)]);

        var result = _engine.Adjudicate(input, Rules);
        Assert.Equal("reject", result.Decision);
        Assert.Equal(0m, result.PayableAmount);
        Assert.Contains("3.2", result.PolicyClauses);
    }

    [Fact]
    public void DuplicateBillWithinSameClaim_IsDeduplicatedBeforeSumming()
    {
        var input = new AdjudicationInput(
            Plan: "Family",
            Age: 35,
            SumInsured: 500000m,
            PolicyStartDate: new DateOnly(2024, 1, 1),
            AdmissionDate: new DateOnly(2026, 10, 1),
            DischargeDate: new DateOnly(2026, 10, 2),
            Diagnosis: "Dengue fever",
            LineItems:
            [
                new("Pharmacy bill", "pharmacy", 5000m, BillKey: "BILL-101"),
                new("Pharmacy bill", "pharmacy", 5000m, BillKey: "BILL-101")
            ]);

        var result = _engine.Adjudicate(input, Rules);
        Assert.Equal(5000m, result.BilledAmount);
        Assert.Equal(5000m, result.PayableAmount);
        Assert.Single(result.LineItems, l => l.IsDuplicateWithinClaim);
    }

    [Fact]
    public void FraudDetection_ImpossibleDates_CheckedPerDocumentEvenWhenMergedDatesValid()
    {
        var result = _fraud.Evaluate(new FraudEvaluationInput(
            ExtractedPatientName: "Anita Bhatt",
            ExtractedPatientAge: 45,
            MergedAdmissionDate: new DateOnly(2026, 10, 16),
            MergedDischargeDate: new DateOnly(2026, 10, 17),
            ClaimPrintedBillTotal: 10000m,
            ClaimLineItemsSum: 10000m,
            PolicyPatientName: "Anita Bhatt",
            PolicyPatientAge: 45,
            Documents:
            [
                new FraudDocumentInput("bill.pdf", new DateOnly(2026, 10, 16), new DateOnly(2026, 10, 17), "Anita Bhatt", 45, "B1", 10000m, [10000m]),
                new FraudDocumentInput("discharge.pdf", new DateOnly(2026, 10, 20), new DateOnly(2026, 10, 17), "Anita Bhatt", 45, null, null)
            ]));

        Assert.Contains("impossible_dates", result.Flags);
        Assert.Contains(result.Evidence, e => e.Signal == "impossible_dates" && e.Message.Contains("discharge.pdf"));

        // Verify query precedence overrides approve/partial/reject
        var adj = _engine.Adjudicate(new AdjudicationInput(
            Plan: "Family",
            Age: 45,
            SumInsured: 500000m,
            PolicyStartDate: new DateOnly(2024, 1, 1),
            AdmissionDate: new DateOnly(2026, 10, 16),
            DischargeDate: new DateOnly(2026, 10, 17),
            Diagnosis: "Dengue fever",
            LineItems: [new("Pharmacy", "pharmacy", 10000m)],
            FraudFlags: result.Flags,
            FraudReasons: result.Reasons), Rules);

        Assert.Equal("query", adj.Decision);
    }

    [Fact]
    public void FraudDetection_TotalMismatch_FlagsDifferenceAboveTolerance()
    {
        var result = _fraud.Evaluate(new FraudEvaluationInput(
            ExtractedPatientName: "Arvind Rao",
            ExtractedPatientAge: 42,
            MergedAdmissionDate: new DateOnly(2026, 11, 17),
            MergedDischargeDate: new DateOnly(2026, 11, 22),
            ClaimPrintedBillTotal: 57250m,
            ClaimLineItemsSum: 55000m,
            PolicyPatientName: "Arvind Rao",
            PolicyPatientAge: 42,
            Documents: []));

        Assert.Contains("total_mismatch", result.Flags);
    }

    [Fact]
    public void FraudDetection_DuplicateBill_FlagsCrossClaimMatch()
    {
        var result = _fraud.Evaluate(new FraudEvaluationInput(
            ExtractedPatientName: "Ravi Kumar",
            ExtractedPatientAge: 38,
            MergedAdmissionDate: new DateOnly(2026, 11, 1),
            MergedDischargeDate: new DateOnly(2026, 11, 3),
            ClaimPrintedBillTotal: 15000m,
            ClaimLineItemsSum: 15000m,
            PolicyPatientName: "Ravi Kumar",
            PolicyPatientAge: 38,
            Documents: [],
            CrossClaimMatches:
            [
                new DuplicateFingerprintMatch("bill_number", "INV9988", Guid.NewGuid(), "CLM002")
            ]));

        Assert.Contains("duplicate_bill", result.Flags);
        Assert.Contains(result.Evidence, e => e.Signal == "duplicate_bill" && e.Message.Contains("CLM002"));
    }

    [Fact]
    public void FraudDetection_NameAgeMismatch_DetectsPolicyDiscrepancy()
    {
        var result = _fraud.Evaluate(new FraudEvaluationInput(
            ExtractedPatientName: "Mr. Sunil Verma",
            ExtractedPatientAge: 52,
            MergedAdmissionDate: new DateOnly(2026, 11, 1),
            MergedDischargeDate: new DateOnly(2026, 11, 3),
            ClaimPrintedBillTotal: 15000m,
            ClaimLineItemsSum: 15000m,
            PolicyPatientName: "Anil Verma",
            PolicyPatientAge: 40,
            Documents: []));

        Assert.Contains("name_age_mismatch", result.Flags);
        Assert.True(result.Evidence.Count(e => e.Signal == "name_age_mismatch") >= 2);
    }

    [Fact]
    public void M7_CutoffBoundary_2026_12_31_UsesV1_And_2027_01_01_UsesV2()
    {
        var all = new[] { Rules, RulesV2 };

        var rBefore = RulesetConfig.ResolveForAdmissionDate(all, new DateOnly(2026, 12, 31));
        Assert.Equal("v1", rBefore.Version);

        var rOn = RulesetConfig.ResolveForAdmissionDate(all, new DateOnly(2027, 1, 1));
        Assert.Equal("v2", rOn.Version);

        var rNull = RulesetConfig.ResolveForAdmissionDate(all, null);
        Assert.Equal("v1", rNull.Version);

        var claim = new AdjudicationInput(
            Plan: "Family",
            Age: 40,
            SumInsured: 500000m,
            PolicyStartDate: new DateOnly(2024, 1, 1),
            AdmissionDate: new DateOnly(2026, 12, 31),
            DischargeDate: new DateOnly(2026, 12, 31),
            Diagnosis: "Dialysis",
            Network: false,
            LineItems: [new("Room rent", "room_rent", 10000m)]);

        var v1Result = _engine.Adjudicate(claim, rBefore);
        Assert.Equal("v1", v1Result.RuleVersion);
        Assert.Equal("inpatient", v1Result.ClaimType);
        Assert.Equal(0m, v1Result.CoPayPercentApplied);
        Assert.Equal(6000m, v1Result.PayableAmount); // Room cap applies in v1

        var v2Result = _engine.Adjudicate(claim with { AdmissionDate = new DateOnly(2027, 1, 1), DischargeDate = new DateOnly(2027, 1, 1) }, rOn);
        Assert.Equal("v2", v2Result.RuleVersion);
        Assert.Equal("daycare", v2Result.ClaimType);
        Assert.Equal(15m, v2Result.CoPayPercentApplied);
        Assert.Equal(8500m, v2Result.PayableAmount); // No room cap, 15% non-network co-pay
    }

    [Theory]
    [InlineData("Cataract", "day care")]
    [InlineData("Dialysis", "day-care")]
    [InlineData("Chemotherapy", "Day Care")]
    [InlineData("Lithotripsy", "day-care unit")]
    [InlineData("Tonsillectomy", "day care procedure")]
    [InlineData("Endoscopy", "day-care")]
    public void M7_DaycareTriggered_ByOvernightTextOrSameDayDates(string diagnosis, string dischargeText)
    {
        var overnightWithText = new AdjudicationInput(
            Plan: "Family",
            Age: 45,
            SumInsured: 500000m,
            PolicyStartDate: new DateOnly(2023, 1, 1),
            AdmissionDate: new DateOnly(2027, 2, 1),
            DischargeDate: new DateOnly(2027, 2, 2),
            Diagnosis: diagnosis,
            Network: true,
            DischargeSummaryTexts: [$"Patient underwent {diagnosis} as {dischargeText} procedure."],
            LineItems: [new("Procedure charges", "surgeon", 20000m)]);

        var r1 = _engine.Adjudicate(overnightWithText, RulesV2);
        Assert.Equal("daycare", r1.ClaimType);
        Assert.Contains("daycare", r1.Reason, StringComparison.OrdinalIgnoreCase);

        var sameDay = overnightWithText with
        {
            DischargeDate = new DateOnly(2027, 2, 1),
            DischargeSummaryTexts = ["Routine discharge."]
        };
        var r2 = _engine.Adjudicate(sameDay, RulesV2);
        Assert.Equal("daycare", r2.ClaimType);
    }

    [Fact]
    public void M7_DaycareSkipsRoomCapAndProportionate_ButEnforcesNonPayablesSublimitAndWaitingPeriod()
    {
        var input = new AdjudicationInput(
            Plan: "Senior",
            Age: 68,
            SumInsured: 500000m,
            PolicyStartDate: new DateOnly(2023, 1, 1),
            AdmissionDate: new DateOnly(2027, 3, 1),
            DischargeDate: new DateOnly(2027, 3, 1),
            Diagnosis: "Cataract",
            Network: true,
            LineItems:
            [
                new("Room rent", "room_rent", 12000m), // exceeds 5000 cap, must NOT trigger 4.2
                new("Surgeon fee", "surgeon", 30000m),
                new("Toiletries", "other", 1000m)
            ]);

        var result = _engine.Adjudicate(input, RulesV2);
        Assert.Equal("daycare", result.ClaimType);
        Assert.Null(result.ProportionateFactor);
        Assert.DoesNotContain("4.2", result.PolicyClauses);
        Assert.Contains("5.1", result.PolicyClauses);
        Assert.Contains("4.3", result.PolicyClauses);
        Assert.Contains("6.1", result.PolicyClauses);
        // 12000 + 30000 = 42000 -> cataract cap 30000 -> Senior 20% co-pay = 24000
        Assert.Equal(24000m, result.PayableAmount);

        // Waiting period still rejects day-care cataract within 24 months
        var waiting = input with { PolicyStartDate = new DateOnly(2026, 6, 1) };
        var rejected = _engine.Adjudicate(waiting, RulesV2);
        Assert.Equal("reject", rejected.Decision);
        Assert.Equal(0m, rejected.PayableAmount);
        Assert.Contains("3.2", rejected.PolicyClauses);
    }

    [Fact]
    public void M7_NonNetworkCoPayStacking_AndCapAt30Percent()
    {
        // SMART < 61: 0% + 15% = 15%
        var smartYoung = new AdjudicationInput(
            Plan: "Smart",
            Age: 45,
            SumInsured: 500000m,
            PolicyStartDate: new DateOnly(2023, 1, 1),
            AdmissionDate: new DateOnly(2027, 4, 1),
            DischargeDate: new DateOnly(2027, 4, 3),
            Diagnosis: "Dengue fever",
            Network: false,
            LineItems: [new("Pharmacy", "pharmacy", 50000m)]);

        var r1 = _engine.Adjudicate(smartYoung, RulesV2);
        Assert.Equal(15m, r1.CoPayPercentApplied);
        Assert.Equal(42500m, r1.PayableAmount);

        // SMART 61+: 10% + 15% = 25%
        var r2 = _engine.Adjudicate(smartYoung with { Age = 65 }, RulesV2);
        Assert.Equal(25m, r2.CoPayPercentApplied);
        Assert.Equal(37500m, r2.PayableAmount);

        // SENIOR: 20% + 15% = 35% capped at 30% -> 50,000 -> 35,000
        var r3 = _engine.Adjudicate(smartYoung with { Plan = "Senior", Age = 70 }, RulesV2);
        Assert.Equal(30m, r3.CoPayPercentApplied);
        Assert.Equal(35000m, r3.PayableAmount);
        Assert.Contains("capped at 30%", r3.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void M7_UnknownNetworkUnderV2_RoutesToQuery_AndKnownHospitalResolvesTrue()
    {
        var unknown = new AdjudicationInput(
            Plan: "Family",
            Age: 35,
            SumInsured: 500000m,
            PolicyStartDate: new DateOnly(2023, 1, 1),
            AdmissionDate: new DateOnly(2027, 5, 1),
            DischargeDate: new DateOnly(2027, 5, 2),
            Diagnosis: "Dengue fever",
            Network: null,
            HospitalName: "Unknown Rural Clinic",
            LineItems: [new("Pharmacy", "pharmacy", 10000m)]);

        var rUnknown = _engine.Adjudicate(unknown, RulesV2);
        Assert.Equal("query", rUnknown.Decision);
        Assert.Null(rUnknown.EffectiveNetwork);
        Assert.Contains("unknown", rUnknown.Reason, StringComparison.OrdinalIgnoreCase);

        var known = unknown with { HospitalName = "Sunrise Multispeciality Hospital" };
        var rKnown = _engine.Adjudicate(known, RulesV2);
        Assert.Equal("approve", rKnown.Decision);
        Assert.True(rKnown.EffectiveNetwork);
        Assert.Equal(0m, rKnown.CoPayPercentApplied);
    }
}
