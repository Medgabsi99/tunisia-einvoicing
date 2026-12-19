# Architecture Decision Records (ADRs)

This directory records the architectural decisions behind the Tunisia E-Invoicing (El Fatoora / TTN) **prototype**. Every ADR distinguishes between sourced legal provisions, reported secondary claims, design assumptions, and open questions awaiting TTN's official technical dossier.

## How to read these

- **Single source of truth for assumptions and unknowns:** See the [Regulatory Baseline & Assumptions](../specifications/regulatory-baseline-and-assumptions.md) (`A01`–`A101`, `OPEN 1`–`48`).
- **System overview & diagrams:** See [docs/architecture.md](../architecture.md).
- **Evolution & amendments:** Earlier ADRs preserve their original phase context and are amended in place (or superseded in part by later ADRs—for example, ADR 0015 resolves ADR 0004/0010's owner-role deferral, ADR 0014 resolves `OPEN 25`, and ADR 0013 adds rate limiting referenced in ADR 0010).
- **Prototype honesty:** Placeholder TEIF XML (`urn:example:einvoicing:placeholder:v0`), interim XMLDSig signing, `mock-v0` QR codes, and `MockTtnGateway` are explicitly marked as **MOCK** and are not TTN-accredited.

## ADR Index

| # | Title | Status | Date | One-line decision |
| --- | --- | --- | --- | --- |
| [0001](0001-modular-monolith-architecture.md) | Modular monolith for the e-invoicing module | Accepted | Revised 2026-11-23 | Build one .NET 10 deployable on one PostgreSQL DB with isolated modules, `*.Contracts` boundaries, and architecture rules (`R1`–`R5`, extended to `R8`). |
| [0002](0002-teif-compliance-anti-corruption-layer.md) | Anti-corruption layer for TEIF and the TTN gateway | Accepted | Revised 2026-11-23 | Isolate TEIF XML, signing, gateway HTTP, and visible seal behind ports using honest `Placeholder*` / `mock` implementations. |
| [0003](0003-issue-transaction-and-signing-boundary.md) | What happens inside the Issue transaction, and where signing lives | Accepted | 2026-11-23 (amended 2026-11-25, 2026-12-03) | Keep issuance fast and DB-local (validate, number, hash, audit, outbox); run signing and submission outside the counter-lock transaction. |
| [0004](0004-persistence-and-transactions.md) | Persistence and transactions | Accepted | Retroactive after Phase 3 (updated Phase 10 Part C) | One `DbContext` and PostgreSQL schema per persisted module, shared `IUnitOfWork` (`READ COMMITTED`), EF tenant query filters, and `xmin` concurrency. |
| [0005](0005-authentication-authorization-and-tenant-resolution.md) | Authentication, authorization and tenant resolution | Accepted | 2026-11-25 (amended 2026-11-26) | In-app identity store, pinned `RS256` short-lived JWTs, default-deny `RequireRole` policies, and strict `tenant_id` claim resolution. |
| [0006](0006-invoice-api-design.md) | Invoice API design | Accepted | 2026-11-26 – 2026-12-07 | Strict DTOs rejecting unknown fields, server-side supplier profile, `Idempotency-Key` + cleanup worker, `ETag`/`If-Match`, and `ProblemDetails` `code` contract. |
| [0007](0007-teif-placeholder-signing-and-key-custody.md) | Placeholder TEIF XML, interim XMLDSig signing, and key custody | Accepted | 2026-12-03 | Deterministic hardened placeholder XML (`2 MiB` cap), enveloped interim XMLDSig (not XAdES), and fail-closed PFX custody outside Dev/Testing. |
| [0008](0008-ttn-submission-architecture.md) | TTN submission architecture (mock gateway) | Accepted | 2026-12-04 (amended 2026-12-07) | Standalone `MockTtnGateway`, submission-owned `FOR UPDATE SKIP LOCKED` queue with `claim_token` leases, and compact `RS256` mock receipt verification. |
| [0009](0009-pdf-qr-document-generation.md) | On-Demand Informative PDF & MOCK QR Generation (`Documents`) | Accepted | 2026-12-07 | On-demand QuestPDF `2025.1.0` + QRCoder `1.6.0` informative PDFs with `mock-v0` QR, bilingual MOCK notice, `500`-line cap, and bounded timeout. |
| [0010](0010-audit-trail-hardening.md) | Audit Trail Hardening, Completeness Gate, & Per-Tenant Tamper-Evident Hash Chain | Accepted | 2026-12-08 | Atomic state-change-only auditing, route/status coverage gate, per-tenant SHA-256 hash chain, and `REPEATABLE READ` verification endpoint. |
| [0011](0011-web-ui-angular.md) | Web UI — Angular Architecture, Auth/Session Handling, Hosting, & i18n | Accepted | 2026-12-09 | Angular `22.3.x` + Node `26.x`, in-memory JWT storage, same-origin proxy (no CORS), zero-dependency OpenAPI codegen, and FR/EN i18n. |
| [0012](0012-web-ui-write-flows-hosting-e2e.md) | Web UI Write Flows, Polling, Downloads, Unprivileged Nginx Hosting, & E2E | Accepted | 2026-12-10 | Full invoice/audit/profile UI, bounded 5m polling, deferred blob cleanup, unprivileged `nginx` (`127.0.0.1:4200`), opt-in `ForwardedHeaders`, and Playwright E2E. |
| [0013](0013-observability-and-rate-limiting.md) | OpenTelemetry Observability & General API Rate Limiting | Accepted | 2026-12-16 | Opt-in OTLP traces/metrics with span/event redaction, no public `/metrics`, `Login`/`Global`/`Expensive` rate limiters, and loopback `observability` profile. |
| [0014](0014-dead-letter-resubmit-and-load-testing.md) | Dead-Lettered Submission Resubmission (`OPEN Q25`) & Dockerized `k6` Load Testing | Accepted | 2026-12-17 | Admin-only idempotency-preserving dead-letter resubmit (`FOR UPDATE`, max 5) plus out-of-solution `k6` load test with drain/audit/gapless checks. |
| [0015](0015-database-identities-and-least-privilege.md) | Database Identities Separation & Least-Privilege Runtime Role | Accepted | 2026-12-18 | Separate `--migrate` owner role (`Migrations`) from non-owner `tunisia_app` runtime role (`Runtime`), `SECURITY DEFINER` audit trigger, and fail-closed startup. |
| [0016](0016-container-hardening-and-supply-chain.md) | Container Hardening & Supply Chain Controls | Accepted | 2026-12-19 | `4 KiB` `/auth/login` cap, `read_only` rootfs + minimal `/tmp` `tmpfs` (`migrate`/`mock-ttn`/`api`/`web`), `@sha256` base-image pinning (8 images), Trivy CI scan + 30d CycloneDX SBOM, and Dependabot. |
