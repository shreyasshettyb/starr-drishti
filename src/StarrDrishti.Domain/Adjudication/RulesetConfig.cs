using System.Text.Json;
using System.Text.Json.Serialization;

namespace StarrDrishti.Domain.Adjudication;

public sealed record RulesetConfig
{
    [JsonPropertyName("version")]
    public string Version { get; init; } = "v1";

    [JsonPropertyName("effectiveFrom")]
    public string EffectiveFrom { get; init; } = "2020-01-01";

    [JsonPropertyName("effective_from")]
    public string? EffectiveFromSnake { get; init; }

    [JsonIgnore]
    public DateOnly EffectiveFromDate
    {
        get
        {
            var raw = !string.IsNullOrWhiteSpace(EffectiveFromSnake) ? EffectiveFromSnake : EffectiveFrom;
            return DateOnly.TryParse(raw, out var d) ? d : new DateOnly(2020, 1, 1);
        }
    }

    [JsonPropertyName("daycare_enabled")]
    public bool DaycareEnabled { get; init; } = false;

    [JsonPropertyName("daycare_procedures")]
    public List<string> DaycareProcedures { get; init; } = [];

    [JsonPropertyName("non_network_copay_pct")]
    public decimal NonNetworkCopayPct { get; init; } = 0m;

    [JsonPropertyName("max_total_copay_pct")]
    public decimal MaxTotalCopayPct { get; init; } = 1.0m;

    [JsonPropertyName("network_hospitals")]
    public List<string> NetworkHospitals { get; init; } = [];

    [JsonPropertyName("rounding")]
    public RoundingConfig Rounding { get; init; } = new();

    [JsonPropertyName("decisionPolicy")]
    public DecisionPolicyConfig DecisionPolicy { get; init; } = new();

    [JsonPropertyName("calculationOrder")]
    public List<string> CalculationOrder { get; init; } =
    [
        "remove_non_payables",
        "proportionate_deduction",
        "cataract_cap",
        "co_pay"
    ];

    [JsonPropertyName("proportionateCategories")]
    public List<string> ProportionateCategories { get; init; } =
    [
        "room_rent",
        "nursing",
        "doctor",
        "surgeon",
        "anaesthetist",
        "ot"
    ];

    [JsonPropertyName("waitingPeriods")]
    public WaitingPeriodsConfig WaitingPeriods { get; init; } = new();

    [JsonPropertyName("claimTypes")]
    public Dictionary<string, ClaimTypeConfig> ClaimTypes { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("coPayRules")]
    public List<CoPayRuleConfig> CoPayRules { get; init; } = [];

    [JsonPropertyName("plans")]
    public Dictionary<string, PlanConfig> Plans { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static RulesetConfig FromJson(string json)
    {
        var config = JsonSerializer.Deserialize<RulesetConfig>(json, JsonOptions)
            ?? throw new InvalidOperationException("Failed to deserialize ruleset JSON.");

        // Ensure case-insensitive dictionary lookups regardless of deserialization behavior.
        return config with
        {
            Plans = new Dictionary<string, PlanConfig>(config.Plans, StringComparer.OrdinalIgnoreCase),
            ClaimTypes = new Dictionary<string, ClaimTypeConfig>(config.ClaimTypes, StringComparer.OrdinalIgnoreCase)
        };
    }

    public PlanConfig GetPlan(string? planName)
    {
        if (!string.IsNullOrWhiteSpace(planName) && Plans.TryGetValue(planName.Trim(), out var exact))
            return exact;

        if (!string.IsNullOrWhiteSpace(planName))
        {
            foreach (var (key, value) in Plans)
            {
                if (planName.Contains(key, StringComparison.OrdinalIgnoreCase))
                    return value;
            }
        }

        throw new InvalidOperationException($"Unknown plan '{planName}' in ruleset '{Version}'.");
    }

    public ClaimTypeConfig GetClaimType(string? claimType)
    {
        if (!string.IsNullOrWhiteSpace(claimType) && ClaimTypes.TryGetValue(claimType.Trim(), out var cfg))
            return cfg;

        if (ClaimTypes.TryGetValue("inpatient", out var fallback))
            return fallback;

        return new ClaimTypeConfig();
    }

    public static RulesetConfig ResolveForAdmissionDate(
        IEnumerable<RulesetConfig> rulesets,
        DateOnly? admissionDate)
    {
        var ordered = rulesets
            .OrderBy(r => r.EffectiveFromDate)
            .ThenBy(r => r.Version, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (ordered.Count == 0)
            throw new InvalidOperationException("No policy rulesets available.");

        if (!admissionDate.HasValue)
            return ordered.FirstOrDefault(r => string.Equals(r.Version, "v1", StringComparison.OrdinalIgnoreCase))
                ?? ordered[0];

        var match = ordered
            .Where(r => r.EffectiveFromDate <= admissionDate.Value)
            .OrderByDescending(r => r.EffectiveFromDate)
            .ThenByDescending(r => r.Version, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        return match
            ?? ordered.FirstOrDefault(r => string.Equals(r.Version, "v1", StringComparison.OrdinalIgnoreCase))
            ?? ordered[0];
    }
}

public sealed record RoundingConfig
{
    [JsonPropertyName("decimals")]
    public int Decimals { get; init; } = 0;

    [JsonPropertyName("mode")]
    public string Mode { get; init; } = "AwayFromZero";
}

public sealed record DecisionPolicyConfig
{
    [JsonPropertyName("precedence")]
    public List<string> Precedence { get; init; } = ["query", "reject", "approve_or_partial"];

    [JsonPropertyName("approvePayableRatioThreshold")]
    public decimal ApprovePayableRatioThreshold { get; init; } = 0.98m;
}

public sealed record WaitingPeriodsConfig
{
    [JsonPropertyName("initialIllnessDays")]
    public int InitialIllnessDays { get; init; } = 30;

    [JsonPropertyName("accidentsExemptFromInitial")]
    public bool AccidentsExemptFromInitial { get; init; } = true;

    [JsonPropertyName("specificConditionsMonths")]
    public int SpecificConditionsMonths { get; init; } = 24;

    [JsonPropertyName("specificConditionKeywords")]
    public List<string> SpecificConditionKeywords { get; init; } = [];
}

public sealed record ClaimTypeConfig
{
    [JsonPropertyName("applyRoomCap")]
    public bool ApplyRoomCap { get; init; } = true;

    [JsonPropertyName("applyWaitingPeriod")]
    public bool ApplyWaitingPeriod { get; init; } = true;

    [JsonPropertyName("subLimitCap")]
    public decimal? SubLimitCap { get; init; }
}

public sealed record CoPayRuleConfig
{
    [JsonPropertyName("ruleCode")]
    public string RuleCode { get; init; } = string.Empty;

    [JsonPropertyName("clause")]
    public string Clause { get; init; } = "6.1";

    [JsonPropertyName("match")]
    public CoPayMatchConfig Match { get; init; } = new();

    [JsonPropertyName("percent")]
    public decimal Percent { get; init; }

    [JsonPropertyName("stacking")]
    public string Stacking { get; init; } = "additive";
}

public sealed record CoPayMatchConfig
{
    [JsonPropertyName("plan")]
    public string? Plan { get; init; }

    [JsonPropertyName("claimType")]
    public string? ClaimType { get; init; }

    [JsonPropertyName("network")]
    public bool? Network { get; init; }

    [JsonPropertyName("minAge")]
    public int? MinAge { get; init; }

    [JsonPropertyName("maxAge")]
    public int? MaxAge { get; init; }
}

public sealed record PlanConfig
{
    [JsonPropertyName("policyDocument")]
    public string PolicyDocument { get; init; } = string.Empty;

    [JsonPropertyName("roomPerDayCap")]
    public CapConfig RoomPerDayCap { get; init; } = new();

    [JsonPropertyName("icuPerDayCap")]
    public CapConfig IcuPerDayCap { get; init; } = new();

    [JsonPropertyName("cataractCap")]
    public decimal? CataractCap { get; init; }

    [JsonPropertyName("clauses")]
    public PlanClausesConfig Clauses { get; init; } = new();
}

public sealed record CapConfig
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = "fixed";

    [JsonPropertyName("value")]
    public decimal Value { get; init; }

    public decimal ComputeDailyCap(decimal sumInsured) =>
        string.Equals(Type, "percent_of_sum_insured", StringComparison.OrdinalIgnoreCase)
            ? sumInsured * Value
            : Value;
}

public sealed record PlanClausesConfig
{
    [JsonPropertyName("roomCap")]
    public string RoomCap { get; init; } = "4.1";

    [JsonPropertyName("proportionate")]
    public string Proportionate { get; init; } = "4.2";

    [JsonPropertyName("cataract")]
    public string Cataract { get; init; } = "4.3";

    [JsonPropertyName("nonPayables")]
    public string NonPayables { get; init; } = "5.1";

    [JsonPropertyName("coPay")]
    public string CoPay { get; init; } = "6.1";

    [JsonPropertyName("fraudQuery")]
    public string FraudQuery { get; init; } = "7.4";
}
