# ADR 0006: Invoice API design

## Status
Accepted (2026-11-26: Phase 5 Part A)

## Context
Phases 1–4 implemented the `Invoicing`, `Taxation`, `Audit`, and `Identity` bounded contexts: domain invariants (`Invoice`, `Customer`, `InvoiceLine`), gapless sequential numbering, transactional outbox, append-only audit trail, JWT authentication (`RS256`), default-deny role policies, and strict `ClaimsTenantContext` resolution from the validated `tenant_id` claim. However, no HTTP endpoints existed yet to create, update, read, list, or issue invoices and credit notes or to query tenant audit entries.

Phase 5 Part A exposes the `Invoicing` domain, `IIssueInvoiceService`, and tenant-scoped `audit.audit_logs` over HTTP under `/api/v1` while preserving every ADR 0001 modular boundary and Phase 4 security guarantee.

**Legal & Regulatory Note**:
Tunisian legislation (Code TVA art. 18 § II and § III.1; Décret gouvernemental n° 2016-1066) mandates required invoice mentions, uninterrupted numbering, electronic signatures, and TTN registration **[SOURCED]**. It does **not** specify REST/HTTP resource shapes, ProblemDetails error extensions, ETag concurrency headers, or paging parameters **[ASSUMPTION]**. Nothing in this ADR claims to be a Tunisian statutory or DGI/TTN requirement unless explicitly tagged **[SOURCED]**. TEIF XML serialization, cryptographic signing, and TTN gateway submission belong to Phases 6–7 and remain **[OPEN]**.

---

## Decisions

### 1. API Resource Model & Strict Anti-Mass-Assignment Contract
- **DTO Isolation**: Endpoints accept and return dedicated HTTP contract models (`CreateDraftInvoiceHttpRequest`, `ReplaceDraftInvoiceHttpRequest`, `CreateCreditNoteDraftHttpRequest`, `InvoiceDetailResponse`, `InvoiceSummaryResponse`, `PagedResponse<T>`, `AuditLogItemResponse`). Domain entities (`Invoice`, `InvoiceLine`) and EF Core entities (`AuditLogEntry`) are never bound from or serialized to HTTP payloads.
- **Forbidden & Unknown Fields (`[JsonUnmappedMemberHandling(Disallow)]`)**: Clients can never supply server-owned attributes (`tenantId`, `number`, `originalInvoiceNumber`, `status`, `totals`, `totalExclTax`, `totalVat`, `fiscalStamp`, `totalPayable`, `lineResults`, `vatSummaries`, `contentHash`, `issuedAt`, `audit`, `lines[i].id`, `lines[i].netAmount`, `lines[i].vatAmount`, etc.). Any unknown or forbidden property at any nesting depth is rejected with `400 Bad Request` (`code: "request.unknown_property"`), not silently ignored **[ASSUMPTION A39]**.
- **Supplier Identity (`supplierMatriculeFiscal`) [ASSUMPTION A35 / OPEN: question 14]**: Because no tenant supplier profile exists yet, `CreateDraft` and `ReplaceDraft` accept `supplierMatriculeFiscal` and validate its structure via `IMatriculeFiscalValidator` (`422` if invalid). Accepting client-supplied `supplierMatriculeFiscal` explicitly **contradicts baseline A08** (`one tenant = one legal entity = one matricule fiscal`): any user with `invoice:create` can place an arbitrary supplier on an invoice. This is a known limitation recorded as `A35` and **OPEN question 14**, to be fixed by a tenant supplier profile in Part B. By contrast, `CreateCreditNote` does not accept supplier or customer inputs and inherits both directly from the referenced original invoice (`ASSUMPTION A15`).
- **Server Tax & Total Computation**: Servers recompute net line amounts, per-rate VAT summaries, fiscal stamp, and payable totals via `ITaxCalculator` (`DbTaxConfigurationProvider` / `HalfUpRoundingPolicy`). Draft entities preserve domain seal rules (`Invoice.Totals` stays `null` until `Issue(...)`), while API responses compute preview totals for `Draft` documents and return sealed stored totals for `Issued`+ documents.
- **Data Formats**: Money and quantity fields accept JSON numbers with at most 3 decimal places (`ASSUMPTION A18`; more decimals are rejected with `400`); monetary responses are JSON numbers rounded to at most 3 decimals; dates use ISO 8601 (`YYYY-MM-DD` for `issueDate`, UTC timestamps for `issuedAt` / `timestamp`); IDs are GUID strings; `status` and `kind` serialize as strings.
- **Issue Date & Chronology [ASSUMPTION A41 / OPEN: question 15]**: `issueDate` is client-supplied and may be back-dated within the numbering fiscal year (`ASSUMPTION A17`); no monotonic chronology is enforced across issued invoice dates (`ASSUMPTION A41`). Whether numbering must follow chronological order of invoice dates is **OPEN question 15**.

### 2. Endpoints & Explicit Authorization Policies
All non-anonymous endpoints require JWT Bearer authentication and carry explicit named authorization policies verified via `EndpointDataSource` tests (`auth:me` on `/api/v1/auth/me`; permission-mapped `RequireRole` policies on invoice/audit endpoints per ADR 0005):

| Method & Path | Authorization Policy | Purpose | Body Limit |
|---|---|---|---|
| `POST /api/v1/invoices` | `invoice:create` | Create a new draft invoice (`201` + `Location` + `ETag`) | 64 KiB |
| `GET /api/v1/invoices/{id}` | `invoice:read` | Get a single invoice or credit note (`200` + `ETag`) | — |
| `GET /api/v1/invoices` | `invoice:read` | Filter, deterministically sort, and page tenant invoices | — |
| `PUT /api/v1/invoices/{id}` | `invoice:create` | Replace an entire draft invoice (`If-Match` required) | 64 KiB |
| `POST /api/v1/invoices/{id}/issue` | `invoice:issue` | Atomically issue a draft via `IIssueInvoiceService` (`200` + `ETag`) | 64 KiB (empty/`{}` only) |
| `POST /api/v1/invoices/{id}/credit-notes` | `invoice:create` | Create a draft credit note against an issued invoice (`201` + `ETag`) | 64 KiB |
| `GET /api/v1/audit` | `audit:read` | Filter, deterministically sort, and page tenant audit entries | — |

### 3. Status & Error Contract (RFC 9110 ProblemDetails + `"code"` Extension)
All non-2xx responses return `application/problem+json` without stack traces or internal CLR diagnostics, including a stable `"code"` extension (and an `"errors"` field-keyed dictionary for `400` / `422` validation failures) **[ASSUMPTION A36]**:

| HTTP Status | Stable `"code"` Values | Meaning |
|---|---|---|
| `200 OK` / `201 Created` | — | Success (`POST` create also sets `Location` and strong quoted `ETag`) |
| `400 Bad Request` | `request.malformed_json`, `request.unknown_property`, `request.validation_failed`, `request.invalid_id`, `request.malformed_request` | Invalid JSON syntax/types, mass-assignment/unknown fields, invalid query params (`pageSize > 100`, bad date/enum), missing required fields, or `> 3` decimals (`A18`) |
| `401 Unauthorized` | — | Missing, invalid, tampered, expired, wrong-audience/issuer, or missing-claim JWT per Phase 4 `JwtBearerHandler` |
| `403 Forbidden` | — | Authenticated role lacks required policy per ADR 0005 role matrix |
| `404 Not Found` | `invoice.not_found` | Invoice/original invoice missing **or** belongs to another tenant (`ASSUMPTION A39`) |
| `409 Conflict` | `invoice.not_draft`, `invoice.concurrency_conflict` | Draft replacement or issuance attempted on non-Draft invoice (e.g., already `Issued`), or concurrent modification detected inside `IssueInvoiceService` |
| `412 Precondition Failed` | `invoice.precondition_failed` | Stale, malformed, wildcard (`*`), or weak (`W/`) `If-Match` ETag on `PUT`, or database `xmin` race on `SaveChanges` |
| `413 Payload Too Large` | `request.payload_too_large` | Request body exceeds `65,536` bytes (64 KiB) |
| `422 Unprocessable Entity` | `invoice.invalid_matricule_fiscal`, `invoice.validation_failed`, `invoice.number_sequence_overflow`, `tax.calculation_failed`, `credit_note.exceeds_balance`, `credit_note.invalid_original_status`, `credit_note.original_is_credit_note`, `credit_note.original_not_found`, `credit_note.validation_failed` | Domain, matricule fiscal structure, VAT configuration, numbering overflow (`> 999,999`), or credit-note invariant violations |
| `428 Precondition Required` | `invoice.precondition_required` | Missing or empty `If-Match` header on `PUT /api/v1/invoices/{id}` |
| `500 Internal Server Error` | `server.internal_error` | Genuine unexpected server faults only (`UseExceptionHandler`); client mistakes never return `500` |

#### Mapping of `IIssueInvoiceService` Outcomes (ADR 0003 Failure Contract)
Because `TunisiaEInvoicing.Modules.Invoicing` keeps domain types internal per ADR 0001 Rule 4, `TunisiaEInvoicing.Modules.Invoicing.Contracts` defines public contract exception base/leaf classes (`InvoiceDomainValidationException`, `CreditNoteDomainValidationException`, `InvoiceStateConflictException`, `NumberSequenceOverflowException`, `DraftConcurrencyException`) inherited by the internal exceptions in `Invoicing`:

| `IIssueInvoiceService` Outcome / Exception | HTTP Status | ProblemDetails `"code"` | Sequence Number Consumed? |
|---|---|---|---|
| `IssueInvoiceResult(false, null, "...not found...")` | `404` | `invoice.not_found` | No |
| `IssueInvoiceResult(false, null, "...not in Draft state...")` | `409` | `invoice.not_draft` | No |
| `IssueInvoiceResult(false, null, "...concurrently modified...")` | `409` | `invoice.concurrency_conflict` | No |
| `InvalidInvoiceStateTransitionException` (`InvoiceStateConflictException`) | `409` | `invoice.not_draft` | No |
| `InvoiceValidationException` (`InvoiceDomainValidationException`) | `422` | `invoice.invalid_matricule_fiscal` or `invoice.validation_failed` | No (rolled back) |
| `CreditNoteValidationException` (`CreditNoteDomainValidationException`) | `422` | `credit_note.exceeds_balance` / `credit_note.invalid_original_status` / `credit_note.original_is_credit_note` / `credit_note.original_not_found` / `credit_note.validation_failed` | No (rolled back) |
| `NumberSequenceOverflowException` (`nextVal > 999,999`) | `422` | `invoice.number_sequence_overflow` | No (rolled back) |
| `TaxCalculationException` | `422` | `tax.calculation_failed` | No (rolled back) |
| `InvalidOperationException` (cross-tenant command guard / no tx) / `PostgresException` | `500` | `server.internal_error` | No (rolled back) |

*Note on Domain Defect Fix*: `PostgresNumberSequenceAllocator` previously threw generic `InvalidOperationException` when exceeding `999,999` despite ADR 0003 documenting `NumberSequenceOverflowException`. It now throws `NumberSequenceOverflowException` so sequence overflow deterministically maps to `422` (`invoice.number_sequence_overflow`).

### 4. Optimistic Concurrency (`ETag` & `If-Match`)
- Responses for `POST /invoices`, `POST /invoices/{id}/credit-notes`, `GET /invoices/{id}`, `PUT /invoices/{id}`, and `POST /invoices/{id}/issue` emit a strong quoted opaque `ETag` encoded from PostgreSQL's `xmin` system column (little-endian Base64 without padding wrapped in double quotes) **[ASSUMPTION A37]**.
- `PUT /api/v1/invoices/{id}` requires a concrete strong `If-Match` header: missing/blank headers return `428`, while weak (`W/`), wildcard (`*`), unparseable, stale, or concurrent-race mismatches (`DbUpdateConcurrencyException` after rollback) return `412`.
- When replacing lines on a `Draft`, `ReplaceDraftAsync` applies a deliberate workaround by forcing `IssueDate` dirty tracking on the parent `Invoice` row so that child-only changes (`invoice_lines`) still execute `UPDATE invoicing.invoices ... WHERE id = @id AND xmin = @expected` and advance `xmin` consistently; this behavior is covered by the concurrency tests (`Concurrency_TwoPutsWithSameETag_OneSucceedsAndOneGets412PreconditionFailed` and `UpdateDraft_MissingIfMatchReturns428_StaleIfMatchReturns412`).

### 5. Tenant Resolution, 404 Indistinguishability, & Paging/Sorting
- **Strict Claim Tenant Resolution**: Tenant ID comes **exclusively** from `ITenantContext.CurrentTenantId` (from the validated `tenant_id` JWT claim). `POST /api/v1/invoices/{id}/issue` passes `tenantContext.CurrentTenantId.Value` directly into `IssueInvoiceCommand`.
- **Conflicting Spoof Attempts**: Any `X-Tenant-Id` header or `?tenantId`/`?tenant_id` query parameter is ignored; any `tenantId` property in JSON request bodies is rejected with `400` (`request.unknown_property`). Cross-tenant lookups/writes on `GET`, `PUT`, `POST /issue`, and `POST /credit-notes` return `404 Not Found` (`invoice.not_found`), indistinguishable from missing IDs **[ASSUMPTION A39]**.
- **Audit Multi-Tenancy**: `AuditDbContext` enforces a global EF Core query filter on `TenantId == CurrentTenantId` (`IAuditLogQueryService`), matching `InvoicingDbContext` and `IdentityDbContext` without touching `AuditDbContextModelSnapshot`.
- **Paging & Deterministic Sort [ASSUMPTION A38]**:
  - Default paging: `page = 1`, `pageSize = 20`, maximum `pageSize = 100`. Values `< 1` or `> 100` are rejected with `400` (never silently clamped).
  - `GET /api/v1/invoices` sorts deterministically by `IssueDate DESC, Id DESC`.
  - `GET /api/v1/audit` sorts deterministically by `CreatedAt DESC, Id DESC`.

### 6. Body Size Limits, Draft Write Auditing, & Privacy
- **Body Size Limit**: Write endpoints enforce a maximum request payload of **64 KiB (`65,536` bytes)** at both Kestrel/Endpoint metadata (`RequestSizeLimitAttribute`) and bounded stream parsing (`StrictJsonBodyParser`), returning `413` `ProblemDetails` on oversize bodies **[ASSUMPTION A40]**.
- **Auditing**: Creating or updating drafts (`DraftCreated`, `DraftUpdated`, `CreditNoteDraftCreated`) writes an entry via `IAuditLogWriter` inside the same `IUnitOfWork` PostgreSQL transaction (`RollbackAsync` undoes both if either fails). `GET` reads do **not** write audit rows. Audit `Details` and application logs record only internal IDs, counts, and status names—never customer names, matricules, addresses, line descriptions, passwords, or JWTs **[ASSUMPTION A40]**.
- **Query-String Log Leak Prevention**: ASP.NET Core's `Microsoft.AspNetCore.Hosting.Diagnostics` logs `"Request starting ... GET http://host/path?query"` at `Information` level whenever that level is enabled (including the default `Development` configuration), which would leak filter values (`customerName`, `entityId`, date ranges) into logs. Therefore `Microsoft.AspNetCore`, `Microsoft.AspNetCore.Hosting.Diagnostics`, `Microsoft.AspNetCore.HttpLogging`, and `Microsoft.AspNetCore.Server.Kestrel` minimum log levels are raised to `Warning` in both `appsettings*.json` and `Program.cs`, `SensitiveDataEnricher` scrubs `QueryString`/`Query`/`RawTarget` and `?query` suffixes on URL/path properties as defense-in-depth, and `UseSerilogRequestLogging` (`IncludeQueryInRequestPath = false`, explicitly bound to the host's configured `Serilog.ILogger`) continues emitting method/path/status request logs without any query string. As a deliberate privacy-over-observability trade-off, raising these framework categories to `Warning` also suppresses `Information`-level framework messages such as authorization-denial logs; denials remain observable as `401`/`403` entries in the Serilog request log.

### 7. Deliberately Not Exposed in Phase 5 Part A
- **No `DELETE` endpoint** and **no endpoint editing an `Issued`+ invoice** (immutability per ADR 0003 / A04).
- **Deferred to Part B**: idempotency keys, a minimal per-tenant supplier profile (replacing client-supplied `supplierMatriculeFiscal`), issue-date validation, OpenAPI schema with the bearer scheme (Development only), and the `scripts/smoke-test.ps1` extension (create and issue an invoice through the API).
- **Deferred to Phases 6–7**: TEIF XML generation, electronic signing, and TTN submission.

---

## Consequences

### Positive
- Exposes the complete Draft -> Update -> Issue -> Credit Note lifecycle and tenant audit queries over HTTP without weakening any ADR 0001 boundary rule or Phase 4 authentication/tenant/rate-limit guarantee.
- Strict DTO binding + `JsonUnmappedMemberHandling.Disallow` prevents mass-assignment and client manipulation of totals, numbers, or tenant scope.
- Real PostgreSQL concurrency tokens (`xmin` ETags) protect Draft edits (`412`), while numbers are allocated from the tenant/series/year counter row via `INSERT ... ON CONFLICT DO UPDATE ... RETURNING` (baseline `A22`) and `Issue` locks the draft row with `FOR UPDATE` (`409`).

### Negative & Trade-offs
- Clients must parse and echo strong `ETag` headers via `If-Match` when editing drafts.
- Recomputing Draft preview totals dynamically on read (`GET` / `LIST`) avoids persisting mutable `Totals` on Drafts, assuming page sizes (`<= 100`) and cached tax rates (`DbTaxConfigurationProvider`) remain lightweight.
- Accepting client-supplied `supplierMatriculeFiscal` contradicts baseline `A08` (`one tenant = one legal entity = one matricule fiscal`): any user with `invoice:create` can put an arbitrary supplier on an invoice. This is a known limitation recorded as `A35` and **OPEN question 14**, to be fixed by a tenant supplier profile in Part B.
