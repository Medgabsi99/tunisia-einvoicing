# ADR 0013: OpenTelemetry Observability & General API Rate Limiting

- **Status:** Accepted (Phase 10 Part A)
- **Date:** 2026-12-16
- **Deciders:** Tunisia E-Invoicing Engineering

---

## 1. Context

Phases 1–9 delivered the modular monolith API, cryptographic signing, asynchronous MOCK TTN submission worker, QuestPDF + mock QR generation, per-tenant hash-chained audit trail, Angular `22.3.x` Web UI, and unprivileged `nginx` reverse proxy. Phase 5 introduced per-IP `LoginPolicy` throttling (`10` req/min sliding window + `3` concurrent requests), and Phase 9 Part B added opt-in `UseForwardedHeaders` middleware (`X-Forwarded-For` only, `ForwardLimit = 1`, explicit `ForwardedHeaders:KnownNetworks`).

Phase 10 Part A adds structured **observability** (OpenTelemetry traces, metrics, and log correlation without leaking PII or secrets) and **general API rate limiting** across authenticated, anonymous, and expensive endpoints.

---

## 2. OpenTelemetry Instrumentation & Package Selection (`ASSUMPTION A91`)

All OpenTelemetry packages are pinned in `Directory.Packages.props` (NuGet Gallery `.nuspec` verified stable versions, no beta/prerelease packages):

| Package | Version | License | Purpose |
|---|---|---|---|
| `OpenTelemetry` | `1.22.0` | `Apache-2.0` | Core SDK, `RedactingActivityProcessor`, SDK exporters/readers |
| `OpenTelemetry.Extensions.Hosting` | `1.22.0` | `Apache-2.0` | Hosted `TracerProvider` / `MeterProvider` lifecycle |
| `OpenTelemetry.Exporter.OpenTelemetryProtocol` | `1.22.0` | `Apache-2.0` | Opt-in OTLP traces & metrics exporter |
| `OpenTelemetry.Exporter.Console` | `1.22.0` | `Apache-2.0` | Opt-in `Development`-only console exporter |
| `OpenTelemetry.Instrumentation.AspNetCore` | `1.21.0` | `Apache-2.0` | HTTP request spans & ASP.NET Core server metrics |
| `OpenTelemetry.Instrumentation.Http` | `1.21.0` | `Apache-2.0` | Outbound HTTP client spans/metrics (e.g. `MockTtnGatewayClient`) |
| `OpenTelemetry.Instrumentation.Runtime` | `1.21.0` | `Apache-2.0` | .NET GC, ThreadPool, exception & assembly runtime metrics |
| `Npgsql.OpenTelemetry` (+ `Npgsql.EntityFrameworkCore.PostgreSQL`) | `10.0.4` | `PostgreSQL` | PostgreSQL/EF Core SQL spans & connection/command metrics without beta packages |

- **Why `Npgsql.OpenTelemetry` instead of `OpenTelemetry.Instrumentation.EntityFrameworkCore`?** No stable NuGet release of `OpenTelemetry.Instrumentation.EntityFrameworkCore` exists (only prerelease `1.21.0-beta.2` as of NuGet check); `Npgsql.OpenTelemetry 10.0.4` is stable and instruments all PostgreSQL queries executed by EF Core and raw `NpgsqlConnection` commands (including `SubmissionWorker` `FOR UPDATE SKIP LOCKED` claims and `Audit` trigger writes) uniformly.

### 2.1 What Is Traced and Measured

- **Framework & Driver Signals:** HTTP ingress (`AspNetCore`), outbound TTN HTTP calls (`HttpClient`), PostgreSQL/EF Core SQL operations (`Npgsql.OpenTelemetry`), and .NET CLR runtime metrics (`Runtime`).
- **Domain `ActivitySource` & `Meter` (`TunisiaEInvoicing.Domain` via `TunisiaEInvoicingTelemetry`):**
  - **Spans:** `Invoice.Issue`, `Invoice.Sign`, `Invoice.Submit`, `Submission.Worker.Claim`, `Submission.Worker.Attempt`, `Audit.Chain.Verify`.
  - **Counters:**
    - `einvoicing.invoices.issued` (tag: `document.kind`)
    - `einvoicing.invoices.signed` (tags: `outcome`, `signer.kind`, `error.code`)
    - `einvoicing.invoices.submitted` (tag: `outcome`)
    - `einvoicing.submission.worker.claims`
    - `einvoicing.submission.attempts` (tags: `outcome`, `error.code`)
    - `einvoicing.audit.verifications` (tags: `result`, `failure.reason`)

### 2.2 Redaction & What Is Deliberately Never Recorded (`ASSUMPTION A92`)

To prevent fiscal, credential, or PII leakage into telemetry backends:
- **Never recorded as span tags/attributes or events:** passwords, JWT tokens, gateway API keys, `Authorization` headers, cookies, HTTP request/response bodies (`http.request.body*`, `http.response.body*`), request/response headers (`http.request.header.*`, `http.response.header.*`), query strings (`url.query` removed; `?query` and `#fragment` stripped from `url.full`, `http.url`, and `http.target`), invoice IDs, tenant IDs, customer names, Matricules Fiscaux, emails, or client IP addresses.
- **Exception hygiene & immutable span events:** `AspNetCore` and `HttpClient` instrumentation explicitly configure `RecordException = false`. However, `Npgsql.OpenTelemetry` (`NpgsqlActivitySource.SetException`) unconditionally attaches immutable `"exception"` `ActivityEvent`s (`exception.type`, `exception.message`, `exception.stacktrace`), which can carry PostgreSQL row values (e.g., `DETAIL: Key (...)=(...) already exists.` when `Include Error Detail=true`) and cannot be removed from `System.Diagnostics.Activity.Events` without reflection hacks. `RedactingActivityProcessor` (registered **before** downstream OTLP/Console exporters in `AddApiObservability`) therefore:
  1. Scrubs sensitive tags (`url.query`, headers, bodies, secrets), strips `?query`/`#fragment` from URL tags, and clears `StatusDescription` on non-domain error spans.
  2. Allows only tagless Npgsql timing events (`"received-first-response"`), keeping parameterized Npgsql client spans (`db.query.text` with `@`/`$1` placeholders and zero parameter values) intact on normal queries, and suppresses export (`ActivityTraceFlags.Recorded` cleared + `IsAllDataRequested = false`) for any framework span carrying `"exception"` or any tagged/unrecognized `ActivityEvent`. During failed SQL commands, callers still observe the parent `Server`/`Domain` span status and structured Serilog error logs without DB exception row-value leakage.
- **Log & Error Correlation:** `TraceContextEnricher` attaches `TraceId` and `SpanId` from `Activity.Current` to Serilog events (`SensitiveDataEnricher` continues redacting passwords/JWTs), and `ProblemDetails` customizer / `UseExceptionHandler` / `RateLimiter.OnRejected` emit `extensions.traceId` (`Activity.Current?.TraceId` or `HttpContext.TraceIdentifier`) without altering the stable `code` field contract validated by `WebProblemCodesSyncTests`.

### 2.3 Exporter Opt-In & Metrics Endpoint Choice (`ASSUMPTION A91`)

- **OTLP exporter opt-in:** Network export (`AddOtlpExporter`) activates **only** when `OTEL_EXPORTER_OTLP_ENDPOINT` (or `Observability:Otlp:Endpoint`) is configured with a valid `http://` or `https://` URI. Default configuration leaves both empty (no network export), and configuring an unreachable collector URI never breaks host startup.
- **Console exporter:** Disabled by default (`Observability:ConsoleExporter:Enabled = false`); active only when `Environment == Development` AND explicitly enabled.
- **No public `/metrics` endpoint:** This service exports metrics exclusively over opt-in **OTLP push** (no unauthenticated `/metrics` scrape endpoint, and no dependency on prerelease `OpenTelemetry.Exporter.Prometheus.AspNetCore` beta packages). Health checks remain unchanged at `/health/live`, `/health/ready`, and `/health` (`AllowAnonymous`).

---

## 3. Local Observability Compose Profile

`docker/docker-compose.yml` defines an opt-in `observability` profile (`docker compose -f docker/docker-compose.yml --profile observability up -d`) with:
1. **`otel-collector`** (`otel/opentelemetry-collector-contrib:0.167.0`): configured by `docker/otel-collector-config.yaml` (`otlp` receiver `4317`/`4318`, `memory_limiter` + `batch` processors, forwarding traces + metrics to `otel-lgtm:4317`).
2. **`otel-lgtm`** (`grafana/otel-lgtm:0.42.0`): unified local Grafana + Tempo (traces) + Prometheus (metrics) viewer. Grafana is chosen over Jaeger alone so both distributed traces and OTLP domain/runtime metrics can be inspected together without adding a beta Prometheus scrape endpoint.

- **Port bindings (`127.0.0.1` only) and opt-in wiring:** Both services belong to `profiles: ["observability"]` (never started by default or by CI `compose-smoke` / `e2e`) and keep `OTEL_EXPORTER_OTLP_ENDPOINT` empty by default on `api`. Published loopback ports are split by role:
  - `otel-lgtm`: publishes **`127.0.0.1:3000:3000`** only (Grafana UI; internal OTLP ingestion from `otel-collector` stays on the Compose network).
  - `otel-collector`: publishes **`127.0.0.1:4317:4317`** (OTLP gRPC) and **`127.0.0.1:4318:4318`** (OTLP HTTP).

---

## 4. General API Rate Limiting & ForwardedHeaders Interaction (`ASSUMPTION A93`, `ASSUMPTION A94`)

### 4.1 Middleware Ordering & Partitioning

In `Program.cs`, the pipeline order is:
`UseForwardedHeaders` -> `UseSerilogRequestLogging` -> Security Headers -> `UseExceptionHandler` -> HSTS/HTTPS -> **`UseAuthentication`** -> **`UseRateLimiter`** -> **`UseAuthorization`**.

Placing `UseAuthentication()` **before** `UseRateLimiter()` populates `HttpContext.User` claims (`sub` / `ClaimTypes.NameIdentifier`) so `GlobalLimiter` and `ExpensiveEndpointPolicy` partition authenticated callers by `user:{sub}` (two users sharing a corporate NAT or nginx reverse proxy receive independent buckets) and anonymous callers by `ip:{RemoteIpAddress}`. Client IP comes exclusively from the opt-in `ForwardedHeadersMiddleware` (`ADR 0012 §4.2`); rate limiters never inspect raw `X-Forwarded-For` headers.

### 4.2 Policies & Configurable Defaults

All limits bind from `RateLimiting` (`ValidateOnStart` enforced via `ValidateApiRateLimitingOptions`):

| Policy | Scope | Partition Key | Default Limit (per `60s` sliding window, 6 segments) |
|---|---|---|---|
| `LoginPolicy` | `POST /api/v1/auth/login` | `RemoteIpAddress` | `PermitLimit = 10`, `ConcurrencyLimit = 3`, `QueueLimit = 0` |
| `GlobalLimiter` | All API endpoints (except `/health*` and Dev/Testing `/openapi*`) | `user:{sub}` if authenticated; `ip:{RemoteIpAddress}` if anonymous | `PermitLimit = 120`, `QueueLimit = 0` |
| `ExpensiveEndpointPolicy` | `GET /api/v1/invoices/{id}/pdf`, `GET /api/v1/audit/verify`, `POST /api/v1/invoices/{id}/submit`, `POST /api/v1/invoices/{id}/submission/resubmit` *(added in [ADR 0014](0014-dead-letter-resubmit-and-load-testing.md))* | `user:{sub}` if authenticated; `ip:{RemoteIpAddress}` if anonymous | `PermitLimit = 20`, `QueueLimit = 0` |

- **Exemptions:** `/health`, `/health/live`, `/health/ready`, and Development/Testing `/openapi/*` use both `RateLimitPartition.GetNoLimiter("exempt")` and `.DisableRateLimiting()`. Angular static assets served by `nginx` (`web`) never hit the API limiter.
- **429 Contract & Web UI Feedback:** `OnRejected` emits HTTP `429`, `Retry-After` integer seconds (`>= 1`), `Content-Type: application/problem+json`, `code: "rate_limit.exceeded"`, and `traceId`. `rate_limit.exceeded` is registered in `openapi/problem-codes.json` (bidirectionally checked by `WebProblemCodesSyncTests`) and handled in Angular's `ApiErrorMapper` to display localized French/English guidance including retry seconds when `Retry-After` is present.

### 4.3 Known Limits

- **Shared anonymous & login IP bucket behind Compose `nginx`:** In `docker/docker-compose.yml`, the `web` (`nginx`) reverse proxy sits at the edge and overwrites `X-Forwarded-For` with `$remote_addr` (`nginx/default.conf`), which inside Docker port-forwarding resolves to the Docker bridge/gateway address for local callers. Because the API trusts RFC 1918 Compose proxy CIDRs and uses the resulting `RemoteIpAddress`, all anonymous callers (and all `POST /api/v1/auth/login` callers) passing through `nginx` in this local stack share one `ip:{gateway}` bucket, whereas authenticated `GlobalLimiter` and `ExpensiveEndpointPolicy` requests partition independently per JWT `sub` (`user:{sub}`). Production deployments behind an external ingress/CDN should forward the verified real client IP (`$remote_addr` at the internet edge -> trusted `ForwardedHeaders:KnownNetworks`).

---

## 5. Deferred Items (`OPEN questions 37, 38`)

- **Production collector, sampling, & storage retention (`OPEN 37`):** Choose head/tail trace sampling ratios, TLS client auth for OTLP export, and log/trace/metric retention in managed observability infrastructure.
- **Per-tenant fair-share quotas (`OPEN 38`):** Current general/expensive limiters partition per authenticated `user:{sub}` (and per IP anonymously). When multi-tenant onboarding scales, consider adding an outer per-tenant `tenant:{tenantId}` quota layer alongside distributed store backing (e.g. Redis) if horizontally scaling API replicas.
