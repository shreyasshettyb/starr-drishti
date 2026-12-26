using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using StarrDrishti.Application.Contracts;
using StarrDrishti.Application.Interfaces;
using StarrDrishti.Domain.Adjudication;
using StarrDrishti.Domain.Fraud;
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
    client.Timeout = TimeSpan.FromSeconds(75);
})
.AddHttpMessageHandler(() => new SoapResilienceHandler());

builder.Services.AddSingleton<ISoapCoreClient, StarrSoapClient>();
builder.Services.AddSingleton<DeterministicAdjudicationEngine>();
builder.Services.AddSingleton<FraudDetectionService>();
builder.Services.AddScoped<IFraudDetectionService, PostgresFraudDetectionService>();
builder.Services.AddScoped<IAdjudicationEngine, PostgresAdjudicationEngine>();
builder.Services.AddScoped<EvalRunnerService>();
builder.Services.AddHostedService<ClaimIngestionWorker>();
builder.Services.AddHostedService<SoapOutboxWorker>();

// JWT Authentication (Zone 2 — Officer Workbench APIs)
var jwtSigningKey = builder.Configuration["JWT_SIGNING_KEY"] ?? string.Empty;
var jwtIssuer = builder.Configuration["JWT_ISSUER"] ?? "starr-drishti";
var jwtAudience = builder.Configuration["JWT_AUDIENCE"] ?? "starr-workbench";

#if !DEBUG
if (Encoding.UTF8.GetByteCount(jwtSigningKey) < 32)
{
    throw new InvalidOperationException("JWT_SIGNING_KEY must be configured and at least 32 bytes in non-DEBUG builds.");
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

#if !DEBUG
app.UseHsts();
app.UseHttpsRedirection();
#endif

// Standard security headers
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    context.Response.Headers["X-XSS-Protection"] = "0";
    context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";
    await next();
});

app.UseCors("WorkbenchCors");
app.UseAuthentication();
app.UseAuthorization();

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
    await using var cmd = new NpgsqlCommand("SELECT 1;", conn);
    await cmd.ExecuteScalarAsync(ct);

    return Results.Ok(new
    {
        status = "healthy",
        service = "StarrDrishti",
        rule_version = activeRuleVersion,
        eval_hook_enabled = evalHookEnabled,
        timestamp = DateTimeOffset.UtcNow
    });
});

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

// Zone 2 (JWT-Protected): Evaluation runner endpoints (gold_set_20)
app.MapPost("/api/evals/run", async (
    EvalRunnerService evalRunner,
    string? ruleVersion,
    string? notes,
    CancellationToken ct) =>
{
    var summary = await evalRunner.RunAsync(ruleVersion, notes, ct);
    return Results.Ok(summary);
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