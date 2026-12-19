# Tunisia E-Invoicing — Project Summary
- **What:** Full-stack **prototype** (MOCK TTN gateway, placeholder TEIF XML, interim XMLDSig—not accredited) modeling Tunisian e-invoicing under Code de la TVA art. 18 & Décret 2016-1066.
- **Stack:** .NET 10, ASP.NET Core, EF Core, PostgreSQL 16, QuestPDF/QRCoder, OpenTelemetry, Angular 22.3 (Node 26 LTS), nginx-unprivileged, Docker Compose, k6, Playwright.
- **Scale:** 7 bounded-context modules, 30 `.csproj` projects (17 src / 13 test), 16 ADRs, 101 documented assumptions (`A01`–`A101`), 48 tracked open questions, 46 synced `ProblemDetails` codes.
- **Decision 1 (Boundaries):** Modular monolith enforcing Rules `R1`–`R8` via IL/reflection architecture tests (no cross-module impl refs, `IgnoreQueryFilters` allow-list, tenant isolation).
- **Decision 2 (Integrity):** Single `READ COMMITTED` `IUnitOfWork` transaction allocates gapless `FAC-YYYY-NNNNNN` numbers, seals `ContentHash` (`V2`), and writes outbox + audit atomically.
- **Decision 3 (Tamper-evidence):** Append-only PostgreSQL audit trail with `SECURITY DEFINER` SHA-256 hash chain, `REPEATABLE READ` C# verification, and non-owner `tunisia_app` runtime DB role (`42501`).
- **Decision 4 (Resilience):** Leased `FOR UPDATE SKIP LOCKED` submission worker (`claim_token` fencing), compact `RS256` mock receipt pinning, and idempotency-preserving Admin dead-letter resubmit.
- **Decision 5 (Security & UI):** Pinned `RS256` JWTs in memory (zero WebStorage), strict CSP same-origin nginx proxy (no CORS), OTel span/event redaction, and `Login`/`Global`/`Expensive` rate limiters.
- **Verified (local/MOCK):** `784` .NET tests (2026-12-19 native), `53/54` Vitest (1 untouched 500-line test timed out at `21.2s`/`20s`), `2` codegen (`0` drift), `47` smoke (`read_only` probes), `3` Playwright; k6 heavy run (single laptop, MOCK): `6489` req, `0` 5xx, `write_flow` p95 `81 ms`, `600` gapless invoices, `3006` valid audit entries.
