# Tunisia E-Invoicing (El Fatoora / TTN)

ASP.NET Core (.NET 10) Modular Monolith implementation for Tunisian e-invoicing compliance, adhering to Decree n° 2016-1066, Law 2015-53 art. 22, and Code de la TVA art. 18.

## Getting Started

### Prerequisites
- Docker Engine & Docker Compose
- .NET 10 SDK (for local development)

### Running with Docker Compose

1. Copy `.env.example` to `docker/.env`:
   ```bash
   cp .env.example docker/.env
   ```
2. Open `docker/.env` and set a strong password for `POSTGRES_PASSWORD`:
   ```env
   POSTGRES_PASSWORD=your_secure_password_here
   ```
3. To apply initial database migrations in Development, set `APPLY_MIGRATIONS=true` once in `docker/.env`:
   ```env
   APPLY_MIGRATIONS=true
   ```
4. Start the stack with Docker Compose:
   ```bash
   docker compose -f docker/docker-compose.yml up --build
   ```

The API service will start on `http://localhost:8080`.
- Liveness check: `http://localhost:8080/health/live`
- Readiness check: `http://localhost:8080/health/ready`
- Root status: `http://localhost:8080/`

### Running the Local Smoke Test

To verify the full Docker Compose stack (migrations on an empty database volume, dev user seeding, readiness check, and auth/verification checks) without losing any existing `docker/.env`:

```powershell
powershell -ExecutionPolicy Bypass -File scripts/smoke-test.ps1
```

*(Or with PowerShell 7+: `pwsh -File scripts/smoke-test.ps1`.)*

The script backs up any pre-existing `docker/.env` and restores it in a `finally` block (or removes the temporary `docker/.env` when none existed), prints `PASS` or `FAIL` for each check, always runs `docker compose down -v` on exit, and returns a non-zero exit code if any check fails.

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

Phase 5 Part A exposes tenant-scoped draft creation/replacement, atomic issuance (`FAC-{YYYY}-{NNNNNN}` / `AV-{YYYY}-{NNNNNN}`), linked credit notes, invoice querying/paging (`pageSize <= 100`), and audit log querying under `/api/v1/invoices` and `/api/v1/audit` per [ADR 0006](docs/adr/0006-invoice-api-design.md). **No TEIF XML generation, electronic signature, or TTN submission exists yet** (planned for Phases 6–7).

- **Known limitation (`A35` vs `A08`)**: Because no tenant supplier profile entity exists yet, draft creation and replacement currently accept a client-supplied `supplierMatriculeFiscal`. This **contradicts assumption `A08`** (`one tenant = one legal entity = one matricule fiscal`) and is documented as a temporary limitation (open question 14) until a tenant supplier profile stores the issuer's matricule fiscal server-side.

### PowerShell Example Against Docker Compose (`Development`)

Assuming the Compose stack is running with `APPLY_MIGRATIONS=true` and `SEED_DEV_USERS=true`:

```powershell
# 1. Authenticate as the seeded Development admin (or accountant)
$loginBody = @{
    email    = "admin@tunisia-einvoicing.local"
    password = "YourStrongDevPassword#2026!"
} | ConvertTo-Json

$token = (Invoke-RestMethod -Method Post `
    -Uri "http://localhost:8080/api/v1/auth/login" `
    -ContentType "application/json" `
    -Body $loginBody).accessToken

$headers = @{ Authorization = "Bearer $token" }

# 2. Create a draft invoice (server computes VAT & totals)
$draftBody = @{
    issueDate               = "2026-05-15"
    supplierMatriculeFiscal = "1234567/A/A/M/000"
    customer                = @{
        name            = "Acme Tunisia SARL"
        address         = "10 Avenue Habib Bourguiba, Tunis"
        matriculeFiscal = "7654321/B/B/M/000"
    }
    lines                   = @(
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

# 3. Atomically issue the draft (allocates uninterrupted number and seals contentHash)
$issued = Invoke-RestMethod -Method Post `
    -Uri "http://localhost:8080/api/v1/invoices/$($draft.id)/issue" `
    -Headers $headers

# 4. Fetch the issued invoice (response also includes ETag header for concurrency tracking)
Invoke-RestMethod -Method Get `
    -Uri "http://localhost:8080/api/v1/invoices/$($issued.id)" `
    -Headers $headers
```
