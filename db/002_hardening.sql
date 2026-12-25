-- StarrDrishti — 002_hardening.sql
-- Enforces append-only audit_events and least-privilege runtime grants for starr_app.

CREATE OR REPLACE FUNCTION prevent_audit_mutation()
RETURNS TRIGGER AS $$
BEGIN
    RAISE EXCEPTION 'audit_events is append-only; % is prohibited', TG_OP;
END;
$$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS trg_audit_events_immutable ON audit_events;
CREATE TRIGGER trg_audit_events_immutable
    BEFORE UPDATE OR DELETE ON audit_events
    FOR EACH ROW EXECUTE FUNCTION prevent_audit_mutation();

DROP TRIGGER IF EXISTS trg_audit_events_no_truncate ON audit_events;
CREATE TRIGGER trg_audit_events_no_truncate
    BEFORE TRUNCATE ON audit_events
    FOR EACH STATEMENT EXECUTE FUNCTION prevent_audit_mutation();

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'starr_app') THEN
        GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO starr_app;
        GRANT USAGE, SELECT, UPDATE ON ALL SEQUENCES IN SCHEMA public TO starr_app;

        -- Runtime can ONLY append & read audit_events
        REVOKE UPDATE, DELETE, TRUNCATE ON TABLE audit_events FROM starr_app;
        GRANT SELECT, INSERT ON TABLE audit_events TO starr_app;

        -- Runtime can ONLY read schema_migrations
        REVOKE INSERT, UPDATE, DELETE, TRUNCATE ON TABLE schema_migrations FROM starr_app;
        GRANT SELECT ON TABLE schema_migrations TO starr_app;
    END IF;
END $$;