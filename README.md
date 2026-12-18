# Tunisia E-Invoicing (El Fatoora / TTN)

[![CI Pipeline](https://github.com/Medgabsi99/tunisia-einvoicing/actions/workflows/ci.yml/badge.svg)](https://github.com/Medgabsi99/tunisia-einvoicing/actions/workflows/ci.yml)

ASP.NET Core (.NET 10) Modular Monolith prototype targeting Tunisian e-invoicing compliance under Code de la TVA art. 18 (§ II, § II ter, § III.1; Law 2015-53 art. 22) and Décret gouvernemental n° 2016-1066 du 15 août 2016 (JORT n° 69, pp. 2653–2655, arts. 1–14; see [Regulatory Baseline](docs/specifications/regulatory-baseline-and-assumptions.md)).

## Getting Started

### Prerequisites
- Docker Engine & Docker Compose
- .NET 10 SDK (for local development)

### Running with Docker Compose

1. Copy `.env.example` to `docker/.env`:
   ```bash
   cp .env.example docker/.env
   ```
2. Open `docker/.env` and set strong passwords for `POSTGRES_PASSWORD` (owner role used only by `migrate`), `RUNTIME_DB_PASSWORD` (least-privilege non-owner runtime role `tunisia_app` used by `api` per [ADR 0015](docs/adr/0015-database-identities-and-least-privilege.md)), and a random Dev-only API key for `MOCK_TTN_API_KEY` (required by `docker/docker-compose.yml`, which wires `api` -> `mock-ttn` and aborts via `:?` if unset):
   ```env
   POSTGRES_PASSWORD=your_secure_password_here
   RUNTIME_DB_PASSWORD=your_runtime_password_here
   MOCK_TTN_API_KEY=<paste-generated-hex-key>
   ```
   Generate a random key in PowerShell or bash:
   ```powershell
   $b = New-Object byte[] 24; [System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); [BitConverter]::ToString($b).Replace('-','').ToLowerInvariant()
   ```
   ```bash
   openssl rand -hex 24
   ```
3. To apply database migrations and provision `tunisia_app` permissions in Development, set `APPLY_MIGRATIONS=true` in `docker/.env`:
   ```env
   APPLY_MIGRATIONS=true
   ```
4. Start the stack with Docker Compose:
   ```bash
   docker compose -f docker/docker-compose.yml up --build
   ```
   Compose runs the one-shot `migrate` container (`--migrate --respect-apply-flag`) using `ConnectionStrings__Migrations` (`postgres`), reconciles least-privilege grants for `RUNTIME_DB_USER` (`tunisia_app`), seeds dev users if `SEED_DEV_USERS=true`, and exits `0` before starting `api` with `ConnectionStrings__Runtime` (`tunisia_app`) only — the long-lived `api` container never receives `POSTGRES_PASSWORD` or `ConnectionStrings__Migrations`. The `migrate` service must run with the `Development` environment for dev seeding, and when `APPLY_MIGRATIONS` is not `true` it intentionally does nothing (so a fresh database volume requires `APPLY_MIGRATIONS=true`, or `api` will fail to authenticate as `tunisia_app`).

### Database Identities, Migrations & Connection Strings (Phase 10 Part C, [ADR 0015](docs/adr/0015-database-identities-and-least-privilege.md))

| Setting | Role | Who Uses It | Notes |
|---|---|---|---|
| `ConnectionStrings:Migrations` | Migration/schema owner (`postgres`) | `--migrate` CLI / Compose `migrate` one-shot service / `dotnet ef` design-time factories | Runs EF Core migrations across all 5 DB schemas (`invoicing`, `taxation`, `audit`, `identity`, `submission`), reconciles grants (`DatabaseRuntimeRoleProvisioner`), and runs optional `Development` seeders. Never given to the HTTP web runtime. |
| `ConnectionStrings:Runtime` | Non-owner runtime (`tunisia_app`) | HTTP `TunisiaEInvoicing.Api`, workers (`SubmissionWorker`, `IdempotencyKeyCleanupWorker`), `/health/ready` | `NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS`. Fails closed on startup in all environments when empty (never falls back to `Migrations` or `DefaultConnection`). |

To run migrations and role provisioning manually against a PostgreSQL instance from the host (requires `ConnectionStrings__Migrations` and `RUNTIME_DB_PASSWORD`):

```powershell
$env:ConnectionStrings__Migrations = "Host=localhost;Port=55432;Database=tunisia_einvoicing;Username=postgres;Password=<owner-password>"
$env:RUNTIME_DB_USER = "tunisia_app"
$env:RUNTIME_DB_PASSWORD = "<runtime-password>"
dotnet run --project src/Apps/TunisiaEInvoicing.Api -- --migrate
```

Add `--respect-apply-flag` when migrating conditionally on `APPLY_MIGRATIONS=true`. See [docs/security/threat-model.md](docs/security/threat-model.md) for the STRIDE control mapping and residual risk register.

The API service will start on `http://localhost:8080` (bound strictly to loopback `127.0.0.1:8080:8080` in Docker Compose, alongside `mock-ttn` on `127.0.0.1:5100:5100`). The PostgreSQL `db` service publishes **no host port** by default (`api` connects over the internal Compose network at `Host=db;Port=5432`, and `scripts/smoke-test.ps1` / CI use `docker compose exec -T db psql`), avoiding port conflicts with local PostgreSQL installations on `5432`.
- Liveness check: `http://localhost:8080/health/live`
- Readiness check: `http://localhost:8080/health/ready`
- Root status: `http://localhost:8080/`

#### Optional Local Database Port Override (Local Debugging Only)

> **Warning:** This override is for **local debugging only**. Keep `db` internal-only in normal, CI, smoke, and production-like setups.

To expose PostgreSQL on loopback (`127.0.0.1:55432` by default, or `POSTGRES_PORT` from `docker/.env` if overridden—chosen instead of `5432` so it does not clash with native local PostgreSQL installs):

```powershell
docker compose -f docker/docker-compose.yml -f docker/docker-compose.db-port.yml up -d
```

Connect from the host using **`psql`** or **DBeaver** (`Host`: `127.0.0.1`, `Port`: `55432`, `Database`: `tunisia_einvoicing`, `Username`: `postgres`, `Password`: your `POSTGRES_PASSWORD` in `docker/.env`):

```powershell
psql "host=127.0.0.1 port=55432 dbname=tunisia_einvoicing user=postgres"
```

### Running the Local Smoke Test

To verify the full Docker Compose stack (migrations on an empty database volume, dev user seeding, readiness check, and auth/verification checks) without losing any existing `docker/.env`:

```powershell
powershell -ExecutionPolicy Bypass -File scripts/smoke-test.ps1
```

*(Or with PowerShell 7+: `pwsh -File scripts/smoke-test.ps1`.)*

The script backs up any pre-existing `docker/.env` and restores it in a `finally` block (or removes the temporary `docker/.env` when none existed), prints `PASS` or `FAIL` for each check, always runs `docker compose down -v` on exit, and returns a non-zero exit code if any check fails.

### Running Full Local Verification (`scripts/verify-all.ps1`)

To run the complete local verification pipeline in order—stopping at the first failure with a per-step `PASS`/`FAIL` summary:

```powershell
powershell -ExecutionPolicy Bypass -File scripts/verify-all.ps1
```

*(Or with PowerShell 7+: `pwsh -File scripts/verify-all.ps1`.)*

The script checks and executes:
1. **Node toolchain:** runs `fnm env` + `fnm use 26.15.0` if `fnm` is installed, then verifies `node -v` is `>= 26.0.0`.
2. **`.NET` restore, scan & formatting:** `dotnet restore`, `dotnet list TunisiaEInvoicing.sln package --vulnerable --include-transitive` (fails if any project reports vulnerabilities), and `dotnet format TunisiaEInvoicing.sln --verify-no-changes --no-restore`.
3. **Docker daemon & `.NET` tests:** checks `docker info` before running Docker-dependent steps, then runs `dotnet test TunisiaEInvoicing.sln -c Release --no-restore` and prints the total test counts.
4. **Web UI (`src/Web/tunisia-einvoicing-web`):** `npm ci`, `npm run api:types:check`, `npm run test:codegen`, `npm run lint`, `npm test`, `npm run build`, and `npm audit --audit-level=high`.
5. **Compose smoke test:** runs [`scripts/smoke-test.ps1`](scripts/smoke-test.ps1), verifies its exit code, and writes its combined output log under `$env:TEMP` (`tunisia-einvoicing-smoke-<timestamp>.log`).

Browser Playwright E2E tests are **excluded** from `scripts/verify-all.ps1`; run them separately per [Running Playwright E2E Tests Against Compose](#running-playwright-e2e-tests-against-compose).

## Authentication

Phase 4 implements an in-app identity store (`identity` schema), asymmetric `RS256` short-lived JWT access tokens, default-deny authorization, role-based authorization policies (`RequireRole`) mapped to the permission matrix (`invoice:create`, `invoice:issue`, `invoice:read`, `audit:read`, `user:manage` over roles `Admin`, `Accountant`, `Auditor` via the single `"role"` claim—no permission claims are issued), and token-based tenant resolution (`tenant_id` claim). See [ADR 0005](docs/adr/0005-authentication-authorization-and-tenant-resolution.md) for trade-offs and security boundaries (no invoice endpoints, TEIF XML, or TTN transmission exist yet).

### Seeded Development Accounts (Development Only)

In `Development` environments, opt-in user seeding can be enabled via environment variables (`docker/.env` or local shell):

```env
APPLY_MIGRATIONS=true
SEED_DEV_USERS=true
DEV_SEED_PASSWORD=YourStrongDevPassword#2026!
```

When enabled in `Development` with a valid password meeting `PasswordPolicy` (>= 8 chars, upper, lower, digit, special character), three users are seeded under the default development tenant (`11111111-1111-1111-1111-111111111111`):
- `admin@tunisia-einvoicing.local` (`Admin`)
- `accountant@tunisia-einvoicing.local` (`Accountant`)
- `auditor@tunisia-einvoicing.local` (`Auditor`)

In `Staging`/`Production`, `Identity:Jwt:PrivateKeyPem` (or `JWT_PRIVATE_KEY_PEM`) is mandatory at host startup and dev seeding is ignored. In `Development` and `Testing`, an ephemeral in-memory 2048-bit RSA key is generated with a warning if no PEM key is configured (tokens invalidate on restart). Do **not** run `Testing` in production, and treat the CI workflow's `CI_DEV_SEED_PASSWORD` as a **CI-only throwaway** value that must never be reused.

The `/api/v1/verification/*` probe endpoints are mapped **only** in `Development` and `Testing` environments (returning `404` in `Production`/`Staging`), whereas `/api/v1/auth/me` exists in all environments.

### Obtaining a Token & Calling Protected Endpoints (`curl.exe` in PowerShell)

```powershell
# 1. Authenticate and extract the access token
$loginBody = @{
    email    = "admin@tunisia-einvoicing.local"
    password = "YourStrongDevPassword#2026!"
} | ConvertTo-Json -Compress

$token = ($loginBody | curl.exe -s -X POST http://localhost:8080/api/v1/auth/login `
    -H "Content-Type: application/json" `
    --data-binary "@-" | ConvertFrom-Json).accessToken

# 2. Call the authenticated user-info endpoint
curl.exe -i http://localhost:8080/api/v1/auth/me `
    -H "Authorization: Bearer $token"
```

### Obtaining a Token & Calling Protected Endpoints (PowerShell)

```powershell
# 1. Authenticate
$loginBody = @{
    email    = "admin@tunisia-einvoicing.local"
    password = "YourStrongDevPassword#2026!"
} | ConvertTo-Json

$loginResponse = Invoke-RestMethod -Method Post `
    -Uri "http://localhost:8080/api/v1/auth/login" `
    -ContentType "application/json" `
    -Body $loginBody

$token = $loginResponse.accessToken

# 2. Call authenticated verification endpoint with Bearer token
$headers = @{ Authorization = "Bearer $token" }
Invoke-RestMethod -Method Get -Uri "http://localhost:8080/api/v1/auth/me" -Headers $headers
```

## Invoice API

Phase 5 (Parts A + B) exposes tenant supplier profile management (`GET`/`PUT /api/v1/tenant/profile`), idempotent draft creation (`Idempotency-Key`), future-date validation (`+1 day` UTC tolerance), atomic issuance (`FAC-{YYYY}-{NNNNNN}` / `AV-{YYYY}-{NNNNNN}`), linked credit notes, invoice querying/paging (`pageSize <= 100`), audit log querying, and non-production OpenAPI (`/openapi/v1.json`) per [ADR 0006](docs/adr/0006-invoice-api-design.md). Phase 6 (Parts A + B) adds placeholder XML serialization, interim XMLDSig signing, signing-key custody (`ISignInvoiceService`), and the HTTP signing and signed-document download endpoints (`POST /api/v1/invoices/{id}/sign`, `GET /api/v1/invoices/{id}/signed-document`). Phase 7 (Parts A + B) adds the asynchronous **MOCK** TTN submission pipeline (`Submission` module + standalone `TunisiaEInvoicing.MockTtnGateway` host + Docker Compose `mock-ttn` service + `POST /api/v1/invoices/{id}/submit`, `GET /api/v1/invoices/{id}/submission`, `GET /api/v1/invoices/{id}/registration-receipt`) per [ADR 0008](docs/adr/0008-ttn-submission-architecture.md).

- **Tenant Supplier Profile (`A08` / `A42` / `A46`)**: Draft creation and replacement **no longer accept `supplierMatriculeFiscal`** from the client (sending it fails with `400 request.unknown_property`). Supplier details (`matriculeFiscal`, `legalName`, `address`) are snapshotted from the tenant's server-side profile (`invoicing.tenant_profiles`, pre-seeded for `DevTenantContext.DefaultTenantId` in `Development` when `SEED_DEV_USERS=true`, or managed via `PUT /api/v1/tenant/profile` with the `Admin` role) and **re-snapshotted inside the issue transaction** for non-credit-note drafts (`422 tenant.supplier_profile_missing` if absent). Once the tenant has issued at least one invoice/credit note, `matriculeFiscal` is locked (`409 tenant.matricule_locked`).
- **Idempotent Creation (`A44` / `A47` / `A48`)**: `POST /api/v1/invoices` and `POST /api/v1/invoices/{id}/credit-notes` accept an optional `Idempotency-Key` header (`16–64` `[A-Za-z0-9_-]` characters). Replaying the same key + payload/route within 24 hours returns the stored `201 Created`, `Location`, current resource JSON + `ETag`, and `Idempotent-Replayed: true`. Reusing a key with a different payload/route returns `422 idempotency.key_reuse_mismatch`; concurrent lock contention exceeding `Invoicing:Idempotency:LockTimeout` (default `5s`) returns `409 idempotency.in_progress` with `Retry-After: 1`. Failed/unauthorized requests leave no stored keys.
- **Idempotency Cleanup Worker (`A48`)**: Expired `invoicing.idempotency_keys` rows (`expires_at <= utcNow`) are periodically deleted in batches across all tenants under a non-blocking PostgreSQL advisory lock (`IdempotencyKeyCleanupWorker`), configured via `Invoicing:Idempotency:Cleanup` (`Enabled` default `true`, `Interval` default `01:00:00`, `BatchSize` default `1000`, `InitialDelay` default `00:01:00`; positive values required at startup).
- **OpenAPI Specification (`A45`)**: In `Development` and `Testing` only, `/openapi/v1.json` serves the built-in .NET 10 OpenAPI document with the `Bearer` JWT scheme, `ETag`/`If-Match`/`Idempotency-Key` headers, and RFC 9110 `ProblemDetails` contracts (`404` in `Production`; no Swagger UI is hosted due to `Content-Security-Policy: default-src 'none'`).

### PowerShell Example Against Docker Compose (`Development`)

Assuming the Compose stack is running with `APPLY_MIGRATIONS=true` and `SEED_DEV_USERS=true`:

```powershell
# 1. Authenticate as the seeded Development admin (or accountant for invoice calls)
$loginBody = @{
    email    = "admin@tunisia-einvoicing.local"
    password = "YourStrongDevPassword#2026!"
} | ConvertTo-Json

$token = (Invoke-RestMethod -Method Post `
    -Uri "http://localhost:8080/api/v1/auth/login" `
    -ContentType "application/json" `
    -Body $loginBody).accessToken

$headers = @{ Authorization = "Bearer $token" }

# 2. Verify (or configure) the tenant's supplier profile before creating drafts
# (Pre-seeded in Development; Admin role + If-Match required to update if already present)
$profileResp = Invoke-WebRequest -Method Get `
    -Uri "http://localhost:8080/api/v1/tenant/profile" `
    -Headers $headers

# Example profile update using the returned ETag header:
# $putHeaders = @{ Authorization = "Bearer $token"; "If-Match" = ($profileResp.Headers["ETag"] | Select-Object -First 1) }
# $profileBody = @{ legalName = "My Company SARL"; matriculeFiscal = "1234567/A/A/M/000"; address = "Tunis, Tunisia" } | ConvertTo-Json
# Invoke-RestMethod -Method Put -Uri "http://localhost:8080/api/v1/tenant/profile" -Headers $putHeaders -ContentType "application/json" -Body $profileBody

# 3. Create a draft invoice with Idempotency-Key (supplier comes from tenant profile; server computes VAT & totals)
$idempotencyKey = "demo-create-key-0001"
$createHeaders = @{
    Authorization     = "Bearer $token"
    "Idempotency-Key" = $idempotencyKey
}

$draftBody = @{
    issueDate = (Get-Date).ToString("yyyy-MM-dd")
    customer  = @{
        name            = "Acme Tunisia SARL"
        address         = "10 Avenue Habib Bourguiba, Tunis"
        matriculeFiscal = "7654321/B/B/M/000"
    }
    lines     = @(
        @{
            description      = "Engineering Advisory"
            quantity         = 2.000
            unitPriceExclTax = 250.000
            vatRate          = 0.19
        }
    )
} | ConvertTo-Json -Depth 4

$draft = Invoke-RestMethod -Method Post `
    -Uri "http://localhost:8080/api/v1/invoices" `
    -Headers $createHeaders `
    -ContentType "application/json" `
    -Body $draftBody

# Repeating with the same Idempotency-Key and body replays the same draft with Idempotent-Replayed: true
$replay = Invoke-WebRequest -Method Post `
    -Uri "http://localhost:8080/api/v1/invoices" `
    -Headers $createHeaders `
    -ContentType "application/json" `
    -Body $draftBody
$replay.Headers["Idempotent-Replayed"]

# 4. Atomically issue the draft (allocates uninterrupted number and seals contentHash)
$issued = Invoke-RestMethod -Method Post `
    -Uri "http://localhost:8080/api/v1/invoices/$($draft.id)/issue" `
    -Headers $headers

# 5. Fetch the issued invoice and (optionally in Development) inspect OpenAPI JSON
Invoke-RestMethod -Method Get `
    -Uri "http://localhost:8080/api/v1/invoices/$($issued.id)" `
    -Headers $headers

# OpenAPI schema (Development / Testing only; 404 in Production):
Invoke-RestMethod -Method Get -Uri "http://localhost:8080/openapi/v1.json" | Out-Null
```

## Signing (interim)

> **Important honesty notice:** The XML format (`urn:example:einvoicing:placeholder:v0`, `Placeholder*` types) and signature implemented in Phase 6 (Parts A + B) are **NOT TEIF-compliant**, **NOT XAdES**, **NOT qualified**, and **NOT accepted by Tunisie Tradenet (TTN)**. Official TTN XSD schemas, gateway specs, and the XAdES/ANCE signing profile remain pending (`OPEN questions 1–3, 21`; see [ADR 0007](docs/adr/0007-teif-placeholder-signing-and-key-custody.md)).

- **What is signed:** After an invoice reaches `Issued`, `POST /api/v1/invoices/{id}/sign` (via `ISignInvoiceService`) verifies its canonical `ContentHash` (`V1`/`V2`), deterministically serializes `TeifInvoiceModel` to UTF-8 (no BOM, invariant culture, 3 decimals, `yyyy-MM-dd`) into `urn:example:einvoicing:placeholder:v0`, and validates it against an embedded placeholder XSD before signing (`Issued -> Signed`, write-once `signed_document_bytes` and `signed_at`). Signing is one-shot (no `Idempotency-Key` support; repeating `/sign` returns `409 invoice.not_issued`).
- **Downloading signed XML:** `GET /api/v1/invoices/{id}/signed-document` (`Admin`, `Accountant`, `Auditor`) streams the stored `signed_document_bytes` verbatim (zero re-serialization; no verify-on-read) for `Signed`, `Submitted`, `Registered`, and `Rejected` invoices with `Content-Type: application/xml; charset=utf-8`, `Content-Disposition: attachment; filename="<invoiceNumber>.xml"`, `Cache-Control: no-store`, `X-Content-Type-Options: nosniff`, and honest header `X-Document-Profile: placeholder-v0; interim-xmldsig`. `Draft` and `Issued` return `409 invoice.not_signed`.
- **Interim XMLDSig profile:** Enveloped `SignedXml` `<ds:Signature>` with `RSA-SHA256` (`>= 2048`-bit RSA), `SHA-256` digest, explicit `Reference URI=""`, strictly `[XmlDsigEnvelopedSignatureTransform, XmlDsigExcC14NTransform]`, public X.509 certificate only in `KeyInfoX509Data`, mandatory immediate verifier self-check, DTD/XXE prohibition, anti-wrapping trailing direct-child enforcement, fixed-time SHA-256 thumbprint verification, `ISystemClock` certificate validity check, and zero online OCSP/CRL/AIA lookups.
- **Development/Testing key provider:** In `Development` and `Testing` only, `DevelopmentSelfSignedKeyProvider` generates a self-signed RSA 3072 certificate per tenant in memory (`CN=DEV ONLY - not for production - <tenant id>`), cached per process without writing to disk. Do **not** run `Testing` in production; `Testing` is not a security boundary.
- **Production PFX configuration (fail-closed):** Outside `Development`/`Testing`, only `ConfiguredPfxKeyProvider` is registered. Configure per-tenant PFX certificates via path and password **environment variable name** (never put password literals in `appsettings*.json` or cache decrypted passwords):
  - `Signing:Keys:<tenantId>:PfxPath`
  - `Signing:Keys:<tenantId>:PfxPasswordEnvironmentVariable`
  - `Signing:Keys:<tenantId>:SignerKind` (`Issuer` | `AuthorisedPerson`)
  The host starts normally when no keys are configured, and signing fails closed with HTTP `503` (`signing.key_unavailable`) when a tenant lacks a valid certificate.

### HTTP Signing & Download Errors

| Endpoint | HTTP Status | `ProblemDetails.code` | Cause |
|---|---|---|---|
| `/sign`, `/signed-document` | `400` | `request.invalid_id` | Route `{id}` is not a valid non-empty GUID |
| `/sign` | `400` | `request.unknown_property` / `request.malformed_json` | Non-empty body other than `{}` or malformed JSON |
| `/sign`, `/signed-document` | `401` | — | Missing or invalid JWT Bearer token |
| `/sign`, `/signed-document` | `403` | — | Role denied (`Auditor` cannot call `/sign`) |
| `/sign`, `/signed-document` | `404` | `invoice.not_found` | Invoice missing or owned by another tenant |
| `/sign` | `409` | `invoice.not_issued` | Invoice is in `Draft` or already `Signed`+ (including re-sign attempts) |
| `/signed-document` | `409` | `invoice.not_signed` | Invoice is in `Draft` or `Issued` and has no signed bytes |
| `/sign` | `413` | `request.payload_too_large` | Body exceeds `64 KiB` |
| `/sign` | `500` | `signing.failed` / `invoice.integrity_check_failed` | Signing error or content-hash mismatch (generic detail; no internals exposed) |
| `/sign` | `503` | `signing.key_unavailable` | Tenant signing certificate missing/unusable outside `Development`/`Testing` |

### PowerShell Sign & Download Example (Docker Compose `Development`)

Assuming the Compose stack is running with `APPLY_MIGRATIONS=true`, `SEED_DEV_USERS=true`, and `DEV_SEED_PASSWORD=YourStrongDevPassword#2026!` in `docker/.env` (matching [Authentication](#seeded-development-accounts-development-only) above):

```powershell
# 1. Authenticate using the seeded Development admin account
$loginBody = @{
    email    = "admin@tunisia-einvoicing.local"
    password = "YourStrongDevPassword#2026!"
} | ConvertTo-Json

$token = (Invoke-RestMethod -Method Post `
    -Uri "http://localhost:8080/api/v1/auth/login" `
    -ContentType "application/json" `
    -Body $loginBody).accessToken

$headers = @{ Authorization = "Bearer $token" }

# 2. Create a draft invoice (supplier details come from the tenant's server-side profile)
$draftBody = @{
    issueDate = [DateTime]::UtcNow.ToString("yyyy-MM-dd", [System.Globalization.CultureInfo]::InvariantCulture)
    customer  = @{
        name            = "Acme Tunisia SARL"
        address         = "10 Avenue Habib Bourguiba, Tunis"
        matriculeFiscal = "7654321/B/B/M/000"
    }
    lines     = @(
        @{
            description      = "Engineering Advisory"
            quantity         = 2.000
            unitPriceExclTax = 250.000
            vatRate          = 0.19
        }
    )
} | ConvertTo-Json -Depth 4

$draft = Invoke-RestMethod -Method Post `
    -Uri "http://localhost:8080/api/v1/invoices" `
    -Headers $headers `
    -ContentType "application/json" `
    -Body $draftBody

# 3. Issue the draft (allocates invoice number and seals contentHash)
$issued = Invoke-RestMethod -Method Post `
    -Uri "http://localhost:8080/api/v1/invoices/$($draft.id)/issue" `
    -Headers $headers

# 4. One-shot sign the issued invoice (placeholder XML + interim XMLDSig)
$signResult = Invoke-RestMethod -Method Post `
    -Uri "http://localhost:8080/api/v1/invoices/$($issued.id)/sign" `
    -Headers $headers

# 5. Download the stored placeholder XML bytes verbatim and inspect response headers
$download = Invoke-WebRequest -Method Get `
    -Uri "http://localhost:8080/api/v1/invoices/$($issued.id)/signed-document" `
    -Headers $headers `
    -UseBasicParsing `
    -OutFile "$($issued.number).xml" `
    -PassThru

$download | Select-Object -ExpandProperty Headers
```

## Submission (mock TTN)

> **Important honesty notice:** `TunisiaEInvoicing.MockTtnGateway` and the Phase 7 `Submission` module implement a **MOCK** submission gateway and **MOCK** compact `RS256` receipt verifier for local development and automated testing. It is **NOT** the real El Fatoora / Tunisie Tradenet (`TTN`) protocol, **NOT** XAdES, and **NOT** a real TTN trust chain (`OPEN questions 1–3, 21–26`; see [ADR 0008](docs/adr/0008-ttn-submission-architecture.md)). The API host (`TunisiaEInvoicing.Api`) never references or bundles the mock gateway binary (`TunisiaEInvoicing.MockTtnGateway` lives in its own multi-stage `mock-ttn` Docker target).

### Submission HTTP Endpoints (Phase 7 Part B)

- `POST /api/v1/invoices/{id}/submit` (`invoice:issue`; `Admin` and `Accountant` allowed, `Auditor` -> `403`): Atomically transitions `Signed -> Submitted`, inserts a `Pending` row into `submission.submissions`, and appends an `InvoiceSubmissionQueued` audit entry. Returns `202 Accepted` with `Location: /api/v1/invoices/{id}/submission`, best-effort `ETag`, and `SubmitInvoiceResponse`. No `Idempotency-Key` replay (`409 submission.already_submitted` on repeat).
- `GET /api/v1/invoices/{id}/submission` (`invoice:read`; `Auditor` allowed): Returns tenant-scoped submission queue state (`nextAttemptAt` populated only while `Pending`) enriched with invoice `registrationReference`, `registeredAt`, and `rejectionCode` (`404 submission.not_found` if missing or cross-tenant; `Cache-Control: no-store`).
- `GET /api/v1/invoices/{id}/registration-receipt` (`invoice:read`; `Auditor` allowed): Returns persisted MOCK receipt JSON (`registrationReference`, `registeredAt`, `documentSha256`, `gatewayKeyId`, `receipt`) **only** when the invoice is `Registered` (`409 invoice.not_registered` otherwise; `404 invoice.not_found` if missing or cross-tenant), with headers `X-Mock-Ttn-Profile: mock-v0`, `X-Mock-Ttn-Notice: MOCK receipt, not a TTN countersignature`, `Cache-Control: no-store`, `X-Content-Type-Options: nosniff`. Receipts are RS256-verified at accept time before persistence (no re-verification on read).
- `GET /api/v1/invoices` and `GET /api/v1/invoices/{id}` expose additive nullable `submittedAt`, `registeredAt`, `registrationReference`, and `rejectionCode` fields (and never expose raw `receipt`).

### Submit, Poll, and Retrieve Receipt Against Docker Compose (PowerShell)

When running the Development Docker Compose stack (`docker/docker-compose.yml` after setting `MOCK_TTN_API_KEY` in `docker/.env`), `mock-ttn` starts on `127.0.0.1:5100` and `api` enables the worker automatically. Assuming an existing signed invoice `$invoiceId` and `$headers` containing the Admin Bearer token:

```powershell
# 1. Queue the Signed invoice for MOCK TTN submission (202 Accepted)
$submit = Invoke-RestMethod -Method Post `
    -Uri "http://localhost:8080/api/v1/invoices/$invoiceId/submit" `
    -Headers $headers
$submit | ConvertTo-Json -Depth 4

# 2. Poll submission status until Succeeded / Rejected / DeadLettered
do {
    Start-Sleep -Seconds 1
    $submissionStatus = Invoke-RestMethod -Method Get `
        -Uri "http://localhost:8080/api/v1/invoices/$invoiceId/submission" `
        -Headers $headers
} while ($submissionStatus.state -in @("Pending", "InFlight"))
$submissionStatus | ConvertTo-Json -Depth 4

# 3. Fetch the MOCK registration receipt (Registered invoices only)
$receipt = Invoke-RestMethod -Method Get `
    -Uri "http://localhost:8080/api/v1/invoices/$invoiceId/registration-receipt" `
    -Headers $headers
$receipt | ConvertTo-Json -Depth 4
```

### Running the Mock TTN Gateway Locally (`Development`)

`TunisiaEInvoicing.MockTtnGateway` is a standalone host (never referenced by `TunisiaEInvoicing.Api` or bundled in its image). Configure the API key via the environment variable referenced by `MockTtn:Auth:ApiKeyEnvironmentVariable` (default `MOCK_TTN_API_KEY` in `Development`):

```powershell
# Start the standalone MOCK gateway in Development (ephemeral RSA-3072 key generated in memory)
$env:MOCK_TTN_API_KEY = "dev-only-mock-ttn-key"
dotnet run --project src/Apps/TunisiaEInvoicing.MockTtnGateway --urls http://localhost:5100
```

- Endpoints exposed by the mock host:
  - `POST /mock-ttn/v0/invoices` (requires `X-Mock-Ttn-Api-Key`, `Idempotency-Key` GUID, `Content-Type: application/xml`)
  - `GET /mock-ttn/v0/keys` (publishes mock RSA public JWK + `kid`)
  - `GET /health/live`
- Outside `Development`/`Testing`, `MockTtn:Signing:PfxPath` and `MockTtn:Signing:PfxPasswordEnvironmentVariable` (an RSA `>= 3072`-bit PFX) are mandatory at startup (fail closed), and the `Submission` worker requires `https://` `Submission:Gateway:BaseUrl`, `Submission:Gateway:ApiKeyEnvironmentVariable`, and pinned public key material (`Submission:Gateway:Receipt:PublicKeyPath` with `KeyId` for PEM, or `PinnedPublicKeyPems`, with `FetchKeysFromGatewayInDevelopment = false`).

### Submission Worker & Gateway Configuration Defaults

`Submission:Worker:Enabled` defaults to **`false`** in **all environments** (`Development`, `Testing`, `Production`) with no secrets stored in any `appsettings*.json`, so the standalone `TunisiaEInvoicing.Api` host starts cleanly with **zero gateway environment variables** required. The repository's Docker Compose Development stack (`docker/docker-compose.yml`) explicitly sets `Submission__Worker__Enabled=true` to wire `api` to `mock-ttn` and requires `MOCK_TTN_API_KEY` in `docker/.env` (Compose aborts via `:?` if unset).

| Environment | `Submission:Worker:Enabled` default | Required when `Enabled = true` | Notes |
|---|---|---|---|
| `Development` | `false` | `NpgsqlDataSource`, `BaseUrl` (`http`/`https`), resolved `ApiKeyEnvironmentVariable`, `AttemptTimeout + 10s < LeaseDuration`, and pinned receipt key **or** `FetchKeysFromGatewayInDevelopment = true` | Standalone `Api` host default starts with no gateway env vars; `docker/docker-compose.yml` sets `Enabled=true` and requires `MOCK_TTN_API_KEY` |
| `Testing` | `false` | Same as above **except** `FetchKeysFromGatewayInDevelopment` must be `false` (pinned key mandatory); PEM `PublicKeyPath` requires `KeyId` | Shared test factories keep worker disabled per Rule R7 |
| `Production` | `false` | Same as `Testing`, **plus** `BaseUrl` must use `https://` and `FetchKeysFromGatewayInDevelopment` must be `false` | Fails closed on startup (`OptionsValidationException`) on any misconfiguration |

### Mock Gateway Invoice-Number Suffix Scenarios

`POST /mock-ttn/v0/invoices` parses `<documentHeader><number>` inside `<PlaceholderTeifInvoice xmlns="urn:example:einvoicing:placeholder:v0">` (without verifying XMLDSig—the `Submission` worker enforces XMLDSig verification locally before dispatch) and selects one deterministic test scenario:

| Invoice Number Suffix | HTTP Status | Response Code / Outcome | Purpose |
|---|---|---|---|
| Any other number | `200 OK` | `MOCK-{16 hex}` registration + compact `RS256` receipt (`v = mock-ttn-receipt-v0`) | Normal mock registration path (`Submitted -> Registered`) |
| `...9999` | `422 Unprocessable Entity` | `mock_ttn.rejected_invalid_supplier` | Permanent gateway rejection (`Submitted -> Rejected`) |
| `...9998` | `503` (first 2 calls per `Idempotency-Key`), then `200 OK` | `mock_ttn.temporarily_unavailable` then `200` receipt | Transient outage + exponential backoff recovery |
| `...9997` | `200 OK` after configurable delay (`MockTtn:Delay:AmbiguousTimeoutMilliseconds`) | Persists `200` result before sleeping; replay returns `Idempotent-Replayed: true` | Ambiguous client timeout / post-200 crash recovery |
| `...9996` | `429 Too Many Requests` (`Retry-After: 1`) | `mock_ttn.rate_limited` | Rate-limit throttle (`Retry-After` + `DeadLettered` at `MaxAttempts`) |

## PDF & MOCK QR Rendering (Phase 8 Part A)

> **Important honesty notice:** Generated PDFs are **informative documents only** and every page carries `"Document informatif – non validé par TTN / MOCK"` / `"Informative document – not validated by TTN / MOCK"`. The embedded QR uses a **MOCK** `mock-v0` JSON payload because TTN's official El Fatoora QR / visible seal specification remains **UNKNOWN** (`OPEN questions 19, 27`; see [ADR 0009](docs/adr/0009-pdf-qr-document-generation.md)).

- **Endpoint:** `GET /api/v1/invoices/{id}/pdf` (`invoice:read`; `Admin`, `Accountant`, and `Auditor` allowed; unauthenticated -> `401`).
- **Behavior & Limits:** Generated on demand exclusively from persisted data (nothing stored). Missing or cross-tenant IDs return `404 invoice.not_found`; `Draft` invoices return `409 invoice.draft_pdf_not_allowed` (no legal number allocated yet); invoices exceeding `Documents:MaxLines` (default `500`, matching the domain, API validation, and placeholder TEIF maximum) return `422 documents.pdf_line_limit_exceeded`; corrupt non-Draft rows missing `Totals` or failing `ContentHash` verification fail closed with `500 invoice.integrity_check_failed`. `Documents:MaxGenerationTime` (`10s`) bounds HTTP wait time via `Task.Run(...).WaitAsync(...)` (returning generic `500 server.internal_error` on timeout), though QuestPDF's synchronous `GeneratePdf()` cannot be cancelled mid-execution so abandoned work finishes in the background. Returns `Content-Type: application/pdf`, `Content-Disposition: attachment; filename="<invoiceNumber>.pdf"`, `Cache-Control: no-store`, and `X-Content-Type-Options: nosniff`.
- **Libraries & Separate License Notice:** While this repository uses the MIT License model, pinned **`QuestPDF` (`2025.1.0`)** is governed by its bundled `PackageLicense.md` (also shown on [`nuget.org/packages/QuestPDF/2025.1.0/License`](https://www.nuget.org/packages/QuestPDF/2025.1.0/License)): free **QuestPDF Community MIT License** terms apply to open-source projects, charitable/educational uses, transitive dependency users, and companies with less than **USD 1,000,000** in annual gross revenue, while companies exceeding **USD 1,000,000** require a paid **Professional** (`<= 10` developers) or **Enterprise** (`> 10` developers) license for production use. By contrast, newer QuestPDF releases on `questpdf.com` use **Community License v3.0** (`Effective Date: 6 July 2026`), a non-MIT source-available commercial license that excludes public-sector entities and publicly traded companies, adds a 90-day eligibility transition and compiled-only redistribution restriction, and prohibits ML training on QuestPDF source/software while permitting ordinary developer use of code assistants; see both versions quoted in [ADR 0009](docs/adr/0009-pdf-qr-document-generation.md). QR generation uses `QRCoder` (`1.6.0`, MIT); test verification uses `PdfPig` (Apache-2.0) and `ZXing.Net` (Apache-2.0).
- **Limitations:** Supports Latin/French text only (`Lato` bundled font). Arabic RTL shaping/BiDi layout is out of scope (`OPEN question 28`).

### Download a Registered Invoice PDF (PowerShell)

Assuming `$invoiceId` is a non-Draft invoice (e.g. `Registered`) and `$headers` holds your Bearer token:

```powershell
$pdfResp = Invoke-WebRequest -Method Get `
    -Uri "http://localhost:8080/api/v1/invoices/$invoiceId/pdf" `
    -Headers $headers `
    -UseBasicParsing `
    -OutFile "$invoiceId.pdf" `
    -PassThru

$pdfResp | Select-Object StatusCode, @{ Name = 'ContentType'; Expression = { $_.Headers['Content-Type'] } }
```

## Audit Trail & Tamper-Evident Hash Chain (Phase 8 Part B)

Phase 8 Part B hardens `audit.audit_logs` (append-only via `trg_audit_logs_append_only`) into an atomic, per-tenant hash-chained audit trail per [ADR 0010](docs/adr/0010-audit-trail-hardening.md):

- **Atomic Coverage of State Changes (`A75`):** Every database state-changing operation across `Invoicing`, `Submission`, and `Identity` writes its audit entry atomically inside the same `IUnitOfWork` PostgreSQL transaction (`DraftCreated`, `DraftUpdated`, `CreditNoteDraftCreated`, `Issued`, `InvoiceSigned`, `TenantProfileCreated`, `TenantProfileUpdated`, `InvoiceSubmissionQueued`, `SubmissionAttemptFailed`, `InvoiceRegistered`, `InvoiceRejected`, `SubmissionDeadLettered`, `UserLoginSuccess`, `UserLoginFailed`, `UserAccountLocked`, `UserDeactivated`; only `InvoiceSigningFailed` intentionally commits in a separate short transaction after rolling back a failed sign attempt). Read queries/downloads (`GET /pdf`, `GET /signed-document`, `GET /registration-receipt`, `GET /audit*`, etc.) and unauthenticated/inactive/already-locked `POST /auth/login` rejections (which perform no state mutation) are not written to `audit.audit_logs`.
- **Audit Details Privacy:** Payloads include internal IDs, statuses, counts, signer thumbprints, registration references, and error codes only — never passwords, JWTs, API keys, XML bodies, mock receipts, or customer/user email PII.
- **Per-Tenant SHA-256 Hash Chain & Verification Endpoint (`A76`, `A77`):**
  - `GET /api/v1/audit` (`audit:read`; `Admin` and `Auditor` allowed, `Accountant` -> `403`, unauthenticated -> `401`) queries tenant audit entries sorted deterministically (`CreatedAt DESC, SequenceNumber DESC, Id DESC`).
  - `GET /api/v1/audit/verify` (`audit:read`; `Admin` and `Auditor` allowed; `Cache-Control: no-store`) independently recomputes every entry's canonical `audit-v1` SHA-256 digest (`sequence_number`, `previous_hash`, `entry_hash`, chained per tenant via `audit.audit_chain_heads`) in C# to detect missing entries, ordering anomalies, or SQL row modifications.
- **Limitation (`OPEN question 30`):** Internal SHA-256 hash chaining detects row tampering when triggers are bypassed on individual entries, **not** a full-history chain rewrite by a compromised PostgreSQL superuser/table owner (non-owner runtime DB roles belong to Phase 11 hardening, and external WORM/KMS anchoring remains deferred).

## Web UI (Phase 9 Parts A & B – Angular + Unprivileged Nginx + Playwright)

Phase 9 delivers the standalone **Angular `22.3.x`** + **Vitest** operator Web UI under `src/Web/tunisia-einvoicing-web` and isolated **Playwright** E2E suite under `src/Web/tunisia-einvoicing-e2e` (both excluded from `TunisiaEInvoicing.sln`; the existing .NET API `docker/Dockerfile` remains untouched, per [ADR 0011](docs/adr/0011-web-ui-angular.md) and [ADR 0012](docs/adr/0012-web-ui-write-flows-hosting-e2e.md)):

- **Runtime & Toolchain:** Targets **Angular `22.3.x`** (`@angular/cli 22.3.1`, TypeScript `~6.0.x`, standalone components, signals, `OnPush`, `@if`/`@for`, strict TypeScript + `strictTemplates`) on **Node.js `26.x` Active LTS** (`@angular/cli` engine requirement: `^22.22.3 || ^24.15.0 || >=26.0.0`).
- **Part A & B Capabilities:**
  - **Authentication & Guards:** `POST /api/v1/auth/login` (with string-serialized `UserDto.role`), in-memory JWT storage (`authInterceptor` Bearer only on same-origin non-login `/api/*` calls), `?returnUrl=` preservation on `401`, `roleGuard`, and dedicated `403 Forbidden` & `404 Not Found` pages.
  - **Permanent Mock Notice & FR/EN i18n:** Every screen (including login & `404`) displays `"MOCK TTN environment – not the real El Fatoora / TTN"`; runtime `FR`/`EN` switch formats `TND` values strictly to `3` decimal places (Arabic RTL out of scope per `OPEN question 28`).
  - **Invoice Lifecycle:** Server-paged `/invoices`, full `/invoices/:id` detail (lines, VAT breakdown, timestamps, hashes, `registrationReference`), `/invoices/new` (`Idempotency-Key`) and `/invoices/:id/edit` (`If-Match` / `ETag` with `412` conflict reload, `1..500` line limits, blank-safe price/quantity validators allowing explicit `0` price, `NNNNNNN/K/V/C/EEE` Matricule Fiscal hints), confirmation dialogs before irreversible `issue`/`sign`/`submit`, automatic exponential-backoff `/submission` polling (`5`-minute cap with localized manual-refresh prompt, `'Succeeded'`/`'Rejected'`/`'DeadLettered'` stop, and destroy cancellation), and `HttpClient` blob downloads (`PDF` with MOCK QR, `Signed XML`, `MOCK Receipt` showing `X-Mock-Ttn-*` headers and `30s`-deferred `URL.revokeObjectURL` cleanup).
  - **Audit & Tenant Supplier Profile:** `/audit` (`Admin` & `Auditor` only; `Accountant` gets `/forbidden`) with entity filters and `"Verify chain"` (`GET /api/v1/audit/verify`), plus `/tenant-profile` (read for all `invoice:read` roles, `Admin`-only editing with `If-Match` and `tenant.matricule_locked` handling).
- **API Type & Error-Code Sync:** Zero-dependency generator ([scripts/generate-api-types.mjs](src/Web/tunisia-einvoicing-web/scripts/generate-api-types.mjs)) generates `src/app/api/openapi.generated.ts` from `openapi/v1.json` (verified by `npm run api:types:check` + `npm run test:codegen`), while `WebProblemCodesSyncTests` and `api-error-mapper.spec.ts` enforce bidirectional sync against [openapi/problem-codes.json](src/Web/tunisia-einvoicing-web/openapi/problem-codes.json).

### Running Locally

#### Option A: Full Docker Compose Stack (Nginx + API + Mock TTN + PostgreSQL)

1. Configure `docker/.env` from `.env.example` with `APPLY_MIGRATIONS=true`, `SEED_DEV_USERS=true`, `DEV_SEED_PASSWORD`, `POSTGRES_PASSWORD`, and `MOCK_TTN_API_KEY`.
2. Build and start all services (`db`, `mock-ttn`, `api`, `web`):

```powershell
docker compose -f docker/docker-compose.yml up --build -d
```

Open **`http://127.0.0.1:4200`** (bound strictly to loopback `127.0.0.1:4200:8080`; `api` is likewise bound strictly to `127.0.0.1:8080:8080` so hosts on the LAN cannot reach the published API port and spoof `X-Forwarded-For` within the Compose trust ranges). The non-root `nginxinc/nginx-unprivileged` container (`web`) serves compiled static assets with strict CSP/security headers, emits `Cache-Control: no-store` on `/`, and proxies `/api/*` same-origin to `api:8080` while overwriting `X-Forwarded-For` with `$remote_addr`. Note: Compose pre-configures RFC 1918 proxy ranges in `ForwardedHeaders__KnownNetworks__0..2` strictly for local Docker networking (a real deployment must set its actual reverse-proxy CIDRs), and if `api` is recreated alone you must run `docker compose -f docker/docker-compose.yml restart web` so nginx refreshes upstream DNS.

#### Option B: Local Angular Dev Server (`ng serve` + Proxy)

From `src/Web/tunisia-einvoicing-web` (using Node `>=22.22.3` / `^24.15.0` / `>=26.0.0`, or `node:26-bookworm-slim`):

```powershell
cd src/Web/tunisia-einvoicing-web
npm ci
npm start
```

### Running Playwright E2E Tests Against Compose

<!-- E2E workflow status badge placeholder (replace <owner>/<repo> with your GitHub repository): -->
<!-- [![Web E2E Pipeline](https://github.com/<owner>/<repo>/actions/workflows/e2e.yml/badge.svg)](https://github.com/<owner>/<repo>/actions/workflows/e2e.yml) -->

From `src/Web/tunisia-einvoicing-e2e` (against `http://127.0.0.1:4200` with `DEV_SEED_PASSWORD` matching `docker/.env`):

```powershell
cd src/Web/tunisia-einvoicing-e2e
npm ci
npx playwright install chromium   # or pass $env:PLAYWRIGHT_CHANNEL = "chrome" on hosts with Chrome installed
$env:E2E_BASE_URL = "http://127.0.0.1:4200"
$env:E2E_SEED_PASSWORD = "<DEV_SEED_PASSWORD from docker/.env>"
npm run e2e
```

In CI, [`.github/workflows/e2e.yml`](.github/workflows/e2e.yml) runs this Playwright suite against the full Compose stack on `push` to `main` and `workflow_dispatch` (`timeout-minutes: 15`, kept out of per-PR `ci.yml` checks per `OPEN question 35`).

### Web UI Screenshot Placeholders

Capture and commit UI screenshots under `docs/screenshots/` after visual verification against Compose:

- `![Login screen with permanent MOCK TTN banner and FR/EN toggle](docs/screenshots/web-01-login-mock-banner.png)` *(Placeholder — login form & MOCK banner)*
- `![Invoice register with 6 status badges and Admin Create Draft action](docs/screenshots/web-02-invoice-list.png)` *(Placeholder — paged invoice list)*
- `![Invoice detail lifecycle actions, submission polling card, and MOCK download headers](docs/screenshots/web-03-invoice-detail-registered.png)` *(Placeholder — registered invoice detail & downloads)*
- `![Immutable Audit trail and verified SHA-256 chain card](docs/screenshots/web-04-audit-verify-chain.png)` *(Placeholder — audit log & chain verification)*

### Interview Talking Points (Web UI Decisions)

- **Why keep JWTs strictly in memory?** Because the backend exposes only `POST /api/v1/auth/login` with short-lived access JWTs (`<= 60m`) and no HttpOnly refresh-token cookie, keeping the token in an Angular signal avoids trivial `localStorage`/`sessionStorage` scraping — while explicitly trading off reload persistence (`F5` requires re-login until refresh cookies are added) and recognizing that in-memory tokens do not excuse XSS hygiene (`CSP`, zero `innerHTML`/`bypassSecurityTrust*`, same-origin-only `Authorization` attachment).
- **Why same-origin reverse proxy over CORS?** Running `ng serve` with `proxy.conf.json` locally and unprivileged `nginx` on port `4200` in Compose prevents opening permissive CORS headers on a fiscal/invoicing API while preserving `ETag`, `Content-Disposition`, and `X-Mock-Ttn-*` headers cleanly.
- **Why inspect the live OpenAPI document, `npm audit`, and response blobs?** Live schema verification caught the `LoginResponse.user.role` type difference cleanly (fixed via property-scoped `JsonStringEnumConverter<UserRole>` in Step 0 while retaining defensive fallback), `npm audit` drove a zero-dependency OpenAPI TypeScript generator (`test:codegen` + `api:types:check`), and unwrapping `Blob`-encoded ProblemDetails failures (`mapErrorAsync`) keeps download error feedback accurate without weakening security headers.

## Observability & API Rate Limiting (Phase 10 Part A)

Phase 10 Part A instruments the API host and key domain workflows with OpenTelemetry while hardening API endpoints against request floods ([ADR 0013](docs/adr/0013-observability-and-rate-limiting.md)):

### OpenTelemetry & Opt-In Local Collector Stack

- **Instrumented Signals:** `AspNetCore`, `HttpClient` (`MockTtnGatewayClient`), `Npgsql.OpenTelemetry` (PostgreSQL + EF Core queries), .NET `Runtime` metrics, and low-cardinality custom domain spans/counters under `TunisiaEInvoicing.Domain` (`Invoice.Issue`, `Invoice.Sign`, `Invoice.Submit`, `Submission.Worker.Claim`, `Submission.Worker.Attempt`, `Audit.Chain.Verify`).
- **Redaction & Privacy (`A92`):** `RecordException = false`, `RedactingActivityProcessor` strips `url.query`, `?query` suffixes, `http.request.header.*`, `http.request.body*`, `http.response.body*`, sensitive keys (`password`, `token`, `secret`, `api_key`, `matricule`, `authorization`), and framework exception descriptions before export. Serilog's `TraceContextEnricher` enriches logs with `TraceId`/`SpanId`, matching `ProblemDetails.extensions.traceId`.
- **Opt-In Exporters (Default = Disabled):** OTLP network export activates only when `OTEL_EXPORTER_OTLP_ENDPOINT` (or `Observability:Otlp:Endpoint`) is configured; Console export activates only in `Development` when `Observability:ConsoleExporter:Enabled = true`. **No** unauthenticated `/metrics` HTTP endpoint is exposed (`GET /metrics` returns `404`).
- **Optional Compose Observability Profile (`127.0.0.1` only):**

```powershell
# Start default stack + local OpenTelemetry Collector + Grafana LGTM (Traces + Metrics UI on http://127.0.0.1:3000)
$env:OTEL_EXPORTER_OTLP_ENDPOINT = "http://otel-collector:4317"
docker compose -f docker/docker-compose.yml --profile observability up -d
```

Grafana UI (default local credentials: `admin` / `admin`) listens strictly on `http://127.0.0.1:3000`, while OTLP receivers listen on `127.0.0.1:4317` (gRPC) and `127.0.0.1:4318` (HTTP). Stop the stack and unset `$env:OTEL_EXPORTER_OTLP_ENDPOINT` when returning to default runs.

### General API Rate Limiting (`A93`, `A94`)

- **Policies (`RateLimiting` section in `appsettings.json`):**
  - `LoginPolicy`: `10` req/`60s` sliding window + `3` concurrent per ForwardedHeaders-resolved IP.
  - `GlobalLimiter`: `120` req/`60s` sliding window across API endpoints, partitioned by JWT `sub` (`user:{sub}`) for authenticated users or `RemoteIpAddress` (`ip:{ip}`) for anonymous callers (running **after** `UseAuthentication()`). Health checks (`/health`, `/health/live`, `/health/ready`) and Development/Testing `/openapi/*` are exempt.
  - `ExpensiveEndpointPolicy`: `20` req/`60s` sliding window partitioned by `user:{sub}` (or `ip:{ip}`) on `GET /api/v1/invoices/{id}/pdf`, `GET /api/v1/audit/verify`, and `POST /api/v1/invoices/{id}/submit`.
- **429 Contract:** Returns `application/problem+json` with `status: 429`, `code: "rate_limit.exceeded"`, `traceId`, and `Retry-After` seconds (`>= 1`). Angular's `ApiErrorMapper` renders localized French/English retry guidance when `Retry-After` is present.

## Dead-Letter Resubmit & Docker `k6` Load Test (Phase 10 Part B)

Phase 10 Part B resolves `OPEN question 25` and adds out-of-solution concurrency load testing ([ADR 0014](docs/adr/0014-dead-letter-resubmit-and-load-testing.md)):

### Dead-Lettered Submission Recovery (`POST /api/v1/invoices/{id}/submission/resubmit`)

- **Authorization & Throttling:** `Admin` only (`submission:resubmit` policy -> `Accountant`/`Auditor` get `403`, unauthenticated gets `401`) behind `ExpensiveEndpointPolicy`.
- **Safe Idempotent Re-Queue (`A95`):** Transitions **only** `DeadLettered` rows on `Submitted` invoices back to `Pending` (`409 submission.not_resubmittable` otherwise; `404 invoice.not_found` for missing/cross-tenant invoices) under a PostgreSQL `FOR UPDATE` lock while preserving `submission.Id` as the gateway `Idempotency-Key` (replaying any prior accepted-but-response-lost registration rather than registering twice).
- **Caps & Audit:** Enforces configurable `Submission:Resubmit:MaxResubmits` (default `5`, `0..100`, `409 submission.max_resubmits_exceeded` above cap), keeps prior attempt/audit records intact, writes `InvoiceSubmissionResubmitted` atomically in the same `IUnitOfWork` transaction, and records `Submission.Resubmit` / `einvoicing.submission.resubmitted` telemetry.

### Dockerized `k6` Load Test & Post-Run Integrity Checks

- **Opt-In & Isolated:** `loadtest/` (pinned `grafana/k6:0.55.0`) sits outside `TunisiaEInvoicing.sln` and default CI jobs, paired with `docker/docker-compose.loadtest.yml` (raises `RateLimiting__*` buckets **strictly for local load testing**) targeting `http://api:8080` directly (bypassing `nginx`).
- **Run Command & Integrity Verification:** Runs `read_mix`, `write_flow` (`POST /invoices -> /issue -> /sign -> /submit`), and `idempotent_replay`, then runs a progress-based queue drain (`-SubmissionStallTimeoutSeconds` `60s` default stall timeout, `-SubmissionDrainMaxSeconds` `900s` default max wait; printing `backlogAtK6End`, `drainSeconds`, and `observedTerminalPerSec` and asserting `rejected=0` / `deadLettered=0`, noting `MockTtnGateway` faults on sequence suffixes `9996`–`9999`), valid `GET /api/v1/audit/verify` hash chain (`isValid == true`), and strictly unique **gapless** invoice numbers (`psql`):

```powershell
.\loadtest\run-loadtest.ps1
# custom stall / max drain limits (Windows PowerShell 5.1 or pwsh):
.\loadtest\run-loadtest.ps1 -SubmissionStallTimeoutSeconds 60 -SubmissionDrainMaxSeconds 900
# or with PowerShell 7+:
pwsh -NoProfile -File .\loadtest\run-loadtest.ps1
```

See [loadtest/README.md](loadtest/README.md) for parameters, `--profile observability` (`http://127.0.0.1:3000`) correlation, and local single-run native results (all runs reflect one developer laptop + MOCK TTN gateway only, never production capacity claims).
