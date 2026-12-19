# Tunisia E-Invoicing (El Fatoora / TTN)

[![CI Pipeline](https://github.com/Medgabsi99/tunisia-einvoicing/actions/workflows/ci.yml/badge.svg)](https://github.com/Medgabsi99/tunisia-einvoicing/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

ASP.NET Core (.NET 10) modular monolith **prototype** modeling Tunisian electronic invoicing workflows under Code de la TVA art. 18 (§ II, § II ter, § III.1; Law 2015-53 art. 22) and Décret gouvernemental n° 2016-1066 du 15 août 2016 (see [Regulatory Baseline](docs/specifications/regulatory-baseline-and-assumptions.md)).

> [!WARNING]
> **Prototype / MOCK TTN Gateway Notice**
> This is **not** an accredited El Fatoora / Tunisie Tradenet (TTN) solution and makes no production compliance claims. XML uses a placeholder namespace (`urn:example:einvoicing:placeholder:v0`, not TEIF), signing uses interim enveloped XMLDSig (not XAdES/qualified), PDF QR codes encode `mock-v0` JSON with `"Document informatif – non validé par TTN / MOCK"`, and submissions go to a standalone **MOCK** gateway (`TunisiaEInvoicing.MockTtnGateway`). Every assumption and unknown is tracked in [regulatory-baseline-and-assumptions.md](docs/specifications/regulatory-baseline-and-assumptions.md).

---

## What It Demonstrates

- **Gapless invoice numbering:** Per-tenant, per-series, per-fiscal-year `FAC-{YYYY}-{NNNNNN}` / `AV-{YYYY}-{NNNNNN}` sequences allocated with `INSERT ... ON CONFLICT DO UPDATE` inside the `Issue` transaction ([ADR 0001](docs/adr/0001-modular-monolith-architecture.md), [ADR 0003](docs/adr/0003-issue-transaction-and-signing-boundary.md)).
- **Immutable issued invoices:** Sealed canonical `ContentHash` (`V2`), PostgreSQL triggers blocking edits to non-draft business columns, and linked credit notes (*avoirs*).
- **Tamper-evident hash-chained audit trail:** Atomic state-change-only audit writes, `SECURITY DEFINER` SHA-256 chain trigger (`audit.audit_chain_heads`), automated route/status coverage gate, and `REPEATABLE READ` verification endpoint `GET /api/v1/audit/verify` ([ADR 0010](docs/adr/0010-audit-trail-hardening.md)).
- **Idempotency & optimistic concurrency:** `Idempotency-Key` advisory locking with 24h cleanup worker, plus PostgreSQL `xmin` `ETag` / mandatory `If-Match` preconditions ([ADR 0006](docs/adr/0006-invoice-api-design.md)).
- **Leased submission worker & dead-letter resubmit:** `FOR UPDATE SKIP LOCKED` queue with `claim_token` fencing, exponential backoff, pinned compact `RS256` mock receipt verification, and Admin-only idempotency-preserving dead-letter recovery ([ADR 0008](docs/adr/0008-ttn-submission-architecture.md), [ADR 0014](docs/adr/0014-dead-letter-resubmit-and-load-testing.md)).
- **Least-privilege DB role split & container hardening:** Dedicated `--migrate` owner role vs non-owner runtime `tunisia_app` role (`SQLSTATE 42501` blocking audit DML, DDL, trigger disabling, and `SET ROLE`), `read_only: true` root filesystems with minimal `/tmp` `tmpfs` (`migrate`/`mock-ttn`/`api`/`web`), `cap_drop: [ALL]`, `@sha256` base-image digests, Trivy CI image scanning + 30-day CycloneDX SBOMs, and Dependabot ([ADR 0015](docs/adr/0015-database-identities-and-least-privilege.md), [ADR 0016](docs/adr/0016-container-hardening-and-supply-chain.md)).
- **RBAC, strict tenant isolation & Angular Web UI:** Pinned `RS256` JWTs (held in memory only), EF global tenant filters enforced by IL-scanning rules `R1`–`R8`, zero CORS via unprivileged `nginx`, FR/EN i18n, and Playwright E2E ([ADR 0005](docs/adr/0005-authentication-authorization-and-tenant-resolution.md), [ADR 0011](docs/adr/0011-web-ui-angular.md), [ADR 0012](docs/adr/0012-web-ui-write-flows-hosting-e2e.md)).
- **Observability & rate limiting:** Opt-in OpenTelemetry traces/metrics with span/event PII redaction, Serilog `TraceId` correlation, and `Login`/`Global`/`Expensive` sliding-window limiters ([ADR 0013](docs/adr/0013-observability-and-rate-limiting.md)).
- **Load testing with correctness proofs:** Out-of-solution Docker `k6` suite asserting zero 5xx, valid audit chain, and strictly gapless numbering after concurrent writes ([loadtest/README.md](loadtest/README.md)).

---

## Screenshots

*Dev seed data against the MOCK TTN gateway.*

| Login (MOCK banner, empty fields) | Invoices register (multiple statuses) |
| --- | --- |
| ![Login screen with permanent MOCK TTN banner and empty credential fields](docs/images/01-login.png) | ![Invoices register showing Draft, Issued, Signed, and Registered invoices with TND totals](docs/images/02-invoice-list.png) |

| Registered invoice detail & downloads | Audit trail & SHA-256 hash-chain verification |
| --- | --- |
| ![Registered invoice detail showing MOCK registration reference, submission status, lines, VAT breakdown, and download actions](docs/images/03-invoice-detail.png) | ![Auditor view of immutable audit log with verified SHA-256 hash-chain result card](docs/images/04-audit-verify.png) |

| Create draft invoice form |
| --- |
| ![New draft invoice form with fictional sample customer and line items](docs/images/05-create-invoice.png) |

---

## Quickstart (Docker Compose)

### 1. Create `docker/.env` with required values

Copy `.env.example` to `docker/.env` and fill in `POSTGRES_PASSWORD`, `RUNTIME_DB_PASSWORD`, `MOCK_TTN_API_KEY` (random hex), `DEV_SEED_PASSWORD` (meets `PasswordPolicy`: `>= 8` chars, upper, lower, digit, special), plus `APPLY_MIGRATIONS=true` and `SEED_DEV_USERS=true` for a fresh dev volume.

**Windows PowerShell:**
```powershell
Copy-Item .env.example docker\.env
# Generate a random key for MOCK_TTN_API_KEY (paste into docker\.env):
$b = New-Object byte[] 24; [System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); [BitConverter]::ToString($b).Replace('-','').ToLowerInvariant()
```

**Bash:**
```bash
cp .env.example docker/.env
# Generate a random key for MOCK_TTN_API_KEY (paste into docker/.env):
openssl rand -hex 24
```

### 2. Build & start the stack

```bash
docker compose -f docker/docker-compose.yml up --build -d
```

Compose starts `db` (internal-only `:5432`), runs the one-shot `migrate` service (`--migrate --respect-apply-flag`, `Development` environment) as the owner role to apply migrations, reconcile `tunisia_app` grants, and seed dev users, then starts `mock-ttn`, `api` (using `ConnectionStrings__Runtime` only), and `web` (`nginx-unprivileged`). When `APPLY_MIGRATIONS != true`, `migrate` intentionally no-ops (fresh volumes require `APPLY_MIGRATIONS=true`).

### 3. Endpoints & seeded dev accounts

| Surface | URL (loopback only) | Notes |
| --- | --- | --- |
| **Web UI (`nginx`)** | <http://127.0.0.1:4200> | Permanent MOCK banner, FR/EN UI, proxies `/api/*` same-origin. |
| **API (`TunisiaEInvoicing.Api`)** | <http://127.0.0.1:8080> | Health: `/health/live`, `/health/ready`, `/health`. |
| **OpenAPI JSON (Dev/Testing)** | <http://127.0.0.1:8080/openapi/v1.json> | `404` in `Production`; no Swagger UI (`CSP: default-src 'none'`). |
| **Mock TTN Gateway** | <http://127.0.0.1:5100> | Dev-only simulator (`mock-ttn` container target). |

Seeded `Development` accounts (when `SEED_DEV_USERS=true`, password = your `DEV_SEED_PASSWORD` in `docker/.env`, tenant `11111111-1111-1111-1111-111111111111`):
- `admin@tunisia-einvoicing.local` (`Admin`)
- `accountant@tunisia-einvoicing.local` (`Accountant`)
- `auditor@tunisia-einvoicing.local` (`Auditor`)

> Full env-var reference, manual `--migrate`, optional DB debug port (`docker-compose.db-port.yml`), signing key custody, and observability profile live in [docs/operations.md](docs/operations.md). Request walkthroughs live in [docs/api-examples.md](docs/api-examples.md).

---

## Verification

| Check | Command | Last Verified Count & Date |
| --- | --- | --- |
| **Full local pipeline** | `powershell -ExecutionPolicy Bypass -File scripts/verify-all.ps1` | Runs `.NET` + Web + smoke (excludes Playwright). |
| **`.NET` suite (`13` projects)** | `dotnet test TunisiaEInvoicing.sln -c Release` | **`784` passed, `0` failed, `0` skipped** (native .NET `10.0.404` run, `2026-12-19`; `0` warnings, `0` vulnerable packages). |
| **Web unit tests (Vitest)** | `cd src/Web/tunisia-einvoicing-web && npm test` | **`53` passed, `1` timed out** (`17` spec files; `invoice-form.component.spec.ts` 500-line test hit `20s` timeout at `21.2s` on `2026-12-19`; untouched from prior `54` baseline). |
| **OpenAPI codegen tests** | `cd src/Web/tunisia-einvoicing-web && npm run test:codegen` | **`2` passed** (plus `npm run api:types:check`, `0` drift; native `2026-12-19`). |
| **Compose smoke test** | `powershell -ExecutionPolicy Bypass -File scripts/smoke-test.ps1` | **`47` checks passed, `0` failed** (`2026-12-19`; includes `read_only` rootfs probes on `api` and `web`, `@sha256` pinned images, non-owner role check, lifecycle, nginx headers, `429` check). |
| **Playwright E2E** | `cd src/Web/tunisia-einvoicing-e2e && npm run e2e` *(requires `E2E_SEED_PASSWORD`)* | **`3` passed** (`20.2s` against `read_only: true` + `@sha256` Compose stack, `2026-12-19`). |
| **k6 load test** | `.\loadtest\run-loadtest.ps1` *(Windows PowerShell 5.1+ / `pwsh`)* | See results below ([loadtest/README.md](loadtest/README.md)). |

*(Note: `npm` packages also pass `npm audit --audit-level=high`; CI workflows live under `.github/workflows/{ci,e2e,loadtest}.yml` with Dependabot in `.github/dependabot.yml`. `ci.yml` includes `container-scan-and-sbom` via commit-pinned `aquasecurity/trivy-action@v0.36.0` (default Trivy `0.70.0`) generating 30-day CycloneDX SBOMs for `api` and `web` — local `aquasec/trivy:0.70.0` scan passed `0` fixable `HIGH`/`CRITICAL` across `api`, `mock-ttn`, and `web` on `2026-12-19` after migrating `web` to `nginx/nginx-unprivileged:1.30-alpine` + `apk upgrade --no-cache`; updated CI run pending on PR push.)*

---

## Load-Test Snapshot (Local, Single Run, MOCK Gateway)

Hardware: Intel Core i7-12650H, 32 GB RAM, Windows 11 Pro, Docker Desktop, `grafana/k6:0.55.0`, default worker (`BatchSize = 5`, `PollInterval = 5 s`). **Not a production capacity claim.**

- **Profile A (Default: `read 6/s, write 2/s, replay 1/s, 60 s`):** `1310` req, `0` failed, `0` `5xx`, `write_flow` p95 `90 ms`, `121` invoices drained in `64.66 s` (`0.96/s`), `audit/verify` valid (`611` entries), `FAC-2026` gapless (`121/121`).
- **Profile B (Heavy: `read 30/s, write 10/s, replay 5/s, 60 s`):** `6489` req, `0` failed, `0` `5xx`, `write_flow` p95 `81 ms`, `600` invoices drained in `547.32 s` (`0.99/s`), `audit/verify` valid (`3006` entries), `FAC-2026` gapless (`600/600`).

Full metrics and commands: [loadtest/README.md](loadtest/README.md).

---

## Documentation Map

- **Architecture & diagrams:** [docs/architecture.md](docs/architecture.md) (modules, rules `R1`–`R8`, Mermaid lifecycle & Compose topology)
- **ADR index (`0001`–`0016`):** [docs/adr/README.md](docs/adr/README.md)
- **Regulatory baseline (`A01`–`A101`, `OPEN 1`–`49`):** [docs/specifications/regulatory-baseline-and-assumptions.md](docs/specifications/regulatory-baseline-and-assumptions.md)
- **Security threat model (STRIDE):** [docs/security/threat-model.md](docs/security/threat-model.md)
- **API request examples:** [docs/api-examples.md](docs/api-examples.md) (PowerShell & `curl.exe`)
- **Operations & config reference:** [docs/operations.md](docs/operations.md) (env vars, migrations, key custody, PDF QuestPDF license, OTel, rate limits)
- **7–10 min interviewer demo script:** [docs/demo/demo-script.md](docs/demo/demo-script.md)
- **10-line summary (CV/recruiter):** [docs/PROJECT-SUMMARY.md](docs/PROJECT-SUMMARY.md)
- **Contributing:** [CONTRIBUTING.md](CONTRIBUTING.md)

---

## Known Limitations & Open Questions

1. **Official TTN dossier missing:** TEIF XSD, gateway protocol/mTLS, XAdES profile, QR/visible seal payload, and credit-note/rejection legal rules remain open (`OPEN 1`–`7`, `19`, `22`–`23`, `27`).
2. **Signing & custody:** Dev/Testing uses ephemeral in-memory keys; non-Dev uses filesystem `.pfx` (`ConfiguredPfxKeyProvider`) without HSM/remote qualified signing (`OPEN 21`).
3. **Database superuser & audit anchoring:** Non-owner `tunisia_app` blocks runtime tampering, but external WORM/KMS anchoring against a compromised DB superuser is absent (`OPEN 30`), and read/download access auditing is omitted (`OPEN 29`).
4. **PDF & UI language scope:** Latin/French only; Arabic RTL shaping and BiDi layout are out of scope (`OPEN 28`).
5. **Auth & CSP trade-offs:** In-memory JWT requires re-login on browser reload (no refresh cookie, `OPEN 33`); `nginx` retains `style-src 'self' 'unsafe-inline'` until `ngCspNonce` wiring (`OPEN 34`).
6. **Single-node scaling & container/supply-chain limits:** In-memory rate limiters (`OPEN 38`), default single worker `~1/s` drain rate (`OPEN 41`), UI dead-letter resubmit screen (`OPEN 39`), `64 KiB` cap on non-login action routes (`OPEN 45`), writable PostgreSQL `db` rootfs (`OPEN 46`), Trivy blocking only fixable `HIGH`/`CRITICAL` and unmonitored `$k6Image` digest (`OPEN 47`), unhardened opt-in `observability` containers + pending updated CI Trivy run (`OPEN 48`), and pulled infra/tooling images (`postgres`, `k6`, `otel-lgtm`, `otel-collector`) outside CI Trivy scan (`OPEN 49`). (`OPEN 42`–`44` resolved in [ADR 0016](docs/adr/0016-container-hardening-and-supply-chain.md): `4 KiB` `/auth/login` cap, `read_only: true` on `migrate`/`mock-ttn`/`api`/`web`, and 8 `@sha256`-pinned base images.)
7. **Separate PDF library license:** Repo is [MIT](LICENSE); pinned `QuestPDF 2025.1.0` uses its bundled `PackageLicense.md` (Community MIT below USD 1M annual revenue / OSS / non-profit; commercial above USD 1M — see [docs/operations.md](docs/operations.md#4-pdf--mock-qr-limits--separate-license-notice-adr-0009)).
