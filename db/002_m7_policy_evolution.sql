-- StarrDrishti — 002_m7_policy_evolution.sql (Additive, Non-Blocking, Idempotent)
-- Supports M7: admission-date rule routing, day-care claim type, nullable network status, decision_reason.

SET lock_timeout = '3s';

ALTER TABLE policy_rulesets
    ADD COLUMN IF NOT EXISTS effective_from DATE NOT NULL DEFAULT '2020-01-01';

ALTER TABLE claims
    ALTER COLUMN network_hospital DROP NOT NULL;

ALTER TABLE claims
    ADD COLUMN IF NOT EXISTS decision_reason TEXT NULL;

ALTER TABLE claim_adjudications
    ADD COLUMN IF NOT EXISTS decision_reason TEXT NULL;

ALTER TABLE claim_adjudications
    ADD COLUMN IF NOT EXISTS claim_type TEXT NULL;
