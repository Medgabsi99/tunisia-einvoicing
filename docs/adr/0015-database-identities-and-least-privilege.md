# ADR 0015: Database Identities Separation & Least-Privilege Runtime Role

- **Status:** Accepted (Phase 10 Part C — resolves `A24`)
- **Date:** 2026-12-18
- **Deciders:** Tunisia E-Invoicing Engineering

---

## 1. Context

From Phase 2 through Phase 10 Part B, all host startup paths (`Program.cs`), module `DbContext` registrations, background workers (`SubmissionWorker`, `IdempotencyKeyCleanupWorker`), and health checks shared a single connection string (`ConnectionStrings:DefaultConnection`) authenticated as PostgreSQL's schema/table owner (`postgres`). As baseline assumption **A24** recorded, PostgreSQL row-immutability triggers (`audit.prevent_audit_log_modification`, `audit.prevent_audit_chain_head_delete`, `invoicing.prevent_invoice_tampering`, `invoicing.prevent_invoice_line_tampering`) protect against accidental bugs only when the application connects as a **non-owner role** — otherwise a compromised app connection or SQL bug can `ALTER TABLE ... DISABLE TRIGGER`, `TRUNCATE`, or `DROP` schema objects directly.

Phase 10 Part C resolves `A24` cleanly by separating the **migration/owner identity** from a **least-privilege non-owner runtime identity** and verifying the split against real PostgreSQL containers.

---

## 2. Decision (`ASSUMPTION A97`, resolves `A24`)

### 2.1 Two Database Identities & Strict Secret Isolation

1. **Migration / Owner Identity (`ConnectionStrings:Migrations`):**
   - Connects as the PostgreSQL schema/table owner (`POSTGRES_USER`, default `postgres` + `POSTGRES_PASSWORD`).
   - Permitted to create schemas, tables, constraints, extensions (`btree_gist`), functions, and triggers via `IDbMigrationRunner` (`Database.MigrateAsync`), run idempotent grant reconciliation (`DatabaseRuntimeRoleProvisioner`), and run `Development` initial data seeders (`IdentitySeedService`, `InvoicingSeedService`).
   - **Used ONLY by CLI migration mode (`dotnet TunisiaEInvoicing.Api.dll --migrate [--respect-apply-flag]`)** implemented in `DatabaseMigrationCli`.

2. **Runtime Identity (`ConnectionStrings:Runtime`, default role `tunisia_app`):**
   - Provisioned idempotently with non-privileged PostgreSQL attributes:
     `LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS NOREPLICATION`.
   - Owns **zero** schemas, tables, sequences, views, or functions.
   - Used exclusively by the HTTP web host, health check (`AddNpgSql`), `IUnitOfWork`, `NpgsqlDataSource`, `SubmissionWorker`, `IdempotencyKeyCleanupWorker`, and `Api.IntegrationTests` / `Submission.IntegrationTests`.

3. **Fail-Closed Connection String Handling (`Program.cs`, `DatabaseMigrationCli`):**
   - Web startup requires `ConnectionStrings:Runtime` (`"Runtime"`) in **every** environment (`Development`, `Testing`, `Production`, `Staging`). If null or whitespace, startup throws `InvalidOperationException` immediately — **never** falling back to `ConnectionStrings:Migrations` or legacy `ConnectionStrings:DefaultConnection`.
   - Migration CLI requires `ConnectionStrings:Migrations` (`"Migrations"`) and `RUNTIME_DB_PASSWORD` (unless `--respect-apply-flag` skips because `APPLY_MIGRATIONS != true`), throwing `InvalidOperationException` without fallback to `Runtime` or `DefaultConnection`.
   - Automatic startup migrations (`APPLY_MIGRATIONS` inside `WebApplication` startup) are removed from HTTP startup so the long-lived `api` container in `docker/docker-compose.yml` never receives `POSTGRES_PASSWORD` or `ConnectionStrings__Migrations`.

### 2.2 Why `--migrate` + Compose One-Shot Service Was Chosen

| Option | Credential Separation (`api` never sees owner password) | `docker compose up` ergonomics | Development Seeding (`IdentitySeedService`) |
|---|---|---|---|
| **Option A (Chosen):** `--migrate` CLI mode + Compose `migrate` one-shot service (`depends_on: service_completed_successfully`) | **Yes** — `migrate` holds `POSTGRES_PASSWORD` and exits `0`; `api` sees only `RUNTIME_DB_PASSWORD` | Seamless single `docker compose up --build` command | Runs cleanly as owner inside `--migrate`, so runtime `tunisia_app` does not need `INSERT` on `identity.users` |
| **Option B:** Apply migrations in `api` startup before switching connection string | Partial — owner password sits in `api` container environment & `/proc/self/environ` | Seamless | Still requires keeping `POSTGRES_PASSWORD` in `api` env |
| **Option C:** Manual `dotnet ef` / external SQL only | Yes, but breaks out-of-the-box `docker compose up` | Poor (`api` crash-loops on fresh volume) | Requires manual script |

- For native host execution:
  `dotnet run --project src/Apps/TunisiaEInvoicing.Api -- --migrate` (uses `ConnectionStrings:Migrations` + `RUNTIME_DB_PASSWORD`; in `Development` with `SEED_DEV_USERS=true`, also seeds dev users and supplier profile). Pass `--respect-apply-flag` in Compose so migrations run only when `APPLY_MIGRATIONS=true`. The `migrate` service must run with the `Development` environment (`ASPNETCORE_ENVIRONMENT`/`DOTNET_ENVIRONMENT`) for dev seeding, and when `APPLY_MIGRATIONS` is not `true` it intentionally does nothing (so a fresh database volume needs `APPLY_MIGRATIONS=true`, otherwise `api` fails to authenticate as `tunisia_app`).
- Note on `loadtest/run-loadtest.ps1` and `scripts/smoke-test.ps1`: host operator `docker compose exec -T db psql -U $postgresUser ...` continues using `$postgresUser` (`postgres`, owner role) for post-run queue drain (`submission.submissions`), gapless invoice numbering (`invoicing.number_sequences` + `invoicing.invoices`), and schema/role verification (`pg_roles`, `to_regclass`). Runtime load and HTTP traffic inside `k6` hit `tunisia_app` through the API container.

---

## 3. Code-Derived Grant Matrix (`DatabaseRuntimeRoleProvisioner`)

All privileges below are reconciled idempotently by `DatabaseRuntimeRoleProvisioner.ApplyAsync(...)` inside one owner transaction:

1. **Cluster & Schema Lockdown:**
   - `REVOKE ALL ON DATABASE <db> FROM PUBLIC` & `<role>`; `GRANT CONNECT ON DATABASE <db> TO <role>`.
   - Across `public`, `invoicing`, `taxation`, `audit`, `identity`, `submission`: `REVOKE ALL ON SCHEMA / ALL TABLES / ALL SEQUENCES / ALL FUNCTIONS ... FROM PUBLIC` and `<role>`, followed by `GRANT USAGE ON SCHEMA <schema> TO <role>` (never `CREATE`).
2. **Future-Object Guard (`ALTER DEFAULT PRIVILEGES` vs explicit post-migration reconciliation):**
   - `ALTER DEFAULT PRIVILEGES FOR ROLE <owner> IN SCHEMA <schema> REVOKE ALL ON TABLES/SEQUENCES/FUNCTIONS FROM PUBLIC` and `<role>`.
   - Why both? `ALTER DEFAULT PRIVILEGES` guarantees any table added by a future migration starts **with zero access for `tunisia_app`** (fail-closed `42501` rather than silently open or over-granted), while `DatabaseRuntimeRoleProvisioner` re-runs after every `--migrate` invocation to apply explicit table grants cleanly.
3. **Audit Trigger Hardening (`20261218000000_HardenAuditChainTriggerSecurityDefiner`):**
   - `audit.chain_audit_log_on_insert()` is altered to `SECURITY DEFINER SET search_path = audit, pg_catalog, pg_temp`.
   - Reason: inserting into `audit.audit_logs` fires `trg_audit_logs_chain_insert`, which upserts `audit.audit_chain_heads`. Running the trigger function with pinned `SECURITY DEFINER` owner privileges removes any need to grant direct `INSERT` or `UPDATE` on `audit.audit_chain_heads` to `tunisia_app`.

### Explicit Table Privileges for `tunisia_app`

| Schema | Object | Granted Privileges | Explicitly Excluded | Code Justification |
|---|---|---|---|---|
| `identity` | `users` | `SELECT`, `UPDATE` | `INSERT`, `DELETE`, `TRUNCATE` | `AuthenticationService` (`SELECT` by email, `UPDATE` `failed_attempt_count`/`lockout_end`), `TenantUserVerificationService` (`SELECT`, `UPDATE is_active`). User creation occurs only in `--migrate` dev seeding. |
| `audit` | `audit_logs` | `SELECT`, `INSERT` | `UPDATE`, `DELETE`, `TRUNCATE` | `AuditLogQueryService` & `AuditChainVerificationService` read; `AuditLogWriter` appends. Protected further by `trg_audit_logs_append_only`. |
| `audit` | `audit_chain_heads` | `SELECT` | `INSERT`, `UPDATE`, `DELETE`, `TRUNCATE` | `AuditChainVerificationService` reads head under `REPEATABLE READ`; trigger updates via `SECURITY DEFINER`. |
| `taxation` | `vat_rates` | `SELECT` | `INSERT`, `UPDATE`, `DELETE`, `TRUNCATE` | `DbTaxConfigurationProvider` reads effective rates (`AsNoTracking`). Seeded by migration only. |
| `taxation` | `fiscal_stamps` | `SELECT` | `INSERT`, `UPDATE`, `DELETE`, `TRUNCATE` | `DbTaxConfigurationProvider` reads effective stamps (`AsNoTracking`). Seeded by migration only. |
| `invoicing` | `invoices` | `SELECT`, `INSERT`, `UPDATE` | `DELETE`, `TRUNCATE` | Draft create/replace, issue, sign, submit/register/reject, PDF/XML projections; no HTTP delete endpoint exists. `trg_invoices_immutability` still blocks non-draft mutations. |
| `invoicing` | `invoice_lines` | `SELECT`, `INSERT`, `DELETE` | `UPDATE`, `TRUNCATE` | `ReplaceDraftAsync` deletes replaced draft lines (`DELETE`) and inserts replacements (`INSERT`); protected by `trg_invoice_lines_draft_only`. |
| `invoicing` | `number_sequences` | `SELECT`, `INSERT`, `UPDATE` | `DELETE`, `TRUNCATE` | `PostgresNumberSequenceAllocator` (`INSERT ... ON CONFLICT DO UPDATE ... RETURNING last_value`). |
| `invoicing` | `outbox_messages` | `INSERT` | `SELECT`, `UPDATE`, `DELETE`, `TRUNCATE` | `IssueInvoiceService` inserts `InvoiceIssued` row atomically; no runtime outbox consumer exists yet. |
| `invoicing` | `tenant_profiles` | `SELECT`, `INSERT`, `UPDATE` | `DELETE`, `TRUNCATE` | `TenantProfileService` (`Get`/`Upsert` with `FOR UPDATE`) & `IssueInvoiceService` (`FOR SHARE`). |
| `invoicing` | `idempotency_keys` | `SELECT`, `INSERT`, `DELETE` | `UPDATE`, `TRUNCATE` | `InvoiceApplicationService` lookup/insert/expired-overwrite & `IdempotencyKeyCleanupWorker` batch `DELETE`. |
| `submission` | `submissions` | `SELECT`, `INSERT`, `UPDATE` | `DELETE`, `TRUNCATE` | `SubmissionService` (`Enqueue`, `GetStatus`, `Resubmit` `FOR UPDATE`) & `SubmissionWorker` (`ReapPoison`, `Claim`, `RenewLease`, outcomes). |
| `*` | `__EFMigrationsHistory` | *(none)* | `SELECT`, `INSERT`, `UPDATE`, `DELETE`, `TRUNCATE` | Owner migration history only; invisible at runtime. |

---

## 4. Migration, Operations & Rollback Notes

1. **Migration Flow:** Start DB -> run `migrate` (`ConnectionStrings:Migrations` + `RUNTIME_DB_USER`/`RUNTIME_DB_PASSWORD`) -> apply EF Core migrations -> execute `DatabaseRuntimeRoleProvisioner.ApplyAsync` -> start `api` (`ConnectionStrings:Runtime`).
2. **Adding New Tables in Future Phases:** EF migration creates the table owned by `Migrations` (automatically inaccessible to `tunisia_app` due to `ALTER DEFAULT PRIVILEGES`), then explicitly add the new minimal `GRANT` block to `DatabaseRuntimeRoleProvisioner.cs` and cover it in `RuntimeDatabaseRoleSecurityTests`.
3. **Password Rotation (`RUNTIME_DB_PASSWORD`):** Updating `RUNTIME_DB_PASSWORD` and running `--migrate` issues `ALTER ROLE tunisia_app WITH ... PASSWORD ...` idempotently; restarting `api` picks up the new `ConnectionStrings:Runtime`.
4. **Rollback:** If rolling back migration `20261218000000_HardenAuditChainTriggerSecurityDefiner`, `audit.chain_audit_log_on_insert()` reverts to `SECURITY INVOKER`, which requires granting `INSERT, UPDATE` on `audit.audit_chain_heads` to any non-owner writer (or temporarily running under owner credentials while remediating).

---

## 5. Verification Coverage & Limitations

- **Proven via Testcontainers (`RuntimeDatabaseRoleSecurityTests`):**
  - `tunisia_app` has `NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS NOREPLICATION LOGIN` and owns `0` application tables.
  - Full lifecycle (login -> profile -> idempotent draft -> draft replace -> issue -> sign -> PDF -> submit -> simulated dead-letter -> admin resubmit -> `/audit/verify`) succeeds as `tunisia_app`.
  - All 25 forbidden statements (`UPDATE`/`DELETE`/`TRUNCATE` on `audit.audit_logs`, direct writes on `audit_chain_heads`/`users`/`vat_rates`, `__EFMigrationsHistory` reads, `DISABLE TRIGGER`, `DROP`, `ALTER`, `CREATE TABLE`/`SCHEMA`/`TEMP TABLE`, `SELECT pg_authid`, `SET ROLE postgres`) fail with SQLSTATE `42501`.
- **Integration Test Suite Split:**
  - `TunisiaEInvoicing.Api.IntegrationTests` & `TunisiaEInvoicing.Submission.IntegrationTests` execute application/worker logic through `RuntimeConnectionString` (`tunisia_app`), keeping `AdminConnectionString` strictly for fixture schema migrations and explicit trigger-tamper test helpers.
  - `TunisiaEInvoicing.Invoicing.IntegrationTests` & `TunisiaEInvoicing.Identity.IntegrationTests` remain on owner `ConnectionString` because they directly test owner-only DDL/trigger-disable mechanics (`DbImmutabilityRawSqlTests`), `TaxationDatabaseTests` seed insertions, and owner-only dev seeding (`IdentitySeedingIntegrationTests`).
- **Mutation Proof:** Adding `GRANT UPDATE ON TABLE audit.audit_logs TO tunisia_app` causes `RuntimeRole_IsBlockedWithSqlState42501_OnForbiddenDmlDdlTriggersSystemCatalogsAndSetRole` to fail immediately on `UPDATE audit.audit_logs`.
- **Limitation:** Non-owner `tunisia_app` limits damage from runtime SQL bugs or compromised app connections; it still cannot defeat a compromised `postgres`/superuser or database host administrator (`OPEN question 30`).
