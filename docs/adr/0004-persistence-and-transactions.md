# ADR 0004: Persistence and transactions

Status: Accepted (written retroactively after Phase 3; describes the implemented design)

## Context

Phase 3 introduced PostgreSQL persistence for several modules. Four questions needed a decision: how modules own their data, how one business operation (issuing an invoice) stays atomic across modules, how tenants are isolated, and how concurrent writers are controlled. ADR 0001 forbids module-to-module implementation references, and ADR 0003 requires the issue operation (number allocation, state change, audit entry, outbox row) to be one transaction.

## Decision

**1. One DbContext per module, one schema per module.**
Each module owns its DbContext, entity configurations, migrations and schema (`invoicing`, `taxation`, `audit`, `identity`, and `submission` added in Phase 7; `Compliance.Teif` and `Documents` own no database schema). Domain and persistence types stay `internal`; only `*ModuleExtensions` is public (ADR 0001 Rule 4). Contracts projects have no EF Core or ASP.NET Core reference (Rule 2). Each module has its own migration history table inside its own schema.

**2. Shared unit of work for cross-module atomicity.**
`IUnitOfWork` in `Infrastructure.Shared` owns one scoped database connection and transaction. Module DbContexts enlist in it, so Invoicing, Audit and the outbox write through the same connection and the same transaction. The unit of work does not save changes itself: callers call `SaveChanges` on each enlisted context, and `CommitAsync` then commits the shared transaction (or `RollbackAsync` undoes all of it). A module reaches another only through a Contracts interface (for example `IAuditLogWriter`), never through its implementation. The issue operation (`IssueInvoiceService`) begins the transaction, locks the draft row, allocates the number, applies the domain transition, writes the audit entry and the outbox row, then commits; any exception rolls everything back. Isolation level is `READ COMMITTED` (the Npgsql default), asserted by an integration test, because the row locks used for numbering and credit-note checks rely on it.

**3. Multi-tenancy by global query filter on `TenantId` (ASSUMPTION A19).**
An `ITenantContext` in `Infrastructure.Shared` supplies the current tenant. EF global query filters on tenant-owned entities apply it to every query. Taxation reference data (VAT rates, fiscal stamps) is global and has no tenant column (A25). The only development resolver, `DevTenantContext`, is registered in the Development environment only. `IgnoreQueryFilters` is confined to a short allow-list (the administrative invoice query handler and the Identity login lookup, ADR 0005) and enforced by an IL-scanning architecture test (Rule 5, with a non-vacuity test). Postgres row-level security was considered and not implemented: it gives defence in depth at the database but needs per-connection tenant settings and complicates pooling and the shared unit of work. It is recorded as open question 10 in the baseline.

**4. Optimistic concurrency with `xmin`.**
Invoices use PostgreSQL's `xmin` system column as the concurrency token. Business-critical sequences (invoice numbers) and cross-row invariants (credit-note totals) use pessimistic row locks inside the issue transaction, as described in ADR 0003 and baseline A22 and A26.

**5. Storage choices.**
Aggregate sub-structures that are read and written as a unit (line results, VAT summaries) are stored as jsonb (A20); money is `numeric(18,3)`; enums are `smallint` with CHECK constraints; timestamps are `timestamptz` in UTC. Database constraints and triggers (ADR 0003, A24) back the domain invariants as defence in depth; they protect against application bugs and mistaken SQL, not against a superuser or table owner.

**6. Migrations & Runtime DB Role Separation.**
Migrations are committed per module. In Phase 10 Part C ([ADR 0015](0015-database-identities-and-least-privilege.md)), HTTP host startup never runs migrations; instead, a dedicated CLI mode (`--migrate`, invoked in Compose by the one-shot `migrate` service) connects using owner credentials (`ConnectionStrings:Migrations`), runs `IDbMigrationRunner` + idempotent least-privilege grant reconciliation (`DatabaseRuntimeRoleProvisioner`), and optionally seeds `Development` data (`SEED_DEV_USERS=true`), while the API and background workers connect exclusively via non-owner `ConnectionStrings:Runtime` (`tunisia_app`) and fail closed if `Runtime` is missing. `PendingModelChangesWarning` is not suppressed, and integration tests fail when models and migrations diverge.

## Alternatives considered

- **One shared DbContext.** Simpler transactions, but one model and one migration stream for every module; it would erase the module boundary ADR 0001 exists to protect.
- **Distributed transactions or sagas between module databases.** Unnecessary inside one deployable and one PostgreSQL instance; the outbox pattern covers later asynchronous integration.
- **Database-per-module.** Stronger isolation but no atomic issue transaction without a distributed protocol.
- **Row-level security now.** Deferred (see decision 3).

## Consequences

**Positive**
- The issue operation is atomic across modules without breaking module boundaries, and tests prove atomic commit and rollback.
- Tenant filtering is automatic and its bypass is controlled and tested.
- The design can later split into services along the schema boundaries.

**Negative / limits**
- Tenant isolation is enforced by the application layer. A bug or raw SQL bypassing EF could cross tenants until row-level security is added.
- All modules share one PostgreSQL instance and one connection per request scope.
- The shared unit of work couples modules to `Infrastructure.Shared`, which is allowed by ADR 0001 but must stay free of module logic.