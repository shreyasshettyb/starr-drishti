# StarrDrishti — Architecture & Rollout Guide

**StarrDrishti** is an AI claims adjudication copilot built for Starr Health on **.NET 11**, **React 19 + Vite + Tailwind**, and **PostgreSQL 16**. It combines multimodal document perception with deterministic C# adjudication, cross-claim fraud screening, an Officer Workbench, and reliable legacy SOAP 1.1 synchronization.

---

## 1. End-to-End Architecture

```mermaid
flowchart LR
    Eval[Eval Hook / Evaluator] -->|POST /api/eval/claims| API[api: RUN_MODE=api]
    Officer[Officer Workbench SPA] -->|JWT /api/claims/*| API
    API --> DB[(PostgreSQL 16)]
    API --> FS[(Shared Volume: /data/files)]
    DB -->|FOR UPDATE SKIP LOCKED| Worker[worker: RUN_MODE=worker]
    Worker --> FS
    Worker -->|GetPolicy SOAP 1.1| SOAP[Starr Legacy SOAP Core]
    Worker -->|IDocumentIntelligenceProvider| Gemini[Gemini Developer API]
    Worker -->|Deterministic Rules + Fraud| DB
    Worker -->|Transactional Outbox| SOAP
```

---

## 2. Milestone Foundations

### M1 — India Data Residency, PII Vaulting & Provider Seam
- **Storage & Database Residency**: Uploaded claim documents (`/data/files`) and PostgreSQL 16 data live on-premises or within Indian cloud regions.
- **PII Residency Roadmap (`PII_VAULT_ENABLED`)**: The configuration flag is reserved for production PHI deployments where a dedicated PII tokenization vault will isolate direct patient identifiers before outbound text-only reasoning and diagnostic logging. Today, multimodal extraction sends raw PDFs/images directly to Gemini for OCR on synthetic competition data, so the vault is not yet active in code.
- **`IDocumentIntelligenceProvider` Seam**: All document extraction sits behind an application-layer interface so Starr Health can swap Gemini Developer API for an in-country/on-prem VLM via DI without touching adjudication, fraud, or UI code.
- *Compliance note*: The prototype uses synthetic competition data only. Production deployment requires in-country model inference before processing real PHI/PII.

### M2–M6 — Extraction, Deterministic Math, Fraud, Workbench & SOAP Outbox
- **Gemini Extraction + `llm_cache`**: All claim packet files are sent in one labeled multimodal request returning strict structured JSON with page-level provenance (`document_filename`, `source_page`, `raw_script_text`, `english_text`). SHA-256 response caching in `llm_cache` eliminates redundant LLM calls and stabilizes eval runs.
- **Deterministic C# Rules Engine (`StarrDrishti.Domain`)**: Zero external dependencies. Executes Clause 5.1 non-payables → Clause 4.1/4.2 room-rent cap & proportionate deduction → Clause 4.3 cataract sub-limit → Clause 6.1 co-pay in exact `decimal` arithmetic with `AwayFromZero` rounding.
- **4-Signal Fraud Detection**: Screens `duplicate_bill` (cross-claim normalized bill number + `file_sha256`), `impossible_dates` (per-document date inversion checks), `total_mismatch` (printed bill total vs. deduplicated line-item sum), and `name_age_mismatch` (against SOAP `GetPolicy`). Fraud flags always route to `query` for human review—never auto-reject.
- **Zone 2 Officer Workbench**: React 19 SPA with JWT auth (`officer`/`supervisor`), document viewer, line-item rule traces, verified policy citations, decision override workflow, and `EvalsView`.
- **SOAP 1.1 Transactional Outbox (`soap_sync_records`)**: `SoapOutboxWorker` delivers claim decisions asynchronously with idempotency keys (`{claim_id}:v{decision_version}`), exponential backoff retry, and on-demand `GetClaimStatus` reconciliation.

### G1 / G2 — Reproducible Eval Harness & Immutable Audit Trail
- **Eval Harness (`EvalRunnerService`)**: Evaluates `gold_set_20` and `m7_eval_set` directly from persisted extractions and policy snapshots, recording `field_f1`, `payable_mae`, `exact_match_pct`, `decision_accuracy`, and `claim_type` match in `eval_runs`.
- **Immutable `audit_events`**: Append-only table enforced by PostgreSQL triggers and least-privilege `starr_app` role grants (`UPDATE`, `DELETE`, `TRUNCATE` revoked). Records every intake, re-adjudication, network status update, officer override, and SOAP sync event.

---

## 3. M7 Zero-Breakage Rollout Strategy

Deploying policy rule changes into a live claims engine carries three primary risks: breaking historical claims, locking production tables during DDL, and dropping in-flight claims during container restarts. M7 eliminates all three:

1. **Date-Routed Concurrent Rulesets (`v1` + `v2`)**:
   - `rules/starr-rules-v1.json` remains frozen and loaded alongside `rules/starr-rules-v2.json`.
   - Every adjudication resolves its ruleset via `RulesetConfig.ResolveForAdmissionDate(admissionDate)`:
     - `admission_date < 2027-01-01` (or missing/unparseable) → **`v1`**
     - `admission_date >= 2027-01-01` → **`v2`**
   - Both versions execute concurrently in the same binary with zero feature-flag cutover panic.

2. **Additive, Non-Blocking Migrations (`lock_timeout = '3s'`)**:
   - `db/002_m7_policy_evolution.sql` starts with `SET lock_timeout = '3s';` so DDL fails fast instead of queueing live API traffic.
   - All changes are strictly additive/backward-compatible: `effective_from` defaulted to `'2020-01-01'`, `claims.network_hospital` relaxed to nullable (`NULL` = unknown), and `decision_reason` / `claim_type` added as nullable columns.

3. **Decoupled `api` + `worker` with True Graceful Drain**:
   - `RUN_MODE=api` serves HTTP + SPA with no background workers registered.
   - `RUN_MODE=worker` runs `ClaimIngestionWorker` and `SoapOutboxWorker` plus `/api/health` only, with `stop_grace_period: 50s` in `compose.yaml`.
   - Both workers check `stoppingToken.IsCancellationRequested` **only before leasing the next row**. In-flight jobs run under an isolated 40-second grace `CancellationTokenSource` (with `HostOptions.ShutdownTimeout = 45s`). If the grace window expires, `ClaimIngestionWorker` releases the lease without incrementing `attempt_count`.

4. **Shadow Evals (`persist=false`) Before Live Cutover**:
   - `POST /api/evals/run?dataset=m7_eval_set&forceRuleVersion=v1&persist=false` establishes the **Before** baseline without mutating `claims`, `claim_adjudications`, or `soap_sync_records`.
   - `POST /api/evals/run?dataset=m7_eval_set&forceRuleVersion=auto&persist=false` verifies the **After** date-routed `v1`+`v2` accuracy against every expected payable, decision, and `claim_type`.

5. **Production Nginx 2-Replica Rolling API Swaps**:
   - In production behind Nginx/load balancer, run two `RUN_MODE=api` replicas (`api-1`, `api-2`) and separate `RUN_MODE=worker` replicas.
   - Roll updates one API replica at a time: drain from upstream → restart with new image → wait for `/api/health` `200 OK` → re-enable traffic → repeat for `api-2` → rolling restart `worker` (each drains in-flight work up to 40s before exiting).

---

## 4. 5-Officer Pilot Rollout Plan

1. **Week 1 — Shadow Mode**: Mirror 100% of live intake for 5 participating officers into StarrDrishti (`persist=false` on SOAP outbox). Measure Field F1, Payable MAE, and latency alongside human baseline without affecting payouts.
2. **Week 2 — Assisted Review (5 Officers)**: Enable the Officer Workbench for the 5 pilot officers with full line-item citations, Hindi/English OCR text toggles, and mandatory override reasons. Officers remain final decision makers on every claim.
3. **Week 3 — Live STP & Expansion Criteria**: Enable straight-through processing (STP) for low-risk `approve` claims (no fraud flags, verified network status, high extraction confidence). Expand to 25+ officers only when all Pilot Success Metrics below pass for 5 consecutive business days.

---

## 5. Pilot Success Metrics

| Metric | Target | Measurement Source |
|---|---|---|
| Turnaround Time (TAT) Reduction | ≥ 60% vs. manual baseline | `GET /api/metrics/turnaround` (`avg_ai_processing_ms`, `avg_end_to_end_ms`) |
| Extraction Field F1 | ≥ 0.95 | `eval_runs.field_f1` |
| Payable Amount MAE | ≤ ₹500 (≤ ₹100 on clean bills) | `eval_runs.payable_mae` |
| Fraud Signal Recall | ≥ 95% on synthetic + historical probes | `fraud_flags` vs. audited claims |
| Officer Override Rate | < 10% | `GET /api/metrics/turnaround` (`override_rate_pct`) |
| AI Cost per Claim | ≤ ₹1.50 / claim | `avg_cost_inr_per_claim` (token usage × configured FX) |

---

## 6. Risk Register

| Risk | Likelihood / Impact | Concrete Mitigation |
|---|---|---|
| OCR / Hindi handwriting errors | Medium / High | Return both `raw_script_text` and `english_text` per page, surface confidence scores and collapsible OCR toggle, route low-confidence or mismatch claims to `query`. |
| LLM hallucination on adjudication math | Low / Critical | LLM performs perception only; all arithmetic runs inside dependency-free C# `DeterministicAdjudicationEngine` using exact `decimal` math with verbatim policy clause traces. |
| Legacy SOAP 1.1 timeouts or flakiness | High / Medium | Async transactional outbox (`soap_sync_records`) with idempotency keys (`{claim_id}:v{n}`), exponential backoff retries, circuit breaker, and on-demand `GetClaimStatus` reconciliation. |
| Officer rubber-stamping AI decisions | Medium / High | Mandatory override reason on changes, visible fraud evidence panel, clickable `[doc · p.N]` citations on every extracted field and line item, and supervisor audit sampling of `audit_events`. |
| DPDP / IRDAI data residency compliance | Medium / Critical | On-prem/India-region PostgreSQL and file storage, PII vault roadmap, and `IDocumentIntelligenceProvider` DI seam to swap Gemini Developer API for Vertex AI (India region) or an on-prem VLM before real PHI ingestion. |

---

## 7. LLM Boundary, Design Decisions & Compromises

### What Is Sent to the LLM vs. Kept Out
- **Sent to Gemini (Perception & Explanation only):**
  - **Document extraction (`GeminiDocumentIntelligenceProvider`)**: Labeled PDF/image claim packets (`≤ 15 MB` per call, split into 2 chunks above 15 MB) to classify pages, transcribe Hindi/handwritten text (`raw_script_text` + `english_text`), and emit structured line items with source page numbers.
  - **Officer Copilot chat (`ClaimChatService`)**: Scoped text context for one claim's active submission (extracted fields, page text, deterministic line-item traces, and version-routed `rules/policy-clauses.json`) to answer officer questions with clickable citations.
- **Kept Strictly Out of the LLM (Deterministic C# / SQL):**
  - Admission-date rule routing (`v1` vs. `v2` at the `2027-01-01` cut-off).
  - Day-care classification and Clause 4.2 room-rent waiver.
  - All settlement arithmetic: Clause 5.1 non-payables, Clause 4.1/4.2 room-rent cap & proportionate deduction, Clause 4.3 cataract sub-limit, Clause 6.1 / M7 non-network co-pay (30% cap), and waiting periods.
  - All 4 fraud signals (`duplicate_bill`, `impossible_dates`, `total_mismatch`, `name_age_mismatch`) and `query` precedence.
  - Officer overrides, immutable `audit_events`, and SOAP 1.1 outbox synchronization.

### Key Compromises & Trade-offs
- **Data Residency & Healthcare Privacy (Main Compromise):** This prototype uses the **Gemini Developer API** on synthetic competition claim files only. For **Indian data residency (DPDP/IRDAI)** and **HIPAA-grade healthcare privacy rules** in production, we would either deploy on **Google Vertex AI in Indian datacenters** (e.g., `asia-south1` / Mumbai with BAA/enterprise data-residency controls) or run a **locally hosted / on-premises Gen AI vision model** for OCR and extraction. All extraction already sits behind the `IDocumentIntelligenceProvider` DI seam so the swap requires zero changes to adjudication, fraud, or UI code.
- **Deferred PII Tokenization Vault:** `PII_VAULT_ENABLED` is reserved for production PHI deployments. Because multimodal OCR requires raw PDF/image bytes, identifiers cannot be stripped pre-OCR without a local redaction stage; pairing a local VLM or India-region Vertex AI with token vaulting for text-only reasoning closes this gap in production.
- **Static `network_hospitals` List in `v2`:** When `network` is omitted (`null`), fallback lookup checks the 5-hospital list in `rules/starr-rules-v2.json`. Unknown hospitals safely route to `query` for officer confirmation; production should query Starr's live empanelment master.
- **Header vs. Line-Item Rounding:** Cataract sub-limit and co-pay scale unrounded line values before rounding the claim total and each line independently, so line sums can differ by ±₹1–₹N from the header on scaled claims (kept as-is to match expected eval baselines).

### Core Design Decisions
- **Date-Routed Concurrent Rulesets (`v1` + `v2`):** Both JSON rulesets run side by side in the same binary (`ResolveForAdmissionDate`), preventing any break to pre-`2027-01-01` or queued claims during M7 rollout.
- **PostgreSQL Queue (`FOR UPDATE SKIP LOCKED`) + Graceful Drain:** Avoids adding Redis/RabbitMQ for on-prem simplicity while guaranteeing atomic leasing and a 40s in-flight drain without penalizing `attempt_count`.
- **SHA-256 `llm_cache`:** Eliminates redundant Gemini calls on identical claim packets, lowering cost and stabilizing eval reproducibility.
- **Transactional SOAP Outbox:** Decouples slow/flaky legacy SOAP 1.1 calls (2–6s latency, expiring sessions) from HTTP intake and officer decisions via idempotency keys and exponential backoff.
