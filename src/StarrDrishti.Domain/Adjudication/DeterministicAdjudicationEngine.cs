using System.Text.Json;

namespace StarrDrishti.Domain.Adjudication;

public sealed record AdjudicationLineItemInput(
    string Description,
    string ChargeCategory,
    decimal BilledAmount,
    bool IsNonPayable = false,
    string? BillKey = null,
    string? DocumentFilename = null,
    int SourcePage = 1,
    decimal? Confidence = null);

public sealed record AdjudicationInput(
    string Plan,
    int Age,
    decimal SumInsured,
    DateOnly? PolicyStartDate,
    DateOnly? AdmissionDate,
    DateOnly? DischargeDate,
    string? Diagnosis,
    IReadOnlyList<AdjudicationLineItemInput> LineItems,
    string ClaimType = "inpatient",
    bool Network = true,
    string? RoomCategory = null,
    int? LengthOfStayDays = null,
    IReadOnlyList<string>? FraudFlags = null,
    IReadOnlyList<string>? FraudReasons = null,
    string? ClaimId = null);

public sealed record AdjudicationLineItemResult(
    string Description,
    string ChargeCategory,
    decimal BilledAmount,
    decimal DeductedAmount,
    decimal PayableAmount,
    bool IsDuplicateWithinClaim,
    string? DeductionRuleCode,
    string RuleTraceJson,
    string? BillKey,
    string? DocumentFilename,
    int SourcePage,
    decimal? Confidence);

public sealed record AdjudicationResult(
    string RuleVersion,
    string Decision,
    decimal BilledAmount,
    decimal DeductedAmount,
    decimal PayableAmount,
    string Reason,
    IReadOnlyList<string> PolicyClauses,
    IReadOnlyList<AdjudicationLineItemResult> LineItems,
    decimal? RoomCapPerDay,
    decimal? IcuCapPerDay,
    decimal? ProportionateFactor,
    decimal CoPayPercentApplied);

public sealed class DeterministicAdjudicationEngine
{
    private static readonly string[] NonPayableKeywords =
    [
        "admission kit",
        "toiletries",
        "toiletry",
        "attendant",
        "diet",
        "documentation charge",
        "documentation fee",
        "glove",
        "telephone",
        "cosmetic"
    ];

    private static readonly string[] AccidentKeywords =
    [
        "accident",
        "fracture",
        "injury",
        "trauma",
        "burn",
        "laceration",
        "sprain",
        "road traffic",
        "rta"
    ];

    public AdjudicationResult Adjudicate(AdjudicationInput input, RulesetConfig rules)
    {
        var plan = rules.GetPlan(input.Plan);
        var claimType = rules.GetClaimType(input.ClaimType);
        var roundingMode = ParseRoundingMode(rules.Rounding.Mode);
        var roundingDecimals = rules.Rounding.Decimals;
        decimal Round(decimal value) => Math.Round(value, roundingDecimals, roundingMode);

        var fraudFlags = input.FraudFlags ?? [];
        var fraudReasons = input.FraudReasons ?? [];
        var clauses = new SortedSet<string>(StringComparer.Ordinal);
        var reasons = new List<string>();
        var nonMinorClauseApplied = false;

        foreach (var fr in fraudReasons)
        {
            if (!string.IsNullOrWhiteSpace(fr))
                reasons.Add(fr);
        }

        // Deduplicate repeated bills within the same claim before summing.
        var seenBillLines = new HashSet<string>(StringComparer.Ordinal);
        var workingItems = new List<WorkingLineItem>(input.LineItems.Count);
        foreach (var item in input.LineItems)
        {
            var billed = Math.Max(0m, item.BilledAmount);
            var isDup = false;
            if (!string.IsNullOrWhiteSpace(item.BillKey))
            {
                var key = $"{item.BillKey.Trim().ToUpperInvariant()}|{NormalizeText(item.Description)}|{NormalizeCategory(item.ChargeCategory)}|{billed:0.00}";
                if (!seenBillLines.Add(key))
                    isDup = true;
            }

            workingItems.Add(new WorkingLineItem(item, billed, isDup));
        }

        var totalBilled = Round(workingItems.Where(w => !w.IsDuplicate).Sum(w => w.Billed));

        // Waiting period checks (clauses 3.1 and 3.2) -> reject (payable 0)
        string? waitingRejectionClause = null;
        string? waitingRejectionReason = null;
        if (claimType.ApplyWaitingPeriod && input.PolicyStartDate.HasValue && input.AdmissionDate.HasValue)
        {
            var policyStart = input.PolicyStartDate.Value;
            var admission = input.AdmissionDate.Value;
            var daysSinceStart = admission.DayNumber - policyStart.DayNumber;
            var diagnosis = input.Diagnosis ?? string.Empty;

            var isAccident = rules.WaitingPeriods.AccidentsExemptFromInitial &&
                             AccidentKeywords.Any(k => diagnosis.Contains(k, StringComparison.OrdinalIgnoreCase));

            if (!isAccident && daysSinceStart < rules.WaitingPeriods.InitialIllnessDays)
            {
                waitingRejectionClause = "3.1";
                waitingRejectionReason = $"Initial waiting period of {rules.WaitingPeriods.InitialIllnessDays} days not completed (clause 3.1)";
            }
            else if (rules.WaitingPeriods.SpecificConditionKeywords.Any(k =>
                         diagnosis.Contains(k, StringComparison.OrdinalIgnoreCase)) &&
                     admission < policyStart.AddMonths(rules.WaitingPeriods.SpecificConditionsMonths))
            {
                waitingRejectionClause = "3.2";
                waitingRejectionReason = $"Specific condition waiting period of {rules.WaitingPeriods.SpecificConditionsMonths} months not completed (clause 3.2)";
            }
        }

        if (waitingRejectionClause is not null)
        {
            clauses.Add(waitingRejectionClause);
            reasons.Add(waitingRejectionReason!);

            var rejectedItems = workingItems.Select(w =>
            {
                var trace = new Dictionary<string, object?>
                {
                    ["billed"] = w.Billed,
                    ["is_duplicate_within_claim"] = w.IsDuplicate,
                    ["waiting_period_rejection"] = waitingRejectionClause,
                    ["payable"] = 0m
                };
                return new AdjudicationLineItemResult(
                    Description: w.Input.Description,
                    ChargeCategory: NormalizeCategory(w.Input.ChargeCategory),
                    BilledAmount: w.Billed,
                    DeductedAmount: w.Billed,
                    PayableAmount: 0m,
                    IsDuplicateWithinClaim: w.IsDuplicate,
                    DeductionRuleCode: w.IsDuplicate ? "DUPLICATE_WITHIN_CLAIM" : $"WAITING_PERIOD_{waitingRejectionClause.Replace('.', '_')}",
                    RuleTraceJson: JsonSerializer.Serialize(trace),
                    BillKey: w.Input.BillKey,
                    DocumentFilename: w.Input.DocumentFilename,
                    SourcePage: Math.Max(1, w.Input.SourcePage),
                    Confidence: w.Input.Confidence);
            }).ToList();

            var rejectDecision = fraudFlags.Count > 0 ? "query" : "reject";
            return new AdjudicationResult(
                RuleVersion: rules.Version,
                Decision: rejectDecision,
                BilledAmount: totalBilled,
                DeductedAmount: totalBilled,
                PayableAmount: 0m,
                Reason: string.Join("; ", reasons),
                PolicyClauses: clauses.ToList(),
                LineItems: rejectedItems,
                RoomCapPerDay: plan.RoomPerDayCap.ComputeDailyCap(input.SumInsured),
                IcuCapPerDay: plan.IcuPerDayCap.ComputeDailyCap(input.SumInsured),
                ProportionateFactor: null,
                CoPayPercentApplied: 0m);
        }

        // Initialize payable to billed for non-duplicate items
        foreach (var w in workingItems)
        {
            if (w.IsDuplicate)
            {
                w.Payable = 0m;
                w.RuleCode = "DUPLICATE_WITHIN_CLAIM";
                w.Steps.Add("duplicate_within_claim_excluded");
            }
            else
            {
                w.Payable = w.Billed;
            }
        }

        // (a) Clause 5.1 non-payables
        foreach (var w in workingItems.Where(w => !w.IsDuplicate))
        {
            if (IsNonPayableItem(w.Input))
            {
                w.Steps.Add($"non_payable_{plan.Clauses.NonPayables}:{w.Payable}->0");
                w.Payable = 0m;
                w.RuleCode = "NON_PAYABLE_5_1";
                clauses.Add(plan.Clauses.NonPayables);
            }
        }

        // (b) Clause 4.1 & 4.2 room/ICU per-day cap and proportionate deduction
        var roomCapPerDay = plan.RoomPerDayCap.ComputeDailyCap(input.SumInsured);
        var icuCapPerDay = plan.IcuPerDayCap.ComputeDailyCap(input.SumInsured);
        var stayDays = ComputeStayDays(input);
        decimal? proportionateFactor = null;
        decimal subtotalAfterProportionate = 0m;
        var appliedProportionate = false;

        if (claimType.ApplyRoomCap)
        {
            var isIcuStay = !string.IsNullOrWhiteSpace(input.RoomCategory) &&
                            input.RoomCategory.Contains("icu", StringComparison.OrdinalIgnoreCase);

            var roomItems = workingItems
                .Where(w => !w.IsDuplicate && w.Payable > 0m && IsRoomOrIcuCategory(w.Category))
                .ToList();

            var icuBilled = roomItems.Where(w => w.Category == "icu").Sum(w => w.Payable);
            var regularRoomBilled = roomItems.Where(w => w.Category != "icu").Sum(w => w.Payable);

            decimal? factor = null;
            decimal? propNum = null;
            decimal? propDen = null;
            if (regularRoomBilled > 0m)
            {
                var maxAllowed = roomCapPerDay * stayDays;
                if (regularRoomBilled > maxAllowed)
                {
                    factor = maxAllowed / regularRoomBilled;
                    propNum = maxAllowed;
                    propDen = regularRoomBilled;
                }
            }
            if (icuBilled > 0m)
            {
                var maxAllowedIcu = icuCapPerDay * stayDays;
                if (icuBilled > maxAllowedIcu)
                {
                    var icuFactor = maxAllowedIcu / icuBilled;
                    if (!factor.HasValue || icuFactor < factor.Value)
                    {
                        factor = icuFactor;
                        propNum = maxAllowedIcu;
                        propDen = icuBilled;
                    }
                }
            }
            if (isIcuStay && icuBilled == 0m && regularRoomBilled > 0m)
            {
                var maxAllowedIcu = icuCapPerDay * stayDays;
                if (regularRoomBilled > maxAllowedIcu)
                {
                    factor = maxAllowedIcu / regularRoomBilled;
                    propNum = maxAllowedIcu;
                    propDen = regularRoomBilled;
                }
                else
                {
                    factor = null;
                    propNum = null;
                    propDen = null;
                }
            }

            if (factor.HasValue && factor.Value < 1m && propNum.HasValue && propDen.HasValue)
            {
                appliedProportionate = true;
                proportionateFactor = factor.Value;
                var propCategories = new HashSet<string>(
                    rules.ProportionateCategories.Select(NormalizeCategory),
                    StringComparer.OrdinalIgnoreCase);

                clauses.Add(plan.Clauses.RoomCap);
                clauses.Add(plan.Clauses.Proportionate);
                nonMinorClauseApplied = true;

                decimal propBeforeTotal = 0m;
                decimal nonPropTotal = 0m;
                foreach (var w in workingItems.Where(w => !w.IsDuplicate && w.Payable > 0m))
                {
                    if (!propCategories.Contains(w.Category) && w.Category != "icu")
                    {
                        nonPropTotal += w.Payable;
                        continue;
                    }

                    var before = w.Payable;
                    propBeforeTotal += before;
                    w.Payable = (before * propNum.Value) / propDen.Value;
                    var ruleCode = IsRoomOrIcuCategory(w.Category) ? "ROOM_CAP_4_1" : "PROPORTIONATE_4_2";
                    w.RuleCode ??= ruleCode;
                    w.Steps.Add($"{ruleCode}:factor={factor.Value:0.######}:{before:0.##}->{w.Payable:0.##}");
                }

                // Compute exact claim-level proportionate subtotal using full numerator/denominator
                // so repeating decimals (e.g. .4999999... vs .5) don't lose ₹1 on final rounding.
                subtotalAfterProportionate = nonPropTotal + (propBeforeTotal * propNum.Value) / propDen.Value;
            }
        }

        if (!appliedProportionate)
        {
            subtotalAfterProportionate = workingItems.Where(w => !w.IsDuplicate).Sum(w => w.Payable);
        }

        var currentPayable = subtotalAfterProportionate;

        // (c) Clause 4.3 cataract sub-limit (applied AFTER room/non-payable deductions)
        var isCataract = !string.IsNullOrWhiteSpace(input.Diagnosis) &&
                         input.Diagnosis.Contains("cataract", StringComparison.OrdinalIgnoreCase);

        if (isCataract && plan.CataractCap.HasValue && currentPayable > plan.CataractCap.Value)
        {
            var cap = plan.CataractCap.Value;
            var scale = cap / currentPayable;
            foreach (var w in workingItems.Where(w => !w.IsDuplicate && w.Payable > 0m))
            {
                var before = w.Payable;
                w.Payable = before * scale;
                w.RuleCode ??= "CATARACT_CAP_4_3";
                w.Steps.Add($"CATARACT_CAP_4_3:{before:0.##}->{w.Payable:0.##}");
            }

            currentPayable = cap;
            clauses.Add(plan.Clauses.Cataract);
            nonMinorClauseApplied = true;
            reasons.Add($"Cataract sub-limit INR {cap:N0} (clause {plan.Clauses.Cataract})");
        }

        // Optional claim-type sub-limit
        if (claimType.SubLimitCap.HasValue && currentPayable > claimType.SubLimitCap.Value)
        {
            var cap = claimType.SubLimitCap.Value;
            var scale = cap / currentPayable;
            foreach (var w in workingItems.Where(w => !w.IsDuplicate && w.Payable > 0m))
            {
                w.Payable *= scale;
                w.Steps.Add($"CLAIM_TYPE_SUBLIMIT:{cap:0.##}");
            }
            currentPayable = cap;
            nonMinorClauseApplied = true;
        }

        // (d) Clause 6.1 declarative coPayRules[] (applied AFTER sub-limits)
        var matchedCoPayPercent = 0m;
        foreach (var rule in rules.CoPayRules)
        {
            if (MatchesCoPayRule(rule, input))
            {
                matchedCoPayPercent += rule.Percent;
                clauses.Add(rule.Clause);
                nonMinorClauseApplied = true;
            }
        }

        matchedCoPayPercent = Math.Clamp(matchedCoPayPercent, 0m, 100m);
        if (matchedCoPayPercent > 0m)
        {
            var multiplier = (100m - matchedCoPayPercent) / 100m;
            foreach (var w in workingItems.Where(w => !w.IsDuplicate && w.Payable > 0m))
            {
                var before = w.Payable;
                w.Payable = before * multiplier;
                w.RuleCode ??= "CO_PAY_6_1";
                w.Steps.Add($"CO_PAY_6_1:{matchedCoPayPercent:0.##}%:{before:0.##}->{w.Payable:0.##}");
            }

            currentPayable *= multiplier;
            reasons.Add($"Co-pay {matchedCoPayPercent:0.##}% (clause {plan.Clauses.CoPay})");
        }

        // Cap final payable at policy sum_insured
        if (input.SumInsured > 0m && currentPayable > input.SumInsured)
        {
            currentPayable = input.SumInsured;
            nonMinorClauseApplied = true;
            reasons.Add($"Capped at policy sum insured INR {input.SumInsured:N0}");
        }

        var finalPayable = Round(Math.Max(0m, currentPayable));
        var finalDeducted = Math.Max(0m, totalBilled - finalPayable);

        // Build per-line-item results with rule_trace_json
        var lineResults = workingItems.Select(w =>
        {
            var linePayable = w.IsDuplicate ? 0m : Round(Math.Max(0m, w.Payable));
            var lineDeducted = Math.Max(0m, w.Billed - linePayable);
            var trace = new Dictionary<string, object?>
            {
                ["billed"] = w.Billed,
                ["category"] = w.Category,
                ["is_duplicate_within_claim"] = w.IsDuplicate,
                ["steps"] = w.Steps,
                ["payable"] = linePayable,
                ["deducted"] = lineDeducted
            };
            return new AdjudicationLineItemResult(
                Description: w.Input.Description,
                ChargeCategory: w.Category,
                BilledAmount: w.Billed,
                DeductedAmount: lineDeducted,
                PayableAmount: linePayable,
                IsDuplicateWithinClaim: w.IsDuplicate,
                DeductionRuleCode: w.RuleCode,
                RuleTraceJson: JsonSerializer.Serialize(trace),
                BillKey: w.Input.BillKey,
                DocumentFilename: w.Input.DocumentFilename,
                SourcePage: Math.Max(1, w.Input.SourcePage),
                Confidence: w.Input.Confidence);
        }).ToList();

        // Decision precedence: query > reject > approve > partial
        string decision;
        if (fraudFlags.Count > 0)
        {
            decision = "query";
        }
        else if (totalBilled > 0m &&
                 !nonMinorClauseApplied &&
                 finalPayable / totalBilled >= rules.DecisionPolicy.ApprovePayableRatioThreshold)
        {
            decision = "approve";
        }
        else
        {
            decision = "partial";
        }

        if (reasons.Count == 0 || (reasons.Count == fraudReasons.Count && !reasons.Any(r => r.Contains("sub-limit", StringComparison.OrdinalIgnoreCase) || r.Contains("Co-pay", StringComparison.OrdinalIgnoreCase))))
        {
            reasons.Add("Payable as per policy");
        }

        return new AdjudicationResult(
            RuleVersion: rules.Version,
            Decision: decision,
            BilledAmount: totalBilled,
            DeductedAmount: finalDeducted,
            PayableAmount: finalPayable,
            Reason: string.Join("; ", reasons),
            PolicyClauses: clauses.ToList(),
            LineItems: lineResults,
            RoomCapPerDay: roomCapPerDay,
            IcuCapPerDay: icuCapPerDay,
            ProportionateFactor: proportionateFactor,
            CoPayPercentApplied: matchedCoPayPercent);
    }

    private static bool MatchesCoPayRule(CoPayRuleConfig rule, AdjudicationInput input)
    {
        var m = rule.Match;
        if (!string.IsNullOrWhiteSpace(m.Plan) && m.Plan != "*" &&
            !string.Equals(m.Plan, input.Plan, StringComparison.OrdinalIgnoreCase) &&
            !input.Plan.Contains(m.Plan, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.IsNullOrWhiteSpace(m.ClaimType) && m.ClaimType != "*" &&
            !string.Equals(m.ClaimType, input.ClaimType, StringComparison.OrdinalIgnoreCase))
            return false;

        if (m.Network.HasValue && m.Network.Value != input.Network)
            return false;

        if (m.MinAge.HasValue && input.Age < m.MinAge.Value)
            return false;

        if (m.MaxAge.HasValue && input.Age > m.MaxAge.Value)
            return false;

        return true;
    }

    private static bool IsNonPayableItem(AdjudicationLineItemInput item)
    {
        var cat = NormalizeCategory(item.ChargeCategory);
        if (cat is "non_payable" or "non-payable" or "nonpayable")
            return true;

        var desc = item.Description ?? string.Empty;
        return NonPayableKeywords.Any(k => desc.Contains(k, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsRoomOrIcuCategory(string normalizedCategory) =>
        normalizedCategory is "room_rent" or "room" or "icu" or "icu_rent";

    private static int ComputeStayDays(AdjudicationInput input)
    {
        if (input.LengthOfStayDays.HasValue && input.LengthOfStayDays.Value > 0)
            return input.LengthOfStayDays.Value;

        if (input.AdmissionDate.HasValue && input.DischargeDate.HasValue)
        {
            var diff = input.DischargeDate.Value.DayNumber - input.AdmissionDate.Value.DayNumber;
            return Math.Max(1, diff);
        }

        return 1;
    }

    private static string NormalizeCategory(string? category)
    {
        if (string.IsNullOrWhiteSpace(category))
            return "other";

        var c = category.Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_');
        return c switch
        {
            "room" => "room_rent",
            "icu_rent" => "icu",
            "doctor_fee" or "doctor_consultation" or "consultation" => "doctor",
            "surgeon_fee" => "surgeon",
            "anaesthesia" or "anesthetist" or "anesthesia" => "anaesthetist",
            "operation_theatre" or "ot_charges" => "ot",
            "diagnostics" or "lab" or "laboratory" or "pathology" or "radiology" => "diagnostic",
            "medicines" or "medicine" or "drugs" => "pharmacy",
            "consumables" => "consumable",
            "implants" => "implant",
            _ => c
        };
    }

    private static string NormalizeText(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : string.Join(' ', value.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private static MidpointRounding ParseRoundingMode(string mode) =>
        Enum.TryParse<MidpointRounding>(mode, ignoreCase: true, out var parsed)
            ? parsed
            : MidpointRounding.AwayFromZero;

    private sealed class WorkingLineItem(AdjudicationLineItemInput input, decimal billed, bool isDuplicate)
    {
        public AdjudicationLineItemInput Input { get; } = input;
        public string Category { get; } = NormalizeCategory(input.ChargeCategory);
        public decimal Billed { get; } = billed;
        public bool IsDuplicate { get; } = isDuplicate;
        public decimal Payable { get; set; } = billed;
        public string? RuleCode { get; set; }
        public List<string> Steps { get; } = [];
    }
}
