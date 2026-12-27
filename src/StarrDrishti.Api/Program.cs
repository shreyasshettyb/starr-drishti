using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using StarrDrishti.Application.Contracts;
using StarrDrishti.Application.Interfaces;
using StarrDrishti.Domain.Adjudication;
using StarrDrishti.Domain.Copilot;
using StarrDrishti.Domain.Fraud;
using StarrDrishti.Domain.Validation;
using StarrDrishti.Infrastructure.Adjudication;
using StarrDrishti.Infrastructure.Ai;
using StarrDrishti.Infrastructure.Evals;
using StarrDrishti.Infrastructure.Persistence;
using StarrDrishti.Infrastructure.Security;
using StarrDrishti.Infrastructure.Soap;
using StarrDrishti.Infrastructure.Storage;
using StarrDrishti.Infrastructure.Workers;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddTransient<DatabaseMigrator>();
builder.Services.AddScoped<ClaimIntakeRepository>();

builder.Services.AddSingleton(_ => new LocalDocumentStorageOptions
{
    LocalStoragePath = builder.Configuration["LOCAL_STORAGE_PATH"] ?? "./.local_files",
    MaxUploadMb = int.TryParse(builder.Configuration["MAX_UPLOAD_MB"], out var mb) && mb > 0 ? mb : 25,
#if DEBUG
    AllowLocalFileUrls = string.Equals(builder.Configuration["ALLOW_LOCAL_FILE_URLS"], "true", StringComparison.OrdinalIgnoreCase)
#else
    AllowLocalFileUrls = false
#endif
});
builder.Services.AddSingleton<LocalDocumentStorage>();

builder.Services.AddSingleton(_ => new GeminiOptions
{
    ApiKey = builder.Configuration["GEMINI_API_KEY"] ?? string.Empty,
    PrimaryModel = builder.Configuration["GEMINI_PRIMARY_MODEL"] ?? "gemini-3.5-flash-lite",
    FallbackModel = builder.Configuration["GEMINI_FALLBACK_MODEL"] ?? "gemini-3.1-flash-lite",
    RpmLimit = int.TryParse(builder.Configuration["GEMINI_RPM_LIMIT"], out var rpm) && rpm > 0 ? rpm : 15
});
builder.Services.AddHttpClient<IDocumentIntelligenceProvider, GeminiDocumentIntelligenceProvider>(client =>
{
    client.Timeout = TimeSpan.FromMinutes(3);
});

builder.Services.AddHttpClient(StarrSoapClient.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(120);
})
.AddHttpMessageHandler(sp => new SoapResilienceHandler(
    sp.GetService<ILogger<SoapResilienceHandler>>()));

var runMode = (builder.Configuration["RUN_MODE"] ?? "all").Trim().ToLowerInvariant();
var runApi = runMode is "all" or "api";
var runWorkers = runMode is "all" or "worker";

builder.Services.Configure<HostOptions>(options =>
{
    options.ShutdownTimeout = TimeSpan.FromSeconds(45);
});

builder.Services.AddSingleton<ISoapCoreClient, StarrSoapClient>();
builder.Services.AddSingleton<DeterministicAdjudicationEngine>();
builder.Services.AddSingleton<FraudDetectionService>();
builder.Services.AddScoped<IFraudDetectionService, PostgresFraudDetectionService>();
builder.Services.AddScoped<IAdjudicationEngine, PostgresAdjudicationEngine>();
builder.Services.AddScoped<ClaimChatService>();
builder.Services.AddScoped<EvalRunnerService>();
if (runWorkers)
{
    builder.Services.AddHostedService<ClaimIngestionWorker>();
    builder.Services.AddHostedService<SoapOutboxWorker>();
}

// JWT Authentication (Zone 2 — Officer Workbench APIs)
var isMigrateOnly = args.Contains("--migrate-only", StringComparer.OrdinalIgnoreCase);
var jwtSigningKey = builder.Configuration["JWT_SIGNING_KEY"] ?? string.Empty;
var jwtIssuer = builder.Configuration["JWT_ISSUER"] ?? "starr-drishti";
var jwtAudience = builder.Configuration["JWT_AUDIENCE"] ?? "starr-workbench";

#if !DEBUG
if (Encoding.UTF8.GetByteCount(jwtSigningKey) < 32)
{
    if (isMigrateOnly)
    {
        jwtSigningKey = "migrate_only_unused_placeholder_key_32bytes";
    }
    else
    {
        throw new InvalidOperationException("JWT_SIGNING_KEY must be configured and at least 32 bytes in non-DEBUG builds.");
    }
}
#else
if (Encoding.UTF8.GetByteCount(jwtSigningKey) < 32)
{
    jwtSigningKey = "local_dev_jwt_signing_key_must_be_32_plus_chars_long";
}
#endif

var signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSigningKey));

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;
#if DEBUG
        options.RequireHttpsMetadata = false;
#else
        options.RequireHttpsMetadata = true;
#endif
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = signingKey,
            ValidateIssuer = true,
            ValidIssuer = jwtIssuer,
            ValidateAudience = true,
            ValidAudience = jwtAudience,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(1),
            RoleClaimType = "role"
        };
    });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("OfficerOrAdmin", policy =>
        policy.RequireAuthenticatedUser()
              .RequireRole("officer", "supervisor", "senior_officer", "admin"));
});

// CORS (explicit allow-list, no wildcard with credentials)
var configuredOrigins = (builder.Configuration["ALLOWED_ORIGINS"]
    ?? builder.Configuration["PUBLIC_BASE_URL"]
    ?? string.Empty)
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

#if DEBUG
var allowedOrigins = configuredOrigins
    .Concat(["http://localhost:5173", "http://localhost:8080", "http://localhost:3000"])
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .ToArray();
#else
var allowedOrigins = configuredOrigins;
#endif

builder.Services.AddCors(options =>
{
    options.AddPolicy("WorkbenchCors", policy =>
    {
        if (allowedOrigins.Length > 0)
        {
            policy.WithOrigins(allowedOrigins)
                  .WithMethods("GET", "POST", "PUT", "PATCH", "DELETE", "OPTIONS")
                  .WithHeaders("Authorization", "Content-Type")
                  .AllowCredentials();
        }
    });
});

var app = builder.Build();

var forwardedHeadersOptions = new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
};
forwardedHeadersOptions.KnownProxies.Clear();
forwardedHeadersOptions.KnownIPNetworks.Clear();
app.UseForwardedHeaders(forwardedHeadersOptions);

#if !DEBUG
app.UseHsts();
#endif

// Standard security headers
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    context.Response.Headers["X-XSS-Protection"] = "0";
    context.Response.Headers["Content-Security-Policy"] = context.Request.Path.StartsWithSegments("/api")
        ? "default-src 'none'; frame-ancestors 'none'"
        : "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; frame-src 'self' blob:; connect-src 'self'; frame-ancestors 'none'";
    await next();
});

if (runApi)
{
    app.UseDefaultFiles();
    app.UseStaticFiles();
    app.UseCors("WorkbenchCors");
    app.UseAuthentication();
    app.UseAuthorization();
}

// One-shot migration & seed mode for the Docker Compose `migrate` service
if (args.Contains("--migrate-only", StringComparer.OrdinalIgnoreCase))
{
    using var scope = app.Services.CreateScope();
    var migrator = scope.ServiceProvider.GetRequiredService<DatabaseMigrator>();
    await migrator.RunAsync();
    return;
}

var activeRuleVersion = app.Configuration["ACTIVE_RULE_VERSION"] ?? "v1";
var evalHookEnabled = string.Equals(
    app.Configuration["ENABLE_EVAL_HOOK"], "true", StringComparison.OrdinalIgnoreCase);

// Zone 2 Auth: Login endpoint (issues HS256 JWT)
app.MapPost("/api/auth/login", async (
    LoginRequest req,
    NpgsqlDataSource ds,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.Email) || string.IsNullOrWhiteSpace(req.Password))
        return Results.BadRequest(new { error = "email and password are required." });

    await using var conn = await ds.OpenConnectionAsync(ct);
    await using var cmd = new NpgsqlCommand("""
        SELECT id, email, display_name, role, password_hash
        FROM users
        WHERE lower(email) = lower(@email) AND is_active = TRUE
        LIMIT 1;
        """, conn);
    cmd.Parameters.AddWithValue("email", req.Email.Trim());

    await using var reader = await cmd.ExecuteReaderAsync(ct);
    if (!await reader.ReadAsync(ct))
        return Results.Unauthorized();

    var userId = reader.GetGuid(0);
    var email = reader.GetString(1);
    var displayName = reader.GetString(2);
    var role = reader.GetString(3);
    var passwordHash = reader.GetString(4);

    if (!PasswordHasher.Verify(req.Password, passwordHash))
        return Results.Unauthorized();

    var expiresAt = DateTimeOffset.UtcNow.AddHours(2);
    var claims = new[]
    {
        new Claim(JwtRegisteredClaimNames.Sub, userId.ToString()),
        new Claim(JwtRegisteredClaimNames.Email, email),
        new Claim(JwtRegisteredClaimNames.Name, displayName),
        new Claim("role", role),
        new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N"))
    };

    var creds = new SigningCredentials(signingKey, SecurityAlgorithms.HmacSha256);
    var jwt = new JwtSecurityToken(
        issuer: jwtIssuer,
        audience: jwtAudience,
        claims: claims,
        notBefore: DateTime.UtcNow,
        expires: expiresAt.UtcDateTime,
        signingCredentials: creds);

    var token = new JwtSecurityTokenHandler().WriteToken(jwt);

    return Results.Ok(new
    {
        token,
        email,
        display_name = displayName,
        role,
        access_token = token,
        token_type = "Bearer",
        expires_in = 7200,
        user = new { id = userId, email, display_name = displayName, role }
    });
});

// Health check (used by Docker Compose --wait and OCI uptime monitor)
app.MapGet("/api/health", async (NpgsqlDataSource ds, CancellationToken ct) =>
{
    await using var conn = await ds.OpenConnectionAsync(ct);
    var loadedRulesets = new List<object>();
    await using (var cmd = new NpgsqlCommand(
        "SELECT version, effective_from FROM policy_rulesets ORDER BY effective_from ASC, version ASC;", conn))
    await using (var reader = await cmd.ExecuteReaderAsync(ct))
    {
        while (await reader.ReadAsync(ct))
        {
            loadedRulesets.Add(new
            {
                version = reader.GetString(0),
                effective_from = reader.GetFieldValue<DateOnly>(1).ToString("yyyy-MM-dd")
            });
        }
    }

    return Results.Ok(new
    {
        status = "healthy",
        service = "StarrDrishti",
        run_mode = runMode,
        rule_version = activeRuleVersion,
        rule_routing = "admission_date",
        rule_versions = loadedRulesets,
        eval_hook_enabled = evalHookEnabled,
        timestamp = DateTimeOffset.UtcNow
    });
});

if (!runApi)
{
    app.Run();
    return;
}

// Zone 1: Evaluation Intake Hook
app.MapPost("/api/eval/claims", async (
    EvalClaimIntakeRequest req,
    ClaimIntakeRepository repo,
    CancellationToken ct) =>
{
    if (!evalHookEnabled)
        return Results.StatusCode(StatusCodes.Status403Forbidden);

    if (string.IsNullOrWhiteSpace(req.ClaimId) ||
        string.IsNullOrWhiteSpace(req.PolicyNumber) ||
        req.Files is null || req.Files.Count == 0)
    {
        return Results.BadRequest(new { error = "claim_id, policy_number, and at least one file URL are required." });
    }

    if (req.Files.Any(f => !IsSafeExternalUrl(f)))
    {
        return Results.BadRequest(new { error = "Every entry in files must be a valid public http or https URL." });
    }

    var result = await repo.EnqueueEvalClaimAsync(req, activeRuleVersion, ct);
    return Results.Accepted($"/api/eval/claims/{Uri.EscapeDataString(result.ClaimId)}", result);
});

// Zone 1: Evaluation Status Polling
app.MapGet("/api/eval/claims/{claimId}", async (
    string claimId,
    ClaimIntakeRepository repo,
    CancellationToken ct) =>
{
    if (!evalHookEnabled)
        return Results.StatusCode(StatusCodes.Status403Forbidden);

    var status = await repo.GetEvalClaimStatusAsync(claimId, ct);
    return status is null ? Results.NotFound(new { error = $"Claim '{claimId}' not found." }) : Results.Ok(status);
});

#if DEBUG
// Dev-only: SOAP GetPolicy smoke test
app.MapGet("/api/debug/soap/{policyNumber}", async (
    string policyNumber,
    ISoapCoreClient soapClient,
    CancellationToken ct) =>
{
    if (!evalHookEnabled)
        return Results.StatusCode(StatusCodes.Status403Forbidden);

    if (string.IsNullOrWhiteSpace(policyNumber))
        return Results.BadRequest(new { error = "policyNumber is required." });

    var snapshot = await soapClient.GetPolicyAsync(policyNumber, ct);
    return Results.Ok(snapshot);
});
#endif

// Zone 2 (JWT-Protected): Evaluation runner endpoints (gold_set_20 / m7_eval_set)
app.MapPost("/api/evals/run", async (
    EvalRunnerService evalRunner,
    string? ruleVersion,
    string? forceRuleVersion,
    string? dataset,
    string? notes,
    bool? persist,
    CancellationToken ct) =>
{
    var summary = await evalRunner.RunAsync(ruleVersion, notes, persist ?? false, dataset, forceRuleVersion, ct);
    return Results.Ok(summary);
})
.RequireAuthorization("OfficerOrAdmin");

app.MapPost("/api/claims/{id:guid}/readjudicate", async (
    Guid id,
    EvalRunnerService evalRunner,
    string? ruleVersion,
    bool? forceOverride,
    bool? force,
    CancellationToken ct) =>
{
    try
    {
        var result = await evalRunner.ReAdjudicateClaimAsync(
            id,
            ruleVersion,
            forceOverride ?? false,
            force ?? false,
            allowRequeue: true,
            ct);
        return result.Requeued
            ? Results.Accepted($"/api/claims/{id}", result)
            : Results.Ok(result);
    }
    catch (KeyNotFoundException ex)
    {
        return Results.NotFound(new { error = ex.Message });
    }
    catch (ReAdjudicateConflictException ex)
    {
        return Results.Conflict(new { error = ex.Message });
    }
})
.RequireAuthorization("OfficerOrAdmin");

app.MapGet("/api/evals/runs", async (
    EvalRunnerService evalRunner,
    int? limit,
    CancellationToken ct) =>
{
    var runs = await evalRunner.ListRunsAsync(limit ?? 20, ct);
    return Results.Ok(runs);
})
.RequireAuthorization("OfficerOrAdmin");

app.MapGet("/api/metrics/turnaround", async (
    NpgsqlDataSource ds,
    IConfiguration config,
    CancellationToken ct) =>
{
    var inCostPer1MUsd = decimal.TryParse(config["LLM_INPUT_COST_PER_1M_USD"], out var ic) && ic >= 0m ? ic : 0.10m;
    var outCostPer1MUsd = decimal.TryParse(config["LLM_OUTPUT_COST_PER_1M_USD"], out var oc) && oc >= 0m ? oc : 0.40m;
    var usdToInrRate = decimal.TryParse(config["USD_TO_INR_RATE"], out var fx) && fx > 0m ? fx : 92.86m;

    await using var conn = await ds.OpenConnectionAsync(ct);

    long totalClaims = 0, readyClaims = 0, reviewedClaims = 0, needsActionCount = 0;
    decimal avgAiMs = 0m, p95AiMs = 0m, avgReviewMs = 0m, avgEndToEndMs = 0m;
    decimal stpRatePct = 0m, overrideRatePct = 0m, avgCostInr = 0m;

    await using (var cmd = new NpgsqlCommand("""
        WITH ready_timings AS (
            SELECT
                c.id,
                COALESCE(
                    (
                        SELECT SUM((kv.value)::double precision)
                        FROM jsonb_each_text(c.stage_timings_ms) AS kv(key, value)
                        WHERE jsonb_typeof(c.stage_timings_ms) = 'object'
                          AND kv.value ~ '^-?[0-9]+(\.[0-9]+)?$'
                    ),
                    EXTRACT(EPOCH FROM (c.completed_at - c.created_at)) * 1000.0
                ) AS ai_processing_ms
            FROM claims c
            WHERE c.status = 'ready' AND c.completed_at IS NOT NULL
        )
        SELECT
            COUNT(*)::bigint AS total_claims,
            COUNT(*) FILTER (WHERE status = 'ready')::bigint AS ready_claims,
            COUNT(*) FILTER (WHERE reviewed_at IS NOT NULL)::bigint AS reviewed_claims,
            COUNT(*) FILTER (
                WHERE status = 'failed'
                   OR decision = 'query'
                   OR COALESCE(array_length(fraud_flags, 1), 0) > 0
                   OR (network_hospital IS NULL AND status = 'ready')
            )::bigint AS needs_action_count,
            COALESCE((SELECT AVG(ai_processing_ms) FROM ready_timings), 0) AS avg_ai_ms,
            COALESCE((SELECT percentile_cont(0.95) WITHIN GROUP (ORDER BY ai_processing_ms) FROM ready_timings), 0) AS p95_ai_ms,
            COALESCE(AVG(EXTRACT(EPOCH FROM (reviewed_at - completed_at)) * 1000.0) FILTER (WHERE reviewed_at IS NOT NULL AND completed_at IS NOT NULL), 0) AS avg_review_ms,
            COALESCE(AVG(EXTRACT(EPOCH FROM (reviewed_at - created_at)) * 1000.0) FILTER (WHERE reviewed_at IS NOT NULL), 0) AS avg_e2e_ms,
            COALESCE(
                100.0 * COUNT(*) FILTER (
                    WHERE status = 'ready'
                      AND decision IN ('approve', 'partial', 'reject')
                      AND override_reason IS NULL
                      AND COALESCE(array_length(fraud_flags, 1), 0) = 0
                ) / NULLIF(COUNT(*) FILTER (WHERE status = 'ready'), 0),
                0
            ) AS stp_rate_pct,
            COALESCE(
                100.0 * COUNT(*) FILTER (WHERE reviewed_at IS NOT NULL AND override_reason IS NOT NULL)
                / NULLIF(COUNT(*) FILTER (WHERE reviewed_at IS NOT NULL), 0),
                0
            ) AS override_rate_pct,
            COALESCE(AVG(COALESCE(llm_tokens_in, 0)) FILTER (WHERE status = 'ready'), 0) AS avg_tokens_in,
            COALESCE(AVG(COALESCE(llm_tokens_out, 0)) FILTER (WHERE status = 'ready'), 0) AS avg_tokens_out
        FROM claims;
        """, conn))
    {
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (await r.ReadAsync(ct))
        {
            totalClaims = r.GetInt64(0);
            readyClaims = r.GetInt64(1);
            reviewedClaims = r.GetInt64(2);
            needsActionCount = r.GetInt64(3);
            avgAiMs = Math.Round((decimal)r.GetDouble(4), 1);
            p95AiMs = Math.Round((decimal)r.GetDouble(5), 1);
            avgReviewMs = Math.Round((decimal)r.GetDouble(6), 1);
            avgEndToEndMs = Math.Round((decimal)r.GetDouble(7), 1);
            stpRatePct = Math.Round(r.GetDecimal(8), 2);
            overrideRatePct = Math.Round(r.GetDecimal(9), 2);
            var avgTokensIn = r.GetDecimal(10);
            var avgTokensOut = r.GetDecimal(11);
            var costUsd = (avgTokensIn / 1_000_000m) * inCostPer1MUsd + (avgTokensOut / 1_000_000m) * outCostPer1MUsd;
            avgCostInr = Math.Round(costUsd * usdToInrRate, 4);
        }
    }

    var avgStageTimings = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
    await using (var cmd = new NpgsqlCommand("""
        SELECT kv.key, AVG((kv.value)::numeric)
        FROM claims c,
             LATERAL jsonb_each_text(c.stage_timings_ms) AS kv(key, value)
        WHERE c.status = 'ready'
          AND c.stage_timings_ms IS NOT NULL
          AND jsonb_typeof(c.stage_timings_ms) = 'object'
          AND kv.value ~ '^-?[0-9]+(\.[0-9]+)?$'
        GROUP BY kv.key
        ORDER BY kv.key;
        """, conn))
    {
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            avgStageTimings[r.GetString(0)] = Math.Round(r.GetDecimal(1), 1);
        }
    }

    return Results.Ok(new
    {
        total_claims = totalClaims,
        ready_claims = readyClaims,
        reviewed_claims = reviewedClaims,
        needs_action_count = needsActionCount,
        avg_ai_processing_ms = avgAiMs,
        p95_ai_processing_ms = p95AiMs,
        avg_officer_review_ms = avgReviewMs,
        avg_end_to_end_ms = avgEndToEndMs,
        stp_rate_pct = stpRatePct,
        override_rate_pct = overrideRatePct,
        avg_stage_timings_ms = avgStageTimings,
        avg_cost_inr_per_claim = avgCostInr,
        usd_to_inr_rate = usdToInrRate
    });
})
.RequireAuthorization("OfficerOrAdmin");

// Zone 2 (JWT-Protected): Officer Workbench Claim APIs
app.MapGet("/api/claims", async (
    string? status,
    string? decision,
    string? search,
    NpgsqlDataSource ds,
    CancellationToken ct) =>
{
    await using var conn = await ds.OpenConnectionAsync(ct);
    var where = new List<string>();
    await using var cmd = new NpgsqlCommand { Connection = conn };

    if (!string.IsNullOrWhiteSpace(status))
    {
        where.Add("c.status = @status");
        cmd.Parameters.AddWithValue("status", status.Trim().ToLowerInvariant());
    }

    if (!string.IsNullOrWhiteSpace(decision))
    {
        where.Add("c.decision = @decision");
        cmd.Parameters.AddWithValue("decision", decision.Trim().ToLowerInvariant());
    }

    if (!string.IsNullOrWhiteSpace(search))
    {
        where.Add("(c.external_claim_id ILIKE @search OR c.policy_number ILIKE @search OR c.extracted_fields->>'patient_name' ILIKE @search OR c.policy_snapshot->>'patient_name' ILIKE @search)");
        cmd.Parameters.AddWithValue("search", $"%{search.Trim()}%");
    }

    var whereSql = where.Count > 0 ? $"WHERE {string.Join(" AND ", where)}" : string.Empty;
    cmd.CommandText = $"""
        SELECT
            c.id,
            c.external_claim_id,
            c.policy_number,
            COALESCE(c.extracted_fields->>'patient_name', c.policy_snapshot->>'patient_name') AS patient_name,
            c.status,
            c.decision,
            c.billed_amount,
            c.payable_amount,
            c.fraud_flags,
            (SELECT s.soap_status FROM soap_sync_records s WHERE s.claim_id = c.id ORDER BY s.decision_version DESC, s.created_at DESC LIMIT 1) AS soap_status,
            c.created_at,
            c.claim_type,
            c.network_hospital,
            c.decision_reason,
            c.rule_version,
            c.extracted_fields->>'hospital_name' AS hospital_name
        FROM claims c
        {whereSql}
        ORDER BY c.created_at DESC
        LIMIT 200;
        """;

    var rows = new List<(
        Guid Id,
        string ExternalClaimId,
        string PolicyNumber,
        string? PatientName,
        string Status,
        string? Decision,
        decimal? BilledAmount,
        decimal? PayableAmount,
        string[] FraudFlags,
        string? SoapStatus,
        DateTimeOffset CreatedAt,
        string ClaimType,
        bool? NetworkHospital,
        string? DecisionReason,
        string RuleVersion,
        string? HospitalName)>();

    await using (var reader = await cmd.ExecuteReaderAsync(ct))
    {
        while (await reader.ReadAsync(ct))
        {
            rows.Add((
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? (decimal?)null : reader.GetDecimal(6),
                reader.IsDBNull(7) ? (decimal?)null : reader.GetDecimal(7),
                reader.IsDBNull(8) ? Array.Empty<string>() : reader.GetFieldValue<string[]>(8),
                reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.GetFieldValue<DateTimeOffset>(10),
                reader.IsDBNull(11) ? "inpatient" : reader.GetString(11),
                reader.IsDBNull(12) ? (bool?)null : reader.GetBoolean(12),
                reader.IsDBNull(13) ? null : reader.GetString(13),
                reader.IsDBNull(14) ? "v1" : reader.GetString(14),
                reader.IsDBNull(15) ? null : reader.GetString(15)
            ));
        }
    }

    var networkHospitalsByRule = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
    var versionsNeedingLookup = rows
        .Where(r => !r.NetworkHospital.HasValue && !string.IsNullOrWhiteSpace(r.HospitalName))
        .Select(r => r.RuleVersion)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    if (versionsNeedingLookup.Length > 0)
    {
        await using var rsCmd = new NpgsqlCommand(
            "SELECT version, rules_json::text FROM policy_rulesets WHERE version = ANY(@versions);", conn);
        rsCmd.Parameters.AddWithValue("versions", versionsNeedingLookup);
        await using var rsReader = await rsCmd.ExecuteReaderAsync(ct);
        while (await rsReader.ReadAsync(ct))
        {
            var rulesCfg = RulesetConfig.FromJson(rsReader.GetString(1));
            networkHospitalsByRule[rsReader.GetString(0)] = new HashSet<string>(
                rulesCfg.NetworkHospitals.Select(h => h.Trim()),
                StringComparer.OrdinalIgnoreCase);
        }
    }

    var items = rows.Select(r =>
    {
        bool? effectiveNetwork = r.NetworkHospital;
        if (!effectiveNetwork.HasValue &&
            !string.IsNullOrWhiteSpace(r.HospitalName) &&
            networkHospitalsByRule.TryGetValue(r.RuleVersion, out var knownHospitals) &&
            knownHospitals.Contains(r.HospitalName.Trim()))
        {
            effectiveNetwork = true;
        }

        return (object)new
        {
            id = r.Id,
            external_claim_id = r.ExternalClaimId,
            policy_number = r.PolicyNumber,
            patient_name = r.PatientName,
            status = r.Status,
            decision = r.Decision,
            billed_amount = r.BilledAmount,
            payable_amount = r.PayableAmount,
            fraud_flags = r.FraudFlags,
            soap_status = r.SoapStatus,
            created_at = r.CreatedAt,
            claim_type = r.ClaimType,
            network_hospital = r.NetworkHospital,
            effective_network_hospital = effectiveNetwork,
            decision_reason = r.DecisionReason,
            rule_version = r.RuleVersion
        };
    }).ToList();

    return Results.Ok(items);
})
.RequireAuthorization("OfficerOrAdmin");

app.MapGet("/api/claims/{id:guid}", async (
    Guid id,
    NpgsqlDataSource ds,
    CancellationToken ct) =>
{
    await using var conn = await ds.OpenConnectionAsync(ct);

    object? claim = null;
    int currentSubmissionVersion = 1;
    await using (var cmd = new NpgsqlCommand("""
        SELECT
            id, external_claim_id, source, policy_number, network_hospital, claim_type,
            status, stage, decision_version, rule_version, decision,
            billed_amount, deducted_amount, payable_amount, override_reason,
            reviewed_by_user_id, reviewed_at,
            policy_snapshot::text, extracted_fields::text, fraud_flags, fraud_evidence::text,
            stage_timings_ms::text, llm_tokens_in, llm_tokens_out,
            error_message, created_at, updated_at, completed_at, submission_version,
            decision_reason
        FROM claims
        WHERE id = @id;
        """, conn))
    {
        cmd.Parameters.AddWithValue("id", id);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
            return Results.NotFound(new { error = $"Claim '{id}' not found." });

        currentSubmissionVersion = r.GetInt32(28);
        bool? networkHospital = r.IsDBNull(4) ? null : r.GetBoolean(4);
        var extractedJson = r.GetString(18);
        bool? effectiveNetworkHospital = networkHospital;
        if (!effectiveNetworkHospital.HasValue)
        {
            var ruleVer = r.GetString(9);
            await using var rsConn = await ds.OpenConnectionAsync(ct);
            await using var rsCmd = new NpgsqlCommand("SELECT rules_json::text FROM policy_rulesets WHERE version = @v", rsConn);
            rsCmd.Parameters.AddWithValue("v", ruleVer);
            var rsJson = await rsCmd.ExecuteScalarAsync(ct) as string;
            if (!string.IsNullOrWhiteSpace(rsJson))
            {
                var rulesCfg = RulesetConfig.FromJson(rsJson);
                using var extDoc = System.Text.Json.JsonDocument.Parse(extractedJson);
                if (extDoc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                    extDoc.RootElement.TryGetProperty("hospital_name", out var hn) &&
                    hn.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    var hospName = hn.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(hospName) &&
                        rulesCfg.NetworkHospitals.Any(h => string.Equals(h.Trim(), hospName, StringComparison.OrdinalIgnoreCase)))
                    {
                        effectiveNetworkHospital = true;
                    }
                }
            }
        }

        claim = new
        {
            id = r.GetGuid(0),
            external_claim_id = r.GetString(1),
            source = r.GetString(2),
            policy_number = r.GetString(3),
            network_hospital = networkHospital,
            effective_network_hospital = effectiveNetworkHospital,
            claim_type = r.GetString(5),
            decision_reason = r.IsDBNull(29) ? null : r.GetString(29),
            status = r.GetString(6),
            stage = r.GetString(7),
            decision_version = r.GetInt32(8),
            rule_version = r.GetString(9),
            decision = r.IsDBNull(10) ? null : r.GetString(10),
            billed_amount = r.IsDBNull(11) ? (decimal?)null : r.GetDecimal(11),
            deducted_amount = r.IsDBNull(12) ? (decimal?)null : r.GetDecimal(12),
            payable_amount = r.IsDBNull(13) ? (decimal?)null : r.GetDecimal(13),
            override_reason = r.IsDBNull(14) ? null : r.GetString(14),
            reviewed_by_user_id = r.IsDBNull(15) ? (Guid?)null : r.GetGuid(15),
            reviewed_at = r.IsDBNull(16) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(16),
            policy_snapshot = System.Text.Json.JsonSerializer.Deserialize<object>(r.GetString(17)),
            extracted_fields = System.Text.Json.JsonSerializer.Deserialize<object>(extractedJson),
            fraud_flags = r.IsDBNull(19) ? Array.Empty<string>() : r.GetFieldValue<string[]>(19),
            fraud_evidence = System.Text.Json.JsonSerializer.Deserialize<object>(r.GetString(20)),
            stage_timings_ms = System.Text.Json.JsonSerializer.Deserialize<object>(r.GetString(21)),
            llm_tokens_in = r.GetInt32(22),
            llm_tokens_out = r.GetInt32(23),
            error_message = r.IsDBNull(24) ? null : r.GetString(24),
            created_at = r.GetFieldValue<DateTimeOffset>(25),
            updated_at = r.GetFieldValue<DateTimeOffset>(26),
            completed_at = r.IsDBNull(27) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(27)
        };
    }

    var documents = new List<object>();
    await using (var cmd = new NpgsqlCommand("""
        SELECT id, original_filename, mime_type, file_size_bytes, page_count, processing_status, error_message, created_at
        FROM claim_documents
        WHERE claim_id = @id AND submission_version = @currentSubmissionVersion
        ORDER BY created_at ASC;
        """, conn))
    {
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("currentSubmissionVersion", currentSubmissionVersion);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            documents.Add(new
            {
                id = r.GetGuid(0),
                original_filename = r.GetString(1),
                mime_type = r.GetString(2),
                file_size_bytes = r.GetInt64(3),
                page_count = r.IsDBNull(4) ? (int?)null : r.GetInt32(4),
                processing_status = r.GetString(5),
                error_message = r.IsDBNull(6) ? null : r.GetString(6),
                created_at = r.GetFieldValue<DateTimeOffset>(7)
            });
        }
    }

    var pages = new List<object>();
    var pageMetaList = new List<(Guid DocumentId, string DocumentFilename, int PageNumber, string PageType)>();
    await using (var cmd = new NpgsqlCommand("""
        SELECT p.id, p.document_id, d.original_filename, p.page_number, p.page_type, p.detected_language, p.is_handwritten, p.confidence, p.raw_script_text, p.english_text
        FROM claim_pages p
        INNER JOIN claim_documents d ON d.id = p.document_id AND d.claim_id = p.claim_id
        WHERE p.claim_id = @id AND d.submission_version = @currentSubmissionVersion
        ORDER BY p.document_id, p.page_number ASC;
        """, conn))
    {
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("currentSubmissionVersion", currentSubmissionVersion);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var docId = r.GetGuid(1);
            var docFilename = r.GetString(2);
            var pageNum = r.GetInt32(3);
            var pageType = r.GetString(4);
            pageMetaList.Add((docId, docFilename, pageNum, pageType));
            pages.Add(new
            {
                id = r.GetGuid(0),
                document_id = docId,
                document_filename = docFilename,
                page_number = pageNum,
                page_type = pageType,
                detected_language = r.GetString(5),
                is_handwritten = r.GetBoolean(6),
                confidence = r.IsDBNull(7) ? (decimal?)null : r.GetDecimal(7),
                raw_script_text = r.IsDBNull(8) ? null : r.GetString(8),
                english_text = r.IsDBNull(9) ? null : r.GetString(9)
            });
        }
    }

    object? PickPage(params string[] preferredTypes)
    {
        foreach (var pt in preferredTypes)
        {
            var match = pageMetaList.FirstOrDefault(p => p.PageType.Contains(pt, StringComparison.OrdinalIgnoreCase));
            if (match.DocumentId != Guid.Empty)
            {
                return new
                {
                    document_id = match.DocumentId,
                    document_filename = match.DocumentFilename,
                    page_number = match.PageNumber,
                    page_type = match.PageType
                };
            }
        }
        if (pageMetaList.Count > 0)
        {
            var first = pageMetaList[0];
            return new
            {
                document_id = first.DocumentId,
                document_filename = first.DocumentFilename,
                page_number = first.PageNumber,
                page_type = first.PageType
            };
        }
        return null;
    }

    var fieldCitations = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
    {
        ["patient_name"] = PickPage("id", "discharge", "bill"),
        ["patient_age"] = PickPage("id", "discharge", "bill"),
        ["admission_date"] = PickPage("discharge", "bill"),
        ["discharge_date"] = PickPage("discharge", "bill"),
        ["primary_diagnosis"] = PickPage("discharge", "bill"),
        ["hospital_name"] = PickPage("discharge", "bill"),
        ["length_of_stay_days"] = PickPage("discharge", "bill"),
        ["total_billed"] = PickPage("bill", "discharge"),
        ["printed_bill_total"] = PickPage("bill", "discharge"),
        ["room_category"] = PickPage("bill", "discharge")
    };

    var lineItems = new List<object>();
    await using (var cmd = new NpgsqlCommand("""
        SELECT
            li.id, li.document_id, d.original_filename, li.source_page,
            li.description, li.charge_category, li.billed_amount, li.deducted_amount, li.payable_amount,
            li.deduction_rule_code, li.rule_trace_json::text, li.policy_citation::text,
            li.is_duplicate_within_claim, li.confidence
        FROM claim_line_items li
        LEFT JOIN claim_documents d ON d.id = li.document_id AND d.claim_id = li.claim_id
        WHERE li.claim_id = @id
        ORDER BY li.source_page ASC, li.id ASC;
        """, conn))
    {
        cmd.Parameters.AddWithValue("id", id);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            lineItems.Add(new
            {
                id = r.GetGuid(0),
                document_id = r.IsDBNull(1) ? (Guid?)null : r.GetGuid(1),
                document_filename = r.IsDBNull(2) ? null : r.GetString(2),
                source_page = r.GetInt32(3),
                description = r.GetString(4),
                charge_category = r.GetString(5),
                billed_amount = r.GetDecimal(6),
                deducted_amount = r.GetDecimal(7),
                payable_amount = r.GetDecimal(8),
                deduction_rule_code = r.IsDBNull(9) ? null : r.GetString(9),
                rule_trace_json = System.Text.Json.JsonSerializer.Deserialize<object>(r.GetString(10)),
                policy_citation = r.IsDBNull(11) ? null : System.Text.Json.JsonSerializer.Deserialize<object>(r.GetString(11)),
                is_duplicate_within_claim = r.GetBoolean(12),
                confidence = r.IsDBNull(13) ? (decimal?)null : r.GetDecimal(13)
            });
        }
    }

    var auditEvents = new List<object>();
    var fraudFlagsByVersion = new Dictionary<int, string[]>();
    await using (var cmd = new NpgsqlCommand("""
        SELECT id, actor_type, actor_label, event_type, payload_json::text, created_at
        FROM audit_events
        WHERE claim_id = @id
        ORDER BY created_at ASC, id ASC;
        """, conn))
    {
        cmd.Parameters.AddWithValue("id", id);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var eventType = r.GetString(3);
            var payloadText = r.GetString(4);
            if (string.Equals(eventType, "claim_readjudicated", StringComparison.OrdinalIgnoreCase))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(payloadText);
                var root = doc.RootElement;
                if (root.TryGetProperty("previous_decision_version", out var prevVerProp) &&
                    prevVerProp.TryGetInt32(out var prevVer) &&
                    root.TryGetProperty("previous_fraud_flags", out var prevFlagsProp) &&
                    prevFlagsProp.ValueKind == System.Text.Json.JsonValueKind.Array &&
                    !fraudFlagsByVersion.ContainsKey(prevVer))
                {
                    fraudFlagsByVersion[prevVer] = prevFlagsProp.EnumerateArray()
                        .Where(x => x.ValueKind == System.Text.Json.JsonValueKind.String)
                        .Select(x => x.GetString()!)
                        .ToArray();
                }

                if (root.TryGetProperty("decision_version", out var newVerProp) &&
                    newVerProp.TryGetInt32(out var newVer) &&
                    root.TryGetProperty("new_fraud_flags", out var newFlagsProp) &&
                    newFlagsProp.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    fraudFlagsByVersion[newVer] = newFlagsProp.EnumerateArray()
                        .Where(x => x.ValueKind == System.Text.Json.JsonValueKind.String)
                        .Select(x => x.GetString()!)
                        .ToArray();
                }
            }

            auditEvents.Add(new
            {
                id = r.GetInt64(0),
                actor_type = r.GetString(1),
                actor_label = r.GetString(2),
                event_type = eventType,
                payload_json = System.Text.Json.JsonSerializer.Deserialize<object>(payloadText),
                created_at = r.GetFieldValue<DateTimeOffset>(5)
            });
        }
    }

    object? soapSyncRecord = null;
    await using (var cmd = new NpgsqlCommand("""
        SELECT id, decision_version, idempotency_key, soap_status, core_reference_id,
               attempt_count, next_attempt_at, last_latency_ms, last_error, synced_at, created_at
        FROM soap_sync_records
        WHERE claim_id = @id
        ORDER BY decision_version DESC, created_at DESC
        LIMIT 1;
        """, conn))
    {
        cmd.Parameters.AddWithValue("id", id);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (await r.ReadAsync(ct))
        {
            soapSyncRecord = new
            {
                id = r.GetGuid(0),
                decision_version = r.GetInt32(1),
                idempotency_key = r.GetString(2),
                soap_status = r.GetString(3),
                core_reference_id = r.IsDBNull(4) ? null : r.GetString(4),
                attempt_count = r.GetInt32(5),
                next_attempt_at = r.GetFieldValue<DateTimeOffset>(6),
                last_latency_ms = r.IsDBNull(7) ? (int?)null : r.GetInt32(7),
                last_error = r.IsDBNull(8) ? null : r.GetString(8),
                synced_at = r.IsDBNull(9) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(9),
                created_at = r.GetFieldValue<DateTimeOffset>(10)
            };
        }
    }

    var adjudications = new List<object>();
    var currentClaimVersion = (int)((dynamic)claim).decision_version;
    var currentClaimFraudFlags = (string[])((dynamic)claim).fraud_flags;
    await using (var cmd = new NpgsqlCommand("""
        SELECT id, decision_version, rule_version, decision,
               billed_amount, deducted_amount, payable_amount, line_items_json::text, created_at
        FROM claim_adjudications
        WHERE claim_id = @id
        ORDER BY decision_version DESC, created_at DESC;
        """, conn))
    {
        cmd.Parameters.AddWithValue("id", id);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var decVer = r.GetInt32(1);
            var versionFraudFlags = fraudFlagsByVersion.TryGetValue(decVer, out var f)
                ? f
                : (decVer == currentClaimVersion ? currentClaimFraudFlags : Array.Empty<string>());

            adjudications.Add(new
            {
                id = r.GetInt64(0),
                decision_version = decVer,
                rule_version = r.GetString(2),
                decision = r.GetString(3),
                billed_amount = r.GetDecimal(4),
                deducted_amount = r.GetDecimal(5),
                payable_amount = r.GetDecimal(6),
                fraud_flags = versionFraudFlags,
                line_items_json = System.Text.Json.JsonSerializer.Deserialize<object>(r.GetString(7)),
                created_at = r.GetFieldValue<DateTimeOffset>(8)
            });
        }
    }

    return Results.Ok(new
    {
        claim,
        documents,
        pages,
        field_citations = fieldCitations,
        line_items = lineItems,
        fraud_flags = ((dynamic)claim).fraud_flags,
        audit_events = auditEvents,
        adjudications,
        soap_sync_record = soapSyncRecord
    });
})
.RequireAuthorization("OfficerOrAdmin");

app.MapGet("/api/claims/{id:guid}/documents/{docId:guid}/file", async (
    Guid id,
    Guid docId,
    NpgsqlDataSource ds,
    LocalDocumentStorageOptions storageOptions,
    CancellationToken ct) =>
{
    await using var conn = await ds.OpenConnectionAsync(ct);
    await using var cmd = new NpgsqlCommand("""
        SELECT storage_key, mime_type, original_filename
        FROM claim_documents
        WHERE id = @docId AND claim_id = @id
        LIMIT 1;
        """, conn);
    cmd.Parameters.AddWithValue("id", id);
    cmd.Parameters.AddWithValue("docId", docId);

    await using var r = await cmd.ExecuteReaderAsync(ct);
    if (!await r.ReadAsync(ct))
        return Results.NotFound(new { error = "Document not found." });

    var storageKey = r.GetString(0);
    var mimeType = r.IsDBNull(1) ? "application/octet-stream" : r.GetString(1);
    var filename = r.GetString(2);

    var basePath = Path.GetFullPath(storageOptions.LocalStoragePath);
    var fullPath = Path.GetFullPath(Path.Combine(basePath, storageKey));
    if (!fullPath.StartsWith(basePath, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
        return Results.NotFound(new { error = "Stored document file not found." });

    var ext = Path.GetExtension(fullPath).ToLowerInvariant();
    var contentType = ext switch
    {
        ".pdf" => "application/pdf",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        _ => mimeType
    };

    var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
    return Results.File(stream, contentType, filename, enableRangeProcessing: true);
})
.RequireAuthorization("OfficerOrAdmin");

app.MapPatch("/api/claims/{id:guid}/network", async (
    Guid id,
    UpdateNetworkRequest req,
    ClaimsPrincipal user,
    NpgsqlDataSource ds,
    EvalRunnerService evalRunner,
    CancellationToken ct) =>
{
    var subClaim = user.FindFirst(JwtRegisteredClaimNames.Sub)?.Value;
    Guid? userId = Guid.TryParse(subClaim, out var parsedUid) ? parsedUid : null;
    var actorLabel = user.FindFirst(JwtRegisteredClaimNames.Email)?.Value
        ?? user.FindFirst(JwtRegisteredClaimNames.Name)?.Value
        ?? "officer";

    await using var conn = await ds.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);

    bool? previousNetwork;
    await using (var selCmd = new NpgsqlCommand("SELECT network_hospital FROM claims WHERE id = @id FOR UPDATE;", conn, tx))
    {
        selCmd.Parameters.AddWithValue("id", id);
        await using var r = await selCmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
            return Results.NotFound(new { error = $"Claim '{id}' not found." });
        previousNetwork = r.IsDBNull(0) ? null : r.GetBoolean(0);
    }

    await using (var updCmd = new NpgsqlCommand("""
        UPDATE claims
        SET network_hospital = @network,
            updated_at = now()
        WHERE id = @id;
        """, conn, tx))
    {
        updCmd.Parameters.AddWithValue("id", id);
        updCmd.Parameters.AddWithValue("network", req.Network);
        await updCmd.ExecuteNonQueryAsync(ct);
    }

    var auditPayload = System.Text.Json.JsonSerializer.Serialize(new
    {
        previous_network_hospital = previousNetwork,
        new_network_hospital = req.Network
    });

    await using (var auditCmd = new NpgsqlCommand("""
        INSERT INTO audit_events (claim_id, actor_type, actor_user_id, actor_label, event_type, payload_json)
        VALUES (@id, 'user', @userId, @actorLabel, 'network_status_updated', @payload::jsonb);
        """, conn, tx))
    {
        auditCmd.Parameters.AddWithValue("id", id);
        auditCmd.Parameters.AddWithValue("userId", (object?)userId ?? DBNull.Value);
        auditCmd.Parameters.AddWithValue("actorLabel", actorLabel);
        auditCmd.Parameters.AddWithValue("payload", auditPayload);
        await auditCmd.ExecuteNonQueryAsync(ct);
    }

    await tx.CommitAsync(ct);

    try
    {
        var readj = await evalRunner.ReAdjudicateClaimAsync(
            id,
            ruleVersion: null,
            forceOverride: true,
            force: false,
            allowRequeue: false,
            ct);
        return Results.Ok(new
        {
            id,
            network_hospital = req.Network,
            readjudication = readj
        });
    }
    catch (KeyNotFoundException ex)
    {
        return Results.NotFound(new { error = ex.Message });
    }
})
.RequireAuthorization("OfficerOrAdmin");

app.MapPost("/api/claims/{id:guid}/chat", async (
    Guid id,
    ClaimChatRequest req,
    ClaimsPrincipal user,
    ClaimChatService chatService,
    CancellationToken ct) =>
{
    var message = req.Message?.Trim();
    if (string.IsNullOrWhiteSpace(message))
        return Results.BadRequest(new { error = "message is required." });

    if (message.Length > ClaimChatContextBuilder.MaxMessageLength)
        return Results.BadRequest(new { error = $"message must be {ClaimChatContextBuilder.MaxMessageLength} characters or fewer." });

    var subClaim = user.FindFirst(JwtRegisteredClaimNames.Sub)?.Value;
    Guid? userId = Guid.TryParse(subClaim, out var parsedUid) ? parsedUid : null;
    var actorLabel = user.FindFirst(JwtRegisteredClaimNames.Email)?.Value
        ?? user.FindFirst(JwtRegisteredClaimNames.Name)?.Value
        ?? "officer";

    try
    {
        var reply = await chatService.AskAsync(id, message, req.History, userId, actorLabel, ct);
        return Results.Ok(reply);
    }
    catch (KeyNotFoundException ex)
    {
        return Results.NotFound(new { error = ex.Message });
    }
    catch (GeminiRateLimitException)
    {
        return Results.Json(
            new { error = "Copilot is temporarily busy (rate limit reached). Please try again in a moment." },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch (ClaimChatInvalidResponseException)
    {
        return Results.Json(
            new { error = "Copilot returned an invalid response. Please try asking again." },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch (Exception ex) when (ex is TaskCanceledException or TimeoutException or HttpRequestException or InvalidOperationException)
    {
        return Results.Json(
            new { error = "Copilot is temporarily unavailable. Please try again shortly." },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
})
.RequireAuthorization("OfficerOrAdmin");

app.MapPost("/api/claims/{id:guid}/decision", async (
    Guid id,
    OfficerDecisionRequest req,
    ClaimsPrincipal user,
    NpgsqlDataSource ds,
    CancellationToken ct) =>
{
    var allowedDecisions = new[] { "approve", "partial", "reject", "query" };
    var normalizedDecision = req.Decision?.Trim().ToLowerInvariant();
    if (string.IsNullOrWhiteSpace(normalizedDecision) || !allowedDecisions.Contains(normalizedDecision))
        return Results.BadRequest(new { error = "decision must be one of: approve, partial, reject, query." });

    if (req.PayableAmount < 0)
        return Results.BadRequest(new { error = "payable_amount cannot be negative." });

    var subClaim = user.FindFirst(JwtRegisteredClaimNames.Sub)?.Value;
    Guid? userId = Guid.TryParse(subClaim, out var parsedUid) ? parsedUid : null;
    var actorLabel = user.FindFirst(JwtRegisteredClaimNames.Email)?.Value
        ?? user.FindFirst(JwtRegisteredClaimNames.Name)?.Value
        ?? "officer";

    await using var conn = await ds.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);

    string ruleVersion;
    int currentVersion;
    string? prevDecision;
    decimal prevBilled;
    decimal? prevPayable;

    await using (var cmd = new NpgsqlCommand("""
        SELECT rule_version, decision_version, decision, COALESCE(billed_amount, 0), payable_amount
        FROM claims
        WHERE id = @id
        FOR UPDATE;
        """, conn, tx))
    {
        cmd.Parameters.AddWithValue("id", id);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
            return Results.NotFound(new { error = $"Claim '{id}' not found." });

        ruleVersion = r.GetString(0);
        currentVersion = r.GetInt32(1);
        prevDecision = r.IsDBNull(2) ? null : r.GetString(2);
        prevBilled = r.GetDecimal(3);
        prevPayable = r.IsDBNull(4) ? (decimal?)null : r.GetDecimal(4);
    }

    var isChanged = !string.Equals(prevDecision, normalizedDecision, StringComparison.OrdinalIgnoreCase)
        || prevPayable != req.PayableAmount;

    if (isChanged && string.IsNullOrWhiteSpace(req.OverrideReason))
    {
        return Results.BadRequest(new { error = "Please enter a brief reason explaining why you are overriding the decision or payable amount." });
    }

    var nextVersion = currentVersion + 1;
    var deducted = Math.Max(0, prevBilled - req.PayableAmount);

    await using (var cmd = new NpgsqlCommand("""
        UPDATE claims
        SET decision = @decision,
            payable_amount = @payable,
            deducted_amount = @deducted,
            decision_version = @version,
            override_reason = @reason,
            reviewed_by_user_id = @userId,
            reviewed_at = now()
        WHERE id = @id;
        """, conn, tx))
    {
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("decision", normalizedDecision);
        cmd.Parameters.AddWithValue("payable", req.PayableAmount);
        cmd.Parameters.AddWithValue("deducted", deducted);
        cmd.Parameters.AddWithValue("version", nextVersion);
        cmd.Parameters.AddWithValue("reason", (object?)req.OverrideReason?.Trim() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("userId", (object?)userId ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    string lineItemsJson;
    await using (var cmd = new NpgsqlCommand("""
        SELECT COALESCE(jsonb_agg(jsonb_build_object(
            'description', description,
            'charge_category', charge_category,
            'billed_amount', billed_amount,
            'deducted_amount', deducted_amount,
            'payable_amount', payable_amount,
            'deduction_rule_code', deduction_rule_code
        )), '[]'::jsonb)::text
        FROM claim_line_items
        WHERE claim_id = @id;
        """, conn, tx))
    {
        cmd.Parameters.AddWithValue("id", id);
        lineItemsJson = (string?)await cmd.ExecuteScalarAsync(ct) ?? "[]";
    }

    await using (var cmd = new NpgsqlCommand("""
        INSERT INTO claim_adjudications (
            claim_id, decision_version, rule_version, decision,
            billed_amount, deducted_amount, payable_amount, line_items_json, created_by
        )
        VALUES (
            @id, @version, @ruleVersion, @decision,
            @billed, @deducted, @payable, @lineItemsJson::jsonb, @userId
        );
        """, conn, tx))
    {
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("version", nextVersion);
        cmd.Parameters.AddWithValue("ruleVersion", ruleVersion);
        cmd.Parameters.AddWithValue("decision", normalizedDecision);
        cmd.Parameters.AddWithValue("billed", prevBilled);
        cmd.Parameters.AddWithValue("deducted", deducted);
        cmd.Parameters.AddWithValue("payable", req.PayableAmount);
        cmd.Parameters.AddWithValue("lineItemsJson", lineItemsJson);
        cmd.Parameters.AddWithValue("userId", (object?)userId ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    var auditPayload = System.Text.Json.JsonSerializer.Serialize(new
    {
        previous_decision = prevDecision,
        new_decision = normalizedDecision,
        previous_payable = prevPayable,
        new_payable = req.PayableAmount,
        decision_version = nextVersion,
        override_reason = req.OverrideReason?.Trim()
    });

    await using (var cmd = new NpgsqlCommand("""
        INSERT INTO audit_events (claim_id, actor_type, actor_user_id, actor_label, event_type, payload_json)
        VALUES (@id, 'user', @userId, @actorLabel, 'officer_decision', @payload::jsonb);
        """, conn, tx))
    {
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("userId", (object?)userId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("actorLabel", actorLabel);
        cmd.Parameters.AddWithValue("payload", auditPayload);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    var idempotencyKey = $"{id:N}:v{nextVersion}";
    await using (var cmd = new NpgsqlCommand("""
        INSERT INTO soap_sync_records (claim_id, decision_version, idempotency_key, soap_status, next_attempt_at)
        VALUES (@id, @version, @idemKey, 'pending', now());
        """, conn, tx))
    {
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("version", nextVersion);
        cmd.Parameters.AddWithValue("idemKey", idempotencyKey);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    await tx.CommitAsync(ct);

    return Results.Ok(new
    {
        id,
        decision = normalizedDecision,
        payable_amount = req.PayableAmount,
        deducted_amount = deducted,
        decision_version = nextVersion,
        override_reason = req.OverrideReason?.Trim(),
        soap_status = "pending"
    });
})
.RequireAuthorization("OfficerOrAdmin");

app.MapPost("/api/claims/{id:guid}/soap-retry", async (
    Guid id,
    ClaimsPrincipal user,
    NpgsqlDataSource ds,
    CancellationToken ct) =>
{
    var subClaim = user.FindFirst(JwtRegisteredClaimNames.Sub)?.Value;
    Guid? userId = Guid.TryParse(subClaim, out var parsedUid) ? parsedUid : null;
    var actorLabel = user.FindFirst(JwtRegisteredClaimNames.Email)?.Value
        ?? user.FindFirst(JwtRegisteredClaimNames.Name)?.Value
        ?? "officer";

    await using var conn = await ds.OpenConnectionAsync(ct);
    await using var cmd = new NpgsqlCommand("""
        UPDATE soap_sync_records
        SET soap_status = 'pending',
            next_attempt_at = now(),
            last_error = NULL
        WHERE id = (
            SELECT id FROM soap_sync_records
            WHERE claim_id = @id AND soap_status = 'failed'
            ORDER BY decision_version DESC, created_at DESC
            LIMIT 1
        )
        RETURNING id, decision_version, soap_status;
        """, conn);
    cmd.Parameters.AddWithValue("id", id);

    await using var r = await cmd.ExecuteReaderAsync(ct);
    if (!await r.ReadAsync(ct))
        return Results.NotFound(new { error = "No failed SOAP sync record found for this claim." });

    var recordId = r.GetGuid(0);
    var version = r.GetInt32(1);
    var soapStatus = r.GetString(2);
    await r.CloseAsync();

    await using (var auditCmd = new NpgsqlCommand("""
        INSERT INTO audit_events (claim_id, actor_type, actor_user_id, actor_label, event_type, payload_json)
        VALUES (@id, 'user', @userId, @actorLabel, 'soap_retry_requested', @payload::jsonb);
        """, conn))
    {
        auditCmd.Parameters.AddWithValue("id", id);
        auditCmd.Parameters.AddWithValue("userId", (object?)userId ?? DBNull.Value);
        auditCmd.Parameters.AddWithValue("actorLabel", actorLabel);
        auditCmd.Parameters.AddWithValue("payload", System.Text.Json.JsonSerializer.Serialize(new { soap_sync_record_id = recordId, decision_version = version }));
        await auditCmd.ExecuteNonQueryAsync(ct);
    }

    return Results.Ok(new { id = recordId, claim_id = id, decision_version = version, soap_status = soapStatus });
})
.RequireAuthorization("OfficerOrAdmin");

app.MapPost("/api/claims/{id:guid}/soap-reconcile", async (
    Guid id,
    ClaimsPrincipal user,
    NpgsqlDataSource ds,
    ISoapCoreClient soapClient,
    CancellationToken ct) =>
{
    var subClaim = user.FindFirst(JwtRegisteredClaimNames.Sub)?.Value;
    Guid? userId = Guid.TryParse(subClaim, out var parsedUid) ? parsedUid : null;
    var actorLabel = user.FindFirst(JwtRegisteredClaimNames.Email)?.Value
        ?? user.FindFirst(JwtRegisteredClaimNames.Name)?.Value
        ?? "officer";

    await using var conn = await ds.OpenConnectionAsync(ct);
    string? externalClaimId;
    await using (var cmd = new NpgsqlCommand("SELECT external_claim_id FROM claims WHERE id = @id;", conn))
    {
        cmd.Parameters.AddWithValue("id", id);
        externalClaimId = (string?)await cmd.ExecuteScalarAsync(ct);
    }

    if (externalClaimId is null)
        return Results.NotFound(new { error = $"Claim '{id}' not found." });

    var soapStatus = await soapClient.GetClaimStatusAsync(externalClaimId, ct);

    await using (var cmd = new NpgsqlCommand("""
        UPDATE soap_sync_records
        SET core_reference_id = COALESCE(@coreRef, core_reference_id),
            core_status_raw = @coreRaw,
            last_latency_ms = @latency,
            reconciled_at = now()
        WHERE id = (
            SELECT id FROM soap_sync_records
            WHERE claim_id = @id
            ORDER BY decision_version DESC, created_at DESC
            LIMIT 1
        );
        """, conn))
    {
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("coreRef", (object?)soapStatus.CoreReferenceId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("coreRaw", (object?)soapStatus.CoreStatusRaw ?? DBNull.Value);
        cmd.Parameters.AddWithValue("latency", soapStatus.LatencyMs);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    await using (var auditCmd = new NpgsqlCommand("""
        INSERT INTO audit_events (claim_id, actor_type, actor_user_id, actor_label, event_type, payload_json)
        VALUES (@id, 'user', @userId, @actorLabel, 'soap_reconciled', @payload::jsonb);
        """, conn))
    {
        auditCmd.Parameters.AddWithValue("id", id);
        auditCmd.Parameters.AddWithValue("userId", (object?)userId ?? DBNull.Value);
        auditCmd.Parameters.AddWithValue("actorLabel", actorLabel);
        auditCmd.Parameters.AddWithValue("payload", System.Text.Json.JsonSerializer.Serialize(new
        {
            core_reference_id = soapStatus.CoreReferenceId,
            core_status_raw = soapStatus.CoreStatusRaw,
            latency_ms = soapStatus.LatencyMs
        }));
        await auditCmd.ExecuteNonQueryAsync(ct);
    }

    return Results.Ok(soapStatus);
})
.RequireAuthorization("OfficerOrAdmin");

app.MapPost("/api/claims", async (
    HttpRequest request,
    ClaimsPrincipal user,
    NpgsqlDataSource ds,
    LocalDocumentStorageOptions storageOptions,
    CancellationToken ct) =>
{
    if (!request.HasFormContentType)
        return Results.BadRequest(new { error = "multipart/form-data is required." });

    var form = await request.ReadFormAsync(ct);
    var policyNumber = form["policy_number"].ToString().Trim();
    var externalClaimId = form["external_claim_id"].ToString().Trim();
    var claimType = string.IsNullOrWhiteSpace(form["claim_type"]) ? "inpatient" : form["claim_type"].ToString().Trim();
    var rawNetwork = form["network_hospital"].ToString().Trim();
    bool? networkHospital = rawNetwork.ToLowerInvariant() switch
    {
        "true" => true,
        "false" => false,
        _ => null
    };

    if (string.IsNullOrWhiteSpace(policyNumber))
        return Results.BadRequest(new { error = "policy_number is required." });

    if (form.Files.Count == 0)
        return Results.BadRequest(new { error = "At least one file is required." });

    if (string.IsNullOrWhiteSpace(externalClaimId))
        externalClaimId = $"WB-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";

    var maxBytes = storageOptions.MaxUploadMb * 1024L * 1024L;
    var validatedFiles = new List<(IFormFile File, byte[] Bytes, string DetectedMime)>(form.Files.Count);
    foreach (var file in form.Files)
    {
        if (file.Length <= 0 || file.Length > maxBytes)
            return Results.BadRequest(new { error = $"File '{file.FileName}' must be between 1 byte and {storageOptions.MaxUploadMb} MB." });

        using var ms = new MemoryStream((int)file.Length);
        await file.CopyToAsync(ms, ct);
        var bytes = ms.ToArray();

        var validation = DocumentValidator.ValidateBytes(bytes, file.FileName, maxBytes);
        if (!validation.IsValid)
            return Results.BadRequest(new { error = validation.ErrorMessage ?? $"File '{file.FileName}' is corrupted or unsupported." });

        validatedFiles.Add((file, bytes, validation.DetectedMimeType!));
    }

    var claimId = Guid.NewGuid();
    var basePath = Path.GetFullPath(storageOptions.LocalStoragePath);
    var claimDir = Path.Combine(basePath, claimId.ToString());
    Directory.CreateDirectory(claimDir);

    var subClaim = user.FindFirst(JwtRegisteredClaimNames.Sub)?.Value;
    Guid? userId = Guid.TryParse(subClaim, out var parsedUid) ? parsedUid : null;
    var actorLabel = user.FindFirst(JwtRegisteredClaimNames.Email)?.Value
        ?? user.FindFirst(JwtRegisteredClaimNames.Name)?.Value
        ?? "officer";

    try
    {
        await using var conn = await ds.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO claims (
                id, external_claim_id, source, policy_number, network_hospital, claim_type,
                status, stage, rule_version, next_attempt_at
            )
            VALUES (
                @id, @extId, 'workbench', @policy, @network, @claimType,
                'queued', 'queued', @ruleVersion, now()
            );
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("id", claimId);
            cmd.Parameters.AddWithValue("extId", externalClaimId);
            cmd.Parameters.AddWithValue("policy", policyNumber);
            cmd.Parameters.AddWithValue("network", (object?)networkHospital ?? DBNull.Value);
            cmd.Parameters.AddWithValue("claimType", claimType);
            cmd.Parameters.AddWithValue("ruleVersion", activeRuleVersion);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        foreach (var (file, bytes, detectedMime) in validatedFiles)
        {
            var docId = Guid.NewGuid();
            var safeName = Path.GetFileName(file.FileName).Replace(' ', '_');
            var storageKey = Path.Combine(claimId.ToString(), $"{docId}_{safeName}");
            var fullPath = Path.Combine(basePath, storageKey);

            await File.WriteAllBytesAsync(fullPath, bytes, ct);
            var sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));

            await using var docCmd = new NpgsqlCommand("""
                INSERT INTO claim_documents (
                    id, claim_id, submission_version, original_filename, mime_type,
                    file_size_bytes, file_sha256, storage_key, processing_status
                )
                VALUES (@docId, @claimId, 1, @filename, @mime, @size, @sha, @storageKey, 'pending');
                """, conn, tx);
            docCmd.Parameters.AddWithValue("docId", docId);
            docCmd.Parameters.AddWithValue("claimId", claimId);
            docCmd.Parameters.AddWithValue("filename", file.FileName);
            docCmd.Parameters.AddWithValue("mime", detectedMime);
            docCmd.Parameters.AddWithValue("size", (long)bytes.Length);
            docCmd.Parameters.AddWithValue("sha", sha256);
            docCmd.Parameters.AddWithValue("storageKey", storageKey);
            await docCmd.ExecuteNonQueryAsync(ct);
        }

        await using (var auditCmd = new NpgsqlCommand("""
            INSERT INTO audit_events (claim_id, actor_type, actor_user_id, actor_label, event_type, payload_json)
            VALUES (@id, 'user', @userId, @actorLabel, 'workbench_claim_uploaded', @payload::jsonb);
            """, conn, tx))
        {
            auditCmd.Parameters.AddWithValue("id", claimId);
            auditCmd.Parameters.AddWithValue("userId", (object?)userId ?? DBNull.Value);
            auditCmd.Parameters.AddWithValue("actorLabel", actorLabel);
            auditCmd.Parameters.AddWithValue("payload", System.Text.Json.JsonSerializer.Serialize(new
            {
                external_claim_id = externalClaimId,
                policy_number = policyNumber,
                file_count = validatedFiles.Count
            }));
            await auditCmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return Results.Accepted($"/api/claims/{claimId}", new { id = claimId, external_claim_id = externalClaimId, status = "queued" });
    }
    catch
    {
        if (Directory.Exists(claimDir))
        {
            try { Directory.Delete(claimDir, recursive: true); } catch { /* ignore cleanup failure */ }
        }
        throw;
    }
})
.RequireAuthorization("OfficerOrAdmin");

app.MapFallbackToFile("index.html");

app.Run();

static bool IsSafeExternalUrl(string rawUrl)
{
    if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
        (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
    {
        return false;
    }

#if !DEBUG
    if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        return false;

    if (IPAddress.TryParse(uri.Host, out var ip))
    {
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
            return false;

        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            // Block RFC1918 private, link-local (169.254.x.x incl. cloud metadata), and 0.0.0.0/8
            if (bytes[0] == 10 ||
                bytes[0] == 0 ||
                bytes[0] == 127 ||
                (bytes[0] == 169 && bytes[1] == 254) ||
                (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                (bytes[0] == 192 && bytes[1] == 168))
            {
                return false;
            }
        }
        else if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast)
        {
            return false;
        }
    }
#endif

    return true;
}

sealed record LoginRequest(string Email, string Password);
sealed record ClaimChatRequest(
    [property: System.Text.Json.Serialization.JsonPropertyName("message")] string Message,
    [property: System.Text.Json.Serialization.JsonPropertyName("history")] IReadOnlyList<ClaimChatMessageInput>? History = null);
sealed record UpdateNetworkRequest(
    [property: System.Text.Json.Serialization.JsonPropertyName("network")] bool Network);
sealed record OfficerDecisionRequest(
    [property: System.Text.Json.Serialization.JsonPropertyName("decision")] string Decision,
    [property: System.Text.Json.Serialization.JsonPropertyName("payable_amount")] decimal PayableAmount,
    [property: System.Text.Json.Serialization.JsonPropertyName("override_reason")] string? OverrideReason);