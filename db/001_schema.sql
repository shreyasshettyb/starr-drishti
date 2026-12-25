-- StarrDrishti — 001_schema.sql (v1 Baseline Schema)
-- Executed exclusively by the --migrate-only runner connecting as starr_admin.

CREATE TABLE IF NOT EXISTS schema_migrations (
    version         TEXT PRIMARY KEY,
    filename        TEXT NOT NULL,
    checksum_sha256 CHAR(64) NOT NULL,
    applied_at      TIMESTAMPTZ NOT NULL DEFAULT now()
);

-- 1. Dashboard Users (Zone 2 JWT Auth)
CREATE TABLE IF NOT EXISTS users (
    id              UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    email           TEXT NOT NULL UNIQUE,
    display_name    TEXT NOT NULL,
    role            TEXT NOT NULL CHECK (role IN ('officer', 'supervisor')),
    password_hash   TEXT NOT NULL,
    is_active       BOOLEAN NOT NULL DEFAULT TRUE,
    created_at      TIMESTAMPTZ NOT NULL DEFAULT now()
);

-- 2. Versioned Policy Rulesets (Declarative JSON rules; v1 frozen baseline, v2+ for rule changes)
CREATE TABLE IF NOT EXISTS policy_rulesets (
    version         TEXT PRIMARY KEY,
    policy_code     TEXT NOT NULL DEFAULT 'STARR_ALL',
    effective_from  DATE NOT NULL,
    rules_json      JSONB NOT NULL,
    changelog_note  TEXT,
    created_at      TIMESTAMPTZ NOT NULL DEFAULT now()
);

-- 3. Claims Aggregate + Authoritative Durable Queue
CREATE TABLE IF NOT EXISTS claims (
    id                  UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    external_claim_id   TEXT NOT NULL UNIQUE,
    source              TEXT NOT NULL CHECK (source IN ('eval_hook', 'workbench', 'eval_runner')),
    policy_number       TEXT NOT NULL,
    network_hospital    BOOLEAN NOT NULL DEFAULT TRUE,
    claim_type          TEXT NOT NULL DEFAULT 'inpatient',
    submission_version  INT NOT NULL DEFAULT 1,

    -- Durable queue & lease fields
    status              TEXT NOT NULL DEFAULT 'queued'
                        CHECK (status IN ('queued', 'processing', 'ready', 'failed')),
    stage               TEXT NOT NULL DEFAULT 'queued'
                        CHECK (stage IN (
                            'queued', 'downloading', 'validating', 'fetching_policy',
                            'extracting', 'adjudicating', 'fraud_check', 'done', 'failed'
                        )),
    locked_by           TEXT,
    locked_until        TIMESTAMPTZ,
    lease_token         UUID,
    attempt_count       INT NOT NULL DEFAULT 0,
    next_attempt_at     TIMESTAMPTZ NOT NULL DEFAULT now(),
    last_error_category TEXT,
    error_message       TEXT,
    failed_at           TIMESTAMPTZ,

    -- Authoritative SOAP GetPolicy snapshot (captured before adjudication & fraud checks)
    policy_snapshot     JSONB NOT NULL DEFAULT '{}'::jsonb,

    -- Authoritative adjudication output
    rule_version        TEXT NOT NULL REFERENCES policy_rulesets(version),
    decision_version    INT NOT NULL DEFAULT 1,
    decision            TEXT CHECK (decision IS NULL OR decision IN ('approve', 'partial', 'reject', 'query')),
    billed_amount       NUMERIC(12,2) CHECK (billed_amount IS NULL OR billed_amount >= 0),
    deducted_amount     NUMERIC(12,2) CHECK (deducted_amount IS NULL OR deducted_amount >= 0),
    payable_amount      NUMERIC(12,2) CHECK (payable_amount IS NULL OR payable_amount >= 0),
    override_reason     TEXT,
    reviewed_by_user_id UUID REFERENCES users(id),
    reviewed_at         TIMESTAMPTZ,

    -- Extracted fields, fraud signals & telemetry
    extracted_fields    JSONB NOT NULL DEFAULT '{}'::jsonb,
    fraud_flags         TEXT[] NOT NULL DEFAULT '{}',
    fraud_evidence      JSONB NOT NULL DEFAULT '[]'::jsonb,
    stage_timings_ms    JSONB NOT NULL DEFAULT '{}'::jsonb,
    llm_tokens_in       INT NOT NULL DEFAULT 0,
    llm_tokens_out      INT NOT NULL DEFAULT 0,
    pii_vault_applied   BOOLEAN NOT NULL DEFAULT FALSE,

    created_at          TIMESTAMPTZ NOT NULL DEFAULT now(),
    updated_at          TIMESTAMPTZ NOT NULL DEFAULT now(),
    completed_at        TIMESTAMPTZ
);

CREATE INDEX IF NOT EXISTS idx_claims_queue_poll
    ON claims (status, next_attempt_at, locked_until, created_at)
    WHERE status IN ('queued', 'processing');

CREATE INDEX IF NOT EXISTS idx_claims_status_created
    ON claims (status, created_at DESC);

CREATE INDEX IF NOT EXISTS idx_claims_fraud_flags_gin
    ON claims USING GIN (fraud_flags);

-- 4. Uploaded / Downloaded Documents (Persisted on /data/files/{claim_id}/{document_id}_{name})
CREATE TABLE IF NOT EXISTS claim_documents (
    id                  UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    claim_id            UUID NOT NULL REFERENCES claims(id) ON DELETE CASCADE,
    submission_version  INT NOT NULL DEFAULT 1,
    source_url          TEXT,
    original_filename   TEXT NOT NULL,
    mime_type           TEXT NOT NULL,
    file_size_bytes     BIGINT NOT NULL CHECK (file_size_bytes >= 0),
    file_sha256         CHAR(64) NOT NULL,
    storage_key         TEXT NOT NULL,
    page_count          INT CHECK (page_count IS NULL OR page_count > 0),
    processing_status   TEXT NOT NULL DEFAULT 'pending'
                        CHECK (processing_status IN ('pending', 'processing', 'ready', 'failed')),
    error_message       TEXT,
    created_at          TIMESTAMPTZ NOT NULL DEFAULT now(),
    completed_at        TIMESTAMPTZ,
    CONSTRAINT uq_claim_documents_id_claim UNIQUE (id, claim_id)
);

CREATE INDEX IF NOT EXISTS idx_claim_documents_claim
    ON claim_documents (claim_id);

CREATE INDEX IF NOT EXISTS idx_claim_documents_sha256
    ON claim_documents (file_sha256);

-- 5. Per-Page Extraction Metadata (Retains Hindi raw script + English translation)
CREATE TABLE IF NOT EXISTS claim_pages (
    id                  UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    claim_id            UUID NOT NULL REFERENCES claims(id) ON DELETE CASCADE,
    document_id         UUID NOT NULL,
    page_number         INT NOT NULL CHECK (page_number > 0),
    page_type           TEXT NOT NULL CHECK (page_type IN ('bill', 'discharge', 'prescription', 'id_card', 'policy', 'other')),
    detected_language   TEXT NOT NULL DEFAULT 'en',
    is_handwritten      BOOLEAN NOT NULL DEFAULT FALSE,
    confidence          NUMERIC(4,3) CHECK (confidence IS NULL OR (confidence >= 0 AND confidence <= 1)),
    raw_script_text     TEXT,
    english_text        TEXT,
    extracted_json      JSONB NOT NULL DEFAULT '{}'::jsonb,
    CONSTRAINT uq_claim_pages_doc_page UNIQUE (document_id, page_number),
    CONSTRAINT fk_claim_pages_document_claim
        FOREIGN KEY (document_id, claim_id)
        REFERENCES claim_documents (id, claim_id) ON DELETE CASCADE
);

CREATE INDEX IF NOT EXISTS idx_claim_pages_claim
    ON claim_pages (claim_id, page_number);

-- 6. Itemized Line Items + Deterministic Rule Trace + Verified Policy Citations
CREATE TABLE IF NOT EXISTS claim_line_items (
    id                          UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    claim_id                    UUID NOT NULL REFERENCES claims(id) ON DELETE CASCADE,
    document_id                 UUID,
    source_page                 INT NOT NULL CHECK (source_page > 0),
    bill_key                    TEXT,
    is_duplicate_within_claim   BOOLEAN NOT NULL DEFAULT FALSE,
    description                 TEXT NOT NULL,
    charge_category             TEXT NOT NULL,
    billed_amount               NUMERIC(12,2) NOT NULL CHECK (billed_amount >= 0),
    deducted_amount             NUMERIC(12,2) NOT NULL DEFAULT 0 CHECK (deducted_amount >= 0),
    payable_amount              NUMERIC(12,2) NOT NULL CHECK (payable_amount >= 0),
    rule_version                TEXT NOT NULL REFERENCES policy_rulesets(version),
    deduction_rule_code         TEXT,
    rule_trace_json             JSONB NOT NULL DEFAULT '{}'::jsonb,
    policy_citation             JSONB,
    confidence                  NUMERIC(4,3) CHECK (confidence IS NULL OR (confidence >= 0 AND confidence <= 1)),
    CONSTRAINT fk_claim_line_items_document_claim
        FOREIGN KEY (document_id, claim_id)
        REFERENCES claim_documents (id, claim_id) ON DELETE SET NULL
);

CREATE INDEX IF NOT EXISTS idx_claim_line_items_claim
    ON claim_line_items (claim_id, source_page);

-- 7. Versioned Adjudication Snapshots (Supports side-by-side v1 vs v2 diffing)
CREATE TABLE IF NOT EXISTS claim_adjudications (
    id               BIGSERIAL PRIMARY KEY,
    claim_id         UUID NOT NULL REFERENCES claims(id) ON DELETE CASCADE,
    decision_version INT NOT NULL,
    rule_version     TEXT NOT NULL REFERENCES policy_rulesets(version),
    decision         TEXT NOT NULL CHECK (decision IN ('approve', 'partial', 'reject', 'query')),
    billed_amount    NUMERIC(12,2) NOT NULL CHECK (billed_amount >= 0),
    deducted_amount  NUMERIC(12,2) NOT NULL CHECK (deducted_amount >= 0),
    payable_amount   NUMERIC(12,2) NOT NULL CHECK (payable_amount >= 0),
    line_items_json  JSONB NOT NULL,
    created_by       UUID REFERENCES users(id),
    created_at       TIMESTAMPTZ NOT NULL DEFAULT now(),
    UNIQUE (claim_id, decision_version, rule_version)
);

-- 8. Cross-Claim Fraud Fingerprints (Normalized bill_number + exact file_sha256)
CREATE TABLE IF NOT EXISTS fraud_fingerprints (
    id                BIGSERIAL PRIMARY KEY,
    claim_id          UUID NOT NULL REFERENCES claims(id) ON DELETE CASCADE,
    document_id       UUID REFERENCES claim_documents(id) ON DELETE CASCADE,
    fingerprint_type  TEXT NOT NULL CHECK (fingerprint_type IN ('file_sha256', 'bill_number')),
    fingerprint_hash  TEXT NOT NULL,
    metadata_json     JSONB NOT NULL DEFAULT '{}'::jsonb,
    created_at        TIMESTAMPTZ NOT NULL DEFAULT now()
);

CREATE UNIQUE INDEX IF NOT EXISTS uq_fraud_fp_per_claim_doc
    ON fraud_fingerprints (claim_id, document_id, fingerprint_type, fingerprint_hash)
    NULLS NOT DISTINCT;

CREATE INDEX IF NOT EXISTS idx_fraud_fp_lookup
    ON fraud_fingerprints (fingerprint_type, fingerprint_hash, created_at ASC);

-- 9. Legacy SOAP Core Transactional Outbox
CREATE TABLE IF NOT EXISTS soap_sync_records (
    id                UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    claim_id          UUID NOT NULL REFERENCES claims(id) ON DELETE CASCADE,
    decision_version  INT NOT NULL,
    idempotency_key   TEXT NOT NULL UNIQUE,
    soap_status       TEXT NOT NULL CHECK (soap_status IN ('pending', 'synced', 'mismatch', 'failed')),
    core_reference_id TEXT,
    core_status_raw   TEXT,
    attempt_count     INT NOT NULL DEFAULT 0,
    next_attempt_at   TIMESTAMPTZ NOT NULL DEFAULT now(),
    last_latency_ms   INT,
    last_error        TEXT,
    synced_at         TIMESTAMPTZ,
    reconciled_at     TIMESTAMPTZ,
    created_at        TIMESTAMPTZ NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS idx_soap_sync_pending
    ON soap_sync_records (soap_status, next_attempt_at)
    WHERE soap_status IN ('pending', 'failed');

CREATE INDEX IF NOT EXISTS idx_soap_sync_claim
    ON soap_sync_records (claim_id, decision_version DESC);

-- 10. Immutable Append-Only Audit Trail
CREATE TABLE IF NOT EXISTS audit_events (
    id              BIGSERIAL PRIMARY KEY,
    claim_id        UUID REFERENCES claims(id) ON DELETE RESTRICT,
    actor_type      TEXT NOT NULL CHECK (actor_type IN ('system', 'user', 'eval_hook')),
    actor_user_id   UUID REFERENCES users(id),
    actor_label     TEXT NOT NULL,
    event_type      TEXT NOT NULL,
    payload_json    JSONB NOT NULL DEFAULT '{}'::jsonb,
    created_at      TIMESTAMPTZ NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS idx_audit_events_claim_time
    ON audit_events (claim_id, created_at ASC);

-- 11. LLM Response Cache
CREATE TABLE IF NOT EXISTS llm_cache (
    content_hash    CHAR(64) PRIMARY KEY,
    model_name      TEXT NOT NULL,
    prompt_version  TEXT NOT NULL,
    response_json   JSONB NOT NULL,
    tokens_in       INT NOT NULL DEFAULT 0,
    tokens_out      INT NOT NULL DEFAULT 0,
    hit_count       INT NOT NULL DEFAULT 0,
    created_at      TIMESTAMPTZ NOT NULL DEFAULT now()
);

-- 12. Reproducible Gold-Set Evaluation Runs
CREATE TABLE IF NOT EXISTS eval_runs (
    id                  UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    rule_version        TEXT NOT NULL REFERENCES policy_rulesets(version),
    dataset_name        TEXT NOT NULL DEFAULT 'starr_claims_v1_gold',
    dataset_hash        CHAR(64),
    model_name          TEXT NOT NULL,
    prompt_version      TEXT NOT NULL,
    schema_version      TEXT NOT NULL,
    git_commit_sha      TEXT,
    evaluator_version   TEXT NOT NULL DEFAULT 'v1',
    claim_count         INT NOT NULL,
    field_f1            NUMERIC(5,4),
    payable_mae         NUMERIC(12,2),
    exact_match_pct     NUMERIC(5,2),
    decision_accuracy   NUMERIC(5,4),
    avg_latency_ms      INT,
    total_tokens_in     BIGINT NOT NULL DEFAULT 0,
    total_tokens_out    BIGINT NOT NULL DEFAULT 0,
    per_claim_results   JSONB NOT NULL DEFAULT '[]'::jsonb,
    notes               TEXT,
    created_at          TIMESTAMPTZ NOT NULL DEFAULT now()
);

-- Auto-update claims.updated_at
CREATE OR REPLACE FUNCTION set_updated_at()
RETURNS TRIGGER AS $$
BEGIN
    NEW.updated_at = now();
    RETURN NEW;
END;
$$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS trg_claims_updated_at ON claims;
CREATE TRIGGER trg_claims_updated_at
    BEFORE UPDATE ON claims
    FOR EACH ROW EXECUTE FUNCTION set_updated_at();