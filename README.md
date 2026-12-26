# StarrDrishti — AI Claims Copilot for Starr Health

StarrDrishti automates multi-document health insurance claim adjudication using **.NET 11**, **React 19 + Vite + Tailwind**, **PostgreSQL 16**, multimodal **Gemini** extraction, a deterministic C# rules engine, 4-signal fraud detection, an Officer Workbench, and a legacy **SOAP 1.1** transactional outbox.

---

## Quickstart (On-Prem / Docker or Podman Compose)

```bash
# 1. Configure environment (fill DB passwords, JWT_SIGNING_KEY, and GEMINI_API_KEY)
cp .env.example .env

# 2. Build & start postgres, one-shot migrator, decoupled api, and worker
docker compose up --build -d --wait

# 3. Verify health
curl http://localhost:8080/api/health
```

- **Officer Workbench UI**: `http://localhost:8080`
- **Demo Credentials** (when `ENABLE_DEMO_SEED=true`, passwords set in `.env`):
  - Officer: `officer@starrhealth.in` (`DEMO_OFFICER_PASSWORD`)
  - Supervisor: `supervisor@starrhealth.in` (`DEMO_SUPERVISOR_PASSWORD`)

### Backup & Restore (`pg_dump` / `psql`)

```bash
# Backup
docker compose exec -T postgres pg_dump -U starr_admin starr_drishti > backup_starr_drishti.sql

# Restore
cat backup_starr_drishti.sql | docker compose exec -T postgres psql -U starr_admin starr_drishti
```

---

## M7 Policy Evolution Eval Suite

Generate the 6 synthetic M7 claim packets (`bill.pdf` + `discharge_summary.pdf` per claim, zero external Python dependencies required) and submit them via the eval hook:

```powershell
# 1. Generate PDFs under evals/m7_pdfs/<CLAIM_ID>/
python evals/generate_m7_cases.py

# 2. Serve evals/m7_pdfs on localhost:9001 (in a separate terminal)
python -m http.server 9001 --directory evals/m7_pdfs

# 3. Submit M7_001..M7_006 to the running API
./evals/m7_load.ps1 -ApiBase "http://localhost:5102" -FileBase "http://localhost:9001"
```

### Before (`v1`-only) vs. After (Date-Routed `v1`+`v2`) Eval Results

Run shadow evals (`persist=false`) via `POST /api/evals/run` or the **Evals** tab in the Officer Workbench, then record the live metrics below:

| Dataset | Rule Mode | Claims | Decision Acc | Field F1 | Payable MAE (INR) | Exact Match % | Claim Type Match | Avg ₹/Claim |
|---|---|---:|---:|---:|---:|---:|---:|---:|
| `gold_set_20` | Force `v1` (Before baseline) | 20 | _TBD_ | _TBD_ | _TBD_ | _TBD_ | N/A | _TBD_ |
| `gold_set_20` | Auto date-routed (`v1`+`v2`) | 20 | _TBD_ | _TBD_ | _TBD_ | _TBD_ | N/A | _TBD_ |
| `m7_eval_set` | Force `v1` (Before baseline) | 6 | _TBD_ | _TBD_ | _TBD_ | _TBD_ | _TBD_ | _TBD_ |
| `m7_eval_set` | Auto date-routed (`v1`+`v2`) | 6 | _TBD_ | _TBD_ | _TBD_ | _TBD_ | _TBD_ | _TBD_ |
| **Cost & Latency per Step** | `avg_cost_inr` & `avg_stage_timings_ms` | — | — | — | — | — | — | Returned by `POST /api/evals/run` & `GET /api/evals/runs` (plus `p95_total_ms`) |

#### Expected M7 Test Cases (`evals/expected/m7_eval_set.json`)

| Claim ID | Policy | Admission → Discharge | Network | Expected Rule | Expected Type | Expected Decision | Expected Payable |
|---|---|---|---|---|---|---|---:|
| `M7_001` | `STH2401961` (SMART, 3L) | `2027-01-05` → `2027-01-05` | `true` | `v2` | `daycare` | `partial` | ₹40,000 |
| `M7_002` | `STH2400074` (SMART, 5L) | `2027-01-10` → `2027-01-11` | `true` | `v2` | `daycare` | `approve` | ₹30,000 |
| `M7_003` | `STH2402405` (SMART, 10L) | `2027-01-12` → `2027-01-15` | `false` | `v2` | `inpatient` | `partial` | ₹51,000 |
| `M7_004` | `STH2400962` (SENIOR, 10L) | `2027-01-15` → `2027-01-18` | `false` | `v2` | `inpatient` | `partial` | ₹35,000 |
| `M7_005` | `STH2400814` (SENIOR, 10L) | `2027-01-18` → `2027-01-18` | `false` | `v2` | `daycare` | `partial` | ₹28,000 |
| `M7_006` | `STH2400222` (FAMILY, 10L) | `2026-12-31` → `2026-12-31` | `false` | `v1` | `inpatient` | `approve` | ₹30,000 |

---

## API Reference

### Zone 1 — Evaluation Hook (`ENABLE_EVAL_HOOK=true`)
- `POST /api/eval/claims` — Enqueues a claim (`claim_id`, `policy_number`, `files`, optional `network: true|false|null`). Returns `202 Accepted`.
- `GET /api/eval/claims/{claimId}` — Polls processing status. Once `ready`, `result` includes `decision`, `payable_amount`, `fields`, `fraud_flags`, and **`claim_type`** (`"inpatient"` | `"daycare"`).

### Zone 2 — Officer Workbench (JWT Bearer)
- `POST /api/auth/login` — Issues HS256 JWT (`officer` / `supervisor`).
- `GET /api/claims` — Filterable queue with `claim_type`, `network_hospital`, `effective_network_hospital`, and `decision_reason`.
- `GET /api/claims/{id}` — Full detail, document pages, line-item rule traces, fraud evidence, audit trail, snapshots, and SOAP sync record.
- `PATCH /api/claims/{id}/network` — Sets `{ "network": true | false }`, logs `network_status_updated`, and re-adjudicates.
- `POST /api/claims/{id}/decision` — Saves officer decision/override and enqueues SOAP outbox sync.
- `POST /api/claims/{id}/readjudicate` — Status-aware re-adjudication (`ruleVersion`, `forceOverride`, `force`).
- `POST /api/claims/{id}/chat` — Grounded single-claim Officer Copilot Q&A returning structured `answer`, clickable `document_citations`, `policy_citations`, token usage, and estimated INR cost (logged as `officer_chat_queried`).
- `POST /api/evals/run` — Runs eval (`dataset=gold_set_20|m7_eval_set`, `forceRuleVersion=auto|v1`, `persist=false|true`).
- `GET /api/evals/runs` — Lists historical evaluation runs.

### Zone 3 — Health
- `GET /api/health` — Returns service health, `run_mode`, and DB status.

---

## Bonus Features
- **Grounded Single-Claim Officer Copilot (`POST /api/claims/{id}/chat`)**: Collapsible panel inside `ClaimDetailView` strictly scoped to the active `submission_version` documents, line-item rule traces, and version-routed policy clauses (`rules/policy-clauses.json`). Returns clickable document/page citation chips wired to the PDF/image viewer and styled policy clause badges while treating deterministic C# settlement totals as authoritative.

## Documentation
- [ARCHITECTURE.md](ARCHITECTURE.md) — System design, M1–M6 foundations, and M7 zero-breakage rollout.
- [CHANGELOG.md](CHANGELOG.md) — Policy ruleset and release changelog (`v2.0.0` / M7).
- [docs/SYSTEM_DESIGN.md](docs/SYSTEM_DESIGN.md) — Detailed technical specification.
