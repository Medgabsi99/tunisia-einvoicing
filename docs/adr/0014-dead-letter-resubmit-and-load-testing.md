# ADR 0014: Dead-Lettered Submission Resubmission (`OPEN Q25`) & Dockerized `k6` Load Testing

- **Status:** Accepted (Phase 10 Part B)
- **Date:** 2026-12-17
- **Deciders:** Tunisia E-Invoicing Engineering

---

## 1. Context

Two operational gaps remained after Phase 10 Part A:

1. **Dead-letter recovery (`OPEN question 25`, ADR 0008):** When `SubmissionWorker` exhausted `Submission:Worker:MaxAttempts` (default `6`), encountered a permanent transport/protocol/config error (`401`/`403`/`4xx` other than `408`/`425`/`429`), or hit a pre-send signature mismatch, the row transitioned to terminal `DeadLettered` while the invoice stayed in `Submitted`. An Admin had no safe API mechanism to recover after transient gateway outages, fixed firewall/key issues, or ambiguous gateway-accepted-but-response-lost timeouts — and repeating `POST /submit` returns `409 submission.already_submitted` by design (`A71`).
2. **Concurrency & throughput verification (`OPEN question 31`, ADR 0010):** Both `PostgresNumberSequenceAllocator` (`invoicing.number_sequences`) and `audit.audit_chain_heads` (`FOR UPDATE` trigger serialization) enforce strict per-tenant serialization locks. An automated load test is required to verify that concurrent mixed read/write/replay load neither introduces invoice numbering gaps/duplicates nor corrupts the per-tenant audit SHA-256 hash chain.

---

## 2. Part 1 — Safe Dead-Letter Resubmission (`ASSUMPTION A95`, resolves `OPEN question 25`)

### 2.1 HTTP Contract, Authorization, and Rate Limiting

- **Endpoint:** `POST /api/v1/invoices/{id}/submission/resubmit`
- **Authorization:** Requires explicit policy `"submission:resubmit"` (`RequireRole("Admin")`). `Accountant` and `Auditor` receive `403 Forbidden`; anonymous callers receive `401 Unauthorized`.
- **Rate Limiting:** Bound to `ExpensiveEndpointPolicy` (`RateLimiting:Expensive`, default `20` req/`60s` per user, returning `429` with `Retry-After` and `"rate_limit.exceeded"`).
- **Success Response (`202 Accepted`):** Sets `Location: /api/v1/invoices/{id}/submission` and returns `ResubmitSubmissionResponse` (`invoiceId`, `submissionId`, `status = "Submitted"`, `submissionState = "Pending"`, `resubmitCount`, `resubmittedAt`, `resubmittedByUserId`). `GET /api/v1/invoices/{id}/submission` also surfaces optional `resubmitCount`, `lastResubmittedAt`, and `lastResubmittedByUserId`.
- **Error Contract (RFC 9110 ProblemDetails):**
  - `400 request.invalid_id` / `request.unknown_property` / `request.malformed_json` (strict optional empty `{}` parser matching `/submit`)
  - `404 invoice.not_found` for missing or cross-tenant invoices (`AsNoTracking`, tenant query filter intact, zero `IgnoreQueryFilters`)
  - `409 submission.not_resubmittable` when invoice status is not `Submitted`, no submission record exists (`Signed`/never submitted), or submission state is not `DeadLettered` (`Pending`, `InFlight`, `Succeeded`, `Rejected`)
  - `409 submission.max_resubmits_exceeded` when `ResubmitCount >= Submission:Resubmit:MaxResubmits`

### 2.2 Idempotency-Key Safety Across Ambiguous Gateway Timeouts

A submission can reach `DeadLettered` after hitting client timeouts (`submission.gateway_timeout`) on an attempt where the gateway actually accepted, registered, and stored the outcome before the HTTP response reached `SubmissionWorker`.

- **Invariant:** `SubmissionRecord.Id` (`submissionId`) IS the gateway HTTP `Idempotency-Key` sent by `MockTtnGatewayClient` (`A64`, ADR 0008).
- **Decision:** `SubmissionService.ResubmitAsync` updates the **existing** `submission.submissions` row (`DeadLettered -> Pending`) **in place**, preserving `submission.Id` untouched while resetting only scheduling/claim state (`AttemptCount = 0`, `NextAttemptAt = now`, `ClaimToken = null`, `LeaseExpiresAt = null`, `LastErrorCode = null`) and recording operator provenance (`ResubmitCount++`, `LastResubmittedAt`, `LastResubmittedByUserId`).
- **Safety guarantee (and explicit limitation):** When the worker picks up the requeued submission, it re-sends the exact same `Idempotency-Key = submissionId` and signed XML bytes. An idempotent gateway (`MockTtnGateway`) replays the previously stored registration reference (`200 OK` + `Idempotent-Replayed: true`) instead of registering the invoice a second time (`MockTtnInMemoryStore.GetIssuedRegistrationsForDocument(sha256).Count == 1`). **Limitation:** replay safety relies entirely on the gateway honoring `Idempotency-Key` replay semantics — proven here **only** against `MockTtnGateway`, and **unknown** for the real TTN El Fatoora gateway (see `OPEN questions 2, 22, 23` in [regulatory-baseline-and-assumptions.md](../specifications/regulatory-baseline-and-assumptions.md)).

### 2.3 Atomicity, Concurrency Serialization, Caps & Audit History

1. **Row Lock & Concurrent Double-Click Safety:** Inside a single `IUnitOfWork` PostgreSQL transaction, `SubmissionService.ResubmitAsync` checks tenant-scoped invoice existence/status via `IInvoiceSubmissionStateService.GetInvoiceStatusAsync` (`AsNoTracking`), then locks the row with `SELECT id FROM submission.submissions WHERE tenant_id = @tenantId AND invoice_id = @invoiceId FOR UPDATE;` and calls `_dbContext.ChangeTracker.Clear()` before reloading via EF Core so cached columns are never reused. Under concurrent double-clicks, the second Admin transaction blocks until the first commits (`Pending`), observes `State == Pending`, and deterministically returns `409 submission.not_resubmittable`.
2. **Preserve Prior History & Atomic Audit (`ADR 0010`):** Existing `submission.submissions` and all prior `audit.audit_logs` rows (`InvoiceSubmissionQueued`, `SubmissionAttemptFailed`, `SubmissionDeadLettered`) remain untouched. Resubmission appends `InvoiceSubmissionResubmitted` with non-sensitive `Details` containing `SubmissionId`, `ResubmitCount`, `PriorAttempts`, `PreviousErrorCode`, and `ActorUserId` (`SubmissionId={id};ResubmitCount={n};PriorAttempts={m};PreviousErrorCode={code};ActorUserId={actorId}`; no email, JWT, XML, or receipt) **immediately before `CommitAsync()`** in the same `IUnitOfWork` transaction (enforced by `AuditCompletenessAndTamperTests`).
3. **Configurable Cap:** `Submission:Resubmit:MaxResubmits` (`SubmissionResubmitOptions`) defaults to `5` (`0..100` validated via `.ValidateOnStart()`). Migration `20261217120000_AddSubmissionResubmitTracking` adds `resubmit_count >= 0`, `last_resubmitted_at`, and `last_resubmitted_by_user_id` to `submission.submissions`.

### 2.4 Telemetry & Scope Boundaries

- **Domain Telemetry (`TunisiaEInvoicingTelemetry`):** Emits span `Submission.Resubmit` with lowercase tags `submission.outcome`, `submission.resubmit_count`, and (on rejection) `error.code`, plus counter `einvoicing.submission.resubmitted` (tags: `outcome`, `error.code`), recording zero invoice IDs, tenant IDs, or PII (`ADR 0013` redaction compliant). Note that `einvoicing.submission.resubmitted` is also incremented for rejected resubmit attempts (`outcome=rejected`), so dashboards and alerts counting actual requeues **must** filter `outcome=resubmitted`.
- **Web UI Scope:** Frontend component updates remain out of scope for Phase 10 Part B (`OPEN question 39`), except adding `"submission.not_resubmittable"` and `"submission.max_resubmits_exceeded"` to `openapi/problem-codes.json`, `problem-details.ts`, and regenerated `openapi.generated.ts` so `WebProblemCodesSyncTests` and `npm run api:types:check` stay synced.
- **Compose Smoke & CI:** `scripts/smoke-test.ps1` and `ci.yml` stay unmodified because `mock-ttn` only triggers dead-letter behavior on deterministic terminal suffixes (`9996`–`9999`) unreachable by sequential gapless `FAC-YYYY-000001+` smoke runs without artificial failure-injection switches; full dead-letter + resubmit + single-registration replay coverage lives in `SubmissionIntegrationTests` and `InvoiceSubmissionApiIntegrationTests`.

### 2.5 Rejected Alternatives

| Alternative | Why Rejected |
| --- | --- |
| **Auto-retry `DeadLettered` rows forever** | Defeats dead-letter circuit breaking, floods broken gateways/logs indefinitely, and prevents operator intervention (`ADR 0008`). |
| **Delete or insert a second `submission.submissions` row with a new `Guid` ID** | Generates a new gateway `Idempotency-Key`, risking double registration at TTN after an ambiguous accepted-but-response-lost timeout; deleting a row violates audit/attempt continuity. |
| **Re-sign / replace XML before resubmit** | An invoice in `Submitted` status is legally issued and cryptographically signed (`A67`); mutating XML breaks the signed document hash. |
| **Reset `AttemptCount` automatically from HTTP `GET /submission`** | Read requests must remain side-effect-free and un-audited (`A75`). |

---

## 3. Part 2 — Dockerized `k6` Load Test & Integrity Verification (`ASSUMPTION A96`)

### 3.1 Tooling Choice: Pinned Containerized `grafana/k6` Over `NBomber`

- **Decision:** Run load scenarios in a pinned container image (`grafana/k6:0.55.0` in `loadtest/run-loadtest.ps1`) with scripts under `loadtest/k6/` and orchestration in `loadtest/run-loadtest.ps1`. Note: tag pullability could not be verified from the restricted authoring host due to Docker Hub TLS `x509` interception and must be exercised on a native/CI runner.
- **Why not `NBomber`?** `NBomber` introduces extra NuGet dependencies, licensing considerations, and load-harness code inside `TunisiaEInvoicing.sln` (violating clean production/test dependency isolation and risk-free vulnerability scanning). Black-box `k6` tests the actual containerized API binary over real TCP/HTTP against Compose PostgreSQL + `MockTtnGateway`, completely decoupled from `.sln` and default CI jobs.

### 3.2 Rate-Limit Override File & Network Targeting

- **Opt-in `docker/docker-compose.loadtest.yml`:** Layered **only** during explicit load tests (`docker compose -f docker/docker-compose.yml -f docker/docker-compose.loadtest.yml`). It overrides `RateLimiting__Login__PermitLimit` (`10000`), `RateLimiting__Login__ConcurrencyLimit` (`1000`), `RateLimiting__Global__PermitLimit` (`100000`), and `RateLimiting__Expensive__PermitLimit` (`50000`) via `ApiRateLimitingOptions` environment variables so synthetic throughput tests do not immediately hit `429 rate_limit.exceeded`. Default rate limits in `appsettings.json` and `docker/docker-compose.yml` stay unchanged.
- **Direct API targeting (bypassing `nginx`):** `loadtest/k6/invoice-lifecycle.js` targets `http://127.0.0.1:8080` by default for native k6, while `loadtest/run-loadtest.ps1` attaches `k6` to the Compose network with `BASE_URL=http://api:8080` so cross-platform Docker runs hit `api` directly without routing through `nginx` (where all callers share nginx's single bridge `$remote_addr` in `X-Forwarded-For`, per `ADR 0013` known limits).
- **Single-login `setup()` & JWT TTL refresh:** `setup()` authenticates once per role (`Admin`, `Accountant`, `Auditor`) using `DEV_SEED_PASSWORD` read silently from env/`docker/.env`. VUs reuse cached tokens and refresh only near `Identity:Jwt:ExpirationMinutes` expiry (`expiresIn - 90s`), keeping login overhead out of steady-state request timings.

### 3.3 Open-Model Scenarios, Thresholds & Post-Run Integrity Checks

`loadtest/k6/invoice-lifecycle.js` uses `constant-arrival-rate` executors (`read_mix` `6/s`, `write_flow` `2/s` covering `POST /invoices` -> `/issue` -> `/sign` -> `/submit`, `idempotent_replay` `1/s` on a seeded `Idempotency-Key`; default `60s`) so fixed VU queuing cannot mask latency spikes under PostgreSQL lock contention (**avoiding coordinated omission**). Intentional 404 probes use `http.expectedStatuses(404)` so thresholds assert `server_5xx == 0`, `unexpected_http_errors < 1%`, `http_req_failed < 1%`, and modest local-laptop p95 bounds.

After `k6` exits, `loadtest/run-loadtest.ps1` enforces three mandatory **integrity checks** (`PASS`/`FAIL`, non-zero exit on failure):
1. **Progress-based worker drain (zero failures):** Polls `submission.submissions` until `Pending (1) + InFlight (2)` reaches `0`, printing `backlogAtK6End`, `drainSeconds`, `drainedDuringWindow`, and `observedTerminalPerSec`, and **fails** if remaining count stops decreasing for `-SubmissionStallTimeoutSeconds` (`60s` default), total drain exceeds `-SubmissionDrainMaxSeconds` (`900s` default; `-SubmissionDrainTimeoutSeconds` kept as alias), or `Rejected (4)` / `DeadLettered (5)` count is `> 0` (printing `succeeded`, `rejected`, and `deadLettered` counts). Note: `MockTtnGateway` injects deterministic faults on invoice sequence suffixes `9996`–`9999` (`9996` `429`, `9997` delayed `200`, `9998` `503`×2, `9999` `422` reject).
2. **Audit hash-chain proof:** Calls `GET /api/v1/audit/verify` as `Auditor` and requires HTTP `200`, `isValid == true`, `entryCount > 0`, and `brokenSequenceNumber == null`.
3. **Gapless unique invoice numbering proof:** Queries `invoicing.number_sequences` `FULL OUTER JOIN` `invoicing.invoices` inside `db` via `psql` and asserts zero duplicates, `min_seq == 1`, `invoice_count == distinct_count == max_seq == last_value` across every `(series, fiscal_year)` group.

### 3.4 What the Load Test Proves — and Does NOT Prove

- **Proves:** Under concurrent mixed read/write/idempotent traffic, the API sustains zero unhandled `5xx` errors, PostgreSQL row locks (`number_sequences`, `audit_chain_heads`) maintain strictly gapless/unique numbering and valid SHA-256 hash-chain linkage, and background workers drain submitted work cleanly.
- **Does NOT prove:** Production cloud capacity, horizontal multi-replica behavior (in-memory rate limiters still belong to `OPEN question 38`), or real TTN El Fatoora / ANCE / HSM / network latency profiles (all outbound submissions run locally against `MockTtnGateway`).

**Measured capacity finding (author's laptop, `MOCK` gateway, local single run per profile):** On **Intel Core i7-12650H (10 cores / 16 threads)**, **32 GB RAM**, **Windows 11 Pro**, and **Docker Desktop (Server 29.10.1)** running **`grafana/k6:0.55.0`** against `MockTtnGateway` under default worker settings (`Submission:Worker:BatchSize = 5`, `Submission:Worker:PollInterval = 00:00:05`, coupled with `Submission:Worker:LeaseDuration = 00:02:00` and `Submission:Gateway:AttemptTimeout = 00:00:10` via `BatchSize * (AttemptTimeout + 10s) < LeaseDuration`):
- **Profile A — Default (`read 6/s`, `write 2/s`, `replay 1/s`, `60 s`):** `1310` requests (`21.48 req/s`), `543` iterations, `1365/1365` checks (`100%`), `0` failed, `0` `5xx`; p95 `http_req_duration = 22.37 ms` (`read_mix = 15 ms`, `write_flow = 90 ms`, `idempotent_replay = 11 ms`); post-run backlog `62` drained in `64.66 s` (`0.96` terminal submissions/s) to `121` `Succeeded`, `0` rejected, `0` dead-lettered; `audit/verify` valid (`611` entries) and `FAC-2026` gapless/unique (`count=121, distinct=121, min=1, max=121, sequence last=121`).
- **Profile B — Heavy (`read 30/s`, `write 10/s`, `replay 5/s`, `60 s`):** `6489` requests (`106.67 req/s`), `2701` iterations (`1` dropped iteration), `6783/6783` checks (`100%`), `0` failed, `0` `5xx`; p95 `http_req_duration = 22.42 ms` (`read_mix = 15 ms`, `write_flow = 81 ms` with `997 ms` max, `idempotent_replay = 11 ms`); post-run backlog `540` drained in `547.32 s` (`0.99` terminal submissions/s) to `600` `Succeeded`, `0` rejected, `0` dead-lettered; `audit/verify` valid (`3006` entries) and `FAC-2026` gapless/unique (`count=600, distinct=600, min=1, max=600, sequence last=600`).

While the synchronous HTTP API path sustained `10 flows/s` at low latency (`81–90 ms` `write_flow` p95), the single default `SubmissionWorker` processes batches sequentially at `~1 submission/s`, causing high-write bursts to queue in `Pending` and drain asynchronously after traffic subsides (motivating progress-based drain bounds `-SubmissionStallTimeoutSeconds = 60` and `-SubmissionDrainMaxSeconds = 900` in `run-loadtest.ps1`). Scaling worker throughput in deployment requires tuning `Submission:Worker:BatchSize`, `PollInterval`, `LeaseDuration`, and `AttemptTimeout` within validator bounds and/or running multiple API replicas whose workers safely share `submission.submissions` concurrently via PostgreSQL `FOR UPDATE SKIP LOCKED` with per-claim `claim_token` leases (`ADR 0008 §5`, `SubmissionWorker.ClaimRowsAsync`) — tracked under `OPEN question 41`. These local single-run laptop numbers apply solely to Compose + `MockTtnGateway` and are not a production capacity claim.

---

## 4. Related Open Questions & Follow-ups

- Resolves **`OPEN question 25`** (dead-lettered submission recovery & resubmit rules).
- Tracks **`OPEN question 39`** (Angular Web UI screen/confirmation modal for Admin `/submission/resubmit`), **`OPEN question 40`** (business/fiscal workflow for permanently `Rejected` or `MaxResubmits`-exhausted invoices), and **`OPEN question 41`** (production submission-worker sizing, concurrency/batch tuning, and backlog-depth/age alerting via `ADR 0013` OpenTelemetry metrics).
- Manual GitHub Actions smoke execution lives in opt-in `.github/workflows/loadtest.yml` (`workflow_dispatch` only, never triggered on `push` or `pull_request`).
