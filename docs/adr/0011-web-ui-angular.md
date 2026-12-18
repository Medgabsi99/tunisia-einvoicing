# ADR 0011: Web UI — Angular Architecture, Auth/Session Handling, Hosting, & i18n

- **Status:** Accepted (Phase 9 Part A)
- **Date:** 2026-12-09
- **Deciders:** Tunisia E-Invoicing Engineering

---

## 1. Context

Phases 1–8 delivered the .NET 10 modular monolith HTTP API (`TunisiaEInvoicing.Api`), asymmetric RS256 Bearer JWT authentication (`POST /api/v1/auth/login`, `GET /api/v1/auth/me`), RBAC policies (`Admin`, `Accountant`, `Auditor`), RFC 9110 `application/problem+json` error payloads with stable `"code"` extensions, OpenAPI (`/openapi/v1.json` in `Development`/`Testing`), placeholder TEIF/XMLDSig signing, mock TTN submission, on-demand PDF rendering with MOCK QR, and hash-chained audit logs.

Phase 9 Part A introduces the browser administration & operator Web UI under `src/Web/tunisia-einvoicing-web` while keeping `TunisiaEInvoicing.sln`, all `.csproj` projects, `docker/Dockerfile`, and `docker/docker-compose.yml` completely untouched.

---

## 2. Framework & Runtime Versions (`ASSUMPTION`)

- **Selected framework (user decision, recorded and justified):** **Angular `22.3.x`** (`@angular/cli` `22.3.1`, `@angular/core` `22.3.2`, TypeScript `~6.0.x`, standalone components, zoneless change detection by default, `OnPush`, signals, built-in `@if`/`@for` control flow, strict TypeScript + `strictTemplates`, Vitest `^5.0.x` via `@angular/build:unit-test`).
- **Node.js runtime:** **Node.js `26.x` Active LTS** (*Lithium*, `v26.15.0` verified; `@angular/cli@22.3.1` declares `node: "^22.22.3 || ^24.15.0 || >=26.0.0"`).
- **Rationale for Angular in this domain:**
  1. Strong compile-time enforcement (`strict: true`, `strictTemplates: true`) reduces data-binding regressions on financial/tax figures (`TND` 3 decimals) and DTO contracts.
  2. Opinionated modular DI, functional route guards (`CanActivateFn`), functional HTTP interceptors (`HttpInterceptorFn`), and Angular's built-in DOM/URL auto-sanitization align naturally with a security-hardened compliance back-office.
  3. Built-in modern primitives (Signals, zoneless rendering, Vitest unit test runner, and `24`-month post-v22 major support lifecycle) avoid bespoke state/router/testing assembly.

---

## 3. Authentication & JWT Session Handling

### 3.1 What the API Supports Today (Verified in Code)
- `POST /api/v1/auth/login` (`LoginRequest(email, password)`) returns HTTP `200 OK` with `LoginResponse`:
  - `accessToken`: RS256-signed JWT (`<= 60` minutes configured expiration; `sub`, `tenant_id`, `email`, `role` string, `jti`, `exp`).
  - `tokenType`: `"Bearer"`.
  - `expiresIn`: integer lifetime in seconds.
  - `user`: `{ id, tenantId, email, role, isActive, createdAt }` — `UserDto.role` serializes as canonical enum strings (`"Admin"`, `"Accountant"`, `"Auditor"`) via `[property: JsonConverter(typeof(JsonStringEnumConverter<UserRole>))]`, matching the JWT `"role"` claim and `GET /api/v1/auth/me` (verified in live `/openapi/v1.json`, while frontend `normalizeUserRole` defensively retains fallback mapping for legacy numeric `1`/`2`/`3` values).
- **429 rate limiting and account lockout ALREADY EXIST in the API today (verified in code):**
  - `POST /api/v1/auth/login` (`AuthEndpoints.cs`) applies `.RequireRateLimiting("LoginPolicy")` (`Program.cs`: per-IP sliding window + concurrency limit), returning HTTP `429 Too Many Requests` (`application/problem+json`, `Retry-After` header, no `"code"` extension).
  - `AuthenticationService.LoginAsync` tracks `failed_attempt_count` and sets a `15`-minute `lockout_end` on the `5`th consecutive bad password attempt, returning generic `Invalid email or password.` (`HTTP 401`, no `"code"` extension — intentionally indistinguishable from wrong credentials to prevent account enumeration).
  - Consequently, `CLIENT_ONLY_CODES` (`auth.invalid_credentials` and `auth.rate_limited`) map live backend login behavior today, while general rate limiting on `/api/v1/invoices` and `/api/v1/audit/verify` remains scheduled for Phase 10 (`A79` / `OPEN question 32`).
- The API provides **no refresh tokens, no sliding token-renewal endpoint, and no HttpOnly cookie authentication scheme**.

### 3.2 Token Storage Decision: In-Memory Signal Only (`ASSUMPTION A81`)
- The JWT `accessToken` and decoded/normalized session state live **exclusively in browser memory** (a private Angular signal inside `AuthService`), never written to `localStorage`, `sessionStorage`, IndexedDB, URLs, or console logs.
- **Explicit UX limitation — no silent re-login on page refresh:** Because the backend issues short-lived access JWTs with no refresh-token endpoint or `HttpOnly` refresh cookie, a full browser reload (F5), hard navigation, or new browser tab clears memory and requires signing in again (`OPEN question 33`).
- **Trade-off vs `sessionStorage`:**
  - `sessionStorage` survives same-tab reloads, **but** any script running in the same origin (including browser extensions or injected DOM scripts) can read `window.sessionStorage.getItem(...)` directly and exfiltrate the bearer token cleanly out-of-band.
  - Keeping the token in memory eliminates trivial `WebStorage` exfiltration and persists zero session credentials on disk/tab cache.
- **Critical XSS Security Caveat:** In-memory storage **does NOT protect against XSS execution itself** — if an attacker achieves JavaScript execution on the origin, malicious code can issue authenticated requests through `fetch`/XHR hooks, intercept HTTP headers, or invoke app services while the tab is open. Strict XSS prevention (zero `innerHTML`, zero `bypassSecurityTrust*`, strict template escaping, strict CSP) remains mandatory regardless of storage choice.
- **Trust Boundary for Client JWT Claims & Roles:** Client-side roles and JWT payload decoding (`exp`, `role`) are UX hints only; there is no signature verification in the browser, and the server enforces every permission independently.
- **Outbound Attachment Rule & 401 Handling:**
  - `isLoginRequest(rawUrl, currentOrigin)` explicitly identifies same-origin `/api/v1/auth/login` requests (allowing trailing slashes and query strings, rejecting cross-origin or backslash-smuggled URLs). Both `isSameOriginApiUrl` (used by `authInterceptor` to attach `Authorization: Bearer <token>`) and `authErrorInterceptor` (401 session-clear/redirect handling) check `!isLoginRequest(...)` explicitly so a `401` on login never clears/navigates as an expired session and login requests never carry stale Bearer headers.
  - All other same-origin `/api/*` requests receive `Authorization: Bearer <token>` only when `!isLoginRequest(...)`, rejecting protocol-relative `//evil.example/api/...`, external `https://...`, backslash-smuggled URLs, and same-origin non-API paths, with fail-closed client expiry checks (`exp` + local clock).
  - HTTP `401 Unauthorized` responses on non-login same-origin `/api/*` requests trigger `AuthService.clearSession()` and redirect to `/login?returnUrl=<safeRelativePath>` (validated strictly to reject open redirects such as `//evil.com` or `https://...`).

---

## 4. Hosting, Dev Proxy vs CORS, & Security Headers (`ASSUMPTION A82`)

### 4.1 Same-Origin Dev Proxy & Production Reverse Proxy (No Permissive CORS)
- `TunisiaEInvoicing.Api` (`Program.cs`) intentionally omits CORS middleware (`default-deny` cross-origin access in browsers). We **do not add `Access-Control-Allow-Origin: *` or permissive CORS** in `.NET`.
- **Development workflow:** `ng serve` runs on `http://localhost:4200` with `proxy.conf.json` forwarding `/api` (and `/openapi` if refreshing contracts locally) to `http://localhost:8080` (`changeOrigin: false`, `secure: false`). To the browser, all UI navigation and `/api/v1/...` requests appear strictly **same-origin**.
- **Deployment architecture (shipped in Phase 9 Part B, [ADR 0012](0012-web-ui-write-flows-hosting-e2e.md)):** Unprivileged `nginx` serves the static compiled Angular `dist/` bundle at `/` and proxies `/api/*` on the **exact same origin** to `TunisiaEInvoicing.Api` (internal Docker network only; HTTPS termination in real deployments remains external per `OPEN questions 13, 36`), keeping CORS disabled.

### 4.2 CSP & Security Headers Plan
- **Client build constraints (`A82`):**
  - Production build sets `optimization.styles.inlineCritical = false` in `angular.json` (preventing Angular CLI/Beasties from injecting an inline `<style>` + inline `<script>` media-swapper into `dist/.../index.html`), disables runtime `eval()`, forbids `innerHTML`/`outerHTML`/`document.write`, forbids `bypassSecurityTrust*`, and forbids external CDNs/fonts/scripts.
- **Explicit `style-src` decision for Part B:** Because Angular's default emulated ViewEncapsulation injects component styles via runtime `<style>` elements unless HTML responses inject a per-request CSP nonce (`ngCspNonce`), Phase 9 Part B explicitly ships **temporary `'unsafe-inline'` strictly on `style-src` (`style-src 'self' 'unsafe-inline'`)** so static reverse-proxy hosting requires zero dynamic HTML rewriting yet blocks inline scripts completely. **Never `'unsafe-inline'` on `script-src`**: `script-src` stays strictly `'self'`. Upgrading `style-src` to per-request `ngCspNonce` reverse-proxy injection remains tracked in `OPEN question 34`.
- **Exact Part B reverse-proxy HTML & asset response headers:**
  - `Content-Security-Policy`: `default-src 'none'; base-uri 'self'; object-src 'none'; frame-ancestors 'none'; form-action 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; connect-src 'self'`
  - `X-Content-Type-Options: nosniff`
  - `X-Frame-Options: DENY`
  - `Referrer-Policy: strict-origin-when-cross-origin`
- **Existing API response headers (unchanged in `Program.cs`):** `Content-Security-Policy: default-src 'none'; frame-ancestors 'none'`, `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy: strict-origin-when-cross-origin`.

---

## 5. Internationalization (i18n) Scope (`ASSUMPTION A83`)

- **Languages supported:** **French (`fr`, default)** and **English (`en`)**, matching Décret 2016-1066 / Phase 8 PDF (`ADR 0009`) language conventions.
- **Arabic (`ar-TN`) / RTL explicitly OUT OF SCOPE** for Phase 9, consistent with `OPEN question 28`.
- **Implementation:** Signal-backed runtime translation catalog (`I18nService`, storing typed `fr` / `en` dictionaries in TypeScript and persisting only the non-sensitive `'fr' | 'en'` locale preference in memory / `<html lang>` attribute). Switching language updates labels, status badges, error messages, and `TND` number formatting (`fr-TN` vs `en-US` with strictly **3 decimal places** matching `A18` / `A73`) immediately without reload or backend calls.
- **Mandatory visible mock banner:** Every authenticated & shell screen renders a permanent high-visibility banner displaying `"MOCK TTN environment – not the real El Fatoora / TTN"` (plus localized French subtitle when `fr` is active).

---

## 6. Workspace Layout & OpenAPI Type Generation + Drift Check (`ASSUMPTION A84`)

### 6.1 Directory Structure (Separate from `.sln`)
Placed strictly under `src/Web/tunisia-einvoicing-web`:

```text
src/Web/tunisia-einvoicing-web/
├── angular.json
├── eslint.config.mjs
├── openapi/
│   ├── problem-codes.json               # SortedProblemDetails codes synced against API .cs sources
│   └── v1.json                          # Snapshot from TunisiaEInvoicing.Api (/openapi/v1.json)
├── package.json
├── package-lock.json
├── proxy.conf.json                      # Same-origin /api proxy -> http://localhost:8080
├── public/
├── scripts/
│   ├── generate-api-types.mjs           # Zero-dependency strict OpenAPI 3.1 JSON -> TS generator + --check
│   └── generate-api-types.test.mjs      # node:test coverage for codegen constructs & unsupported failures
├── src/
│   ├── index.html
│   ├── main.ts
│   ├── styles.scss
│   └── app/
│       ├── api/
│       │   ├── openapi.generated.ts     # Generated directly from openapi/v1.json
│       │   └── api.models.ts            # Narrow app aliases + runtime UserRole & ProblemDetails adapters
│       ├── core/
│       │   ├── auth/                    # AuthService (memory signal), interceptor, guards
│       │   ├── errors/                  # RFC 9110 ProblemDetails parser & FR/EN code mapper
│       │   └── i18n/                    # FR/EN Signal dictionary & TND 3-decimal formatters
│       ├── layout/shell/                # Persistent MOCK TTN banner, nav, role badge, lang toggle
│       └── features/
│           ├── login/                   # Login form + safe ProblemDetails error feedback
│           ├── invoices/                # Read-only Invoice List (server paging, badges, TND)
│           └── forbidden/               # Explicit 403 UI route for unauthorized roles
├── tsconfig.json
├── tsconfig.app.json
└── tsconfig.spec.json
```

Keeping `tunisia-einvoicing-web` out of `TunisiaEInvoicing.sln` ensures `dotnet restore`, `dotnet format`, `dotnet build`, `dotnet test`, and `docker/Dockerfile` stay completely isolated and unchanged (`A84`).

### 6.2 API Contract Strategy: Generated from OpenAPI + Drift Check
- **Choice:** Deterministic zero-dependency Node ESM script ([generate-api-types.mjs](../../src/Web/tunisia-einvoicing-web/scripts/generate-api-types.mjs)) generates `src/Web/tunisia-einvoicing-web/src/app/api/openapi.generated.ts` directly from checked-in `openapi/v1.json` (extracted from `TunisiaEInvoicing.Api`).
- **Why verified against alternatives:**
  - `openapi-typescript@7.13.0` currently requires `peer typescript@^5.x`, conflicting (`ERESOLVE`) with Angular `22.3.x`'s `typescript@6.0.3`.
  - `@hey-api/openapi-ts@0.99.0` pulls transitive `cross-spawn` (critical) and `js-yaml` (high) advisories reported by `npm audit --audit-level=high`.
  - Because `TunisiaEInvoicing.Api` emits OpenAPI 3.1 in JSON (no YAML parsing or subprocess spawning required), `generate-api-types.mjs` achieves full OpenAPI-to-TypeScript fidelity (including `.NET 10` OpenAPI `["integer", "string"]` and `["null", "string"]` union types and string-serialized `UserDto.role: "Admin" | "Accountant" | "Auditor"`) with **zero external CVEs** and zero runtime bundle impact.
- **Drift & error-code coverage checks (`A84`, `A85`):**
  - `npm run api:types:check` runs `node scripts/generate-api-types.mjs --check` in CI and local checks, failing immediately if `openapi/v1.json` changes without regenerating `src/Web/tunisia-einvoicing-web/src/app/api/openapi.generated.ts`. When backend contracts evolve, refresh `openapi/v1.json` from `/openapi/v1.json` and run `npm run api:types`.
  - `openapi/problem-codes.json` stores the sorted list of all stable ProblemDetails `"code"` strings emitted by `TunisiaEInvoicing.Api` (`43` at Phase 9 Part A; **`46`** after Phase 10 Parts A & B added `rate_limit.exceeded`, `submission.not_resubmittable`, and `submission.max_resubmits_exceeded`). `WebProblemCodesSyncTests` (`TunisiaEInvoicing.Api.UnitTests`) fails on any bidirectional drift against the `.cs` sources / `*.Contracts` `ErrorCode` constants, and `api-error-mapper.spec.ts` asserts `PROBLEM_CODE_MESSAGES` covers `problem-codes.json ∪ CLIENT_ONLY_CODES` with zero orphans.

#### Generator limitations (`ASSUMPTION A85`)
`src/Web/tunisia-einvoicing-web/scripts/generate-api-types.mjs` is a hand-written, zero-dependency ESM code generator that deliberately covers **only** the OpenAPI constructs exercised by its `node:test` suite (`src/Web/tunisia-einvoicing-web/scripts/generate-api-types.test.mjs`, run via `npm run test:codegen`): local `#/components/schemas/<Name>` `$ref` references resolved against `components.schemas`, nullable and multi-type unions (`["null", "string"]`, `["integer", "string"]`, `["number", "string"]`), typed `array` schemas with `items`, primitive `enum` unions, `object` schemas (`properties`, `required` vs optional fields, typed or `false` `additionalProperties`), and `OpenApiPaths`. Scanning `openapi/v1.json` confirmed it currently uses none of `$ref`, `allOf`, `oneOf`, `anyOf`, `not`, or `patternProperties`. To fail closed rather than silently emitting `unknown`, any unsupported construct (`allOf`, `oneOf`, `anyOf`, `not`, `patternProperties`, non-component or unresolved `$ref`, empty typeless schemas, or empty `{ type: "object" }` without `properties`/`additionalProperties`) throws an explicit error.

---

## 7. Roles to UI Capability Mapping (Verified Against `Program.cs`)

| Backend Role (`UserRole`) | `Program.cs` Policies Granted | Part A UI Capabilities (Active) | Part B+ Planned UI Capabilities (Future) |
|---|---|---|---|
| **Admin** (`1` / `"Admin"`) | `invoice:read`, `invoice:create`, `invoice:issue`, `audit:read`, `user:manage` | Login, App Shell, Read-only Invoice List (`GET /api/v1/invoices`) | Invoice detail/create/edit/issue/sign/submit, PDF/XML/receipt downloads, Tenant profile editor, Audit viewer + verify, User admin |
| **Accountant** (`2` / `"Accountant"`) | `invoice:read`, `invoice:create`, `invoice:issue` | Login, App Shell, Read-only Invoice List (`GET /api/v1/invoices`) | Invoice detail/create/edit/issue/sign/submit, PDF/XML/receipt downloads, Read-only tenant profile; **no** Audit UI (`403` route-guarded) |
| **Auditor** (`3` / `"Auditor"`) | `invoice:read`, `audit:read` | Login, App Shell, Read-only Invoice List (`GET /api/v1/invoices`) | Read-only invoice detail, PDF/XML/receipt inspection, Audit viewer + verify; **no** create/edit/issue/sign/submit/profile-write controls |

Unauthenticated visitors attempting to navigate to `/invoices` or `/forbidden` are redirected by `authGuard` to `/login?returnUrl=...`. Authenticated users lacking required role permissions for guarded routes are redirected by `roleGuard(...)` to `/forbidden`. Client-side roles and JWT payload decoding (`exp`, `role`) are UX hints only; there is no signature verification in the browser, and the server enforces every permission independently.

---

## 8. Known Limitations (Deferred Beyond Phase 9 Part A)

1. **No silent refresh across page reload (`OPEN question 33`, `A81`):** Refreshing the browser clears the in-memory JWT and requires signing in again until a dedicated refresh-token / cookie flow exists on the API.
2. **Read-only UI scope (`Part A` only):** Draft create/edit, invoice detail view, issue, sign, submit, PDF/XML/receipt download buttons, tenant supplier profile editing, and audit log viewer/verifier belong to Phase 9 Part B+.
3. **Host Node version constraint:** `@angular/cli@22.3.1` requires Node `^22.22.3 || ^24.15.0 || >=26.0.0`; developer workstations on older Node 22 patches (e.g., `22.22.2`) should run inside `node:26-bookworm-slim` or upgrade local Node to 26 Active LTS.
4. **Live browser E2E smoke test & reverse-proxy container (`Part B`):** Vitest unit/component specs run cleanly in `jsdom`, while full Chromium Playwright/browser smoke + containerized static reverse proxy remain for Phase 9 Part B.
