#!/usr/bin/env bash
# db/init/01-roles.sh
# Runs automatically once on fresh PostgreSQL volume initialization via
# /docker-entrypoint-initdb.d/. Creates the least-privilege runtime role
# (starr_app) and sets default privileges for objects created by starr_admin.

# Run in a subshell so `set -u` never leaks into docker-entrypoint.sh if sourced.
(
  set -euo pipefail

  : "${POSTGRES_USER:?POSTGRES_USER is required}"
  : "${POSTGRES_DB:?POSTGRES_DB is required}"
  : "${APP_DB_USER:?APP_DB_USER is required}"
  : "${APP_DB_PASSWORD:?APP_DB_PASSWORD is required}"

  if [ "$APP_DB_USER" = "$POSTGRES_USER" ]; then
    echo "ERROR: APP_DB_USER must be different from POSTGRES_USER ($POSTGRES_USER)." >&2
    exit 1
  fi

  psql --username "$POSTGRES_USER" \
       --dbname "$POSTGRES_DB" \
       --set=ON_ERROR_STOP=1 \
       --set=app_user="$APP_DB_USER" \
       --set=app_password="$APP_DB_PASSWORD" \
       --set=db_name="$POSTGRES_DB" \
       --set=owner_role="$POSTGRES_USER" <<'SQL'
-- 1. Create least-privilege runtime role if it does not exist
SELECT format(
  'CREATE ROLE %I LOGIN PASSWORD %L NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT',
  :'app_user',
  :'app_password'
)
WHERE NOT EXISTS (
  SELECT 1 FROM pg_roles WHERE rolname = :'app_user'
)\gexec

-- Keep password and attributes synchronized if re-run manually
SELECT format(
  'ALTER ROLE %I WITH LOGIN PASSWORD %L NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT',
  :'app_user',
  :'app_password'
)\gexec

-- 2. Database & schema access (USAGE only; runtime cannot run DDL)
GRANT CONNECT ON DATABASE :"db_name" TO :"app_user";
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
GRANT USAGE ON SCHEMA public TO :"app_user";

-- 3. Default privileges for all future tables/sequences/functions created by starr_admin
--    (002_hardening.sql later revokes UPDATE/DELETE/TRUNCATE on audit_events and writes on schema_migrations)
ALTER DEFAULT PRIVILEGES FOR ROLE :"owner_role" IN SCHEMA public
  GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO :"app_user";

ALTER DEFAULT PRIVILEGES FOR ROLE :"owner_role" IN SCHEMA public
  GRANT USAGE, SELECT, UPDATE ON SEQUENCES TO :"app_user";

ALTER DEFAULT PRIVILEGES FOR ROLE :"owner_role" IN SCHEMA public
  GRANT EXECUTE ON FUNCTIONS TO :"app_user";
SQL

  echo "Initialized least-privilege PostgreSQL role '$APP_DB_USER' on database '$POSTGRES_DB'."
)