# ADR 0003: What happens inside the Issue transaction, and where signing lives

## Status
Accepted (new, 2026-11-23); amended 2026-11-25 (failure contract of IssueInvoiceService); amended 2026-12-03 (Phase 6 Part A `ISignInvoiceService` boundary and failure contract). Supersedes the ambiguity in ADR 0001 between "Issued" and "cryptographically immutable".

## Context
The lifecycle is `Draft → Issued → Signed → Submitted → Registered | Rejected` (A09). Two questions were left open:

1. Is an Issued invoice already signed?
2. What exactly is immutable after Issue?

Signing may use a hardware token or remote service that is slow or unavailable (A06). The counter row is locked for the whole Issue transaction (ADR 0001), so anything slow inside it throttles every issuance for that tenant.

## Decision
**Inside the Issue transaction (fast, local, database only):**

1. Validate the draft (Code TVA art. 18 § II mentions, totals recomputed).
2. Allocate the number from the tenant/series/year counter row (row lock held until commit; baseline A22).
3. Compute the **content hash** (SHA-256 over a canonical serialisation of the business content: number, date, parties, lines, taxes, totals).
4. Set state `Issued`; persist the hash; append the audit event.
5. Insert the outbox message `InvoiceIssued`.

**Outside it (retriable — `ISignInvoiceService` / worker):**

6. Map → serialize → validate → **sign** → persist the signed bytes once (`ISignInvoiceService.SignAsync`, implemented synchronously in Phase 6 Part A for on-demand API invocation in Part B and/or future worker execution, strictly outside the Issue transaction).
7. Submit to TTN (idempotency key = invoice id) → on success persist the TTN-countersigned bytes, TTN reference and seal payload → state `Registered`.

**What "immutable" means.** After `Issued`, the business content cannot change; this is enforced by the aggregate (no mutators), a database trigger or constraint rejecting updates to sealed columns, and verified by the content hash. The sealed set is the business content only. Lifecycle state, signed bytes, TTN-countersigned bytes, TTN reference and seal payload are **not** sealed: they are written later by the worker, each at most once, so the database guard must exclude them. It is a *business* seal, not a cryptographic signature; the cryptographic signatures are the issuer's (step 6) and TTN's.

**Signing is performed once.** The signed bytes are stored; retries resubmit the **same bytes**, never re-sign (re-signing changes the signature value and would break idempotency).

**Customer visibility [ASSUMPTION: design choice, not a legal rule].** An invoice that is Issued but not yet Registered is not shown to customers and no PDF is produced (ADR 0002, rule 4).

### Failure Contract of IssueInvoiceService

The issuance transaction explicitly distinguishes clean business failure results (returned without throwing) from operational or invariant violations (which abort the transaction, rollback, and throw):

1. **Clean Failure Return (`IssueInvoiceResult(false, null, Error)`)**:
   - The invoice does not exist or does not belong to the calling tenant (draft row not found for this tenant).
   - The invoice is not in `Draft` state (e.g. already `Issued`, `Signed`, `Submitted`, etc.).
   - Concurrency conflict on the draft row (`DbUpdateConcurrencyException`).
   In these scenarios, the service rolls back the transaction using `CancellationToken.None` and returns the descriptive error message, consuming no sequence counter.

2. **Exceptional Abort (Throws and Rolls Back)**:
   - **Cross-tenant access violation**: The command's `TenantId` does not match the scoped `ITenantContext` (`InvalidOperationException`).
   - **No active transaction**: Attempting to execute issuance or credit-note locking queries outside an active transaction (`InvalidOperationException`).
   - **Credit-note reference invalid**:
     - Credit note is missing original invoice number (`CreditNoteValidationException`).
     - Original invoice does not exist for the tenant (`CreditNoteValidationException`).
     - Original referenced document is a credit note, not an invoice (`CreditNoteValidationException`).
     - Original invoice is in `Draft` or `Rejected` state (`CreditNoteValidationException`).
     - Prospective credit note total exceeds the remaining creditable balance (`CreditNoteValidationException`).
   - **Domain validation failures**: Missing supplier matricule fiscal, invalid customer details, line taxes inconsistent, or 999,999 annual numbering sequence overflow (`InvoiceValidationException`, `NumberSequenceOverflowException`).
   - **Infrastructure / persistence failures**: Failure in writing append-only audit entry, failure in saving outbox message, or PostgreSQL trigger constraint rejection (`InvalidOperationException` / `PostgresException`).
   In all exceptional scenarios, the transaction is rolled back via `RollbackAsync(CancellationToken.None)` to undo any state mutations and leave sequence counters untouched before rethrowing.

### Failure Contract of SignInvoiceService (Phase 6 Part A)

Unlike `IssueInvoiceService` (which returns `IssueInvoiceResult(false, ...)` for missing/non-draft/concurrency cases), `ISignInvoiceService.SignAsync` returns `SignInvoiceResult` on success and throws typed contract exceptions (`InvoicingExceptions` / `SigningKeyUnavailableException`) across all failure paths while preserving ADR 0003's core invariants (outside the Issue transaction, atomic write-once persistence, retriable `Issued` state on failure):

1. **Precondition Rejections (Rollback, Throw, No Failure Audit):**
   - `InvoiceNotFoundException` (`invoice.not_found`): Invoice does not exist or belongs to a different tenant (`_tenantContext.CurrentTenantId` only).
   - `InvoiceNotIssuedException` (`invoice.not_issued`): Invoice is in `Draft`, `Signed`, `Submitted`, `Registered`, or `Rejected` (including concurrent duplicate calls losing the `FOR UPDATE` race).
2. **Signing Failures (Rollback Main Tx, Record `InvoiceSigningFailed` in Separate Short Tx, Rethrow):**
   - `InvoiceIntegrityException` (`invoice.integrity_check_failed`): Recomputed `ContentHash` (`V1`/`V2`) mismatches or required issued totals/number are corrupt.
   - `SigningKeyUnavailableException` (`signing.key_unavailable`): No valid certificate/private key is available for the current tenant.
   - `SigningFailedException` (`signing.failed`, generic message without key/path/XML details): XSD validation, cryptographic signing, self-verification, or transaction commit fails.
   After rolling back the primary `IUnitOfWork` transaction (leaving `Issued` and `signed_document_bytes = NULL` intact for retry), `SignInvoiceService` opens an isolated short transaction via `IServiceScopeFactory` to append an `InvoiceSigningFailed` audit entry containing the stable error code only; if that secondary audit write fails, it logs safe diagnostics and rethrows the original signing exception.

## Consequences

**Positive**

- The lock window contains only local database work, which keeps the throughput trade-off in ADR 0001 small.
- A signing or TTN outage never blocks issuance and never loses an invoice; the outbox retries.
- Clear invariants for tests: same content → same hash; Issued content never changes; signed bytes written once.

**Negative / trade-offs**

- There is a window in which an invoice holds a number but is not yet legally registered. The UI must show these states honestly, and an alert is needed for invoices stuck in `Issued`/`Signed` beyond a threshold.
- If TTN rejects, the number is already consumed (A03, A09). Handling is **[OPEN]**: resolve before Phase 7.
- Needs a DB-level guard in addition to the aggregate to be credible as "immutable".