using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
using StarrDrishti.Infrastructure.Security;

namespace StarrDrishti.Infrastructure.Persistence;

public sealed class DatabaseMigrator(
    NpgsqlDataSource dataSource,
    IConfiguration configuration,
    ILogger<DatabaseMigrator> logger)
{
    public async Task RunAsync(CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);

        await EnsureSchemaMigrationsTableAsync(conn, ct);

        string dbDir = ResolveDirectory("db");
        await ApplyMigrationsAsync(conn, dbDir, ct);

        string rulesDir = ResolveDirectory("rules");
        await UpsertRulesetsAsync(conn, rulesDir, ct);

        bool demoSeed = string.Equals(configuration["ENABLE_DEMO_SEED"], "true", StringComparison.OrdinalIgnoreCase);
        if (demoSeed)
        {
            await SeedDemoUsersAsync(conn, ct);
        }
    }

    private static async Task EnsureSchemaMigrationsTableAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        const string sql = """
            CREATE TABLE IF NOT EXISTS schema_migrations (
                version         TEXT PRIMARY KEY,
                filename        TEXT NOT NULL,
                checksum_sha256 CHAR(64) NOT NULL,
                applied_at      TIMESTAMPTZ NOT NULL DEFAULT now()
            );
            """;
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task ApplyMigrationsAsync(NpgsqlConnection conn, string dbDir, CancellationToken ct)
    {
        if (!Directory.Exists(dbDir))
        {
            logger.LogWarning("Migrations directory not found: {DbDir}", dbDir);
            return;
        }

        var files = Directory.GetFiles(dbDir, "*.sql")
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .ToArray();

        foreach (var file in files)
        {
            string filename = Path.GetFileName(file);
            string version = Path.GetFileNameWithoutExtension(file);
            string sql = await File.ReadAllTextAsync(file, ct);
            string checksum = ComputeSha256Hex(sql);

            await using var checkCmd = new NpgsqlCommand(
                "SELECT checksum_sha256 FROM schema_migrations WHERE version = @version;", conn);
            checkCmd.Parameters.AddWithValue("version", version);
            var existing = await checkCmd.ExecuteScalarAsync(ct) as string;

            if (existing is not null)
            {
                if (!string.Equals(existing.Trim(), checksum, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Migration checksum mismatch for '{filename}'. Applied: {existing.Trim()}, Current: {checksum}");
                }
                logger.LogInformation("Migration {Filename} already applied; skipping.", filename);
                continue;
            }

            logger.LogInformation("Applying migration {Filename}...", filename);
            await using var tx = await conn.BeginTransactionAsync(ct);

            await using (var applyCmd = new NpgsqlCommand(sql, conn, tx))
            {
                await applyCmd.ExecuteNonQueryAsync(ct);
            }

            await using (var recordCmd = new NpgsqlCommand("""
                INSERT INTO schema_migrations (version, filename, checksum_sha256)
                VALUES (@version, @filename, @checksum);
                """, conn, tx))
            {
                recordCmd.Parameters.AddWithValue("version", version);
                recordCmd.Parameters.AddWithValue("filename", filename);
                recordCmd.Parameters.AddWithValue("checksum", checksum);
                await recordCmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
            logger.LogInformation("Applied migration {Filename}.", filename);
        }
    }

    private async Task UpsertRulesetsAsync(NpgsqlConnection conn, string rulesDir, CancellationToken ct)
    {
        if (!Directory.Exists(rulesDir))
        {
            logger.LogWarning("Rules directory not found: {RulesDir}", rulesDir);
            return;
        }

        var files = Directory.GetFiles(rulesDir, "starr-rules-*.json")
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .ToArray();

        foreach (var file in files)
        {
            string json = await File.ReadAllTextAsync(file, ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string version = root.GetProperty("version").GetString()
                ?? throw new InvalidOperationException($"Missing 'version' in {file}");
            DateOnly effectiveFrom =
                (root.TryGetProperty("effective_from", out var efs) && efs.GetString() is string efsStr && DateOnly.TryParse(efsStr, out var d1))
                    ? d1
                    : (root.TryGetProperty("effectiveFrom", out var ef) && ef.GetString() is string efStr && DateOnly.TryParse(efStr, out var d2))
                        ? d2
                        : new DateOnly(2020, 1, 1);
            string changelogNote = $"Loaded from {Path.GetFileName(file)}";

            const string sql = """
                INSERT INTO policy_rulesets (version, policy_code, effective_from, rules_json, changelog_note)
                VALUES (@version, 'STARR_ALL', @effectiveFrom, CAST(@rulesJson AS jsonb), @changelogNote)
                ON CONFLICT (version) DO UPDATE
                SET effective_from = EXCLUDED.effective_from,
                    rules_json = EXCLUDED.rules_json,
                    changelog_note = EXCLUDED.changelog_note;
                """;

            await using var cmd = new NpgsqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("version", version);
            cmd.Parameters.AddWithValue("effectiveFrom", effectiveFrom);
            cmd.Parameters.AddWithValue("rulesJson", json);
            cmd.Parameters.AddWithValue("changelogNote", changelogNote);
            await cmd.ExecuteNonQueryAsync(ct);

            logger.LogInformation("Upserted policy ruleset {Version} from {Filename}.", version, Path.GetFileName(file));
        }
    }

    private async Task SeedDemoUsersAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        string officerEmail = configuration["DEMO_OFFICER_EMAIL"] ?? "officer@starr.local";
        string officerPassword = configuration["DEMO_OFFICER_PASSWORD"] ?? "Officer@123!";
        string supervisorEmail = configuration["DEMO_SUPERVISOR_EMAIL"] ?? "supervisor@starr.local";
        string supervisorPassword = configuration["DEMO_SUPERVISOR_PASSWORD"] ?? "Supervisor@123!";

        await UpsertUserAsync(conn, officerEmail, "Claims Officer", "officer", officerPassword, ct);
        await UpsertUserAsync(conn, supervisorEmail, "Claims Supervisor", "supervisor", supervisorPassword, ct);
        logger.LogInformation("Seeded demo users (officer, supervisor).");
    }

    private static async Task UpsertUserAsync(
        NpgsqlConnection conn,
        string email,
        string displayName,
        string role,
        string password,
        CancellationToken ct)
    {
        const string sql = """
            INSERT INTO users (email, display_name, role, password_hash, is_active)
            VALUES (@email, @displayName, @role, @passwordHash, TRUE)
            ON CONFLICT (email) DO NOTHING;
            """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("email", email);
        cmd.Parameters.AddWithValue("displayName", displayName);
        cmd.Parameters.AddWithValue("role", role);
        cmd.Parameters.AddWithValue("passwordHash", PasswordHasher.Hash(password));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static string ResolveDirectory(string folderName)
    {
        foreach (var startDir in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(startDir);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, folderName);
                if (Directory.Exists(candidate))
                    return candidate;

                dir = dir.Parent;
            }
        }

        throw new DirectoryNotFoundException(
            $"Required directory '{folderName}' not found from '{AppContext.BaseDirectory}' or '{Directory.GetCurrentDirectory()}'.");
    }

    private static string ComputeSha256Hex(string input)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(hash);
    }
}
