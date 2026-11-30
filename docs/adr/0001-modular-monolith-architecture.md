# ADR 0001: Modular monolith for the e-invoicing module

## Status
Accepted (revised 2026-11-23: legal citations corrected, numbering rationale sourced, trade-offs added)

## Context
Legal constraints that shape the architecture (see `docs/specifications/regulatory-baseline-and-assumptions.md`):

1. **Uninterrupted numbering.** Invoices must be numbered in an uninterrupted series (Code TVA art. 18 § III.1) **[SOURCED]**. Per-tenant, per-year scope is our assumption (A03).
2. **Electronic signatures and registration reference.** Under **Code TVA art. 18 § II ter [SOURCED]**, an electronic invoice must carry the issuer's electronic signature(s), be registered with the authorised body, and carry a unique reference issued by the authorised body; dual-signature flow and TTN onboarding data (`OPEN question 14`) are based on procedural/secondary sources **[REPORTED / OPEN]** while the article-level text of Décret n° 2016-1066 remains unverified.
3. **Registrar / message format / archiving.** Registration with the authorised body is statutory (**Code TVA art. 18 § II ter [SOURCED]**); TTN ("El Fatoora") message format ownership and issuer-side archiving obligations remain unverified against the unread article-level text of Décret n° 2016-1066 (**[REPORTED / OPEN]**, `OPEN questions 1, 18`).
4. **Multi-tenant.** Several legal entities, each with its own matricule fiscal, certificate and counters (A08).
5. **Unreliable external gateway.** Submission needs retries, idempotency and dead-lettering.

Splitting numbering, invoicing and submission into separate services with separate databases would require distributed transactions or sagas. A failed saga could leave a number allocated to no invoice, which would break requirement 1.

## Decision
A **modular monolith** on .NET 10 / ASP.NET Core, one deployable, one PostgreSQL database.

Modules (bounded contexts): `Invoicing`, `Taxation`, `Compliance.Teif`, `Submission`, `Audit`, `Identity`.

**Issue transaction.** One local ACID transaction performs: validate the draft → allocate the next number from the tenant/series/year counter row (row lock via INSERT … ON CONFLICT DO UPDATE … RETURNING, A22) → seal the business content (content hash) → set state `Issued` → append the audit event → insert the outbox message. Signing and submission happen afterwards (ADR 0003).

**Boundary rules**

- Modules depend on each other only through public contracts (interfaces and DTOs) in a `*.Contracts` project; no cross-module EF navigation properties or foreign keys.
- Cross-module reactions use in-process domain events and the outbox, not shared tables.
- Enforced by architecture tests that fail the build on forbidden references.
- One schema per module inside the same database.
- **The one allowed cross-schema write path** is the Issue transaction, which writes Invoicing rows (invoice, counter), an Audit event and a Submission outbox message atomically. It does so through a shared unit of work (one connection and one transaction) owned by `Infrastructure.Shared`; modules do not open their own transactions for it **[ASSUMPTION]**. Confirmed in Phase 3: each module has its own DbContext, coordinated by the shared unit of work (ADR 0004).

## Enforced architecture rules

These rules are enforced by the architecture tests (`ModuleBoundaryTests`). Each has a proof test that fails on a violating input.

1. **Rule 1:** a module implementation assembly references no other module's implementation, only its `*.Contracts`.
2. **Rule 2:** `*.Contracts` assemblies reference no module implementation, `Infrastructure.Shared`, EF Core or ASP.NET Core.
3. **Rule 3:** module assemblies do not reference the Api host.
4. **Rule 4:** the only public types in a module implementation assembly are `*ModuleExtensions`.
5. **Rule 5:** `IgnoreQueryFilters` may be called only from allow-listed types: `AdministrativeInvoiceQueryHandler` (Invoicing) and `AuthenticationService` (Identity login lookup, ADR 0005). Enforced by an IL scan with a non-vacuity test.

## Consequences

**Positive**

- A rolled-back Issue consumes no number: allocation and issuance commit or fail together.
- No distributed tracing, service mesh or per-service CI to operate.
- Fast, deterministic integration tests with `WebApplicationFactory` + Testcontainers.
- A module can later be extracted (the `Submission` worker is the likely first) because its boundary is already a contract.

**Negative / trade-offs**

- **The counter-row lock serialises issuance per tenant.** Throughput per tenant is bounded by the Issue transaction time. Acceptable for SME volumes; the load test must measure it and the README must state the result honestly. Mitigations if needed: shorten the transaction (no signing or network I/O inside it), batch issuance.
- **Once Issued, a number is consumed even if TTN later rejects the invoice** (A03, A09). The series stays uninterrupted, but rejected invoices need a defined handling path (open question 5).
- Boundary discipline relies on tooling (architecture tests), not on the network.
- All modules share one connection pool and one failure domain.
