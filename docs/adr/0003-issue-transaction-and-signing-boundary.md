# ADR 0003: What happens inside the Issue transaction, and where signing lives

## Status
Accepted (new, 2026-11-23). Supersedes the ambiguity in ADR 0001 between "Issued" and "cryptographically immutable".

## Context
The lifecycle is `Draft → Issued → Signed → Submitted → Registered | Rejected` (A09). Two questions were left open:

1. Is an Issued invoice already signed?
2. What exactly is immutable after Issue?

Signing may use a hardware token or remote service that is slow or unavailable (A06). The counter row is locked for the whole Issue transaction (ADR 0001), so anything slow inside it throttles every issuance for that tenant.

## Decision
**Inside the Issue transaction (fast, local, database only):**

1. Validate the draft (Code TVA art. 18 § II mentions, totals recomputed).
2. Lock the tenant counter row and allocate the number.
3. Compute the **content hash** (SHA-256 over a canonical serialisation of the business content: number, date, parties, lines, taxes, totals).
4. Set state `Issued`; persist the hash; append the audit event.
5. Insert the outbox message `InvoiceIssued`.

**Outside it (the worker, retriable):**

6. Map → serialize → validate → **sign** → persist the signed bytes once.
7. Submit to TTN (idempotency key = invoice id) → on success persist the TTN-countersigned bytes, TTN reference and seal payload → state `Registered`.

**What "immutable" means.** After `Issued`, the business content cannot change; this is enforced by the aggregate (no mutators), a database trigger or constraint rejecting updates to sealed columns, and verified by the content hash. The sealed set is the business content only. Lifecycle state, signed bytes, TTN-countersigned bytes, TTN reference and seal payload are **not** sealed: they are written later by the worker, each at most once, so the database guard must exclude them. It is a *business* seal, not a cryptographic signature; the cryptographic signatures are the issuer's (step 6) and TTN's.

**Signing is performed once.** The signed bytes are stored; retries resubmit the **same bytes**, never re-sign (re-signing changes the signature value and would break idempotency).

**Customer visibility [ASSUMPTION: design choice, not a legal rule].** An invoice that is Issued but not yet Registered is not shown to customers and no PDF is produced (ADR 0002, rule 4).

## Consequences

**Positive**

- The lock window contains only local database work, which keeps the throughput trade-off in ADR 0001 small.
- A signing or TTN outage never blocks issuance and never loses an invoice; the outbox retries.
- Clear invariants for tests: same content → same hash; Issued content never changes; signed bytes written once.

**Negative / trade-offs**

- There is a window in which an invoice holds a number but is not yet legally registered. The UI must show these states honestly, and an alert is needed for invoices stuck in `Issued`/`Signed` beyond a threshold.
- If TTN rejects, the number is already consumed (A03, A09). Handling is **[OPEN]**: resolve before Phase 7.
- Needs a DB-level guard in addition to the aggregate to be credible as "immutable".
