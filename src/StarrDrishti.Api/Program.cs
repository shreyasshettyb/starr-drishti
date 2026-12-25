using Npgsql;
using StarrDrishti.Application.Contracts;
using StarrDrishti.Application.Interfaces;
using StarrDrishti.Domain.Adjudication;
using StarrDrishti.Domain.Fraud;
using StarrDrishti.Infrastructure.Adjudication;
using StarrDrishti.Infrastructure.Ai;
using StarrDrishti.Infrastructure.Evals;
using StarrDrishti.Infrastructure.Persistence;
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
    AllowLocalFileUrls = string.Equals(builder.Configuration["ALLOW_LOCAL_FILE_URLS"], "true", StringComparison.OrdinalIgnoreCase)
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

var app = builder.Build();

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

    if (req.Files.Any(f => !Uri.TryCreate(f, UriKind.Absolute, out var uri) ||
                           (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
    {
        return Results.BadRequest(new { error = "Every entry in files must be a valid http or https URL." });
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

// Evaluation runner endpoints (gold_set_20)
app.MapPost("/api/evals/run", async (
    EvalRunnerService evalRunner,
    string? ruleVersion,
    string? notes,
    CancellationToken ct) =>
{
    var summary = await evalRunner.RunAsync(ruleVersion, notes, ct);
    return Results.Ok(summary);
});

app.MapGet("/api/evals/runs", async (
    EvalRunnerService evalRunner,
    int? limit,
    CancellationToken ct) =>
{
    var runs = await evalRunner.ListRunsAsync(limit ?? 20, ct);
    return Results.Ok(runs);
});

app.Run();