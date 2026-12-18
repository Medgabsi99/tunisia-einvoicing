# ADR 0001: Modular monolith for the e-invoicing module

## Status
Accepted (revised 2026-11-23: legal citations corrected, numbering rationale sourced, trade-offs added)

## Context
Legal constraints that shape the architecture (see `docs/specifications/regulatory-baseline-and-assumptions.md`):

1. **Uninterrupted numbering.** Invoices must be numbered in an uninterrupted series (Code TVA art. 18 § III.1) **[SOURCED]**. Per-tenant, per-year scope is our assumption (A03).
2. **Signatures, TTN reference, and adhesion declaration.** Under **Code TVA art. 18 § II ter [SOURCED]** and **Décret gouvernemental n° 2016-1066 du 15 août 2016, art. 3 (JORT n° 69, pp. 2653–2655) [SOURCED]**, an electronic invoice must carry the electronic signature of the issuer or an authorised person, TTN's electronic signature, and a unique readable reference issued by TTN; under **art. 4 [SOURCED]**, issuers file an administration declaration plus TTN adhesion attestation with the tax service outside software (`A50`; optional tenant onboarding fields remain **OPEN question 14**).
3. **TTN is the registrar, archiver, and format authority.** **Décret n° 2016-1066 [SOURCED]** assigns automated system management to Tunisie Tradenet (`TTN`, art. 2), grants TTN format authority (`cahier des charges` art. 1; electronic message format art. 5), assigns registration and archiving to TTN (art. 6) plus Ministry of Finance delivery (art. 8), and exempts users from keeping paper copies (art. 12); technical TEIF XSD details remain **[REPORTED / OPEN]** (`OPEN question 1`).
4. **Multi-tenant.** Several legal entities, each with its own matricule fiscal, certificate and counters (A08).
5. **Unreliable external gateway.** Submission needs retries, idempotency and dead-lettering.

Splitting numbering, invoicing and submission into separate services with separate databases would require distributed transactions or sagas. A failed saga could leave a number allocated to no invoice, which would break requirement 1.

## Decision
A **modular monolith** on .NET 10 / ASP.NET Core, one deployable, one PostgreSQL database.

Modules (bounded contexts): `Invoicing`, `Taxation`, `Compliance.Teif`, `Submission`, `Audit`, `Identity` *(plus `Documents`, added in Phase 8 Part A per [ADR 0009](0009-pdf-qr-document-generation.md))*.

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

*(Rules R6–R8—JWT lifetime/TimeProvider guard, shared test-factory worker disablement, and `BackgroundTenantContext.SetTenant` confinement—were added in subsequent phases; see [docs/architecture.md](../architecture.md#enforced-architecture-rules-r1r8).)*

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
