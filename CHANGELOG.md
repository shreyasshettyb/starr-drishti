# Changelog

All notable changes to StarrDrishti are documented in this file.

## [M7 — Policy Evolution & Rollout Hardening] - 2026-12-26

### Added
- **Date-routed policy rulesets (`rules/starr-rules-v2.json`)**:
  - Claims with an admission date on or after `2027-01-01` now automatically route to ruleset `v2`.
  - Claims admitted before `2027-01-01` (or with a missing/unparseable admission date) remain on frozen ruleset `v1` for backward compatibility.
  - Added `RulesetConfig.ResolveForAdmissionDate` and automatic multi-ruleset loading in `DatabaseMigrator`.
- **Day-care claim type (`daycare`) under `v2`**:
  - Automatically classifies a claim as `daycare` when `admission_date == discharge_date` or when `"day care"` / `"day-care"` appears in discharge summary text, room category, diagnosis, or line-item descriptions.
  - Skips Clause 4.1/4.2 room-rent capping and proportionate deduction for day-care claims while continuing to enforce Clause 5.1 non-payables, waiting periods, cataract sub-limit, and co-pay.
  - Surfaces `claim_type` (`inpatient` | `daycare`) inside `result` on `GET /api/eval/claims/{claimId}` (and kept in sync top-level), in the Officer Workbench queue and detail views, and in `decision_reason`.
- **Non-network hospital co-pay rule under `v2`**:
  - Added nullable `network_hospital` handling and hospital-name resolution against `network_hospitals`.
  - Unknown network status under `v2` routes the claim to `query` with an explicit reason for officer confirmation.
  - Applies a `15%` non-network co-pay after all other deductions, stacked additively on top of age co-pay (Smart 10% at 61+, Senior 20%), capped at `30%` total co-pay (`max_total_copay_pct: 0.30`).
  - Added `PATCH /api/claims/{id}/network` (`[Authorize]`) with `network_status_updated` audit logging and automatic re-adjudication, plus **Network / Non-Network** controls in Claim Detail.
- **Additive, non-blocking DB migration (`db/002_m7_policy_evolution.sql`)**:
  - Uses `SET lock_timeout = '3s'`, ensures `policy_rulesets.effective_from`, makes `claims.network_hospital` nullable, and adds `decision_reason` to `claims` and `claim_adjudications` (plus `claim_type` on `claim_adjudications`).
- **Decoupled `RUN_MODE` and true graceful drain**:
  - Supports `RUN_MODE=all|api|worker` to separate HTTP/SPA serving from background queue workers.
  - Configured `HostOptions.ShutdownTimeout = 45s` and isolated 40-second grace `CancellationTokenSource` for in-flight leased jobs in `ClaimIngestionWorker` and `SoapOutboxWorker`, releasing leases cleanly without incrementing `attempt_count` if interrupted during shutdown.
- **Eval runner and UI enhancements**:
  - Added `dataset` (`gold_set_20` / `m7_eval_set`) and `forceRuleVersion` (`auto` / `v1`) support to `POST /api/evals/run`, with `claim_type` scoring when `expected_claim_type` is present.
  - Added selectors in `EvalsView` for dataset and rule mode.
- **Unit tests**:
  - Added `xunit.v3` tests in `AdjudicationEngineTests.cs` covering the `2026-12-31` / `2027-01-01` cut-off boundary, day-care triggers across all 6 procedures, room-cap skipping with Clause 5.1/4.3/waiting-period enforcement, non-network co-pay stacking and 30% cap (₹50,000 → ₹35,000), and unknown network `query` routing.

### Why
- Implements Starr Health's M7 policy year change request (effective 1 Jan 2027) in the deterministic rules engine without altering Gemini extraction prompts or `rules/starr-rules-v1.json`, while hardening production deployments for safe, zero-downtime rollouts.
