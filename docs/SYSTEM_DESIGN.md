# StarrDrishti — System Design

**Subtitle:** AI Claims Copilot for Starr Health  
**Stack:** .NET 11 (`net11.0`, C# 15) · React 19 + Vite + Tailwind + `pdf.js` · PostgreSQL 16 · Gemini Developer API · Caddy TLS  
**Deployment:** Single-container application + PostgreSQL 16 via Docker Compose (`linux/amd64`)

---

## 1. System Overview & Architectural Principles

**StarrDrishti** is a claims adjudication copilot built for Starr Health. It ingests multi-document claim packets (mixed scanned PDFs and phone-captured images), enriches them with authoritative policy data from Starr Health's legacy SOAP core, extracts structured clinical and financial data with page-level provenance, computes payouts deterministically in C#, flags potential fraud for human review, and synchronizes approved decisions back to the SOAP core through a transactional outbox.

### Core Design Principles
1. **Claim as a Multi-Document Aggregate:** A claim consists of 4–6 heterogeneous documents (`.pdf`, `.jpg`, `.png`) tracked individually in `claim_documents` with per-file processing state, but consolidated into a single adjudication decision and audit trail.
2. **LLM for Perception, Deterministic C# for Math:** The multimodal LLM extracts fields, line items, and candidate policy clauses. All financial arithmetic, rounding, sub-limits, waiting periods, co-pays, and decision precedence execute deterministically in `StarrDrishti.Domain` using C# `decimal` arithmetic.
3. **Database-Driven Rule Extensibility:** Policy rules, claim-type configurations, and co-pay predicates live as versioned JSON documents in `policy_rulesets`. Introducing new claim types or co-pay rules requires inserting a new ruleset version (e.g., `v2`) rather than modifying existing adjudication logic.
4. **Decoupled Durability:** Claim ingestion and legacy SOAP synchronization are backed by PostgreSQL leases (`FOR UPDATE SKIP LOCKED`) and a transactional outbox (`soap_sync_records`), preventing slow external APIs from blocking HTTP responses or losing work on restarts.
5. **Strict Auditability & Provenance:** Every extracted field and line item links back to `(document_id, source_page)`. All state transitions and officer overrides are recorded in an append-only `audit_events` table enforced by PostgreSQL triggers and least-privilege database roles.

> **Data Residency & Compliance Notice:**  
> *This prototype uses synthetic data only. Files and the database are stored in India, but model inference is not guaranteed to be. Production requires in-country inference before any real patient data is processed.*

---

## 2. High-Level Architecture

```mermaid
flowchart TD
    J[Automated Evaluator] -->|HTTPS POST /api/eval/claims| C[Caddy TLS Proxy]
    UI[Officer Workbench SPA] -->|HTTPS JWT /api/claims/*| C
    C --> API[.NET 11 Modular Monolith]
    API --> DB[(PostgreSQL 16)]
    API --> FS[(Persistent Storage /data/files)]
    DB -->|FOR UPDATE SKIP LOCKED| W[ClaimIngestionWorker]
    W --> FS
    W -->|1. GetPolicy SOAP 1.1| SOAP[Starr Legacy SOAP /core]
    W -->|2. IDocumentIntelligenceProvider| G[Gemini Developer API]
    W -->|3. Declarative Rules + 4-Signal Fraud| R[Domain Engine]
    R -->|Single TX: Decision + Snapshot + Outbox| DB
    DB -->|Transactional Outbox| SW[SoapSyncWorker]
    SW -->|4. SubmitClaimDecision + RequestId| SOAP
```

---

## 3. Solution Structure

```text
starr-drishti/
├── global.json                       # SDK 11.0.100 + Microsoft.Testing.Platform
├── Dockerfile                        # Multi-stage React 19 + .NET 11 + curl healthcheck
├── compose.yaml                      # PostgreSQL 16 + one-shot migrator + App
├── Caddyfile                         # TLS reverse proxy -> 127.0.0.1:8080
├── .env.example                      # Configuration template (zero secrets)
├── ARCHITECTURE.md                   # Rollout plan, KPIs, DPDP/IRDAI compliance
├── CHANGELOG.md                      # Ruleset version history (v1 -> v2)
├── README.md                         # Setup, on-prem Docker Compose runbook, evals
├── db/
│   ├── init/01-roles.sh              # Creates least-privilege starr_app role
│   ├── 001_schema.sql                # Base schema (12 tables + schema_migrations)
│   ├── 002_hardening.sql             # Append-only audit triggers & role grants
│   └── 003_m7_seed.sql               # Versioned ruleset seed (v2)
├── policies/
│   ├── *.pdf                         # Original Starr Health policy wordings
│   └── extracted/*.json              # Clause-indexed policy text for citation verification
├── rules/
│   ├── starr-rules-v1.json           # Baseline v1 ruleset
│   └── starr-rules-v2.json           # Updated v2 ruleset
├── evals/
│   └── expected/gold_set_20.json     # Packaged evaluation benchmark
├── src/
│   ├── StarrDrishti.Domain/          # Pure C# 15 domain, rules, fraud (zero NuGet deps)
│   ├── StarrDrishti.Application/     # IDocumentIntelligenceProvider, DTOs, pipelines, evals
│   ├── StarrDrishti.Infrastructure/  # EF Core 11, Gemini provider, SOAP client, LocalStorage
│   └── StarrDrishti.Api/             # Minimal APIs, JWT auth, background workers, wwwroot/
├── frontend/                         # React 19 + Vite + TypeScript + Tailwind + pdf.js
└── tests/
    └── StarrDrishti.Domain.Tests/    # xUnit v3 (Microsoft.Testing.Platform)
```

---

## 4. API Design & Security Zones

### Zone 1 — Evaluation Intake Facade (Feature-Flagged)
Mapped only when `ENABLE_EVAL_HOOK=true` (defaults to `false`). Protected by per-IP rate limiting and an SSRF-hardened file downloader (HTTPS only, blocks private/link-local/metadata IP ranges across redirects, enforces `MAX_UPLOAD_MB=25` via `ResponseHeadersRead`, validates PDF/JPG/PNG magic bytes).

* **`POST /api/eval/claims`**
  * Request:
    ```json
    {
      "claim_id": "CLM-001",
      "policy_number": "POL-001",
      "files": ["https://..."],
      "network": true
    }
    ```
    *(`network` is an optional boolean defaulting to `true`.)*
  * Idempotency: Identical `(claim_id, files)` returns the existing `status_url`. A repeated `claim_id` with updated signed URLs increments `submission_version`, re-enqueues cleanly, and returns `202 Accepted`.
  * Response (`202 Accepted`): `{"status_url": "{PUBLIC_BASE_URL}/api/eval/claims/CLM-001"}`
* **`GET /api/eval/claims/{claim_id}`**
  * Response (`200 OK`):
    ```json
    {
      "status": "queued|processing|ready|failed",
      "result": {
        "decision": "approve|partial|reject|query",
        "payable_amount": 42850,
        "fields": {
          "patient_name": "Ramesh Kumar Sharma",
          "admission_date": "2026-11-04",
          "discharge_date": "2026-11-08",
          "diagnosis": "Acute Appendicitis",
          "total_billed": 58400
        },
        "fraud_flags": ["total_mismatch"]
      }
    }
    ```
    *(`result` is `null` until `status` reaches `ready`.)*

### Zone 2 — Officer Workbench APIs (JWT-Protected)
* `POST /api/auth/login` — Issues JWT for `officer` and `supervisor` roles.
* `POST /api/claims` — Multipart claim upload enforcing `MAX_UPLOAD_MB`.
* `GET /api/claims` — Filterable queue with processing `stage`, turnaround time, and override metrics.
* `GET /api/claims/{id}` — Full claim detail: extracted fields with `(document_id, source_page)`, itemized rule traces, verified policy citations, `v1`/`v2` adjudication snapshots, fraud evidence, and SOAP sync status.
* `GET /api/claims/{id}/documents/{docId}/file` — Streams original PDF/JPG from `/data/files` for `pdf.js` and `<img>` rendering.
* `POST /api/claims/{id}/decision` — Officer approval or override with mandatory `override_reason`; increments `decision_version`, appends `audit_events`, writes a `claim_adjudications` snapshot, and enqueues a `soap_sync_records` outbox item in a single transaction.
* `POST /api/claims/{id}/soap-reconcile` — Queries SOAP core status and reconciles drift.
* `GET /api/claims/{id}/audit` — Returns the immutable append-only audit log.
* `POST /api/claims/{id}/readjudicate` — Status-aware re-adjudication (query params: `ruleVersion`, `forceOverride`, `force`): re-queues from the beginning with `202 Accepted` (and a `claim_requeued` audit event) when `status` is `failed` or `force=true` (blocked with `409 Conflict` if `processing` or if `force=true` after manual officer intervention); otherwise synchronously recalculates deterministic fraud and adjudication from persisted `policy_snapshot` and `extracted_fields` (`200 OK`, skipping manual overrides unless `forceOverride=true`).
* `POST /api/evals/run` & `GET /api/evals/runs` — Executes and retrieves reproducible gold-set evaluation runs (internally calls `ReAdjudicateClaimAsync` with `allowRequeue: false` so eval runs stay synchronous; `eval_runner` claims never emit outbound SOAP `SubmitClaimDecision` writes).

### Zone 3 — Health Probe
* `GET /api/health` — Verifies PostgreSQL connectivity (`SELECT 1`) and returns `{"status": "ok", "db": "up"}`.

---

## 5. Multi-File Ingestion & External Integrations

### 5.1 Document Storage & Collision Safety
Original files are stored on the persistent local volume under `/data/files/{claim_id}/{document_id}_{sanitized_filename}` so identical filenames across unrelated claims (e.g., `IMG_3993.jpg`) never collide. Each file is tracked in `claim_documents` with its SHA-256 hash, MIME type, and `processing_status` (`pending|processing|ready|failed`).

### 5.2 Document Intelligence (`IDocumentIntelligenceProvider`)
All extraction runs behind `IDocumentIntelligenceProvider` in `StarrDrishti.Application`, allowing the inference backend to be swapped via DI without modifying adjudication, fraud, or workbench code.

* **Implementation:** `GeminiDocumentIntelligenceProvider` calling `POST https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent` (`x-goog-api-key`).
* **Models:** Primary `gemini-3.5-flash-lite` (`MINIMAL` thinking); fallback `gemini-3.1-flash-lite` (`MINIMAL` thinking). Sampling parameters (`temperature`, `topP`, `topK`, penalties) are omitted.
* **Single-Request Multi-File Bundling:** All 4–6 files of a claim are attached as separate labeled `inlineData` parts (`FILE 1: scan_01.pdf`, `FILE 2: IMG_5569.jpg`, etc.) in one structured JSON request (`responseMimeType = "application/json"` with strict `responseSchema`). This preserves per-file and per-page provenance without merging PDFs.
* **Schema Requirements:**
  * Canonical claim fields (`patient_name`, `age`, `date_of_birth`, `diagnosis`, `claim_type_hint`, `hospital_name`, `bill_number`, `printed_grand_total`).
  * **Per-document dates:** `admission_date` and `discharge_date` extracted separately for every document so cross-document date inversions are never silently masked.
  * **Line items:** `document_filename`, `page_number`, `bill_number`, `description`, `category`, `amount`.
  * **Multilingual retention:** `raw_script_text` and `english_text` stored per page when Hindi or handwritten text is present.
* **Caching & Rate Limiting:** Every request checks `llm_cache` (`sha256(sorted_file_hashes + prompt_version + model)`) first, enforces `GEMINI_RPM_LIMIT` via `System.Threading.RateLimiting`, and reschedules `429` responses via PostgreSQL `next_attempt_at`.
* **PII Tokenization (`PiiTokenizationVault`):** Strips or tokenizes direct patient identifiers before outbound text-only policy reasoning calls and diagnostic logs.

### 5.3 Legacy SOAP 1.1 Core Adapter
* **Endpoint:** `POST https://d1zpa9eaxy19y4.cloudfront.net/core` using SOAP 1.1 with explicit `SOAPAction` headers.
* **Session Management:** Tracks both the **5-minute TTL** and the **25-call limit** inside a `SemaphoreSlim` lock, proactively refreshing before 25 calls and immediately on `SESSION_EXPIRED`.
* **Operations:**
  1. `Login` — Acquires/refreshes session token.
  2. `GetPolicy(SessionToken, PolicyNumber)` — Executed in `ClaimIngestionWorker` **before** adjudication and fraud checks; snapshots `plan`, `member_name`, `age`, `gender`, `dob`, `sum_insured`, and `first_policy_start_date` onto `claims.policy_snapshot`.
  3. `SubmitClaimDecision` — Executed asynchronously by `SoapSyncWorker` from `soap_sync_records`, passing `{external_claim_id}:v{decision_version}` as `RequestId` on every retry and sending **UPPERCASE** decisions (`APPROVE`, `PARTIAL`, `REJECT`, `QUERY`).
  4. `GetClaimStatus` — Reconciles core status on demand.
* **Retry Policy:** 12s per-attempt timeout with 3 jittered retries on transport errors and `SYSTEM_BUSY`; permanent faults (`POLICY_NOT_FOUND`, `INVALID_REQUEST`) fail immediately without retry.

---

## 6. Deterministic Adjudication & Fraud Detection

### 6.1 Baseline Policy Rules (`v1`)
The three one-page policy wordings are indexed into `policies/extracted/*.json` (`clause_code`, `section`, `page`, `clause_text`). The LLM selects and explains applicable clauses; the server verifies every cited quote exists verbatim in the stored policy JSON.

| Rule | Family Floater | Senior Care | Smart Health |
|---|---|---|---|
| **Room / day** (`4.1`) | ₹6,000 | ₹5,000 | 1% of Sum Insured |
| **ICU / day** (`4.1`) | ₹12,000 | ₹10,000 | 2% of Sum Insured |
| **Cataract sub-limit** (`4.3`) | ₹35,000 | ₹30,000 | ₹40,000 |
| **Co-pay** (`6.1`) | None | 20% | 10% if age ≥ 61 at admission |

* **Calculation Order:** 1) Remove non-payables (`5.1`) → 2) Proportionate deduction (`4.2`, applied **only** to `room_rent`, `nursing`, `doctor`, `surgeon`, `anaesthetist`, `ot`) → 3) Cataract cap (`4.3`) → 4) Co-pay (`6.1`).
* **Waiting Periods:** 30 days initial illness (accidents exempt); 24 months for listed specific conditions, evaluated against `first_policy_start_date` from SOAP `GetPolicy`.
* **Rounding:** Whole rupees per line item (`Math.Round(value, 0, MidpointRounding.AwayFromZero)`).
* **Intra-Claim Deduplication:** Repeated `(hospital, bill_number)` entries within the same claim packet are deduplicated before summing and are not flagged as fraud.
* **`total_billed`:** Always the sum of deduplicated line items; `printed_grand_total` is used exclusively for `total_mismatch`.
* **Decision Precedence:** `query` → `reject` → `approve` / `partial`. `query` still returns the computed `payable_amount`. `approve` is assigned when `payable >= approvePayableRatioThreshold * total_billed` (default `0.98`, configurable in rules JSON), else `partial`.

### 6.2 Open-Closed Extensibility for Rule Changes
1. **Declarative JSON/DB Rules:** `claims.claim_type` and `claims.network_hospital` are persisted and passed into `AdjudicationContext`. `claimTypes` and `coPayRules[]` in `policy_rulesets.rules_json` evaluate predicates (`plan`, `claimType`, `network`, `minAge`, `maxAge`) and combine matches via `stacking` (`additive`, `max`, `override`). Adding a new claim type or co-pay rule is a **database-only ruleset seed** (`v2`) with zero changes to existing C# code.
2. **Pluggable Rule Handlers:** `DeterministicAdjudicationEngine` also executes an ordered `IEnumerable<IClaimRuleHandler>` from DI so any future non-declarative formula can be added as a new class without modifying existing handlers.
3. **Versioned Snapshots:** `claim_adjudications` stores `(claim_id, decision_version, rule_version)` so `v1` and `v2` outcomes can be diffed side-by-side.

### 6.3 Fraud Signals (Review Signals — Never Auto-Reject)
1. **`duplicate_bill`:** Cross-claim lookup on normalized `bill_number` (and exact `file_sha256`). Flags **only the later submission** and excludes rows matching the current `claim_id` so re-runs never self-flag.
2. **`impossible_dates`:** Validates `admission_date <= discharge_date` across **every individual document** as well as canonical claim dates.
3. **`total_mismatch`:** Flags discrepancies between deduplicated line-item sums and `printed_grand_total` beyond tolerance.
4. **`name_age_mismatch`:** Compares first and last name tokens separately (preventing surname swaps from passing full-string similarity) plus `age`/`dob` across typed documents and SOAP `GetPolicy`; treats handwritten pages as weak evidence.

---

## 7. Database Security, Migrations & Deployment

* **Least-Privilege Roles:** PostgreSQL initializes a non-owner `starr_app` runtime role via `db/init/01-roles.sh`. `starr_app` has no DDL privileges and is explicitly revoked from `UPDATE`, `DELETE`, and `TRUNCATE` on `audit_events` and all writes on `schema_migrations`.
* **Single Migration Mechanism:** The one-shot `migrate` container (`--migrate-only`, connecting as `starr_admin`) applies `db/*.sql` in lexical order, verifies SHA-256 checksums in `schema_migrations`, and seeds active rulesets and demo accounts. The application container starts only after `migrate` exits with code `0`.
* **Containerized Runtime:** `compose.yaml` isolates PostgreSQL on an internal Docker network, mounts persistent named volumes (`starr_pgdata`, `starr_files`), includes `curl` in the `.NET 11` runtime image for `docker compose up -d --wait` healthchecks, and binds port `8080` to loopback behind Caddy for automatic HTTPS.