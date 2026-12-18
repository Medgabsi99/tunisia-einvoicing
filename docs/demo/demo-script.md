# Interviewer Walkthrough & Demo Script (7–10 Minutes)

> **Before you begin:** This is a **prototype** with a **MOCK TTN gateway**, placeholder XML (`urn:example:einvoicing:placeholder:v0`), interim XMLDSig signing, and `mock-v0` QR codes—state that clearly upfront. Never print passwords from `docker/.env` on screen.

---

## Advance Setup (2 minutes before the call)

1. Ensure `docker/.env` exists with `APPLY_MIGRATIONS=true`, `SEED_DEV_USERS=true`, `POSTGRES_PASSWORD`, `RUNTIME_DB_PASSWORD`, `DEV_SEED_PASSWORD`, and `MOCK_TTN_API_KEY`.
2. Start the full stack:
   ```powershell
   docker compose -f docker/docker-compose.yml up --build -d
   docker compose -f docker/docker-compose.yml ps
   ```
   Confirm `migrate` shows `Exited (0)` and `db`, `mock-ttn`, `api`, and `web` are healthy/running.
3. Open a PowerShell terminal and load `.env` silently into variables (zero echoed secrets):
   ```powershell
   $envMap = @{}
   Get-Content docker/.env | Where-Object { $_ -and $_ -notmatch '^\s*#' } | ForEach-Object {
       $i = $_.IndexOf('=')
       if ($i -gt 0) { $envMap[$_.Substring(0, $i).Trim()] = $_.Substring($i + 1).Trim() }
   }
   $baseUrl      = 'http://127.0.0.1:8080'
   $seedPassword = $envMap['DEV_SEED_PASSWORD']
   $ownerUser    = if ($envMap['POSTGRES_USER']) { $envMap['POSTGRES_USER'] } else { 'postgres' }
   $runtimeUser  = if ($envMap['RUNTIME_DB_USER']) { $envMap['RUNTIME_DB_USER'] } else { 'tunisia_app' }
   $dbName       = if ($envMap['POSTGRES_DB']) { $envMap['POSTGRES_DB'] } else { 'tunisia_einvoicing' }
   ```
4. Optionally open **`http://127.0.0.1:4200`** in a browser tab alongside the terminal to show the permanent `"MOCK TTN environment – not the real El Fatoora / TTN"` banner and FR/EN toggle.

---

## Step 1 — Login as Roles (45 s)

```powershell
function Get-Token($email) {
    $body = @{ email = $email; password = $seedPassword } | ConvertTo-Json -Compress
    (Invoke-RestMethod -Method Post -Uri "$baseUrl/api/v1/auth/login" -ContentType 'application/json' -Body $body).accessToken
}

$adminToken      = Get-Token 'admin@tunisia-einvoicing.local'
$accountantToken = Get-Token 'accountant@tunisia-einvoicing.local'
$auditorToken    = Get-Token 'auditor@tunisia-einvoicing.local'

$adminH      = @{ Authorization = "Bearer $adminToken" }
$accountantH = @{ Authorization = "Bearer $accountantToken" }
$auditorH    = @{ Authorization = "Bearer $auditorToken" }

Invoke-RestMethod -Method Get -Uri "$baseUrl/api/v1/auth/me" -Headers $auditorH
```

- **Expected output:** `accessToken` issued for all three roles; `/auth/me` shows `tenantId: 11111111-1111-1111-1111-111111111111` and `role: "Auditor"`.
- **Talking points ([ADR 0005](../adr/0005-authentication-authorization-and-tenant-resolution.md), [ADR 0011](../adr/0011-web-ui-angular.md)):**
  - Short-lived `RS256` JWTs (algorithm pinned); `tenant_id` comes exclusively from the validated token, never headers or query strings.
  - Default-deny `FallbackPolicy`; Angular keeps the JWT strictly in an in-memory signal (trading off reload persistence vs `localStorage` scraping).

---

## Step 2 — Create Draft & Idempotent Replay (60 s)

```powershell
$idemKey = "demo-walk-$([Guid]::NewGuid().ToString('N').Substring(0, 12))"
$draftBody = @{
    issueDate = [DateTime]::UtcNow.ToString('yyyy-MM-dd', [System.Globalization.CultureInfo]::InvariantCulture)
    customer  = @{ name = 'Client Demo SARL'; address = 'Tunis'; matriculeFiscal = '7654321/B/B/M/000' }
    lines     = @(
        @{ description = 'Consulting'; quantity = 2.000; unitPriceExclTax = 250.000; vatRate = 0.19 }
    )
} | ConvertTo-Json -Depth 4

$createH = @{ Authorization = "Bearer $accountantToken"; 'Idempotency-Key' = $idemKey }
$draft   = Invoke-RestMethod -Method Post -Uri "$baseUrl/api/v1/invoices" -Headers $createH -ContentType 'application/json' -Body $draftBody
$replay  = Invoke-WebRequest -Method Post -Uri "$baseUrl/api/v1/invoices" -Headers $createH -ContentType 'application/json' -Body $draftBody -UseBasicParsing

"Draft ID: $($draft.id) | Status: $($draft.status) | Replayed: $($replay.Headers['Idempotent-Replayed'])"
```

- **Expected output:** `Status: Draft | Replayed: true` with the same `id` (no duplicate row). Notice client cannot pass `supplierMatriculeFiscal` or totals (`400 request.unknown_property`).
- **Talking points ([ADR 0006](../adr/0006-invoice-api-design.md)):**
  - `pg_advisory_xact_lock` serializes concurrent duplicate keys before lookup; same payload replays cleanly, altered payload fails with `422 idempotency.key_reuse_mismatch`.
  - Supplier identity is snapshotted server-side from `invoicing.tenant_profiles`.

---

## Step 3 — Issue (Gapless Numbering) (45 s)

```powershell
$issued = Invoke-RestMethod -Method Post -Uri "$baseUrl/api/v1/invoices/$($draft.id)/issue" -Headers $accountantH
$issued | Select-Object id, status, number,
    @{ Name = 'totalExclTax'; Expression = { $_.totals.totalExclTax } },
    @{ Name = 'totalVat'; Expression = { $_.totals.totalVat } },
    @{ Name = 'totalPayable'; Expression = { $_.totals.totalPayable } },
    contentHash
```

- **Expected output:** `status: "Issued"`, `number: "FAC-2026-000001"` (or next sequential number), `totalExclTax: 500`, `totalVat: 95`, `totalPayable: 596` (nested under `totals` in `InvoiceDetailResponse`, incl. `1.000` TND sample fiscal stamp), non-empty `contentHash`.
- **Talking points ([ADR 0001](../adr/0001-modular-monolith-architecture.md), [ADR 0003](../adr/0003-issue-transaction-and-signing-boundary.md)):**
  - Why a modular monolith? One local ACID transaction allocates `number_sequences` (`INSERT ... ON CONFLICT DO UPDATE`), seals `ContentHash`, writes `Issued` audit, and inserts `outbox_messages`. A rollback consumes zero numbers (`Code de la TVA art. 18 § III.1`).
  - Signing is intentionally kept **outside** this counter lock so slow crypto/HSM calls never throttle issuance.

---

## Step 4 — Sign (Interim XMLDSig) (30 s)

```powershell
$signed = Invoke-RestMethod -Method Post -Uri "$baseUrl/api/v1/invoices/$($issued.id)/sign" -Headers $accountantH
$signed | Select-Object invoiceId, status, signerKind, signerCertificateThumbprint
```

- **Expected output:** `status: "Signed"`, `signerKind`, 64-hex `signerCertificateThumbprint`.
- **Talking points ([ADR 0007](../adr/0007-teif-placeholder-signing-and-key-custody.md)):**
  - Placeholder XML (`urn:example:einvoicing:placeholder:v0`) + enveloped `RSA-SHA256` XMLDSig with self-check before commit—honestly **not** XAdES and **not** TTN-accepted (`OPEN 1–3, 21`).
  - Write-once `signed_document_bytes` and thumbprint; re-signing returns `409 invoice.not_issued`.

---

## Step 5 — Submit & Watch Worker Transition to `Registered` (60 s)

```powershell
$queued = Invoke-RestMethod -Method Post -Uri "$baseUrl/api/v1/invoices/$($issued.id)/submit" -Headers $accountantH
do {
    Start-Sleep -Seconds 1
    $sub = Invoke-RestMethod -Method Get -Uri "$baseUrl/api/v1/invoices/$($issued.id)/submission" -Headers $auditorH
    Write-Host "state=$($sub.state) attempts=$($sub.attemptCount) ref=$($sub.registrationReference)"
} while ($sub.state -in @('Pending', 'InFlight'))
```

- **Expected output:** `202 Accepted`, then within ~5 s (`PollInterval=5s`) transitions `Pending -> InFlight -> Succeeded` with `registrationReference: "MOCK-..."`.
- **Talking points ([ADR 0008](../adr/0008-ttn-submission-architecture.md)):**
  - `SubmissionWorker` claims rows via `FOR UPDATE SKIP LOCKED` + `claim_token` UUID fencing, verifies archived XMLDSig at `SignedAt`, calls `MockTtnGateway` with `Idempotency-Key = submission.Id`, and verifies the compact `RS256` mock receipt before committing `Registered`.

---

## Step 6 — Download PDF & Registration Receipt (45 s)

```powershell
$pdfPath = Join-Path ([System.IO.Path]::GetTempPath()) 'demo.pdf'
$pdf = Invoke-WebRequest -Method Get -Uri "$baseUrl/api/v1/invoices/$($issued.id)/pdf" -Headers $auditorH -OutFile $pdfPath -PassThru -UseBasicParsing
$magic = [System.Text.Encoding]::ASCII.GetString([System.IO.File]::ReadAllBytes($pdfPath)[0..3])
$receipt = Invoke-WebRequest -Method Get -Uri "$baseUrl/api/v1/invoices/$($issued.id)/registration-receipt" -Headers $auditorH -UseBasicParsing

"PDF status=$($pdf.StatusCode) magic=$magic size=$($pdf.RawContentLength) path=$pdfPath | Receipt header=$($receipt.Headers['X-Mock-Ttn-Profile'])"
```

- **Expected output:** `PDF status=200 magic=%PDF size=<bytes> path=<temp>\demo.pdf | Receipt header=mock-v0`. Open `$pdfPath` to show the bilingual `"Document informatif – non validé par TTN / MOCK"` notice and `mock-v0` QR.
- **Talking points ([ADR 0009](../adr/0009-pdf-qr-document-generation.md)):**
  - On-demand rendering (`QuestPDF 2025.1.0` + `QRCoder 1.6.0`), zero stored PDFs, `500`-line cap matching domain limits, positional line pairing (zero `?? 0m` fallbacks). Note QuestPDF `2025.1.0`'s Community MIT license vs v3.0.

---

## Step 7 — Audit View & Hash-Chain Verification (45 s)

```powershell
# Accountant is denied audit access (expect 403)
try { Invoke-RestMethod -Uri "$baseUrl/api/v1/audit" -Headers $accountantH } catch { "Accountant /audit HTTP: $([int]$_.Exception.Response.StatusCode)" }

# Auditor lists entries and verifies SHA-256 hash chain
Invoke-RestMethod -Method Get -Uri "$baseUrl/api/v1/audit?page=1&pageSize=10" -Headers $auditorH | Select-Object -ExpandProperty items | Select-Object action, entityType, entityId, timestamp
Invoke-RestMethod -Method Get -Uri "$baseUrl/api/v1/audit/verify" -Headers $auditorH
```

- **Expected output:** Accountant gets `403`; Auditor sees `DraftCreated`, `Issued`, `InvoiceSigned`, `InvoiceSubmissionQueued`, `InvoiceRegistered` (note: `AuditLogItemResponse` exposes `id`, `entityType`, `entityId`, `action`, `details`, `timestamp`—no `sequenceNumber` field), and `audit/verify` returns `isValid: true`, `brokenSequenceNumber: null`.
- **Talking points ([ADR 0010](../adr/0010-audit-trail-hardening.md)):**
  - Every state transition writes its audit row in the **same PostgreSQL transaction** (enforced by `AuditCompletenessAndTamperTests`).
  - Verification reads rows + `audit_chain_heads` inside one read-only `REPEATABLE READ` snapshot to prevent false mismatches under concurrent writes.

---

## Step 8 — Tamper Attempt Blocked (Runtime Role `42501` + Trigger) (60 s)

```powershell
# 1. Attempt UPDATE as the non-owner runtime role (tunisia_app) — expected SQLSTATE 42501
docker compose -f docker/docker-compose.yml exec -T db psql -v ON_ERROR_STOP=1 -U $runtimeUser -d $dbName -c "UPDATE audit.audit_logs SET details = 'tampered';"

# 2. Attempt UPDATE even as the DB owner (postgres):
#    - WHERE false matches 0 rows (row-level trigger does not fire -> UPDATE 0)
#    - WHERE sequence_number = 1 hits trg_audit_logs_append_only (error, no row altered)
docker compose -f docker/docker-compose.yml exec -T db psql -v ON_ERROR_STOP=1 -U $ownerUser -d $dbName -c "UPDATE audit.audit_logs SET details = 'tampered' WHERE false;"
docker compose -f docker/docker-compose.yml exec -T db psql -v ON_ERROR_STOP=1 -U $ownerUser -d $dbName -c "UPDATE audit.audit_logs SET details = 'tampered' WHERE sequence_number = 1;"
```

- **Expected output** (verified against `postgres:16-alpine`, whose default `pg_hba.conf` sets `local all all trust` so `docker compose exec` connects over the local Unix socket without a password):
  - `tunisia_app`: `ERROR:  permission denied for table audit_logs` (with `-v VERBOSITY=verbose`: `ERROR:  42501: permission denied for table audit_logs`; `tunisia_app` cannot `UPDATE`, `DELETE`, `TRUNCATE`, `DISABLE TRIGGER`, or `SET ROLE postgres`).
  - `postgres` owner `WHERE false`: `UPDATE 0` (row-level trigger does not fire when zero rows match).
  - `postgres` owner `WHERE sequence_number = 1`: `ERROR:  audit_logs table is append-only. UPDATE operations are forbidden.` (`PL/pgSQL function audit.prevent_audit_log_modification()`).
- **Talking points ([ADR 0015](../adr/0015-database-identities-and-least-privilege.md), `OPEN 30`):**
  - Defense in depth: `api` never holds `POSTGRES_PASSWORD` or schema ownership. Be honest about the boundary: a compromised DB superuser can still disable triggers and rewrite the entire chain until external WORM/KMS anchoring is added (`OPEN 30`).

---

## Step 9 — Dead-Letter Resubmit as `Admin` (60 s)

Create, issue, sign, and submit a **second fresh invoice** (do **not** disable triggers or touch a `Registered` invoice), then immediately guard-update only its `submission.submissions` row while it is still `Pending` (`state = 1`). Here `MaxAttempts` defaults to `6` (`Submission:Worker:MaxAttempts` in `SubmissionOptions.cs`):

```powershell
function New-SubmittedInvoice {
    $d = Invoke-RestMethod -Method Post -Uri "$baseUrl/api/v1/invoices" -Headers $accountantH -ContentType 'application/json' -Body $draftBody
    $null = Invoke-RestMethod -Method Post -Uri "$baseUrl/api/v1/invoices/$($d.id)/issue" -Headers $accountantH
    $null = Invoke-RestMethod -Method Post -Uri "$baseUrl/api/v1/invoices/$($d.id)/sign" -Headers $accountantH
    $null = Invoke-RestMethod -Method Post -Uri "$baseUrl/api/v1/invoices/$($d.id)/submit" -Headers $accountantH
    return $d.id
}

$retryInvoiceId = New-SubmittedInvoice

# TEST SETUP ONLY (owner SQL): move ONLY a still-Pending (state = 1) row to DeadLettered (state = 5).
# The invoice itself stays in status Submitted (4); no triggers are disabled.
docker compose -f docker/docker-compose.yml exec -T db psql -v ON_ERROR_STOP=1 -U $ownerUser -d $dbName -c "UPDATE submission.submissions SET state = 5, attempt_count = 6, last_error_code = 'simulated_timeout', lease_expires_at = NULL, claim_token = NULL WHERE invoice_id = '$retryInvoiceId' AND state = 1;"
# If psql prints "UPDATE 0", the background worker picked the row up first — run this step again with a new invoice.

# Accountant gets 403 Forbidden
try { Invoke-RestMethod -Method Post -Uri "$baseUrl/api/v1/invoices/$retryInvoiceId/submission/resubmit" -Headers $accountantH } catch { "Accountant resubmit HTTP: $([int]$_.Exception.Response.StatusCode)" }

# Admin recovers it -> 202 Accepted (preserves submission.Id as the gateway Idempotency-Key)
Invoke-RestMethod -Method Post -Uri "$baseUrl/api/v1/invoices/$retryInvoiceId/submission/resubmit" -Headers $adminH | Select-Object status, submissionState, resubmitCount

# Watch the worker pick it up and reach Succeeded
do {
    Start-Sleep -Seconds 1
    $resub = Invoke-RestMethod -Method Get -Uri "$baseUrl/api/v1/invoices/$retryInvoiceId/submission" -Headers $auditorH
    Write-Host "state=$($resub.state) attempts=$($resub.attemptCount) resubmitCount=$($resub.resubmitCount) ref=$($resub.registrationReference)"
} while ($resub.state -in @('Pending', 'InFlight'))
```

- **Expected output:**
  - `psql` prints `UPDATE 1` (if it prints `UPDATE 0`, the worker beat the script to `state = 1`; call `New-SubmittedInvoice` again and re-run the guarded `UPDATE` immediately).
  - Accountant gets `403`; Admin gets `202 Accepted` with `status: "Submitted"`, `submissionState: "Pending"`, `resubmitCount: 1` (`ResubmitSubmissionResponse`).
  - Polling `GET /api/v1/invoices/{id}/submission` transitions `Pending -> InFlight -> Succeeded` with a `MOCK-...` `registrationReference`.
  - **Honest replay note:** Because the guarded `WHERE state = 1` update intercepted this second invoice **before** the worker ever dispatched it, the mock gateway processes this submission for the first time and issues a fresh `MOCK-...` reference. When an earlier attempt **did** reach `MockTtnGateway` (matching `Idempotency-Key` + `BodySha256`), `MockTtnInMemoryStore.Process` replays the stored outcome with `Idempotent-Replayed: true` and creates no duplicate registration — proven automatically in `SubmissionIntegrationTests.DeadLetterAfterAcceptedResponseLost_ThenAdminResubmit_ReusesSameIdempotencyKeyAndProducesSingleRegistration` (`...9997` delayed-timeout scenario).
- **Talking points ([ADR 0014](../adr/0014-dead-letter-resubmit-and-load-testing.md)):**
  - Locks `submission.submissions ... FOR UPDATE`, preserves `submission.Id` as the gateway `Idempotency-Key` (proven against `MockTtnGateway`; real TTN replay semantics remain `OPEN 2, 22, 23`), caps resubmits at `5`, and audits `InvoiceSubmissionResubmitted`.

---

## Step 10 — Rate Limiting `429` (30 s)

`ExpensiveEndpointPolicy` (`20` req/`60s`, sliding window, partitioned per `user:{sub}`) protects `GET /api/v1/invoices/{id}/pdf` (alongside `/audit/verify`, `/submit`, and `/submission/resubmit`).

```powershell
$statuses = 1..22 | ForEach-Object {
    try {
        (Invoke-WebRequest -Method Get -Uri "$baseUrl/api/v1/invoices/$($issued.id)/pdf" -Headers $auditorH -UseBasicParsing).StatusCode
    } catch {
        $resp = $_.Exception.Response
        "$([int]$resp.StatusCode) Retry-After=$($resp.Headers['Retry-After'])"
    }
}
$statuses | Select-Object -Last 5
```

- **Expected output:** The first ~`18–20` requests return `200` (if run within `60s` of Steps 6 and 7, those two calls as Auditor already spent `2` permits from the `20/60s` bucket: `GET /pdf` and `GET /audit/verify`); remaining requests return `429 Retry-After=<seconds>` with `application/problem+json` `code: "rate_limit.exceeded"` and `traceId`.
- **Talking points ([ADR 0013](../adr/0013-observability-and-rate-limiting.md)):**
  - `UseAuthentication()` runs **before** `UseRateLimiter()`, so authenticated users get independent `user:{sub}` buckets (`ExpensiveEndpointPolicy = 20/60s`). In-memory single-node limiters only (`OPEN 38`).

---

## Step 11 — Mention One `k6` Load-Test Result (30 s)

Point to [loadtest/README.md](../../loadtest/README.md) — **Profile B (Heavy: `read 30/s, write 10/s, replay 5/s, 60 s`)**, local single run on author's laptop (`i7-12650H`, `32 GB`, `Docker Desktop`, **MOCK gateway — not a production capacity claim**):
- `6489` requests (`106.67 req/s`), `0` failed, `0` `5xx`, `6783/6783` checks (`100%`).
- `http_req_duration` p95 **`22.42 ms`**, `write_flow` p95 **`81 ms`**.
- Default worker drained `540` backlog in `547.32 s` (`~1 submission/s` with `BatchSize = 5`, `PollInterval = 5 s`) to `600` `Succeeded`, `0` rejected, `0` dead-lettered.
- Post-run invariants: `audit/verify` valid (`3006` entries) and `FAC-2026` strictly **gapless** (`count=600, distinct=600, min=1, max=600, seq_last=600`).

---

## Troubleshooting ("If Something Goes Wrong")

| Symptom | Likely Cause & Fix |
| --- | --- |
| `api` fails to start with PostgreSQL auth error for `tunisia_app` | Fresh volume started without `APPLY_MIGRATIONS=true`. Set `APPLY_MIGRATIONS=true` in `docker/.env` and re-run `docker compose -f docker/docker-compose.yml up -d`. |
| Login returns `401` for seeded accounts | `migrate` ran with `SEED_DEV_USERS=false` or password failed `PasswordPolicy`. Check `docker compose -f docker/docker-compose.yml logs migrate` for `SEED_DEV_USERS=true ignored` or policy errors. |
| Browser at `http://127.0.0.1:4200` gets `502 Bad Gateway` on `/api/*` | `api` was recreated alone and nginx cached its old IP. Run `docker compose -f docker/docker-compose.yml restart web`. |
| Ports `4200`, `8080`, or `5100` already in use | Stop conflicting local services or stale Compose stack (`docker compose -f docker/docker-compose.yml down -v`). |
| Step 10 returns `429` immediately | Previous requests used the `60s` sliding window; wait up to `60s` or switch to the `admin` token (separate `user:{sub}` bucket). |
| `psql` asks for password / fails with `tunisia_app` in Step 8 | Ensure `docker compose exec` passes `-U $runtimeUser` (over local Unix socket `trust` inside container or `PGPASSWORD` env var). Never run `ALTER TABLE ... DISABLE TRIGGER` during Step 8. |
| Step 9 `psql` prints `UPDATE 0` | The submission worker claimed the fresh invoice before the SQL ran. Call `New-SubmittedInvoice` again and run the guarded `UPDATE ... AND state = 1` immediately. |
| Cleanup after the demo | Run `Remove-Item $pdfPath -ErrorAction SilentlyContinue` (in `$env:TEMP`) and `docker compose -f docker/docker-compose.yml down -v`. |
