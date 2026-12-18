# ADR 0010: Audit Trail Hardening, Completeness Gate, & Per-Tenant Tamper-Evident Hash Chain

- **Status:** Accepted (Phase 8 Part B)
- **Date:** 2026-12-08
- **Deciders:** Tunisia E-Invoicing Engineering

---

## 1. Context

Phases 3–8 Part A built an append-only PostgreSQL audit table (`audit.audit_logs`) guarded by `trg_audit_logs_append_only` (`BEFORE UPDATE OR DELETE`), tenant-scoped by EF Core global query filters (`ADR 0004`, `ADR 0005`), exposed via `GET /api/v1/audit` (`audit:read`, `Admin` and `Auditor` allowed), and written across module boundaries through `IAuditLogWriter` (`Audit.Contracts`).

Phase 8 Part B hardens the audit trail across three dimensions:
1. Auditing **every** state-changing operation across all modules atomically inside the same database transaction (`IUnitOfWork`) as its business mutation, closing gaps uncovered by a codebase completeness audit.
2. Establishing an automated **audit coverage gate** (`AuditCompletenessAndTamperTests`) so new `InvoiceStatus` lifecycle states or mutating HTTP routes cannot ship silently without audit coverage.
3. Adding per-tenant sequential ordering (`sequence_number`) and a **SHA-256 hash chain** (`previous_hash`, `entry_hash`) across `audit.audit_logs` with an independent C# verification service (`IAuditChainVerificationService`) exposed at `GET /api/v1/audit/verify` — while explicitly bounding what hash chaining does and does not prove.

---

## 2. Completeness Audit Inventory (State-Changing & Non-Mutating Paths)

Every write path, background worker, startup seeder, and HTTP endpoint across `Api`, `Invoicing`, `Submission`, `Identity`, `Documents`, `Compliance.Teif`, `Taxation`, and `Audit` was audited against the codebase:

| Module / Route / Operation | State Mutation | Audit Action Written | Same Transaction? | Pre-Part B Finding & Part B Action |
|---|---|---|---|---|
| `Invoicing` · `POST /api/v1/invoices` (`InvoiceApplicationService.CreateDraftAsync`) | Insert `Draft` invoice + lines (+ `IdempotencyKeyEntity`) | `DraftCreated` | **Yes** (`IUnitOfWork`) | Already complete and atomic. *(Replay returns stored draft cleanly without extra state mutation or duplicate audit.)* |
| `Invoicing` · `POST /api/v1/invoices/{id}/credit-notes` (`CreateCreditNoteDraftAsync`) | Insert `Draft` credit note + lines (+ `IdempotencyKeyEntity`) | `CreditNoteDraftCreated` | **Yes** (`IUnitOfWork`) | Already complete and atomic. |
| `Invoicing` · `PUT /api/v1/invoices/{id}` (`ReplaceDraftAsync`) | Update `Draft` `issue_date`, supplier snapshot, customer, lines | `DraftUpdated` | **Yes** (`IUnitOfWork`) | Already complete and atomic. |
| `Invoicing` · Draft delete | *(No endpoint / service exists)* | — | — | No draft deletion exists; none added. |
| `Invoicing` · `POST /api/v1/invoices/{id}/issue` (`IssueInvoiceService.IssueInvoiceAsync`) | Lock row, allocate gapless number, `Draft -> Issued`, `Totals`, `ContentHash`, `OutboxMessage` | `Issued` | **Yes** (`IUnitOfWork`) | Already complete and atomic. |
| `Invoicing` · `POST /api/v1/invoices/{id}/sign` (`SignInvoiceService.SignAsync`) | `Issued -> Signed`, write-once `signed_document_bytes`, `signed_at`, signer identity | `InvoiceSigned` (success); `InvoiceSigningFailed` (failure) | **Yes** on `InvoiceSigned`; intentional post-rollback separate tx on `InvoiceSigningFailed` | Already complete; failure audit intentionally commits in a separate short tx after rolling back the failed sign attempt (`A58`). |
| `Invoicing` · `PUT /api/v1/tenant/profile` (`TenantProfileService.UpsertCurrentAsync`) | Insert or update `invoicing.tenant_profiles` | `TenantProfileCreated` / `TenantProfileUpdated` | **Yes** (`IUnitOfWork`) | Already complete and atomic. |
| `Invoicing` · `IdempotencyKeyCleanupWorker.RunCleanupCycleAsync` | Batch-delete expired `invoicing.idempotency_keys` (`expires_at <= @now`) | None | — | Housekeeping only (no tenant business state transition; `expires_at` keys are already logically expired). Explicitly excluded with justification (`A75`). |
| `Invoicing` · `InvoicingSeedService.SeedAsync` | `Development`-only startup profile seed (`SEED_DEV_USERS=true`) | None | — | Development startup bootstrap outside HTTP/tenant claims; explicitly excluded (`A75`). |
| `Submission` · `POST /api/v1/invoices/{id}/submit` (`SubmissionService.EnqueueAsync`) | `Signed -> Submitted` + insert `submission.submissions` (`Pending`) | `InvoiceSubmissionQueued` | **Yes** (`IUnitOfWork`) | Already complete and atomic across `Invoicing`, `Submission`, and `Audit`. |
| `Submission` · `SubmissionWorker` (`Accepted200` + verified receipt) | Submission `InFlight -> Succeeded` + invoice `Submitted -> Registered` | `InvoiceRegistered` | **Yes** (`IUnitOfWork`) | Already complete and atomic. |
| `Submission` · `SubmissionWorker` (`Rejected422`) | Submission `InFlight -> Rejected` + invoice `Submitted -> Rejected` | `InvoiceRejected` | **Yes** (`IUnitOfWork`) | Already complete and atomic. |
| `Submission` · `SubmissionWorker` (direct `DeadLetter`, `signature_invalid`, `receipt_invalid`, `signed_document_missing`, `signer_identity_missing`, `invoice_state_mismatch`) | Submission `InFlight -> DeadLettered` | `SubmissionDeadLettered` | **Yes** (`IUnitOfWork`) | Already complete and atomic (`TryFencedDeadLetterInTransactionAsync`). |
| `Submission` · `SubmissionWorker.ReapPoisonRowsAsync` | Due/expired `attempt_count >= MaxAttempts` -> `DeadLettered` | `SubmissionDeadLettered` | **Yes** (`IUnitOfWork`) | Hardened sort order (`reaped.OrderBy(p => p.TenantId)`) so multi-tenant claim batches lock per-tenant chain heads in deterministic order (`A76`). |
| `Submission` · `SubmissionWorker` (`GatewayOutcomeKind.Transient`) | `Pending` retry update (`< MaxAttempts`) or `DeadLettered` (`>= MaxAttempts`) | `SubmissionAttemptFailed` (plus `SubmissionDeadLettered` at `>= MaxAttempts`) | **Was NO -> Fixed to YES** (`IUnitOfWork`) | **Gap fixed:** `TryRecordAttemptFailedAuditAsync` previously executed in a separate DI scope *after* `unitOfWork.CommitAsync()`. Moved `SubmissionAttemptFailed` directly into the same `IUnitOfWork` transaction as the fenced submission update and removed `TryRecordAttemptFailedAuditAsync`. |
| `Identity` · `POST /api/v1/auth/login` (`AuthenticationService.LoginAsync` valid password) | Atomic SQL reset `failed_attempt_count = 0, lockout_end = NULL` | `UserLoginSuccess` | **Was NO -> Fixed to YES** (`IUnitOfWork`) | **Gap fixed:** `AuthenticationService` previously omitted `IUnitOfWork`, committing SQL reset and `AuditDbContext.SaveChangesAsync()` in separate auto-committed statements. Now wraps update + `UserLoginSuccess` in one `IUnitOfWork` transaction after PBKDF2 hashing. |
| `Identity` · `POST /api/v1/auth/login` (`AuthenticationService.LoginAsync` wrong password) | Atomic SQL increment `failed_attempt_count` (+ `lockout_end` at 5) | `UserLoginFailed` (+ `UserAccountLocked` when locked) | **Was NO -> Fixed to YES** (`IUnitOfWork`) | **Gap fixed:** Wrapped failed-attempt increment + `UserLoginFailed` + optional `UserAccountLocked` inside one `IUnitOfWork` transaction after password verification (`RollbackAsync` restores failed count & lockout cleanly on audit error). |
| `Identity` · `POST /api/v1/auth/login` (unknown email / inactive user / already locked user) | **None** (returns generic `401` after 1 dummy hash verification) | None (Serilog warnings only) | N/A | **Documented policy:** No DB state changes occur; writing `audit_logs` on unauthenticated `AllowAnonymous` unknown/inactive/already-locked rejections would allow DB storage flooding or lack a tenant (`A28`, `A75`). |
| `Identity` · `POST /api/v1/verification/users/{userId:guid}/deactivate` (`TenantUserVerificationService`) | Sets `identity.users.is_active = false` (`Development`/`Testing` verification endpoint) | **Was None -> Fixed: `UserDeactivated`** | **Was NO -> Fixed to YES** (`IUnitOfWork`) | **Gap fixed:** Previously mutated `is_active` with zero audit log and no `IUnitOfWork`. Now transitions inside `IUnitOfWork`, writes `UserDeactivated` (`EntityType="User"`, user `Guid` only, no email PII) atomically when `IsActive` transitions `true -> false`, and is idempotent on repeat calls. |
| `Identity` · `IdentitySeedService.SeedAsync` | `Development`-only startup dev user seed (`SEED_DEV_USERS=true`) | None | — | Development startup bootstrap outside HTTP/tenant context (`A75`). |
| `Documents` · `GET /api/v1/invoices/{id}/pdf`, `GET /signed-document`, `GET /registration-receipt`, `GET /submission`, `GET /invoices*`, `GET /audit*`, `GET /tenant/profile`, `GET /auth/me` | **None** (all reads use `AsNoTracking()`, zero DB writes) | None | N/A | Explicitly **not audited** in `audit.audit_logs` (see §3). |

*(All other modules — `Taxation`, `Compliance.Teif`, and `Documents` — perform zero runtime database state mutations.)*

---

## 3. Read Auditing & Audit Payload Privacy Decisions

1. **Read endpoints & document downloads (`GET /pdf`, `GET /signed-document`, `GET /registration-receipt`, `GET /audit`, etc.) are NOT audited in `audit.audit_logs`:**
   - Reads perform zero domain or persistence state transitions (`AsNoTracking()` only).
   - Writing append-only SQL rows (and taking per-tenant hash-chain locks) on read queries or polling (`GET /submission`, multi-page `GET /audit`, `Auditor` inspection of `PDF`/receipts/XML) would inflate table storage via authenticated read amplification and introduce unnecessary write lock contention on read paths.
   - HTTP access telemetry (method, path without query string, status code) is recorded in Serilog request logs (`UseSerilogRequestLogging`).
   - If Tunisian regulatory rules or compliance policies later require formal export/consultation audit logs, those belong in a dedicated access-telemetry sink rather than mutating-transaction hash chains (`OPEN question 29`).
2. **Audit Payload Hygiene (`A40`, `A32`, `LogHygieneTests`):**
   - Audit `Details` remain strictly limited to internal GUIDs, invoice/profile codes, safe `SignerKind`/certificate thumbprint, registration references, counts, and stable error codes — **never** JWTs, raw passwords, password hashes, API keys, full XML documents, compact receipts, or customer/user email PII.

---

## 4. Automated Audit Coverage Gate

`AuditCompletenessAndTamperTests` enforces two complementary guards:
1. **`StructuralAuditCoverageGate_EveryInvoiceStatusAndMutatingRouteIsExplicitlyAccountedFor`:**
   - Reflects every `InvoiceStatus` enum member and asserts every status maps to explicit expected audit action(s).
   - Inspects ASP.NET Core's runtime `EndpointDataSource` (`Development` host) and asserts every `POST`/`PUT`/`PATCH`/`DELETE` endpoint in the API is classified either in the audited endpoint registry (`ExpectedAuditActionsByMutatingEndpoint`) or in the stateless non-persisting verification probe list (`StatelessNonPersistingMutatingProbes`). Adding a new mutating endpoint or `InvoiceStatus` without auditing it fails the build/test suite immediately.
2. **`EveryMutatingOperationAndLifecycleTransition_EmitsExpectedAuditActionAndValidPerTenantHashChain`:**
   - Exercises all mutating HTTP endpoints and worker transitions (`TenantProfileCreated`, `TenantProfileUpdated`, `DraftCreated`, `DraftUpdated`, `Issued`, `CreditNoteDraftCreated`, `InvoiceSigned`, `InvoiceSubmissionQueued`, `SubmissionAttemptFailed`, `InvoiceRegistered`, `InvoiceRejected`, `SubmissionDeadLettered`, `UserLoginFailed`, `UserAccountLocked`, `UserLoginSuccess`, `UserDeactivated`) end-to-end against PostgreSQL and verifies every expected action exists with a valid `GET /api/v1/audit/verify` hash chain.

---

## 5. Per-Tenant Tamper-Evident Hash Chain Design & Implementation

### 5.1 Ordering Key & Schema (`20261208174500_AddAuditHashChain`)
- **`audit.audit_logs` additions:**
  - `sequence_number` (`bigint NOT NULL`, `CHECK (sequence_number >= 1)`): strictly monotonic 1-based sequence **per `tenant_id`**, resolving concurrent timestamp ties deterministically alongside unique index `(tenant_id, sequence_number)`.
  - `previous_hash` (`character(64) NOT NULL`, `^[0-9a-f]{64}$`): 64 hex zeros (`0000...0000`) for `sequence_number = 1`; otherwise the `entry_hash` of `(tenant_id, sequence_number - 1)`.
  - `entry_hash` (`character(64) NOT NULL`, `^[0-9a-f]{64}$`): SHA-256 digest over canonical fields.
- **`audit.audit_chain_heads`:**
  - Tracks `(tenant_id uuid PK, last_sequence_number bigint NOT NULL >= 0, last_entry_hash character(64) NOT NULL ^[0-9a-f]{64}$)` so each insert knows its exact predecessor without scanning `audit_logs`.
  - Guarded by `trg_audit_chain_heads_no_delete` (`BEFORE DELETE` raises `'audit_chain_heads table rows cannot be deleted.'`).
- **`AuditLogQueryService` deterministic sort:** Updated tie-breaking to `CreatedAt DESC, SequenceNumber DESC, Id DESC` so events emitted within the same microsecond (or fixed test clocks) always return in exact causal chain order.

### 5.2 Canonical Hash Definition (`audit-v1`, Bit-for-Bit SQL & C# Parity)
Both PostgreSQL (`audit.compute_audit_entry_hash(...)`) and .NET (`AuditHashCalculator.ComputeEntryHash(...)`) hash UTF-8 bytes of the newline-separated canonical string:

```text
audit-v1
<tenant_id (lowercase UUID 'D')>
<sequence_number (decimal integer)>
<id (lowercase UUID 'D')>
<created_at_utc ('yyyy-MM-ddTHH:mm:ss.ffffffZ', microsecond-truncated)>
<utf8_byte_len(entity_type)>:<entity_type>
<utf8_byte_len(entity_id)>:<entity_id>
<utf8_byte_len(action)>:<action>
<"NULL" if details IS NULL, else utf8_byte_len(details):details>
<previous_hash (64 lowercase hex chars)>
```

Length-prefixing variable text fields (`entity_type`, `entity_id`, `action`, `details`) and distinguishing `NULL` from `""` (`"NULL"` vs `"0:"`) prevents delimiter-injection ambiguity; normalizing timestamps to exact microseconds in `AuditLogWriter` (`TruncateToMicroseconds`) and in PostgreSQL (`date_trunc('microsecond', NEW.created_at)`) ensures zero sub-microsecond `.NET` tick vs PostgreSQL `timestamptz` rounding drift.

### 5.3 Concurrency Serialization, Lock-Ordering Convention, Isolation Levels, & Triggers
- **Why DB `BEFORE INSERT` trigger (`trg_audit_logs_chain_insert`) + C# verification service:**
  - Computing `sequence_number`, `previous_hash`, and `entry_hash` inside PostgreSQL `BEFORE INSERT` (`audit.chain_audit_log_on_insert`) serializes concurrent writers for the **same tenant** using `INSERT ... ON CONFLICT (tenant_id) DO NOTHING; SELECT ... FROM audit.audit_chain_heads WHERE tenant_id = NEW.tenant_id FOR UPDATE;` inside the caller's active `IUnitOfWork` transaction, with zero cross-tenant contention (different `tenant_id`s lock independent rows).
  - Putting chain assignment in the trigger guarantees raw SQL inserts (including trigger tests) and EF Core `AuditLogWriter` writes (`ValueGeneratedOnAddOrUpdate` reading `RETURNING sequence_number, previous_hash, entry_hash`) cannot leave unchained rows, while **independent verification** runs in C# (`AuditChainVerificationService`, not trusting PostgreSQL to self-attest).
- **`IUnitOfWork` transaction isolation level (verified in code):**
  - `UnitOfWork.BeginTransactionAsync` (`UnitOfWork.cs`) calls `NpgsqlConnection.BeginTransactionAsync(cancellationToken)` without specifying an `IsolationLevel`, so all module write transactions execute under PostgreSQL's default **`READ COMMITTED`** (`IsolationLevel.ReadCommitted`, also noted explicitly in `IssueInvoiceService.cs`).
- **Audit-last lock-ordering convention and verified exceptions:**
  - Placing `<domain writes> -> _auditLogWriter.WriteAsync(...) -> CommitAsync()` is an engineering **convention** intended to acquire `audit.audit_chain_heads(tenant_id)` (`FOR UPDATE`) last before commit and minimize head-lock hold time, rather than a compile-time or trigger-enforced invariant.
  - **Paths verified as audit-last before commit:** Draft create (`InvoiceApplicationService.CreateDraftAsync`), Draft replace (`InvoiceApplicationService.ReplaceDraftAsync` via `PersistWriteInTransactionAsync`), Credit-note draft create (`InvoiceApplicationService.CreateCreditNoteDraftAsync`), Sign (`SignInvoiceService.SignAsync` and standalone failure tx `TryRecordFailureAuditAsync`), Submit/enqueue (`SubmissionService.EnqueueAsync`), Tenant profile upsert (`TenantProfileService.UpsertCurrentAsync` create and update), Login (`AuthenticationService.LoginAsync` failed/lockout and success), User deactivate (`TenantUserVerificationService.DeactivateUserInCurrentTenantAsync`), and all `SubmissionWorker` outcome branches (`Accepted200` `InvoiceRegistered`, `Rejected422` `InvoiceRejected`, `DeadLetter`/max-attempts `TryFencedDeadLetterInTransactionAsync`, and `Transient` retry `< MaxAttempts` `SubmissionAttemptFailed`).
  - **Explicit exceptions violating audit-last convention:**
    1. `IssueInvoiceService.IssueInvoiceAsync`: inserts `OutboxMessage` into `invoicing.outbox_messages` (`SaveChangesAsync`) **after** `_auditLogWriter.WriteAsync("Issued")`, holding `audit.audit_chain_heads(tenant_id)` `FOR UPDATE` across the outbox `INSERT` (insert-only new `Guid` row; acquires no conflicting lock on `invoices` or `tenant_profiles`).
    2. `SubmissionWorker.ClaimAndReapBatchAsync`: calls `ReapPoisonRowsAsync`, writes `SubmissionDeadLettered` audit entries per reaped tenant (ordered deterministically by `TenantId`), and **then** runs `ClaimRowsAsync` (`UPDATE submission.submissions ... FOR UPDATE SKIP LOCKED`) inside the same transaction before `CommitAsync()`.
- **Per-tenant serialization throughput ceiling & failed-login audit noise (`A78`, `A79`, `OPEN 31`):**
  - Every audit write for a tenant holds `audit.audit_chain_heads(tenant_id)` `FOR UPDATE` until the enclosing write transaction commits; maximum single-tenant write throughput (`tps`) is therefore serialized per tenant. *(Updated: local laptop single-run k6 measurements against `MockTtnGateway` were recorded in Phase 10 Part B — see [ADR 0014 §3.4](0014-dead-letter-resubmit-and-load-testing.md#34-what-the-load-test-proves--and-does-not-prove); production SLA targets remain **OPEN question 31**.)*
  - Wrong-password attempts on active, unlocked accounts write `UserLoginFailed` (and `UserAccountLocked` at 5 failures) per attempt, creating bounded audit-log growth and chain-head serialization per targeted account during credential stuffing until lockout (`15 minutes` per user); unknown-email, inactive, and already-locked rejections perform no DB writes (Serilog warnings only). *(Updated: HTTP login and API rate limiting shipped in Phase 10 Part A — see [ADR 0013](0013-observability-and-rate-limiting.md).)*

### 5.4 Backfill & Migration Transaction Behavior (Verified in Code)
The migration `20261208174500_AddAuditHashChain` safely upgrades pre-existing unchained rows by:
1. Temporarily disabling `trg_audit_logs_append_only`.
2. Backfilling per `tenant_id` in deterministic `(created_at ASC, id ASC)` order using `audit.compute_audit_entry_hash(...)` and populating `audit.audit_chain_heads`.
3. Re-enabling `trg_audit_logs_append_only`, applying `NOT NULL` / `CHECK` / unique `(tenant_id, sequence_number)` constraints, and attaching `trg_audit_logs_chain_insert`.
Verified end-to-end by `AuditMigration_BackfillExistingPreHashRows_ProducesVerifiablePerTenantChains`.
- **Single-transaction migration execution (`A80`):** `AuditMigrationRunner.MigrateAsync` delegates to EF Core `_context.Database.MigrateAsync`, and `20261208174500_AddAuditHashChain` leaves `suppressTransaction` unset, so EF Core/Npgsql wraps the entire `Up()` migration (`DISABLE TRIGGER`, backfill `UPDATE` loop, `ENABLE TRIGGER`, constraints, triggers) inside **one PostgreSQL transaction** (`ACCESS EXCLUSIVE` lock prevents concurrent unhashed inserts during cutover). Across modules, `Program.cs` runs each `IDbMigrationRunner` sequentially in its own transaction. Doing a full-table `UPDATE` in one migration transaction assumes small/pre-launch row counts; large populated production tables would require a maintenance window or batched cutover (`A80`).

### 5.5 Verification Endpoint (`GET /api/v1/audit/verify`) & Tenant Query-Filter Isolation
- **Policy:** `audit:read` (`Admin` and `Auditor` allowed; `Accountant` `403`; unauthenticated `401`; tenant resolved strictly from `ITenantContext` without `IgnoreQueryFilters()`).
- **Consistent Snapshot Read (`IsolationLevel.RepeatableRead` + `READ ONLY`):** Whenever `_dbContext.Database.CurrentTransaction is null && _dbContext.Database.IsRelational()`, `AuditChainVerificationService.VerifyCurrentTenantAsync` opens `BeginTransactionAsync(IsolationLevel.RepeatableRead)` and issues `SET TRANSACTION READ ONLY;` before reading `AuditLogs` and `AuditChainHeads`, ensuring both queries share one PostgreSQL MVCC snapshot with zero head/write lock contention and no false `chain_head_mismatch` during concurrent writes (`VerifyAuditChain_RepeatedVerificationUnderConcurrentAuditWrites_AlwaysReturnsValid`).
- **`AuditChainHeads` Query Filter Isolation:** `AuditDbContext` configures identical EF Core global tenant query filters (`CurrentTenantId == null || e.TenantId == CurrentTenantId`) on **both** `AuditLogs` (`AuditDbContext.cs` line 68) and `AuditChainHeads` (`AuditDbContext.cs` line 91), verified both when a tenant has `EntryCount == 0` alongside another tenant's head and when another tenant's head row is corrupted (`VerifyAuditChain_AuditChainHeadsQueryFilterIsolatesTenants_EvenWhenHeadIsEmptyOrCorrupted`).
- **Headers & Response:** `Cache-Control: no-store`. Streams all rows for `CurrentTenantId` ordered by `(SequenceNumber, CreatedAt, Id)`, verifies contiguous `1..N` sequence, links (`PreviousHash == prior EntryHash`, starting from `0000...0000`), independently recomputes SHA-256 via `AuditHashCalculator`, and checks agreement with `audit.audit_chain_heads`. Returns `200 OK` `AuditChainVerificationResponse` (`IsValid = true/false`, `EntryCount`, `FirstSequenceNumber`, `LastSequenceNumber`, `HeadHash`, `BrokenSequenceNumber`, `FailureReason`), detecting intermediate SQL tampering when triggers are bypassed (`VerifyAuditChain_EnforcesRbacCrossTenantIsolationAndDetectsSqlTampering`).
- **`O(N)` Scan Cost & Rate Limiting (`A79`, `OPEN 32`):** Each verification call performs an `O(N)` full-chain scan and `O(N)` SHA-256 recomputations for that tenant. *(Updated: `ExpensiveEndpointPolicy` (`20` req/`60s`) shipped on `GET /api/v1/audit/verify` in Phase 10 Part A per [ADR 0013](0013-observability-and-rate-limiting.md); incremental checkpointed range verification remains open under `OPEN question 32`.)*

### 5.6 Immutability Triggers Confirmed
- `trg_audit_logs_append_only` (`BEFORE UPDATE OR DELETE ON audit.audit_logs`) raises `'audit_logs table is append-only. <OP> operations are forbidden.'` (`AuditLogs_AppendOnlyTrigger_RejectsUpdateAndDelete`).
- `trg_audit_chain_heads_no_delete` (`BEFORE DELETE ON audit.audit_chain_heads`) raises `'audit_chain_heads table rows cannot be deleted.'` (`AuditHashChain_TriggerAndHeadNoDelete_MatchCSharpCalculatorAcrossEdgeInputs`).

### 5.7 Threat-Model Boundaries (What This Does NOT Prove)
- **Compromised PostgreSQL superuser / table owner:** A principal with table ownership or superuser privilege can run `ALTER TABLE audit.audit_logs DISABLE TRIGGER trg_audit_logs_append_only` (as demonstrated in test `VerifyAuditChain_EnforcesRbacCrossTenantIsolationAndDetectsSqlTampering` and in migration backfill) or `TRUNCATE`, and **rewrite an entire tenant's chain and `audit.audit_chain_heads` from entry 1 to N** so every SHA-256 link passes internal verification.
- Mitigating a compromised database owner requires:
  1. Connecting the application as a **non-owner PostgreSQL role** restricted to `SELECT, INSERT` on `audit.audit_logs` and `SELECT` on `audit.audit_chain_heads` with `SECURITY DEFINER` trigger hardening (`REVOKE UPDATE, DELETE, TRUNCATE` + no trigger/DDL ownership — **implemented in Phase 10 Part C**, resolving `A24`; see [ADR 0015](0015-database-identities-and-least-privilege.md)).
  2. **External trust anchoring / signing** (e.g., periodic signed head-hash checkpoints exported to external WORM/append-only storage or HSM/KMS-signed chain roots — recorded as `OPEN question 30`).

---

## 6. Known Limitations (Original Phase 8 Part B Baseline, With Phase 10 Updates)

1. **Per-tenant write serialization throughput ceiling (`A78`, `OPEN question 31`):** `audit.audit_chain_heads` `FOR UPDATE` locking serializes same-tenant audit writers per transaction. *(Local laptop single-run k6 measurements recorded in [ADR 0014 §3.4](0014-dead-letter-resubmit-and-load-testing.md#34-what-the-load-test-proves--and-does-not-prove); production SLA targets remain open.)*
2. **`GET /api/v1/audit/verify` `O(N)` cost (`A79`, `OPEN question 32`):** Streams all entries for the tenant cleanly (`AsAsyncEnumerable()`), computing `O(N)` hashes per call. *(HTTP `ExpensiveEndpointPolicy` rate limiting shipped in Phase 10 Part A per [ADR 0013](0013-observability-and-rate-limiting.md); incremental range verification from signed checkpoints remains deferred.)*
3. **Credential-stuffing failed-login audit noise on active accounts (`A79`):** Wrong-password bursts against active unlocked emails emit `UserLoginFailed`/`UserAccountLocked` rows up to the 5-attempt lockout threshold per user (15m window), while unknown/inactive/locked attempts are Serilog-only. *(HTTP rate limiting shipped via `LoginPolicy` + `GlobalLimiter`, [ADR 0013](0013-observability-and-rate-limiting.md).)*
4. **No external/HSM head-hash checkpointing (`OPEN question 30`):** Internal SHA-256 chaining detects partial row modification or sequence deletion, not a full chain rewrite by a compromised DB table owner.
5. **Non-owner DB runtime role (`A24`) — [Resolved in Phase 10 Part C]:** Migration owner (`ConnectionStrings:Migrations`) and restricted runtime role (`ConnectionStrings:Runtime` / `tunisia_app`) are separated in [ADR 0015](0015-database-identities-and-least-privilege.md).
6. **Single-transaction migration backfill assumption (`A80`):** `20261208174500_AddAuditHashChain` executes backfill in one transaction holding `ACCESS EXCLUSIVE` on `audit.audit_logs`, assuming pre-launch/small table sizes.
7. **Access/read audit policy (`OPEN question 29`):** Read downloads (`GET /pdf`, `GET /registration-receipt`, `GET /signed-document`, `GET /audit*`) are intentionally omitted from `audit.audit_logs` today and logged only in Serilog request logs.
