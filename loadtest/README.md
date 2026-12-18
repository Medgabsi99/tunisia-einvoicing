# Tunisia E-Invoicing — k6 Load Test & Concurrency Integrity Suite

Self-contained load test using a pinned **`grafana/k6:0.55.0`** container image (excluded from `TunisiaEInvoicing.sln` and default PR/push CI jobs).

> [!WARNING]
> **Local MOCK gateway & load-test rate-limit override only.**
> `docker/docker-compose.loadtest.yml` raises `RateLimiting__Login__*`, `RateLimiting__Global__PermitLimit`, and `RateLimiting__Expensive__PermitLimit` so k6 traffic is not throttled by HTTP 429 during synthetic benchmarks. **Never deploy `docker-compose.loadtest.yml` outside isolated local load testing.**
> All traffic targets the MOCK TTN gateway (`MockTtnGateway`) — not the real El Fatoora / TTN production or sandbox system.

---

## Why This Design

1. **Direct API targeting (`http://api:8080` on the Compose network / `http://127.0.0.1:8080` on host)**: avoids routing anonymous callers through `nginx`, where every caller shares nginx's single bridge `$remote_addr` in `X-Forwarded-For`.
2. **Open-model arrival rate (`constant-arrival-rate`)**: fixed iteration arrival rates (`read_mix`, `write_flow`, `idempotent_replay`) prevent coordinated omission when PostgreSQL row locks (`invoicing.number_sequences` and `audit.audit_chain_heads` `FOR UPDATE`) increase tail latency.
3. **One login per role + JWT expiry handling**: `setup()` authenticates `Admin`, `Accountant`, and `Auditor` once via `/api/v1/auth/login`. Each VU refreshes its cached token only if runtime approaches JWT expiry (`Identity:Jwt:ExpirationMinutes`, default `15m`).
4. **Post-run database & audit integrity verification** (the real correctness guarantee):
   - Runs a **progress-based worker drain** polling `submission.submissions` until `Pending` + `InFlight` hits `0` (printing `backlogAtK6End`, `drainSeconds`, `drainedDuringWindow`, and `observedTerminalPerSec`, plus `succeeded`/`rejected`/`deadLettered`), failing if the pending backlog does not decrease for `-SubmissionStallTimeoutSeconds` (default `60s`), if total drain exceeds `-SubmissionDrainMaxSeconds` (default `900s`; `-SubmissionDrainTimeoutSeconds` kept as alias), or if `rejected > 0` / `deadLettered > 0`.
   - Calls `GET /api/v1/audit/verify` as `Auditor` and requires `isValid == true`.
   - Executes `psql` inside `db` as `$POSTGRES_USER` (`postgres`, the Compose DB owner role configured in `docker/.env`, while runtime HTTP traffic inside `k6` uses non-owner `tunisia_app` via `ConnectionStrings__Runtime`) verifying that every `(series, fiscal_year)` invoice number sequence for the seeded tenant is strictly unique and **gapless** (`invoice_count == distinct_count == max_seq == number_sequences.last_value` and `min_seq == 1`).

---

## Prerequisites

1. Copy `.env.example` to `docker/.env` and set:
   - `POSTGRES_PASSWORD=<your-owner-db-password>`
   - `RUNTIME_DB_PASSWORD=<your-runtime-db-password>`
   - `MOCK_TTN_API_KEY=<random-hex-key>`
   - `APPLY_MIGRATIONS=true`
   - `SEED_DEV_USERS=true`
   - `DEV_SEED_PASSWORD=<your-dev-seed-password>`
2. Ensure Docker Engine is running.
   *(Note: image tag `grafana/k6:0.55.0` is pinned in [`loadtest/run-loadtest.ps1`](loadtest/run-loadtest.ps1); verify pullability from an unrestricted Docker host — it could not be pulled on the restricted authoring host because Docker Hub TLS failed with `x509`.)*

---

## Running the Load Test

Default laptop-friendly run (~60s total: `6 req/s` read mix, `2 flows/s` full draft->issue->sign->submit lifecycle, `1 req/s` idempotent replay). The script is compatible with **Windows PowerShell 5.1** and fails the drain check on stall (`>= 60s` without progress), max timeout (`>= 900s`), or any `Rejected`/`DeadLettered` rows (note: `MockTtnGateway` injects deterministic faults on invoice sequence suffixes `9996`–`9999`):

```powershell
.\loadtest\run-loadtest.ps1
```

Or with PowerShell 7+:

```powershell
pwsh -NoProfile -File .\loadtest\run-loadtest.ps1
```

Custom duration, rates, or progress-drain bounds (backed inside k6 by `LOADTEST_DURATION`, `READ_RATE`, `WRITE_RATE`, `REPLAY_RATE`, plus host-side `-SubmissionStallTimeoutSeconds` [default `60`] and `-SubmissionDrainMaxSeconds` [default `900`]):

```powershell
.\loadtest\run-loadtest.ps1 -Duration 90s -ReadRate 10 -WriteRate 3 -ReplayRate 2 -SubmissionStallTimeoutSeconds 90 -SubmissionDrainMaxSeconds 1200
```

Expected drain output prints the measured backlog at k6 completion, total drain duration, and observed terminal throughput:

```text
Drain metrics: backlogAtK6End=<n>, drainSeconds=<sec>s, drainedDuringWindow=<n>, observedTerminalPerSec=<rate>
PASS: Submissions progress drain (clean): pendingOrInFlight=0, succeeded=<n>, rejected=0, deadLettered=0, backlogAtK6End=<n>, drainSeconds=<sec>s, observedTerminalPerSec=<rate> (mock gateway injects faults on sequence suffixes 9996-9999)
```

Keep containers up after the run (for manual DB/API inspection — remember to run `docker compose -f docker/docker-compose.yml -f docker/docker-compose.loadtest.yml down -v` afterward):

```powershell
.\loadtest\run-loadtest.ps1 -LeaveStackRunning
```

---

## Optional: Correlate with Grafana & OpenTelemetry (`--profile observability`)

Pass `-WithObservability` to start the opt-in Grafana LGTM + OpenTelemetry Collector containers alongside the load test (`OTEL_EXPORTER_OTLP_ENDPOINT=http://otel-collector:4317`, `-LeaveStackRunning` recommended so Grafana stays open afterwards):

```powershell
.\loadtest\run-loadtest.ps1 -WithObservability -LeaveStackRunning
```

Open Grafana at **<http://127.0.0.1:3000>** to inspect traces (`Invoice.Issue`, `Invoice.Sign`, `Invoice.Submit`, `Submission.Worker.*`) and metrics (`einvoicing.invoices.*`, `einvoicing.submission.*`, Npgsql/runtime metrics). Clean up everything when done:

```powershell
docker compose -f docker/docker-compose.yml -f docker/docker-compose.loadtest.yml --profile observability down -v
```

---

## Results

**Environment & Disclaimer:** Local, single run per profile against the **MOCK TTN gateway** — **not a production capacity claim**.  
Hardware / Runtime: **Intel Core i7-12650H (10 cores / 16 threads)**, **32 GB RAM**, **Windows 11 Pro**, **Docker Desktop (Server 29.10.1)**, **`grafana/k6:0.55.0`**, default submission worker settings (`Submission:Worker:BatchSize = 5`, `Submission:Worker:PollInterval = 5 s`).

| Metric | Profile A — Default (`read 6/s, write 2/s, replay 1/s, 60 s`) | Profile B — Heavy (`read 30/s, write 10/s, replay 5/s, 60 s`) |
| --- | --- | --- |
| Requests & throughput | `1310` (`21.48 req/s`) | `6489` (`106.67 req/s`) |
| Iterations (dropped) | `543` (`0` dropped) | `2701` (`1` dropped) |
| Checks passed | `1365/1365` (`100%`) | `6783/6783` (`100%`) |
| Failed HTTP requests / `server_5xx` | `0` / `0` | `0` / `0` |
| `http_req_duration` p95 | `22.37 ms` | `22.42 ms` |
| `read_mix_duration` p95 | `15 ms` | `15 ms` |
| `write_flow_duration` p95 (max) | `90 ms` | `81 ms` (`997 ms` max) |
| `idempotent_replay_duration` p95 | `11 ms` | `11 ms` |
| Post-run drain (backlog at k6 end -> time & rate) | `62` -> `64.66 s` (`0.96` terminal submissions/s) | `540` -> `547.32 s` (`0.99` terminal submissions/s) |
| Terminal submission counts | `succeeded=121`, `rejected=0`, `deadLettered=0` | `succeeded=600`, `rejected=0`, `deadLettered=0` |
| Post-run `GET /api/v1/audit/verify` | Valid (`611` entries) | Valid (`3006` entries) |
| Post-run gapless invoice numbering (`FAC-2026`) | `count=121`, `distinct=121`, `min=1`, `max=121`, `seq_last=121` | `count=600`, `distinct=600`, `min=1`, `max=600`, `seq_last=600` |

**How to read this:** The synchronous API path keeps its latency under load (`http_req_duration` p95 `~22 ms`, full `write_flow` p95 `81–90 ms`) while the asynchronous submission backlog drains in the background at the worker's configured rate (`~1/s` with default `BatchSize = 5`, `PollInterval = 5 s`). Correctness invariants (gapless unique invoice numbering, valid per-tenant SHA-256 audit hash chain, zero rejected or dead-lettered submissions) held in both profiles.
