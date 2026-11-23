# ADR 0001: Modular monolith for the e-invoicing module

## Status
Accepted (revised 2026-11-23: legal citations corrected, numbering rationale sourced, trade-offs added)

## Context
Legal constraints that shape the architecture (see `docs/specifications/regulatory-baseline-and-assumptions.md`):

1. **Uninterrupted numbering.** Invoices must be numbered in an uninterrupted series (Code TVA art. 18 § III.1) **[SOURCED]**. Per-tenant, per-year scope is our assumption (A03).
2. **Two signatures and a TTN reference.** An electronic invoice carries the issuer's signature, TTN's signature and a unique TTN reference (decree 2016-1066, art. 3) **[SOURCED]**.
3. **TTN is the registrar and archive** (art. 2, 6) and defines the message format (art. 5) **[SOURCED]**.
4. **Multi-tenant.** Several legal entities, each with its own matricule fiscal, certificate and counters (A08).
5. **Unreliable external gateway.** Submission needs retries, idempotency and dead-lettering.

Splitting numbering, invoicing and submission into separate services with separate databases would require distributed transactions or sagas. A failed saga could leave a number allocated to no invoice, which would break requirement 1.

## Decision
A **modular monolith** on .NET 10 / ASP.NET Core, one deployable, one PostgreSQL database.

Modules (bounded contexts): `Invoicing`, `Taxation`, `Compliance.Teif`, `Submission`, `Audit`, `Identity`.

**Issue transaction.** One local ACID transaction performs: validate the draft → lock the tenant's counter row (`SELECT … FOR UPDATE`) → assign the next number → seal the business content (content hash) → set state `Issued` → append the audit event → insert the outbox message. Signing and submission happen afterwards (ADR 0003).

**Boundary rules**

- Modules depend on each other only through public contracts (interfaces and DTOs) in a `*.Contracts` project; no cross-module EF navigation properties or foreign keys.
- Cross-module reactions use in-process domain events and the outbox, not shared tables.
- Enforced by architecture tests that fail the build on forbidden references.
- One schema per module inside the same database.
- **The one allowed cross-schema write path** is the Issue transaction, which writes Invoicing rows (invoice, counter), an Audit event and a Submission outbox message atomically. It does so through a shared unit of work (one connection and one transaction) owned by `Infrastructure.Shared`; modules do not open their own transactions for it **[ASSUMPTION]**. Confirm in Phase 3, because it decides whether each module gets its own `DbContext`.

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
