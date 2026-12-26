# StarrDrishti — AI Claims Copilot for Starr Health

Multi-document health insurance claims adjudication copilot built with **.NET 11**, **PostgreSQL 16**, **React 19 + Vite + Tailwind + `pdf.js`**, and the **Gemini Developer API**, integrating with Starr Health's legacy **SOAP 1.1** core via a transactional outbox.

---

## Quickstart & On-Premises Docker Compose Runbook

### 1. Configure Environment
```bash
cp .env.example .env
```
Edit `.env` and replace all placeholder secrets (e.g. `openssl rand -hex 24`):
- `POSTGRES_PASSWORD`, `APP_DB_PASSWORD`
- `JWT_SIGNING_KEY` (32+ characters)
- `GEMINI_API_KEY`
- `DEMO_OFFICER_PASSWORD`, `DEMO_SUPERVISOR_PASSWORD`

### 2. Build & Start
```bash
docker compose up --build -d --wait
```
The stack brings up:
1. `postgres` (`postgres:16-alpine`) on an isolated internal network with `db/init/01-roles.sh` creating the least-privilege `starr_app` runtime role.
2. `migrate` (one-shot `--migrate-only` container using `starr_admin`) applying `db/*.sql` in lexical order and seeding active rulesets and demo accounts.
3. `app` (`.NET 11` API + bundled React 19 SPA in `wwwroot/`, running as non-root `$APP_UID`) bound to `127.0.0.1:${APP_PORT:-8080}:8080`.

### 3. Verify Health
```bash
curl http://localhost:8080/api/health
```
Expected response:
```json
{"status":"ok","db":"up"}
```

### 4. Demo Logins (Zone 2 Workbench)
When `ENABLE_DEMO_SEED=true`, two accounts are seeded using the passwords from `.env`:
| Role | Email | Env Variable |
|---|---|---|
| Officer | `officer@starrhealth.in` | `DEMO_OFFICER_PASSWORD` |
| Supervisor | `supervisor@starrhealth.in` | `DEMO_SUPERVISOR_PASSWORD` |

### 5. PostgreSQL Backup & Restore (`pg_dump`)
Backup:
```bash
docker exec -t starr-drishti-db pg_dump -U starr_admin -d starr_drishti -F c -f /tmp/starr_drishti.dump
docker cp starr-drishti-db:/tmp/starr_drishti.dump ./starr_drishti_$(date +%Y%m%d).dump
```
Restore:
```bash
docker cp ./starr_drishti_YYYYMMDD.dump starr-drishti-db:/tmp/starr_drishti.dump
docker exec -t starr-drishti-db pg_restore -U starr_admin -d starr_drishti --clean --if-exists /tmp/starr_drishti.dump
```

---

## Local Hybrid Development

Run PostgreSQL in Docker/Podman and the backend + frontend natively:

1. **Start PostgreSQL only:**
   ```bash
   docker compose up -d postgres
   # or with Podman:
   podman compose up -d postgres
   ```
2. **Run migrations & start .NET 11 API:**
   ```bash
   dotnet run --project src/StarrDrishti.Api -- --migrate-only
   dotnet run --project src/StarrDrishti.Api
   ```
3. **Start Vite dev server:**
   ```bash
   cd frontend
   npm ci
   npm run dev
   ```
4. **Run domain tests:**
   ```bash
   dotnet test tests/StarrDrishti.Domain.Tests
   ```

---

## API Endpoint Reference

### Zone 1 — Evaluation Intake Facade (`ENABLE_EVAL_HOOK=true`)
| Method | Path | Description |
|---|---|---|
| `POST` | `/api/eval/claims` | Submit claim packet (`claim_id`, `policy_number`, `files[]`, optional `network` defaulting to `true`). Returns `202 Accepted` with `status_url`. |
| `GET` | `/api/eval/claims/{claim_id}` | Poll processing status (`queued\|processing\|ready\|failed`) and structured `result` once ready. |

### Zone 2 — Officer Workbench APIs (JWT-Protected)
| Method | Path | Description |
|---|---|---|
| `POST` | `/api/auth/login` | Issue JWT for `officer` or `supervisor` roles. |
| `POST` | `/api/claims` | Multipart claim upload (enforces `MAX_UPLOAD_MB`). |
| `GET` | `/api/claims` | Filterable claim queue with stage, turnaround time, and override metrics. |
| `GET` | `/api/claims/{id}` | Full claim detail: extracted fields, provenance `(document_id, source_page)`, rule traces, citations, snapshots, fraud evidence, SOAP sync status. |
| `GET` | `/api/claims/{id}/documents/{docId}/file` | Stream original PDF/JPG/PNG from `/data/files`. |
| `POST` | `/api/claims/{id}/decision` | Officer approval/override (requires `override_reason`); updates `decision_version`, appends `audit_events`, and enqueues SOAP outbox in one transaction. |
| `POST` | `/api/claims/{id}/soap-reconcile` | Query legacy SOAP core status and reconcile drift. |
| `GET` | `/api/claims/{id}/audit` | Retrieve immutable append-only audit log. |
| `POST` | `/api/evals/run` | Run reproducible gold-set evaluation (`eval_runner` claims never write to SOAP). |
| `GET` | `/api/evals/runs` | List historical evaluation runs. |

### Zone 3 — Health Probe
| Method | Path | Description |
|---|---|---|
| `GET` | `/api/health` | Verifies PostgreSQL connectivity (`SELECT 1`). |
