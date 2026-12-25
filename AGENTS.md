# StarrDrishti — Agent Rules (Strict Token-Saving Mode)

## Hard Rules
- Stack: .NET 11 (non-CPM; versions live directly in each .csproj), PostgreSQL 16 (Npgsql raw SQL / NpgsqlDataSource), React 19 + Vite + Tailwind + pdf.js (added in Phase 5).
- Build v1 baseline ONLY. Do NOT implement M7 changes yet (keep `network` optional defaulting to `true`, and load rules from `policy_rulesets.rules_json`).
- NEVER read or list `evals/raw/` or `policies/*.pdf` unless explicitly instructed.
- NEVER run `docker compose build` or `docker compose up` unless explicitly asked in the prompt.
- Read ONLY the exact files named in the prompt. Do not explore unrelated folders.
- Keep edits minimal, clean, and compiling. Stop immediately once `dotnet build` (and `dotnet test` if requested) passes.
- Output a concise 5-line summary of files created/changed—no long explanations.

## Git Auto-Commit Rule
- After completing and verifying any bug fix or code update, you must stage and commit the changes to the local Git repository.
- Run `git status` and `git diff` first to ensure no unintended files or secrets are included.
- Stage the relevant files with `git add` and commit locally using a clear conventional commit message (e.g., `fix: <summary>` or `feat: <summary>`).
- Do not push (`git push`) to a remote repository unless explicitly asked.

## Architecture Map
- `docs/SYSTEM_DESIGN.md` — authoritative design spec
- `db/001_schema.sql`, `db/002_hardening.sql` — authoritative PostgreSQL schema
- `rules/starr-rules-v1.json` — authoritative v1 policy rules
- `src/StarrDrishti.Domain` — pure C# domain models, deterministic adjudication engine, fraud checks (zero external deps)
- `src/StarrDrishti.Application` — contracts, interfaces (`IDocumentIntelligenceProvider`, `ISoapCoreClient`)
- `src/StarrDrishti.Infrastructure` — Postgres repositories, `DatabaseMigrator`, `StarrSoapClient`, `GeminiDocumentIntelligenceProvider`, `ClaimIngestionWorker`, `SoapOutboxWorker`
- `src/StarrDrishti.Api` — Minimal API endpoints, JWT auth, `Program.cs`
- `tests/StarrDrishti.Domain.Tests` — `xunit.v3` tests (`Microsoft.Testing.Platform`, `<OutputType>Exe</OutputType>`)