# API Request Examples (PowerShell & `curl.exe`)

All examples target the local Docker Compose `Development` stack (`docker/docker-compose.yml`, bound to `http://127.0.0.1:8080`) with `APPLY_MIGRATIONS=true`, `SEED_DEV_USERS=true`, and `DEV_SEED_PASSWORD` set in `docker/.env`.

> **Honesty notice:** XML signing uses placeholder XML (`urn:example:einvoicing:placeholder:v0`) with interim XMLDSig, submission targets `MockTtnGateway`, and PDFs carry an informative **MOCK** notice + `mock-v0` QR. None of these are TTN-accredited.

---

## 0. Load Dev Password Silently from `docker/.env` (PowerShell)

Avoid typing or hardcoding passwords in scripts or terminal history:

```powershell
$envLines = Get-Content docker/.env | Where-Object { $_ -and $_ -notmatch '^\s*#' }
$envMap = @{}
foreach ($line in $envLines) {
    $idx = $line.IndexOf('=')
    if ($idx -gt 0) {
        $envMap[$line.Substring(0, $idx).Trim()] = $line.Substring($idx + 1).Trim()
    }
}
$seedPassword = $envMap['DEV_SEED_PASSWORD']
$baseUrl = 'http://127.0.0.1:8080'
```

*(In bash: `set -a; source docker/.env; set +a` and use `$DEV_SEED_PASSWORD` with `curl`.)*

---

## 1. Authenticate (`POST /api/v1/auth/login`) & Call `/api/v1/auth/me`

Seeded `Development` accounts (under tenant `11111111-1111-1111-1111-111111111111`):
- `admin@tunisia-einvoicing.local` (`Admin`)
- `accountant@tunisia-einvoicing.local` (`Accountant`)
- `auditor@tunisia-einvoicing.local` (`Auditor`)

### PowerShell (`Invoke-RestMethod`)

```powershell
$loginBody = @{
    email    = 'admin@tunisia-einvoicing.local'
    password = $seedPassword
} | ConvertTo-Json -Compress

$token = (Invoke-RestMethod -Method Post `
    -Uri "$baseUrl/api/v1/auth/login" `
    -ContentType 'application/json' `
    -Body $loginBody).accessToken

$headers = @{ Authorization = "Bearer $token" }
Invoke-RestMethod -Method Get -Uri "$baseUrl/api/v1/auth/me" -Headers $headers
```

### `curl.exe` (Windows PowerShell)

```powershell
$token = ($loginBody | curl.exe -s -X POST "$baseUrl/api/v1/auth/login" `
    -H 'Content-Type: application/json' `
    --data-binary '@-' | ConvertFrom-Json).accessToken

curl.exe -i "$baseUrl/api/v1/auth/me" -H "Authorization: Bearer $token"
```

---

## 2. Tenant Supplier Profile, Draft Create, Idempotent Replay, & Issue

Draft create/replace **reject** client-supplied `supplierMatriculeFiscal` (`400 request.unknown_property`); supplier identity is snapshotted from `invoicing.tenant_profiles` (pre-seeded in `Development` when `SEED_DEV_USERS=true`) and re-snapshotted inside the `issue` transaction for non-credit-note drafts (`422 tenant.supplier_profile_missing` if absent; `409 tenant.matricule_locked` once any document is issued).

```powershell
# Inspect tenant supplier profile (Admin role + If-Match required for updates)
$profileResp = Invoke-WebRequest -Method Get `
    -Uri "$baseUrl/api/v1/tenant/profile" `
    -Headers $headers `
    -UseBasicParsing

# Optional profile update example using the returned ETag header:
# $putHeaders = @{ Authorization = "Bearer $token"; 'If-Match' = ($profileResp.Headers['ETag'] | Select-Object -First 1) }
# $profileBody = @{ legalName = 'My Company SARL'; matriculeFiscal = '1234567/A/A/M/000'; address = 'Tunis, Tunisia' } | ConvertTo-Json
# Invoke-RestMethod -Method Put -Uri "$baseUrl/api/v1/tenant/profile" -Headers $putHeaders -ContentType 'application/json' -Body $profileBody

# Create a draft invoice with Idempotency-Key (16-64 chars: [A-Za-z0-9_-])
$idempotencyKey = "demo-create-key-$([Guid]::NewGuid().ToString('N').Substring(0, 8))"
$createHeaders = @{
    Authorization     = "Bearer $token"
    'Idempotency-Key' = $idempotencyKey
}

$draftBody = @{
    issueDate = [DateTime]::UtcNow.ToString('yyyy-MM-dd', [System.Globalization.CultureInfo]::InvariantCulture)
    customer  = @{
        name            = 'Acme Tunisia SARL'
        address         = '10 Avenue Habib Bourguiba, Tunis'
        matriculeFiscal = '7654321/B/B/M/000'
    }
    lines     = @(
        @{
            description      = 'Engineering Advisory'
            quantity         = 2.000
            unitPriceExclTax = 250.000
            vatRate          = 0.19
        }
    )
} | ConvertTo-Json -Depth 4

$draft = Invoke-RestMethod -Method Post `
    -Uri "$baseUrl/api/v1/invoices" `
    -Headers $createHeaders `
    -ContentType 'application/json' `
    -Body $draftBody

# Replay with the same Idempotency-Key and body -> returns same ID + Idempotent-Replayed: true
$replay = Invoke-WebRequest -Method Post `
    -Uri "$baseUrl/api/v1/invoices" `
    -Headers $createHeaders `
    -ContentType 'application/json' `
    -Body $draftBody `
    -UseBasicParsing
$replay.Headers['Idempotent-Replayed']

# Atomically issue the draft (allocates gapless FAC-YYYY-NNNNNN and seals contentHash)
$issued = Invoke-RestMethod -Method Post `
    -Uri "$baseUrl/api/v1/invoices/$($draft.id)/issue" `
    -Headers $headers

# Fetch issued invoice and (Development/Testing only) OpenAPI JSON
Invoke-RestMethod -Method Get -Uri "$baseUrl/api/v1/invoices/$($issued.id)" -Headers $headers
Invoke-RestMethod -Method Get -Uri "$baseUrl/openapi/v1.json" | Out-Null
```

---

## 3. Sign & Download Placeholder Signed XML

Signing is one-shot (`Issued -> Signed`, no `Idempotency-Key`; repeating `/sign` returns `409 invoice.not_issued`).

```powershell
# One-shot sign (placeholder XML + interim XMLDSig)
$signResult = Invoke-RestMethod -Method Post `
    -Uri "$baseUrl/api/v1/invoices/$($issued.id)/sign" `
    -Headers $headers

# Download stored placeholder XML bytes verbatim
$xmlResp = Invoke-WebRequest -Method Get `
    -Uri "$baseUrl/api/v1/invoices/$($issued.id)/signed-document" `
    -Headers $headers `
    -UseBasicParsing `
    -OutFile "$($issued.number).xml" `
    -PassThru

$xmlResp.Headers['X-Document-Profile']
```

### HTTP Signing & Download Error Reference

| Endpoint | HTTP Status | `ProblemDetails.code` | Cause |
| --- | --- | --- | --- |
| `/sign`, `/signed-document` | `400` | `request.invalid_id` | Route `{id}` is not a valid non-empty GUID |
| `/sign` | `400` | `request.unknown_property` / `request.malformed_json` | Non-empty body other than `{}` or malformed JSON |
| `/sign`, `/signed-document` | `401` | — | Missing or invalid JWT Bearer token |
| `/sign`, `/signed-document` | `403` | — | Role denied (`Auditor` cannot call `/sign`) |
| `/sign`, `/signed-document` | `404` | `invoice.not_found` | Invoice missing or owned by another tenant |
| `/sign` | `409` | `invoice.not_issued` | Invoice is in `Draft` or already `Signed`+ |
| `/signed-document` | `409` | `invoice.not_signed` | Invoice is in `Draft` or `Issued` (no signed bytes) |
| `/sign` | `413` | `request.payload_too_large` | Body exceeds `64 KiB` |
| `/sign` | `500` | `signing.failed` / `invoice.integrity_check_failed` | Signing error or content-hash mismatch (generic detail) |
| `/sign` | `503` | `signing.key_unavailable` | Tenant certificate missing/unusable outside Dev/Testing |

---

## 4. Submit, Poll Status, Download MOCK Receipt, & Dead-Letter Resubmit

```powershell
# 1. Queue the Signed invoice for MOCK TTN submission (202 Accepted)
$submit = Invoke-RestMethod -Method Post `
    -Uri "$baseUrl/api/v1/invoices/$($issued.id)/submit" `
    -Headers $headers
$submit | ConvertTo-Json -Depth 4

# 2. Poll submission status until Succeeded / Rejected / DeadLettered
do {
    Start-Sleep -Seconds 1
    $submissionStatus = Invoke-RestMethod -Method Get `
        -Uri "$baseUrl/api/v1/invoices/$($issued.id)/submission" `
        -Headers $headers
} while ($submissionStatus.state -in @('Pending', 'InFlight'))
$submissionStatus | ConvertTo-Json -Depth 4

# 3. Fetch the MOCK registration receipt (Registered invoices only)
$receipt = Invoke-RestMethod -Method Get `
    -Uri "$baseUrl/api/v1/invoices/$($issued.id)/registration-receipt" `
    -Headers $headers
$receipt | ConvertTo-Json -Depth 4

# 4. Admin-only recovery for DeadLettered submissions (returns 409 submission.not_resubmittable otherwise)
# Invoke-RestMethod -Method Post -Uri "$baseUrl/api/v1/invoices/$($issued.id)/submission/resubmit" -Headers $headers
```

### Mock Gateway Invoice-Number Suffix Scenarios (`MockTtnGateway`)

`POST /mock-ttn/v0/invoices` parses `<documentHeader><number>` (without verifying XMLDSig—the `Submission` worker verifies XMLDSig locally before dispatch):

| Invoice Number Suffix | HTTP Status | Response Code / Outcome | Purpose |
| --- | --- | --- | --- |
| Any other number | `200 OK` | `MOCK-{16 hex}` registration + compact `RS256` receipt (`v = mock-ttn-receipt-v0`) | Normal mock registration (`Submitted -> Registered`) |
| `...9999` | `422 Unprocessable Entity` | `mock_ttn.rejected_invalid_supplier` | Permanent rejection (`Submitted -> Rejected`) |
| `...9998` | `503` (first 2 calls per `Idempotency-Key`), then `200 OK` | `mock_ttn.temporarily_unavailable` then `200` receipt | Transient outage + backoff recovery |
| `...9997` | `200 OK` after delay (`MockTtn:Delay:AmbiguousTimeoutMilliseconds`) | Persists `200` before sleeping; replay returns `Idempotent-Replayed: true` | Ambiguous timeout / post-200 recovery |
| `...9996` | `429 Too Many Requests` (`Retry-After: 1`) | `mock_ttn.rate_limited` | Throttle (`Retry-After` + `DeadLettered` at `MaxAttempts`) |

---

## 5. Download Informative PDF with MOCK QR (`GET /api/v1/invoices/{id}/pdf`)

Allowed for `Admin`, `Accountant`, and `Auditor` on non-Draft invoices (`409 invoice.draft_pdf_not_allowed` for Drafts; `422 documents.pdf_line_limit_exceeded` above `500` lines):

```powershell
$pdfResp = Invoke-WebRequest -Method Get `
    -Uri "$baseUrl/api/v1/invoices/$($issued.id)/pdf" `
    -Headers $headers `
    -UseBasicParsing `
    -OutFile "$($issued.number).pdf" `
    -PassThru

$pdfResp | Select-Object StatusCode, @{ Name = 'ContentType'; Expression = { $_.Headers['Content-Type'] } }
```

---

## 6. Query & Verify Audit Hash Chain (`Admin` / `Auditor` Only)

```powershell
# Page audit logs (Accountant receives 403 Forbidden)
Invoke-RestMethod -Method Get -Uri "$baseUrl/api/v1/audit?page=1&pageSize=20" -Headers $headers

# Independently verify per-tenant SHA-256 chain (snapshot-consistent REPEATABLE READ)
Invoke-RestMethod -Method Get -Uri "$baseUrl/api/v1/audit/verify" -Headers $headers
```
