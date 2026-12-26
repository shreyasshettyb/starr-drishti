# StarrDrishti — Architecture

This document summarizes the key architectural pillars, modules (**M1–M6**), and governance/evaluation controls (**G1–G2**) for StarrDrishti. For the full specification, see [docs/SYSTEM_DESIGN.md](docs/SYSTEM_DESIGN.md).

---

## M1 — Data Residency, Storage, PII Vaulting & Provider Seam

> **Compliance Notice:** This prototype uses synthetic data only. Files and the database are stored in India, but model inference is not guaranteed to be. Production requires in-country inference before any real patient data is processed.

- **Local On-Premises Storage:** Original claim packets (mixed scanned PDFs and phone-captured images) are stored on a persistent local volume (`/data/files/{claim_id}/{document_id}_{sanitized_filename}`), preventing cross-claim filename collisions and tracking SHA-256 hashes and MIME types in `claim_documents`.
- **PII Vaulting (`PiiTokenizationVault`):** Strips or tokenizes direct patient identifiers before outbound text-only policy reasoning calls and diagnostic logs (`PII_VAULT_ENABLED=true`).
- **Provider Seam (`IDocumentIntelligenceProvider`):** All multimodal extraction runs behind `IDocumentIntelligenceProvider` in `StarrDrishti.Application`. Production deployments can swap `GeminiDocumentIntelligenceProvider` (AI Studio) for a private **VPC / Vertex AI Mumbai (`asia-south1`)** implementation via DI with zero changes to adjudication, fraud detection, or the workbench.

---

## M2–M6 — Core Claims Pipeline

### M2: Multi-File Gemini Extraction & `llm_cache`
- All 4–6 files in a claim packet are sent in a single structured JSON request (`responseMimeType = "application/json"`, strict `responseSchema`) as labeled `inlineData` parts to preserve per-file and per-page provenance without merging PDFs.
- Primary model: `gemini-3.5-flash-lite` (`MINIMAL` thinking); fallback: `gemini-3.1-flash-lite` (`MINIMAL` thinking).
- Captures canonical claim fields, per-document `admission_date`/`discharge_date`, itemized line items (`document_filename`, `page_number`, `bill_number`, `description`, `category`, `amount`), and multilingual `raw_script_text`/`english_text`.
- **`llm_cache`:** Keys responses by `sha256(sorted_file_hashes + prompt_version + model)` to guarantee repeatability and avoid redundant API calls. Enforces `GEMINI_RPM_LIMIT` via `System.Threading.RateLimiting` and reschedules `429` responses via `next_attempt_at`.

### M3: Deterministic C# Adjudication Engine
- Runs in `StarrDrishti.Domain` using C# `decimal` arithmetic (LLM for perception, C# for math).
- Loads versioned policy rules from `policy_rulesets.rules_json` (`v1` baseline: Family Floater, Senior Care, Smart Health).
- Exact calculation order: remove non-payables (`5.1`) → proportionate deduction (`4.2` on room rent, nursing, doctor, surgeon, anaesthetist, OT) → cataract sub-limit (`4.3`) → co-pay (`6.1`).
- Whole-rupee rounding per line item (`MidpointRounding.AwayFromZero`), intra-claim `(hospital, bill_number)` deduplication before summing `total_billed`, and decision precedence `query` → `reject` → `approve`/`partial`.

### M4: 4-Signal Fraud Detection
All fraud flags are **human review signals** — they never auto-reject a claim:
1. **`duplicate_bill`:** Cross-claim lookup on normalized `bill_number` and exact `file_sha256`. Flags only the later submission and excludes the current `claim_id`.
2. **`impossible_dates`:** Checks `admission_date <= discharge_date` on every individual document and canonical claim dates.
3. **`total_mismatch`:** Flags discrepancies between deduplicated line-item sums and `printed_grand_total` beyond tolerance.
4. **`name_age_mismatch`:** Compares first/last name tokens separately plus `age`/`dob` across typed documents and SOAP `GetPolicy`; treats handwritten pages as weak evidence.

### M5: Zone 2 Officer Workbench
- React 19 + Vite + Tailwind + `pdf.js` SPA bundled into `src/StarrDrishti.Api/wwwroot`.
- Protected by JWT auth (`officer` and `supervisor` roles).
- Displays filterable claim queue, original PDF/image viewer alongside extracted fields with `(document_id, source_page)` provenance, itemized rule traces, verified policy citations, fraud evidence, and SOAP sync status.
- Supports officer approval/override with mandatory `override_reason`, incrementing `decision_version` atomically with audit logging and outbox enqueue.

### M6: Legacy SOAP 1.1 Outbox
- Integrates with `SOAP_ENDPOINT` (`/core`) using explicit `SOAPAction` headers.
- Session management tracks both the 5-minute TTL and 25-call limit under a `SemaphoreSlim` lock, refreshing proactively and on `SESSION_EXPIRED`.
- `ClaimIngestionWorker` calls `GetPolicy` **before** adjudication and snapshots member/policy fields onto `claims.policy_snapshot`.
- `SoapOutboxWorker` reads `soap_sync_records` (transactional outbox) and sends `SubmitClaimDecision` with idempotent `RequestId = {external_claim_id}:v{decision_version}` and uppercase decisions (`APPROVE`, `PARTIAL`, `REJECT`, `QUERY`), plus on-demand `GetClaimStatus` reconciliation.

---

## G1/G2 — Evaluation & Audit Governance

### G1: Gold-Set Evaluation Harness (100% v1 Baseline)
- Packaged benchmark at `evals/expected/gold_set_20.json`.
- Executable via `POST /api/evals/run` and tracked via `GET /api/evals/runs`.
- Claims initiated by `eval_runner` are isolated from outbound SOAP `SubmitClaimDecision` writes so evaluation runs never mutate the core system.

### G2: Immutable PostgreSQL `audit_events` Enforcement
- `db/001_schema.sql` and `db/002_hardening.sql` enforce an append-only `audit_events` table via PostgreSQL triggers blocking `UPDATE`, `DELETE`, and `TRUNCATE`.
- The runtime database role (`starr_app`, created by `db/init/01-roles.sh`) has no DDL privileges and is explicitly revoked from mutating `audit_events` or `schema_migrations`.
