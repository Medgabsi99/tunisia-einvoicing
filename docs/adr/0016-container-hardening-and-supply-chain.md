# ADR 0016: Container Hardening & Supply Chain Controls

- **Status:** Accepted (Phase 12 Part A — resolves `OPEN 42`, `OPEN 43`, `OPEN 44`)
- **Date:** 2026-12-19
- **Deciders:** Tunisia E-Invoicing Engineering

---

## 1. Context

Following the Phase 10 Part C security review (`A98`, `docs/security/threat-model.md`), three concrete hardening gaps remained open:

1. **OPEN 42:** `POST /api/v1/auth/login` used Minimal API parameter binding under Kestrel's default 30 MiB request-body limit, unlike invoice and tenant-profile routes guarded by `StrictJsonBodyParser`'s `64 KiB` cap.
2. **OPEN 43:** Compose application containers (`migrate`, `mock-ttn`, `api`, `web`) dropped all Linux capabilities (`cap_drop: [ALL]`) and enforced `no-new-privileges:true`, but kept writable container root filesystems.
3. **OPEN 44:** Dockerfiles, `docker/docker-compose.yml`, and `loadtest/run-loadtest.ps1` referenced mutable image tags without immutable `@sha256:...` digests, and CI lacked container image vulnerability scanning, SBOM artifacts, and automated dependency update configuration.

---

## 2. Decisions (`ASSUMPTIONS A99–A101`)

### 2.1 Login Request Body Limit (`OPEN 42`, `A99`)

- `AuthEndpoints.MaxLoginRequestBodyBytes` is set to **`4_096` bytes (`4 KiB`)**, scoped strictly to `POST /api/v1/auth/login`.
- The endpoint attaches `.WithMetadata(new RequestSizeLimitAttribute(4_096))` so Kestrel enforces the limit before buffering past `4 KiB` at the transport layer.
- Because `TestServer` (`WebApplicationFactory`) does not enforce `IHttpMaxRequestBodySizeFeature` automatically on request streams, the handler reads the body through `StrictJsonBodyParser.ReadBoundedBodyAsync(request, MaxLoginRequestBodyBytes, cancellationToken)` rather than Minimal API model binding. `ReadBoundedBodyAsync` rejects `Content-Length > 4096` immediately with zero bytes read and caps each `ReadAsync` call at `Math.Min(buffer.Length, (maxBytes - totalRead) + 1)`, stopping at `4097` bytes even for chunked/unknown-length streams.
- Oversized requests return HTTP `413` (`application/problem+json`) reusing existing problem code `request.payload_too_large` plus `traceId` and `Cache-Control: no-store` (zero additions to `openapi/problem-codes.json`). Non-JSON requests return `415` (`request.unsupported_media_type`) and malformed/empty bodies return `400` (`request.malformed_request`).
- `POST /api/v1/invoices` and other endpoints retain their existing `64 KiB` (`65_536`-byte) cap.

### 2.2 Read-Only Container Root Filesystems (`OPEN 43`, `A100`)

In `docker/docker-compose.yml`, all four application containers keep `cap_drop: [ALL]` and `security_opt: [no-new-privileges:true]` and add `read_only: true` with the minimal empirical `tmpfs` mount verified under full `scripts/smoke-test.ps1` execution (migrations, dev user seed, login, draft, issue, signing, submit, mock receipt polling, QuestPDF/QR PDF generation, audit chain verification, nginx static/proxy serving, and rate limiting):

| Service | `read_only` | `tmpfs` Mounts | Why |
| --- | --- | --- | --- |
| `migrate` | `true` | `/tmp:size=32m,mode=1777,noexec,nosuid,nodev` | .NET runtime IPC sockets and transient temp files during migration execution. |
| `mock-ttn` | `true` | `/tmp:size=32m,mode=1777,noexec,nosuid,nodev` | .NET runtime IPC sockets and transient temp files for the standalone simulator. |
| `api` | `true` | `/tmp:size=64m,mode=1777,noexec,nosuid,nodev` | .NET runtime IPC sockets, ASP.NET Core / QuestPDF transient temp files (no separate `$HOME` or fontconfig `tmpfs` was required during full smoke execution). |
| `web` | `true` | `/tmp:size=16m,mode=1777,noexec,nosuid,nodev` | `nginx/nginx-unprivileged` writes `pid /tmp/nginx.pid` and `*_temp_path` directories under `/tmp`; `/var/log/nginx/{access,error}.log` are symlinks to `/dev/stdout` and `/dev/stderr`, so `/var/log/nginx` is intentionally **not** shadowed by a `tmpfs`. |
| `db` | `false` *(writable)* | *(none)* | PostgreSQL stores persistent database files in volume `pgdata` (`/var/lib/postgresql/data`), runtime Unix sockets/locks in `/var/run/postgresql`, and temp files in `/tmp`. Recorded as **OPEN 46**. |

Verification probes in `scripts/smoke-test.ps1` and `.github/workflows/ci.yml` execute `docker compose -f docker/docker-compose.yml exec -T <service> sh -c 'touch /probe'` on both `api` and `web` (both images include `/bin/sh`) and assert a non-zero exit code with `Read-only file system` output.

Opt-in `observability` profile containers (`otel-lgtm`, `otel-collector`) are digest-pinned below but not yet hardened with `read_only: true` or `cap_drop: [ALL]` (**OPEN 48**).

### 2.3 Base Image SHA-256 Digest Pinning (`OPEN 44`, `A101`)

All 8 base image references across Dockerfiles, Compose, and load-test tooling now keep a readable tag paired with its immutable manifest digest (`repo:tag@sha256:...`), resolved via `docker buildx imagetools inspect <image:tag> --format '{{.Manifest.Digest}}'` on `2026-12-19`:

| File(s) | Image Reference |
| --- | --- |
| `docker/Dockerfile` (`build`) | `mcr.microsoft.com/dotnet/sdk:10.0@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e` |
| `docker/Dockerfile` (`mock-ttn`, `runtime`) | `mcr.microsoft.com/dotnet/aspnet:10.0@sha256:48d998547a4ababd526e52f9d11420393ca8671648025978813ec7f46feae8b4` |
| `src/Web/tunisia-einvoicing-web/Dockerfile` (`build`) | `node:26-bookworm-slim@sha256:91800df00693b328158b9ed5ed77eb28d63afdba500fed37789eed57dc17e214` |
| `src/Web/tunisia-einvoicing-web/Dockerfile` (`runtime`) | `nginx/nginx-unprivileged:1.30-alpine@sha256:4d4a6da0f8f556d28219a23cf9560936a6c340575989adb5446e56847bf74829` *(migrated from legacy `nginxinc/nginx-unprivileged:1.27-alpine` — Alpine `3.21.3` -> `3.24.4`, `nginx/1.30.9` — plus `apk upgrade --no-cache` layer; see §2.4)* |
| `docker/docker-compose.yml` (`db`) | `postgres:16-alpine@sha256:e7642ac3e515e24afb33f63eb6a21f3326e4c0ae6110129f5ef206ee48502c93` |
| `docker/docker-compose.yml` (`otel-lgtm`) | `grafana/otel-lgtm:0.42.0@sha256:4985d774edb38c05314eb517b929af7464340d8e025e4aff789d395ca74281f1` |
| `docker/docker-compose.yml` (`otel-collector`) | `otel/opentelemetry-collector-contrib:0.167.0@sha256:f563e1c93442c64c14b6922c9ec92ef611b74af509987e17014e685d64f2b8d0` |
| `loadtest/run-loadtest.ps1` (`$k6Image`) | `grafana/k6:0.55.0@sha256:b24f418fc99a26dd57904c952c03bfaf79462be18508acc45aafa07ff68e7df2` |

**Refreshing digests manually:**

```powershell
docker buildx imagetools inspect <repository>:<tag> --format '{{.Manifest.Digest}}'
```

Dependabot (`docker` and `docker-compose` ecosystems) automatically proposes digest bumps for Dockerfiles and `docker/docker-compose.yml`; `$k6Image` inside `loadtest/run-loadtest.ps1` must be refreshed manually (**OPEN 47**).

### 2.4 CI Container Image Scanning & CycloneDX SBOM (`A101`)

- `.github/workflows/ci.yml` adds a parallel `container-scan-and-sbom` job (`timeout-minutes: 20`, no secrets required).
- It builds `tunisia-einvoicing-api:scan` (`--target runtime`), `tunisia-einvoicing-mock-ttn:scan` (`--target mock-ttn`), and `tunisia-einvoicing-web:scan`.
- Using **`aquasecurity/trivy-action@ed142fd0673e97e23eac54620cfb913e5ce36c25`** (`v0.36.0`, released `2026-04-22`, pinned by commit SHA > 2 weeks old — never `@master` or `@latest`):
  1. Generates CycloneDX SBOMs (`format: cyclonedx`, `scanners: vuln`, `vuln-type: os,library`, `exit-code: '0'`) for `api` (`sbom-api.cdx.json`) and `web` (`sbom-web.cdx.json`), uploaded with `if: always()` via `actions/upload-artifact@v6` (`retention-days: 30`) so artifacts remain available for triage even when a scan fails.
  2. Fails the job (`exit-code: '1'`) on `CRITICAL,HIGH` OS or library vulnerabilities that have a fix available (`ignore-unfixed: true`) across `api`, `mock-ttn`, and `web`.
- No `.trivyignore` file is checked in; any future suppression must document justification and a review/expiry date.
- **Moving gate & remediation policy:** Trivy is a moving gate — newly published CVEs or Alpine/Debian package fixes can turn CI red without any repository code change. The documented response is:
  1. Refresh the pinned base-image tag/digest (`docker buildx imagetools inspect <repo>:<tag> --format '{{.Manifest.Digest}}'`; Dependabot proposes weekly updates for Dockerfiles and `docker/docker-compose.yml`, while `$k6Image` in `loadtest/run-loadtest.ps1` must be refreshed manually).
  2. Only if the newest maintained base image still ships fixable `HIGH`/`CRITICAL` OS packages, add a temporary `USER root` → `apk upgrade --no-cache` (Alpine) or `apt-get upgrade` with cleanup (Debian) → `USER <non-root>` layer, explicitly noting the time-dependent rebuild trade-off.
- **2026-12-19 Trivy `0.70.0` remediation (approaches 2a + 2b):**
  - Baseline scan (`aquasec/trivy:0.70.0@sha256:be1190afcb28352bfddc4ddeb71470835d16462af68d310f9f4bca710961a41e`, `--scanners vuln --pkg-types os,library --severity CRITICAL,HIGH --ignore-unfixed`): `api` **`0`**, `mock-ttn` **`0`**, `web` (legacy `nginxinc/nginx-unprivileged:1.27-alpine`, Alpine `3.21.3`) **`78`** fixable `HIGH`/`CRITICAL` findings.
  - **Step 2a (base bump):** Switched to the maintained repository/branch `nginx/nginx-unprivileged:1.30-alpine@sha256:4d4a6da0f8f556d28219a23cf9560936a6c340575989adb5446e56847bf74829` (Alpine `3.24.4`, `nginx/1.30.9`), cutting `web` from `78` to **`9`** findings — all in `busybox`, `busybox-binsh`, and `ssl_client` (`1.37.0-r31` → `1.37.0-r32/-r33/-r35`, `CVE-2026-140044`, `CVE-2026-38754`, `CVE-2026-124747`). Checking `1.31-alpine` (`mainline-alpine`) and `1.30-alpine-slim` showed the exact same `9` findings.
  - **Step 2b (package upgrade layer):** Added `USER root` → `RUN apk upgrade --no-cache` → `USER 101` in `src/Web/tunisia-einvoicing-web/Dockerfile` (upgrading `busybox`/`busybox-binsh`/`ssl_client` to `1.37.0-r35`, `libapk`/`apk-tools` `3.0.9-r0 -> 3.0.13-r0`, and `zlib` `1.3.2-r1 -> 1.4-r0`). Re-scan result: `api` **`0`**, `mock-ttn` **`0`**, `web` **`0`**. Trade-off: `apk upgrade --no-cache` makes rebuilds time-dependent on the Alpine mirror until a newer base digest bundles the patched packages.
- **Verification status:** Executed locally against `aquasec/trivy:0.70.0` on `2026-12-19` (`0` fixable `HIGH`/`CRITICAL` across `api`, `mock-ttn`, `web`). GitHub Actions CI run of `container-scan-and-sbom` (including CycloneDX artifact upload) remains to be observed on PR push (**OPEN 48**).

### 2.5 Dependabot Configuration (`A101`)

`.github/dependabot.yml` (`version: 2`) configures weekly Monday (`06:00 UTC`) updates with `open-pull-requests-limit: 5`, grouped `minor`/`patch` updates (`patterns: ["*"]`, leaving `major` upgrades isolated), descriptive labels, and **no auto-merge** across:
- `nuget` at `/` (Central Package Management via `Directory.Packages.props`)
- `npm` at `/src/Web/tunisia-einvoicing-web` and `/src/Web/tunisia-einvoicing-e2e`
- `docker` at `/docker` and `/src/Web/tunisia-einvoicing-web`
- `docker-compose` at `/docker`
- `github-actions` at `/`

---

## 3. Residual Risks & Trade-Offs

- **Login-only `4 KiB` cap (`OPEN 45`):** Action endpoints without bodies or with small payloads still share the `64 KiB` cap in `StrictJsonBodyParser`.
- **Writable `db` rootfs (`OPEN 46`):** Required for PostgreSQL runtime files and `pgdata`; database compromise relies on `tunisia_app` least privilege (`ADR 0015`) and external anchoring (`OPEN 30`).
- **Fixed `HIGH`/`CRITICAL` gate only (`OPEN 47`):** Unfixed, `MEDIUM`, and `LOW` CVEs do not fail CI (visible via CycloneDX SBOMs), and `loadtest/run-loadtest.ps1` `grafana/k6` digest is outside Dependabot's scanned ecosystems.
- **Pending CI run & `observability` hardening (`OPEN 48`):** Local `aquasec/trivy:0.70.0` scan passed (`0` fixable `HIGH`/`CRITICAL` across `api`, `mock-ttn`, `web`), while the first GitHub Actions `container-scan-and-sbom` run + SBOM upload remain pending; `otel-lgtm` and `otel-collector` remain local-only debug containers without `read_only`/`cap_drop`.
- **Unscanned pulled infra/tooling images (`OPEN 49`):** `container-scan-and-sbom` scans only the built app images (`api`, `mock-ttn`, `web`), not pulled `postgres:16-alpine`, `grafana/k6:0.55.0`, `grafana/otel-lgtm:0.42.0`, or `otel/opentelemetry-collector-contrib:0.167.0`.
