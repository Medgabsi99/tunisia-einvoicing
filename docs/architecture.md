# Architecture Overview

> **Prototype honesty notice:** This repository is a .NET 10 modular monolith prototype targeting Tunisian e-invoicing (Code de la TVA art. 18 & Décret gouvernemental n° 2016-1066). It uses a **placeholder** XML format (`urn:example:einvoicing:placeholder:v0`), **interim** enveloped XMLDSig signing (not XAdES), **mock-v0** QR payloads, and a standalone **MOCK** TTN gateway (`TunisiaEInvoicing.MockTtnGateway`). It is not accredited by Tunisie Tradenet (TTN). See [regulatory-baseline-and-assumptions.md](specifications/regulatory-baseline-and-assumptions.md) for sourced rules vs assumptions and open questions.

---

## 1. Bounded Contexts & Modules

The .NET solution (`TunisiaEInvoicing.sln`, `30` `.csproj` projects: `17` under `src/`, `13` under `tests/`) contains seven modules, one shared infrastructure library, and two runnable hosts, plus two Node/Angular workspaces excluded from `.sln`:

| Component | Projects | Database Schema | Responsibility |
| --- | --- | --- | --- |
| **Invoicing** | `Invoicing`, `Invoicing.Contracts` | `invoicing` | Invoices, credit notes, supplier profiles (`tenant_profiles`), gapless sequence allocator (`number_sequences`), `idempotency_keys`, transactional `outbox_messages`, `IdempotencyKeyCleanupWorker`, `ContentHash` (`V1`/`V2`), `IssueInvoiceService`, `SignInvoiceService`. |
| **Taxation** | `Taxation`, `Taxation.Contracts` | `taxation` | Effective-dated global VAT rates (`vat_rates`) and fiscal stamps (`fiscal_stamps`) with GiST non-overlap constraints; `DbTaxConfigurationProvider` & half-up rounding (`IRoundingPolicy`). |
| **Compliance.Teif** | `Compliance.Teif`, `Compliance.Teif.Contracts` | *(none)* | Anti-corruption layer: `PlaceholderTeifXmlSerializer`, embedded XSD validator (`PlaceholderTeifInvoice.v0.xsd`, `2 MiB` cap), `InterimXmlDsigInvoiceSigner` / verifier, `ISigningKeyProvider` (`DevelopmentSelfSignedKeyProvider` vs `ConfiguredPfxKeyProvider`). |
| **Submission** | `Submission`, `Submission.Contracts` | `submission` | Submission queue (`submissions`), `SubmissionService` (enqueue, status, dead-letter resubmit), `SubmissionWorker` (`FOR UPDATE SKIP LOCKED` + `claim_token` leases + poison reaping), `MockTtnGatewayClient`, compact `RS256` receipt verifier. |
| **Documents** | `Documents`, `Documents.Contracts` | *(none)* | On-demand informative PDF rendering (`QuestPDF 2025.1.0`) and `mock-v0` QR PNG generation (`QRCoder 1.6.0`), bilingual MOCK notice, `500`-line limit, bounded `10s` wait. |
| **Audit** | `Audit`, `Audit.Contracts` | `audit` | Append-only `audit_logs` + `audit_chain_heads`, `IAuditLogWriter`, `AuditLogQueryService`, `AuditChainVerificationService` (`REPEATABLE READ` snapshot SHA-256 chain verifier). |
| **Identity** | `Identity`, `Identity.Contracts` | `identity` | In-app `users` store, PBKDF2 password hashing, lockout (`5` failures / `15m`), `RS256` JWT issuance (`TokenService`), `ClaimsTenantContext`, dev seeding. |
| **Infrastructure.Shared** | `Infrastructure.Shared` | *(none)* | Shared `IUnitOfWork` (`READ COMMITTED`), `ITenantContext` / `BackgroundTenantContext`, `ISystemClock`, `IDbMigrationRunner`, `IDevDataSeeder`, `DatabaseRuntimeRoleProvisioner`, `TunisiaEInvoicingTelemetry`. |
| **Api Host** | `TunisiaEInvoicing.Api` | *(orchestrator)* | HTTP endpoints (`/api/v1/*`), `--migrate` CLI (`DatabaseMigrationCli`), middleware pipeline (`UseForwardedHeaders`, Serilog, security headers, `UseExceptionHandler`, `UseAuthentication`, `UseRateLimiter`, `UseAuthorization`), OpenTelemetry wiring, OpenAPI (Dev/Testing). |
| **Mock TTN Host** | `TunisiaEInvoicing.MockTtnGateway` | *(none)* | Standalone dev-only simulator (`mock-ttn` Docker target, never referenced by `Api`), implementing `POST /mock-ttn/v0/invoices`, `GET /mock-ttn/v0/keys`, `GET /health/live`, and deterministic suffix fault scenarios (`9996`–`9999`). |
| **Web UI & E2E** | `src/Web/tunisia-einvoicing-web`, `src/Web/tunisia-einvoicing-e2e` | *(browser)* | Angular `22.3.x` standalone SPA (in-memory JWT, FR/EN i18n, unprivileged `nginx` reverse proxy) and Playwright Chromium E2E suite; both excluded from `TunisiaEInvoicing.sln`. |

---

## 2. Enforced Architecture Rules (`R1`–`R8`)

All rules are verified automatically on every build/test run by [ModuleBoundaryTests.cs](../tests/TunisiaEInvoicing.ArchitectureTests/ModuleBoundaryTests.cs) (including proof and non-vacuity tests that fail on synthetic violations):

| Rule | Guarantee | Enforcing Test Method(s) in `ModuleBoundaryTests` |
| --- | --- | --- |
| **R1** | Module implementation assemblies reference no other module's implementation—only `*.Contracts`. | `Rule1_ModuleImplementationAssemblies_MustNotReferenceOtherModuleImplementationAssemblies` (+ `ProofOfRule1_*`) |
| **R2** | `*.Contracts` assemblies reference no module implementation, `Infrastructure.Shared`, EF Core, or ASP.NET Core. | `Rule2_ContractsAssemblies_MustNotReferenceForbiddenAssemblies` (+ `ProofOfRule2_*`) |
| **R3** | Module implementation assemblies never reference `TunisiaEInvoicing.Api`. | `Rule3_ModuleImplementationAssemblies_MustNotReferenceApiHost` (+ `ProofOfRule3_*`) |
| **R4** | Only `*ModuleExtensions` types are `public` inside module implementation assemblies. | `Rule4_AllModuleImplementationTypes_MustBeInternalExceptModuleExtensions` (+ `ProofOfRule4_*`, `Rule4_And_Rule5_*`) |
| **R5** | EF Core `IgnoreQueryFilters` is confined by IL scan strictly to `AdministrativeInvoiceQueryHandler` (`Invoicing`) and `AuthenticationService` (`Identity`). | `Rule5_IgnoreQueryFiltersMustBeConfinedToExplicitAllowList` (+ `ProofOfRule5_*`, `Rule5_NonVacuity_*`) |
| **R6** | Production code never sets `ValidateLifetime = false`, `RequireExpirationTime = false`, custom `LifetimeValidator`, or unapproved `TimeProvider` overrides. | `Rule6_ProductionSource_MustNotDisableJwtLifetimeValidationOrOverrideTimeProvider` (+ `ProofOfRule6_*`) |
| **R7** | Shared test host factories disable background cleanup workers by default (`Enabled = false`). | `Rule7_TestHostFactories_MustDisableCleanupWorkerThroughSharedFactories` (+ `ProofOfRule7_*`) |
| **R8** | `BackgroundTenantContext.SetTenant` is confined strictly to `SubmissionWorker` (with `finally` clear). | `Rule8_BackgroundTenantContextSetTenantMustBeConfinedToExplicitAllowList` (+ `ProofOfRule8_*`, `Rule8_NonVacuity_*`) |
| **Host isolation** | `MockTtnGateway` follows R1/R3/R4 and is referenced by zero production projects; production code uses `IHttpClientFactory`. | `MockTtnGateway_FollowsRules1_3_4_AndIsNotReferencedByAnyProductionProject`, `ProductionSource_MustUseIHttpClientFactory_NotDirectNewHttpClient_AndNeverReadGatewaySecretsFromRequests` |

---

## 3. End-to-End Request Flow (`create -> issue -> sign -> submit -> worker -> registered`)

*(Note: Mermaid syntax below was not rendered locally because `mmdc` is not installed on the authoring host; GitHub renders fenced `mermaid` blocks natively.)*

```mermaid
sequenceDiagram
    actor Client as Client / Web UI
    participant Api as TunisiaEInvoicing.Api
    participant Invoicing as Invoicing Module
    participant Taxation as Taxation Module
    participant Teif as Compliance.Teif
    participant Sub as Submission Module
    participant Audit as Audit Module
    participant DB as PostgreSQL (5 schemas)
    participant Worker as SubmissionWorker
    participant Mock as MockTtnGateway

    Client->>Api: POST /api/v1/invoices (Idempotency-Key)
    Api->>Invoicing: CreateDraftAsync (IUnitOfWork tx)
    Invoicing->>Taxation: Compute VAT and stamp
    Invoicing->>Audit: WriteAsync(DraftCreated)
    Invoicing->>DB: Commit invoices, lines, idempotency_keys, audit_logs
    Api-->>Client: 201 Created + ETag

    Client->>Api: POST /api/v1/invoices/{id}/issue
    Api->>Invoicing: IssueInvoiceAsync (IUnitOfWork tx)
    Invoicing->>DB: Lock draft FOR UPDATE, tenant_profile FOR SHARE
    Invoicing->>DB: Allocate gapless number_sequences row
    Invoicing->>Invoicing: Seal ContentHash (V2) & status Issued
    Invoicing->>Audit: WriteAsync(Issued)
    Invoicing->>DB: Insert outbox_messages & commit
    Api-->>Client: 200 OK (FAC-YYYY-NNNNNN)

    Client->>Api: POST /api/v1/invoices/{id}/sign
    Api->>Invoicing: SignInvoiceAsync (outside Issue tx)
    Invoicing->>Teif: Serialize placeholder XML, XSD validate, interim XMLDSig sign
    Invoicing->>Audit: WriteAsync(InvoiceSigned)
    Invoicing->>DB: Persist signed_document_bytes, thumbprint, status Signed
    Api-->>Client: 200 OK (status Signed)

    Client->>Api: POST /api/v1/invoices/{id}/submit
    Api->>Sub: EnqueueAsync (IUnitOfWork tx)
    Sub->>Invoicing: MarkSubmittedAsync (Signed -> Submitted)
    Sub->>Audit: WriteAsync(InvoiceSubmissionQueued)
    Sub->>DB: Insert submission.submissions (Pending) & commit
    Api-->>Client: 202 Accepted

    loop PollInterval (default 5s, BatchSize 5)
        Worker->>DB: ReapPoisonRows + claim FOR UPDATE SKIP LOCKED (claim_token)
        Worker->>Teif: Verify archived XMLDSig at SignedAt
        Worker->>Mock: POST /mock-ttn/v0/invoices (Idempotency-Key = submission.Id)
        Mock-->>Worker: 200 OK (MOCK ref + compact RS256 receipt)
        Worker->>Sub: Verify RS256 receipt & documentSha256
        Worker->>Invoicing: MarkRegisteredAsync (Submitted -> Registered)
        Worker->>Audit: WriteAsync(InvoiceRegistered)
        Worker->>DB: Fenced UPDATE WHERE claim_token matches & commit
    end
```

---

## 4. Data Ownership & Database Identities ([ADR 0004](adr/0004-persistence-and-transactions.md), [ADR 0015](adr/0015-database-identities-and-least-privilege.md))

Each persisted module owns one PostgreSQL schema and its own `DbContext` + `__EFMigrationsHistory` table inside that schema. There are **no cross-schema foreign keys**; cross-module writes enlist in a single scoped `IUnitOfWork` (`READ COMMITTED`) transaction.

- **Schemas & core tables:**
  - `invoicing`: `invoices`, `invoice_lines`, `number_sequences`, `outbox_messages`, `tenant_profiles`, `idempotency_keys`
  - `taxation`: `vat_rates`, `fiscal_stamps` (global, no `tenant_id`, GiST exclusion constraints)
  - `audit`: `audit_logs`, `audit_chain_heads`
  - `identity`: `users`
  - `submission`: `submissions`
- **Owner vs runtime separation:**
  - `ConnectionStrings:Migrations` (`postgres` owner) runs **only** in `--migrate` CLI mode (`DatabaseMigrationCli`, Compose `migrate` one-shot service) to apply EF Core migrations, run idempotent least-privilege grant reconciliation (`DatabaseRuntimeRoleProvisioner`), and seed `Development` users/profiles when `SEED_DEV_USERS=true`.
  - `ConnectionStrings:Runtime` (`tunisia_app`: `LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS NOREPLICATION`, owning zero objects) runs the HTTP API and background workers. Missing `ConnectionStrings:Runtime` fails closed at startup across all environments.
  - `audit.chain_audit_log_on_insert()` runs as `SECURITY DEFINER SET search_path = audit, pg_catalog, pg_temp` so `tunisia_app` needs only `SELECT` on `audit.audit_chain_heads` and `SELECT, INSERT` on `audit.audit_logs` (no `UPDATE`, `DELETE`, `TRUNCATE`, or `DISABLE TRIGGER`).

---

## 5. Audit Hash Chain ([ADR 0010](adr/0010-audit-trail-hardening.md))

- Every state-changing operation writes its audit record atomically in the same `IUnitOfWork` transaction (except `InvoiceSigningFailed`, which commits in a separate short transaction after rolling back a failed sign). Read/download requests are excluded (`OPEN 29`).
- `trg_audit_logs_append_only` blocks `UPDATE` and `DELETE` on `audit.audit_logs`; `trg_audit_chain_heads_no_delete` blocks `DELETE` on `audit.audit_chain_heads`.
- `trg_audit_logs_chain_insert` locks `audit.audit_chain_heads(tenant_id) FOR UPDATE`, assigns contiguous `sequence_number`, and computes the canonical length-prefixed `audit-v1` SHA-256 `entry_hash` chained to `previous_hash`.
- `GET /api/v1/audit/verify` (`Admin`, `Auditor`) runs `AuditChainVerificationService` inside a read-only `REPEATABLE READ` PostgreSQL snapshot, recomputing every SHA-256 link in C# to stay consistent under concurrent writes.
- **Boundary (`OPEN 30`):** Protects against runtime bugs and partial row edits, **not** a full-history rewrite by a compromised PostgreSQL superuser/table owner (external WORM/KMS checkpoint anchoring is not implemented).

---

## 6. Background Workers

| Worker | Module | Coordination | Default Cadence & Safety |
| --- | --- | --- | --- |
| `SubmissionWorker` | `Submission` | `FOR UPDATE SKIP LOCKED` + `claim_token` UUID + `lease_expires_at` (`2m`) | Disabled by default in standalone `Api` (`docker-compose.yml` sets `Enabled=true`). `PollInterval=5s`, `BatchSize=5`, `MaxAttempts=6`, exponential backoff (`5s`..`15m`) + jitter, pre-dispatch lease renewal, poison-row reaping, fenced outcome updates, `BackgroundTenantContext` cleared in `finally` (`R8`). |
| `IdempotencyKeyCleanupWorker` | `Invoicing` | Dedicated `NpgsqlConnection` session advisory lock (`pg_try_advisory_lock(0x5445494944454D01)`) | Enabled by default (`InitialDelay=1m`, `Interval=1h`, `BatchSize=1000`; disabled in test factories per `R7`). Deletes expired `invoicing.idempotency_keys` rows across tenants in short batches via raw SQL without `IgnoreQueryFilters()`. |

---

## 7. Observability & Rate Limiting ([ADR 0013](adr/0013-observability-and-rate-limiting.md))

- **Signals:** ASP.NET Core, `HttpClient`, `Npgsql.OpenTelemetry`, .NET `Runtime` metrics, plus custom `ActivitySource` / `Meter` `TunisiaEInvoicing.Domain` (`Invoice.Issue`, `Invoice.Sign`, `Invoice.Submit`, `Submission.Resubmit`, `Submission.Worker.Claim`, `Submission.Worker.Attempt`, `Audit.Chain.Verify` and matching `einvoicing.*` counters with low-cardinality tags only).
- **Redaction:** `RecordException = false`; `RedactingActivityProcessor` strips query strings, headers, bodies, secrets, and suppresses export of framework spans carrying `"exception"` or tagged/unrecognized `ActivityEvent`s (e.g., `PostgresException` row values). Serilog `TraceContextEnricher` correlates `TraceId`/`SpanId` with `ProblemDetails.extensions.traceId`.
- **Exporters:** OTLP disabled by default (opt-in via `OTEL_EXPORTER_OTLP_ENDPOINT`); Console exporter `Development`-only and disabled by default; **no** public `/metrics` endpoint.
- **Rate Limiting (after `UseAuthentication()`):** `LoginPolicy` (`10/60s` + `3` concurrent per ForwardedHeaders IP), `GlobalLimiter` (`120/60s` per `user:{sub}` or `ip:{ip}`), `ExpensiveEndpointPolicy` (`20/60s` on `/pdf`, `/audit/verify`, `/submit`, `/submission/resubmit`). Health checks and Dev/Testing `/openapi/*` are exempt.

---

## 8. Deployment Topology (`docker/docker-compose.yml`)

Every published port binds strictly to `127.0.0.1`. `db` publishes no host port by default (opt-in debug override: `docker/docker-compose.db-port.yml` on `127.0.0.1:55432`). `migrate`, `mock-ttn`, `api`, and `web` enforce `read_only: true`, `cap_drop: [ALL]`, `no-new-privileges:true`, and minimal `/tmp` `tmpfs` mounts, and all 8 base images pin `@sha256` digests ([ADR 0016](adr/0016-container-hardening-and-supply-chain.md)).

```mermaid
flowchart LR
    Browser["Browser / Playwright / curl"]
    K6["k6 Container (opt-in loadtest)"]

    subgraph Compose["Docker Compose Network"]
        Web["web (nginx-unprivileged 127.0.0.1:4200 -> 8080)"]
        Api["api (TunisiaEInvoicing.Api 127.0.0.1:8080 -> 8080)"]
        Migrate["migrate (one-shot --migrate, exits 0)"]
        DB["db (postgres:16-alpine, internal :5432)"]
        Mock["mock-ttn (MockTtnGateway 127.0.0.1:5100 -> 5100)"]

        subgraph Obs["Profile: observability (opt-in)"]
            OtelCol["otel-collector (127.0.0.1:4317/4318)"]
            Lgtm["otel-lgtm / Grafana (127.0.0.1:3000)"]
        end
    end

    Browser -->|"HTTP :4200 (SPA + /api/*)"| Web
    Browser -.->|"Direct :8080 (API docs / curl)"| Api
    K6 -.->|"Direct http://api:8080 (bypasses nginx)"| Api
    Web -->|"proxy_pass http://api:8080/api/ (X-Forwarded-For)"| Api
    Migrate -->|"ConnectionStrings__Migrations (owner)"| DB
    Api -.->|"depends_on: service_completed_successfully"| Migrate
    Api -->|"ConnectionStrings__Runtime (tunisia_app)"| DB
    Api -->|"HTTP POST /mock-ttn/v0/invoices"| Mock
    Api -.->|"OTLP gRPC (when OTEL_EXPORTER_OTLP_ENDPOINT set)"| OtelCol
    OtelCol -->|"OTLP gRPC :4317"| Lgtm
```

*Static note:* `web` resolves `api` DNS once at nginx startup; if `api` is recreated alone, run `docker compose -f docker/docker-compose.yml restart web`.
