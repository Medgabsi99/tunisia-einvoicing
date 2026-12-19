# Operations, Configuration & Local Reference

This guide consolidates environment variables, database identity management, signing key custody, mock gateway settings, PDF limits, audit semantics, observability, rate limits, reverse-proxy behavior, and verification scripts.

---

## 1. Environment Variables & `docker/.env`

Copy `.env.example` to `docker/.env` (never commit `docker/.env`). Generate random hex keys for `MOCK_TTN_API_KEY`:
- PowerShell: `$b = New-Object byte[] 24; [System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); [BitConverter]::ToString($b).Replace('-','').ToLowerInvariant()`
- Bash: `openssl rand -hex 24`

| Variable | Required in Compose | Purpose |
| --- | --- | --- |
| `POSTGRES_DB` | Optional (`tunisia_einvoicing`) | Database name. |
| `POSTGRES_USER` | Optional (`postgres`) | Schema/table owner used **only** by the one-shot `migrate` service and operator `psql` scripts. |
| `POSTGRES_PASSWORD` | **Yes** | Owner DB password (`migrate` + `db`). Never passed to `api`. |
| `POSTGRES_PORT` | Optional (`55432`) | Host port used **only** when layering `docker/docker-compose.db-port.yml` (local debug). |
| `RUNTIME_DB_USER` | Optional (`tunisia_app`) | Non-owner least-privilege runtime DB role ([ADR 0015](adr/0015-database-identities-and-least-privilege.md)). |
| `RUNTIME_DB_PASSWORD` | **Yes** | Password for `tunisia_app` (`migrate` provisions role; `api` connects with it). |
| `APPLY_MIGRATIONS` | Recommended `true` on fresh volume | Controls `migrate --respect-apply-flag`. When not `true`, `migrate` intentionally no-ops (so a fresh volume requires `APPLY_MIGRATIONS=true` or `api` fails to authenticate as `tunisia_app`). |
| `SEED_DEV_USERS` | Optional (`false`) | Seeds `admin@`, `accountant@`, `auditor@tunisia-einvoicing.local` and default supplier profile when `migrate` runs in `Development`. Logs a `Warning` and skips if non-`Development`. |
| `DEV_SEED_PASSWORD` | Required when `SEED_DEV_USERS=true` | Password meeting `PasswordPolicy` (`>= 8` chars, upper, lower, digit, special). |
| `MOCK_TTN_API_KEY` | **Yes** | Dev-only shared key between `api` and `mock-ttn` (Compose aborts via `:?` if unset). |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | Optional (empty) | Enables OTLP gRPC export when set (e.g., `http://otel-collector:4317` with `--profile observability`). |
| `JWT_PRIVATE_KEY_PEM` / `Identity:Jwt:PrivateKeyPem` | Mandatory outside Dev/Testing | RS256 private key (`>= 2048` bit). Dev/Testing generates an ephemeral in-memory key with a warning if absent. |

---

## 2. Database Identities, Migrations & Debug Port ([ADR 0015](adr/0015-database-identities-and-least-privilege.md))

| Setting | Role | Who Uses It | Notes |
| --- | --- | --- | --- |
| `ConnectionStrings:Migrations` | Owner (`postgres`) | `--migrate` CLI / Compose `migrate` / `dotnet ef` factories | Applies migrations across `invoicing`, `taxation`, `audit`, `identity`, `submission`; reconciles grants (`DatabaseRuntimeRoleProvisioner`); runs optional `Development` seeders. |
| `ConnectionStrings:Runtime` | Non-owner (`tunisia_app`) | `TunisiaEInvoicing.Api`, `SubmissionWorker`, `IdempotencyKeyCleanupWorker`, `/health/ready` | `NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS`. Fails closed on startup in every environment when empty (never falls back to `Migrations` or `DefaultConnection`). |

Run migrations manually from the host (against `docker-compose.db-port.yml`):

```powershell
$env:ConnectionStrings__Migrations = 'Host=127.0.0.1;Port=55432;Database=tunisia_einvoicing;Username=postgres;Password=<owner-password>'
$env:RUNTIME_DB_USER = 'tunisia_app'
$env:RUNTIME_DB_PASSWORD = '<runtime-password>'
dotnet run --project src/Apps/TunisiaEInvoicing.Api -- --migrate
```

Optional loopback database port override (**local debugging only** — `db` publishes no host port by default to avoid clashing with native PostgreSQL on `5432`):

```powershell
docker compose -f docker/docker-compose.yml -f docker/docker-compose.db-port.yml up -d
psql "host=127.0.0.1 port=55432 dbname=tunisia_einvoicing user=postgres"
```

*Note on `migrate` environment resolution:* `DatabaseMigrationCli.ResolveEnvironmentName` checks `ASPNETCORE_ENVIRONMENT`, then `DOTNET_ENVIRONMENT`, falling back fail-closed to `Production` (never `Development`). `docker/docker-compose.yml` sets both `ASPNETCORE_ENVIRONMENT: "Development"` and `DOTNET_ENVIRONMENT: "Development"` on `migrate`.

---

## 3. Signing Key Custody, Worker Defaults & Mock Gateway ([ADR 0007](adr/0007-teif-placeholder-signing-and-key-custody.md), [ADR 0008](adr/0008-ttn-submission-architecture.md))

- **Invoice signing (`ISigningKeyProvider`):**
  - `Development` / `Testing`: `DevelopmentSelfSignedKeyProvider` generates an in-memory RSA-3072 self-signed certificate per tenant (`CN=DEV ONLY - not for production - <tenant id>`). Do **not** run `Testing` in production.
  - Non-Dev/Testing: only `ConfiguredPfxKeyProvider` is registered. Configure `Signing:Keys:<tenantId>:PfxPath`, `Signing:Keys:<tenantId>:PfxPasswordEnvironmentVariable`, and `Signing:Keys:<tenantId>:SignerKind` (`Issuer` | `AuthorisedPerson`). Host starts cleanly without keys and returns `503 signing.key_unavailable` when signing lacks a usable cert.
- **Submission worker (`Submission:Worker:Enabled`):** Defaults to **`false`** in all environments (`Development`, `Testing`, `Production`) so standalone `Api` starts with zero gateway env vars. `docker/docker-compose.yml` explicitly sets `Submission__Worker__Enabled=true`.
  - Enabled requirements: `NpgsqlDataSource`, `BaseUrl` (`https://` mandatory in `Production`), resolved env var named by `ApiKeyEnvironmentVariable`, `BatchSize * (AttemptTimeout + 10s) < LeaseDuration` (defaults: `5`, `10s`, `2m`), and pinned receipt keys (`PinnedPublicKeyPems` or `PublicKeyPath` + `KeyId`; `FetchKeysFromGatewayInDevelopment` forbidden outside `Development`).
- **Dead-letter resubmit (`ADR 0014`):** `Submission:Resubmit:MaxResubmits` defaults to `5` (valid range `0..100`).
- **Idempotency cleanup (`ADR 0006`, `A48`):** `Invoicing:Idempotency:Cleanup` defaults: `Enabled=true`, `Interval=01:00:00`, `BatchSize=1000`, `InitialDelay=00:01:00`. `Invoicing:Idempotency:LockTimeout` defaults to `5s`.
- **Standalone Mock TTN host:**
  ```powershell
  $env:MOCK_TTN_API_KEY = '<random-dev-only-key>'
  dotnet run --project src/Apps/TunisiaEInvoicing.MockTtnGateway --urls http://127.0.0.1:5100
  ```
  Endpoints: `POST /mock-ttn/v0/invoices`, `GET /mock-ttn/v0/keys`, `GET /health/live`. Outside Dev/Testing, `MockTtn:Signing:PfxPath` and `MockTtn:Signing:PfxPasswordEnvironmentVariable` (`>= 3072`-bit RSA PFX) are mandatory.

---

## 4. PDF & MOCK QR Limits & Separate License Notice ([ADR 0009](adr/0009-pdf-qr-document-generation.md))

- `GET /api/v1/invoices/{id}/pdf` renders on demand (nothing stored) with `"Document informatif – non validé par TTN / MOCK"` + English equivalent, `mock-v0` QR JSON, `Content-Disposition: attachment; filename="<invoiceNumber>.pdf"`, `Cache-Control: no-store`, and `X-Content-Type-Options: nosniff`.
- Limits: `Documents:MaxLines = 500` (`422 documents.pdf_line_limit_exceeded` above cap), `Documents:MaxGenerationTime = 10s` (`Task.Run(...).WaitAsync(...)` returns generic `500 server.internal_error` while abandoned synchronous `GeneratePdf()` finishes in background), `10 MiB` max output size. Latin/French only (`Lato`); Arabic RTL shaping is out of scope (`OPEN 28`).
- **Separate library license notice:** While this repository is MIT-licensed ([LICENSE](../LICENSE)), pinned **`QuestPDF 2025.1.0`** is governed by its bundled `PackageLicense.md` (`nuget.org/packages/QuestPDF/2025.1.0/License`): free **Community MIT License** terms apply to open-source projects, charitable/educational uses, transitive dependency users, and companies with less than **USD 1,000,000** annual gross revenue; companies above USD 1,000,000 require a paid Professional or Enterprise license. (Newer QuestPDF releases use Community License v3.0 — see both quoted in [ADR 0009](adr/0009-pdf-qr-document-generation.md).) QR generation uses `QRCoder 1.6.0` (MIT); tests use `PdfPig` (Apache-2.0) and `ZXing.Net` (Apache-2.0).

---

## 5. Audit Events & Chain Verification ([ADR 0010](adr/0010-audit-trail-hardening.md))

State-changing actions written atomically to `audit.audit_logs`:
`DraftCreated`, `DraftUpdated`, `CreditNoteDraftCreated`, `Issued`, `InvoiceSigned`, `TenantProfileCreated`, `TenantProfileUpdated`, `InvoiceSubmissionQueued`, `SubmissionAttemptFailed`, `InvoiceRegistered`, `InvoiceRejected`, `SubmissionDeadLettered`, `InvoiceSubmissionResubmitted`, `UserLoginSuccess`, `UserLoginFailed`, `UserAccountLocked`, `UserDeactivated`. (`InvoiceSigningFailed` intentionally commits in a short post-rollback transaction.)

Read/download endpoints (`GET /pdf`, `/signed-document`, `/registration-receipt`, `/audit*`) and non-mutating unknown/inactive/already-locked login rejections write no audit rows. Payloads exclude passwords, JWTs, API keys, XML bodies, receipts, and email PII.

---

## 6. OpenTelemetry & Rate Limiting ([ADR 0013](adr/0013-observability-and-rate-limiting.md))

### Opt-in Observability Stack (`127.0.0.1` only)

```powershell
$env:OTEL_EXPORTER_OTLP_ENDPOINT = 'http://otel-collector:4317'
docker compose -f docker/docker-compose.yml --profile observability up -d
```

- `otel-lgtm` (Grafana UI, default local creds `admin` / `admin`): `http://127.0.0.1:3000`
- `otel-collector`: `127.0.0.1:4317` (gRPC), `127.0.0.1:4318` (HTTP)
- Console exporter: `Development` only when `Observability:ConsoleExporter:Enabled=true`. No unauthenticated `/metrics` endpoint is exposed (`GET /metrics` returns `404`).

### Rate Limiting Defaults (`RateLimiting` section in `appsettings.json`)

| Policy | Scope | Partition Key | Defaults (per `60s` sliding window, 6 segments) |
| --- | --- | --- | --- |
| `LoginPolicy` | `POST /api/v1/auth/login` | ForwardedHeaders `RemoteIpAddress` | `PermitLimit = 10`, `ConcurrencyLimit = 3`, `QueueLimit = 0` |
| `GlobalLimiter` | All API endpoints (exempt: `/health*`, Dev/Testing `/openapi/*`) | `user:{sub}` or `ip:{RemoteIpAddress}` | `PermitLimit = 120`, `QueueLimit = 0` |
| `ExpensiveEndpointPolicy` | `GET /api/v1/invoices/{id}/pdf`, `GET /api/v1/audit/verify`, `POST /api/v1/invoices/{id}/submit`, `POST /api/v1/invoices/{id}/submission/resubmit` | `user:{sub}` or `ip:{RemoteIpAddress}` | `PermitLimit = 20`, `QueueLimit = 0` |

Rejections emit HTTP `429`, `Retry-After` (`>= 1` s), `application/problem+json` with `code: "rate_limit.exceeded"`, and `traceId`.

---

## 7. Web Hosting, Reverse Proxy, & Forwarded Headers ([ADR 0012](adr/0012-web-ui-write-flows-hosting-e2e.md))

- **Web container (`web`):** `nginx/nginx-unprivileged:1.30-alpine` (digest-pinned, Alpine `3.24.4`, `nginx/1.30.9`, `apk upgrade --no-cache` layer for `busybox` CVEs — rebuilds time-dependent on Alpine mirror; `USER 101`, `cap_drop: [ALL]`, `no-new-privileges:true`, `read_only: true` + `16m` `/tmp` `tmpfs`), bound strictly to `127.0.0.1:4200:8080`. Serves Angular `dist/`, sends strict CSP (`script-src 'self'`, `style-src 'self' 'unsafe-inline'`, `OPEN 34`) + `X-Frame-Options: DENY` + `nosniff` + `Cache-Control: no-store` on `/`, and proxies `location ^~ /api/` same-origin to `http://api:8080/api/` while overwriting `X-Forwarded-For` with `$remote_addr`.
- **Container hardening & supply chain ([ADR 0016](adr/0016-container-hardening-and-supply-chain.md)):** `migrate`, `mock-ttn`, `api`, and `web` run `read_only: true` with `noexec,nosuid,nodev` `/tmp` `tmpfs` mounts (`32m`, `32m`, `64m`, `16m`); `db` stays writable for `pgdata`/sockets (`OPEN 46`). All 8 base image references pin readable tags + `@sha256` digests. Trivy (`v0.36.0` action, `0.70.0` default) is a **moving gate**: newly disclosed CVEs can turn CI red without code changes. Refresh digests with `docker buildx imagetools inspect <repo>:<tag> --format '{{.Manifest.Digest}}'` (Dependabot proposes weekly updates for Dockerfiles and `docker/docker-compose.yml`; `$k6Image` inside `loadtest/run-loadtest.ps1` is **not** covered by Dependabot and must be refreshed manually). `.github/dependabot.yml` manages weekly grouped `minor`/`patch` updates (`nuget`, `npm`, `docker`, `docker-compose`, `github-actions`, no auto-merge). `POST /api/v1/auth/login` enforces a `4 KiB` (`4096`-byte) request body cap (`413 request.payload_too_large`).
- **API container (`api`):** Bound strictly to `127.0.0.1:8080:8080` so LAN hosts cannot spoof `X-Forwarded-For` against Compose's RFC 1918 `ForwardedHeaders__KnownNetworks__0..2`. Real deployments must restrict `KnownNetworks` to their actual proxy subnet (`OPEN 36`).
- **Nginx DNS caching:** `proxy_pass http://api:8080/api/` resolves `api` once at nginx startup; if `api` is recreated alone, run `docker compose -f docker/docker-compose.yml restart web`.
- **Local Angular dev server:** From `src/Web/tunisia-einvoicing-web` (`Node 26.x` LTS): `npm ci` then `npm start` (`proxy.conf.json` forwards `/api` to `http://localhost:8080`).

---

## 8. Verification Scripts & CI Workflows

- **`scripts/verify-all.ps1`:** Runs Node check (`fnm` `26.15.0` if present, `node >= 26.0.0`), `dotnet restore`, vulnerability scan, `dotnet format --verify-no-changes`, `docker info`, `dotnet test -c Release`, Web checks (`npm ci`, `api:types:check`, `test:codegen`, `lint`, `npm test`, `build`, `npm audit --audit-level=high`), and `scripts/smoke-test.ps1` (saving smoke output to `$env:TEMP\tunisia-einvoicing-smoke-*.log`). Playwright is excluded.
- **`scripts/smoke-test.ps1`:** Backs up and restores any existing `docker/.env`, runs `docker compose down -v` first, boots a fresh stack with throwaway secrets, checks migrations, non-owner `tunisia_app` role flags, auth, lifecycle, PDF, receipt, audit, nginx headers, `read_only` rootfs write-failure probes on `api` and `web`, `429` rate limit, and tears down cleanly.
- **GitHub Actions workflows:**
  - `.github/workflows/ci.yml`: `.NET` build/format/vuln/tests + Compose smoke + `web-build-and-test` (`actions/setup-node@v5`) + `container-scan-and-sbom` (`aquasecurity/trivy-action@ed142fd0673e97e23eac54620cfb913e5ce36c25`, `v0.36.0`, failing on fixable `HIGH`/`CRITICAL`, uploading 30-day CycloneDX SBOMs for `api` and `web`). Uses runtime-generated masked throwaway secrets.
  - `.github/workflows/e2e.yml`: Playwright Chromium against full Compose (`push` to `main` and `workflow_dispatch`, `timeout-minutes: 15`, runtime-generated masked secrets).
  - `.github/workflows/loadtest.yml`: Opt-in manual `workflow_dispatch` k6 run with integrity checks (never runs on PR/push).

### Regenerating README Screenshots

With the Compose stack running (`APPLY_MIGRATIONS=true`, `SEED_DEV_USERS=true`, `DEV_SEED_PASSWORD` configured in `docker/.env`), run the isolated screenshot runner from `src/Web/tunisia-einvoicing-e2e` (excluded from `npm run e2e` and all CI workflows; it idempotently seeds fictional demo invoices via the API and overwrites `docs/images/*.png`):

```powershell
cd src/Web/tunisia-einvoicing-e2e
$env:DEV_SEED_PASSWORD = '<DEV_SEED_PASSWORD from docker/.env>'
npm run screenshots
Remove-Item Env:DEV_SEED_PASSWORD
```
