# Changelog

All notable changes to StarrDrishti are documented in this file.

## [v2.0.0 — M7 Policy Evolution] - 2026-12-26

### Changed & Added
- **Admission-Date Rule Routing (`rules/starr-rules-v1.json` + `rules/starr-rules-v2.json`)**:
  - **2027-01-01 Cut-Off**: Claims with an admission date on or after `2027-01-01` automatically route to ruleset `v2`. Claims admitted before `2027-01-01` (including `2026-12-31`) or with missing/unparseable admission dates remain on frozen baseline ruleset `v1` for byte-for-byte backward compatibility.
  - Added `RulesetConfig.ResolveForAdmissionDate` and automatic multi-ruleset seeding in `DatabaseMigrator` (loads all `rules/starr-rules-*.json` files into `policy_rulesets` with `effective_from`).
- **New Claim Type: Day-Care Procedures (`daycare`) under `v2`**:
  - Classifies a claim as `daycare` when `admission_date == discharge_date` or when `"day care"` / `"day-care"` (case-insensitive) appears in discharge summary text, room category, primary diagnosis, or any line-item description.
  - Skips Clause 4.1/4.2 room-rent capping and proportionate deduction for day-care claims while continuing to enforce Clause 5.1 non-payables, waiting periods, cataract sub-limits, and co-pay.
  - Surfaces `claim_type` (`"inpatient"` | `"daycare"`) inside the `result` object of `GET /api/eval/claims/{claimId}` (and keeps top-level `claim_type` in sync). All other hook fields remain unchanged.
  - Displays `Inpatient` / `Day-care` badges in the Officer Workbench queue and claim detail, and includes claim type in `decision_reason`.
- **New Co-Pay Rule: Non-Network Hospital under `v2`**:
  - Uses explicit `network` (`true` / `false`) from the eval hook; when `null` (unknown), matches normalized `hospital_name` against `v2.network_hospitals`, else routes the claim to `query` for officer confirmation.
  - Applies a `15%` non-network co-pay after all other deductions, stacked additively on top of age co-pay (Smart `10%` at 61+, Senior `20%`), capped at `30%` total co-pay (`max_total_copay_pct: 0.30`). Example: Senior + non-network on ₹50,000 payable after deductions = `min(20% + 15%, 30%)` = `30%` → ₹35,000 payable.
  - Added `PATCH /api/claims/{id}/network` (`[Authorize]`) with `network_status_updated` audit events and automatic re-adjudication, plus **Network / Non-Network** controls in Claim Detail.
- **Rollout Safety Guarantees**:
  - **Additive, non-blocking DB migration** (`db/002_m7_policy_evolution.sql`) starting with `SET lock_timeout = '3s';` so DDL fails fast rather than blocking live traffic. Makes `claims.network_hospital` nullable and adds `effective_from`, `decision_reason`, and `claim_type` (`claim_adjudications`).
  - **Decoupled `RUN_MODE` (`all` | `api` | `worker`)**: `compose.yaml` splits HTTP/SPA (`api`) from background workers (`worker` with `stop_grace_period: 50s`), sharing the `starr_files` volume.
  - **True graceful drain**: `HostOptions.ShutdownTimeout = 45s` and isolated 40-second grace `CancellationTokenSource` for in-flight leased claims and SOAP submissions; interrupted claims release their lease without incrementing `attempt_count`.
- **M7 Eval Suite & Deployment Assets**:
  - Added `evals/generate_m7_cases.py` (zero-dependency stdlib PDF 1.4 generator), `evals/expected/m7_eval_set.json` (6 cases including `M7_006` cut-off guard), and `evals/m7_load.ps1`.
  - Updated `POST /api/evals/run` and `EvalsView` to support `dataset` (`gold_set_20` / `m7_eval_set`) and `forceRuleVersion` (`auto` / `v1`).
  - Added `ARCHITECTURE.md` and `README.md` with on-prem runbook and Before vs. After eval tables.

### Why
- Implements Starr Health's M7 policy year change request (effective `2027-01-01`) strictly inside the deterministic C# rules engine — with zero edits to Gemini prompts or `rules/starr-rules-v1.json` — while ensuring safe, zero-downtime rollout in production.
