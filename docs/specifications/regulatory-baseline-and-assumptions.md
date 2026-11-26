# Tunisian E-Invoicing: Regulatory Baseline & Assumptions

_Last reviewed: 2026-11-26. This file is the single source of truth for what is **known** versus **guessed**.
Paste it into any AI assistant at the start of every phase._

Every statement carries one tag:

| Tag | Meaning |
|---|---|
| **[SOURCED]** | Taken from a legal text the project owner supplied (named in the "Sources" section). |
| **[REPORTED]** | Stated by secondary sources (vendor blogs, press, tooling sites). Not verified against an official text. |
| **[ASSUMPTION]** | A design decision or guess. Must be configurable or isolated; replace when an official source is found. |
| **[OPEN]** | Unknown. An official document is needed before implementing. |

---

## 1. Legal framework

### 1.1 Primary texts [SOURCED]

**Code de la TVA, art. 18** (consolidated text supplied by the project owner; this version predates the 2025/2026 amendments):

- **§ II**: a VAT-registered person must issue an invoice for each operation. Mandatory mentions: date of the operation; identification and address of the customer and, where the customer must declare its existence, its tax identification number; the supplier's VAT tax identification number; designation of the goods/services and the price excluding tax; VAT rates and amounts.
- **§ II ter** (added by art. 22 of Law n° 2015-53 of 25 Dec 2015, the 2016 Finance Law): VAT-registered persons may issue electronic invoices carrying the § II mentions. An electronic invoice must: carry the **electronic signature(s) of the seller/service provider**; be **registered with the authorised body**; carry a **unique reference issued by the authorised body**. Conditions and procedures are set by government decree. Issuers must file a declaration with the tax administration together with an attestation of adhesion issued by the authorised body. Paper copies are allowed if they carry the registration reference and the issuer's signature and stamp.
- **§ III.1**: VAT-registered persons must use **invoices numbered in an uninterrupted series** ("série ininterrompue").

**Décret gouvernemental n° 2016-1066 of 15 Aug 2016** (conditions and procedures for issuing and archiving electronic invoices), supplied by the project owner:

| Art. | Content | Design consequence |
|---|---|---|
| 1 | Electronic invoice = structured, intelligible, archived content, per a technical specification set by the authorised body. | TEIF spec comes from TTN, not from us. |
| 2 | Management of the system is entrusted to **Tunisie TradeNet (TTN)**. | TTN is the only legal operator. |
| 3 | Invoice carries the **issuer's e-signature** (per the e-certification legislation) **and the authorised body's e-signature**, plus a **unique, readable reference issued by the authorised body**. | Domain must store: issuer-signed XML, TTN-countersigned XML, TTN reference. |
| 4 | Issuers file a declaration with the tax service + TTN adhesion attestation. | Onboarding concern; tenant record may hold the attestation reference. |
| 5 | Processing = **electronic messages exchanged between issuer and TTN; TTN fixes the message format.** | `ITtnGatewayClient` is an anti-corruption boundary. |
| 6 | TTN **registers and archives** invoices. | TTN holds the legal archive. Our local copy is a business record (see A-ARCH). |
| 7-8 | TTN may issue copies on request, and systematically sends copies to the Ministry of Finance. | Nothing to build. |
| 9-10 | Paper copy must say "copie de la facture électronique enregistrée auprès de TTN sous la référence unique n° …" with signature and stamp, **or** a **visible electronic seal** replacing them. | PDF is produced only after registration. |
| 11 | The form of the visible electronic seal is **fixed by TTN**. | QR/seal content comes from TTN **[OPEN]**. |
| 12 | Issuers are exempt from keeping a paper copy; the TTN-registered copy prevails. | |
| 13 | Fees for processing/archiving are paid by the issuer. | Irrelevant to the mock. |

### 1.2 Scope extension to service companies [REPORTED]

- Press and vendor sources attribute the extension to service providers to **article 54 of the 2026 Finance Law**, and the penalty regime (from 1 July 2025) to **article 71 of the 2025 Finance Law**. The consolidated Code TVA text in 1.1 does not contain either amendment. **[OPEN]**: obtain both texts before stating dates, scope or penalty amounts in the README.

### 1.3 Corrections to earlier drafts

- ~~"Article 42 of Finance Law 2015-53"~~ → the relevant provision is **article 22** of Law 2015-53.
- ~~"Decree n° 2016-1098"~~ → that number belongs to an unrelated decree (Financial Analysis Commission). The e-invoicing decree is **n° 2016-1066**.
- The earlier claim that "tax auditors treat gaps as unrecorded sales" had **no source** and has been removed. What the law says is only: invoices must be numbered in an uninterrupted series (art. 18 § III.1).

---

## 2. Assumptions

- **A01 Currency and rounding [ASSUMPTION].** TND, three decimals (millimes), `decimal(18,3)`, half-up rounding (`MidpointRounding.AwayFromZero`). The rounding point (per line vs per tax rate vs per invoice) must follow the TEIF spec **[OPEN]**; isolate it in one `IRoundingPolicy`.
- **A02 VAT rates and fiscal stamp [ASSUMPTION].** Rates 7 % / 13 % / 19 % and a 1.000 TND *droit de timbre* are commonly cited but **no supplied source states them**. Model both as global, effective-dated configuration data (see A25), never as constants. Secondary sources say TEIF totals include the stamp **[REPORTED]**.
- **A03 Numbering [SOURCED rule + ASSUMPTION scope].** Rule: uninterrupted series (Code TVA art. 18 § III.1). Assumptions: one series per tenant, reset each fiscal year, format `FAC-{YYYY}-{NNNNNN}`. The text does not say whether series reset yearly or how many series are allowed **[OPEN]**. Enforced with a per-tenant counter row locked inside the Issue transaction (ADR 0001).
- **A04 Immutability and corrections [ASSUMPTION].** After Issue, business content never changes. Corrections use a linked credit note (*avoir*). The legal treatment of credit notes and the TEIF document-type code are **[OPEN]**.
- **A05 TEIF placeholder [ASSUMPTION].** The decree only says the message format is fixed by TTN **[SOURCED: decree art. 1, 5]**. That this format is XML validated by an XSD is **[REPORTED]** by secondary sources, not by the decree. Secondary sources mention versions 1.8.x and a file-naming convention **[REPORTED, low confidence]**, and one third-party parser reads EDIFACT-style segment names (`Bgm`, `Dtm`, `Lin`, `InvoiceMoa`) **[REPORTED]**. **TEIF must not be assumed to resemble UBL.** Until the official XSD is obtained, the project emits a *simplified placeholder* in its own namespace (`urn:example:einvoicing:placeholder:v0`), clearly named `Placeholder*`, never described as "TEIF-compliant".
- **A06 Signature [REPORTED + OPEN].** The decree requires the issuer's e-signature under the e-certification legislation (art. 3). Secondary sources report XAdES-B/BES with RSA-SHA256 and a TunTrust (ex-ANCE) qualified certificate **[REPORTED]**. The exact profile is **[OPEN]**. Dev/CI uses a self-signed X.509 certificate behind `IInvoiceSigner`.
- **A07 Mock gateway [ASSUMPTION].** Every behaviour of `MockTtnGateway` (status codes, rate limiting, async clearance, reference format) is invented for testing. It is documented as such in the README.
- **A08 Multi-tenancy [ASSUMPTION].** One tenant = one legal entity = one matricule fiscal. Isolation via EF Core global query filters on `TenantId`, plus PostgreSQL row-level security (considered and deferred: ADR 0004, open question 10).
- **A09 Lifecycle [ASSUMPTION].** `Draft → Issued → Signed → Submitted → Registered | Rejected`. "Registered" replaces "Accepted" to match the law's wording (*enregistrée*). A rejected invoice has already consumed its number (A03). Whether it can be corrected and resubmitted under the same number or must be cancelled by credit note is **[OPEN]**; until answered, `Rejected` is a terminal state that requires manual action.
- **A-ARCH Local archive [ASSUMPTION].** TTN is the legal archive (decree art. 6). We nevertheless persist issuer-signed XML, TTN-countersigned XML and the TTN reference as a business record, and make no claim to be an archiving system.
- **A10 Matricule fiscal [REPORTED].** Structure from tooling/advice sites: 13 characters `NNNNNNN/K/V/C/EEE`: 7-digit identifier; check letter `K`; VAT code `V` ∈ {A, B, P, D, N}; category `C` ∈ {M, C, P, N, E}; establishment `EEE` (`000` = head office). The check letter is reported as "mod 23 over a 23-letter alphabet excluding I, O, U", but the mapping from remainder to letter is not given, and a sanity check of the one real-looking example found (`1847070` → `C`) **did not match** the obvious mapping (A=0 gives `K`). **Do not implement the check-letter algorithm** until verified against several real matricules. Phase 2 validates structure and allowed letters only, with the check letter behind `IMatriculeFiscalCheckStrategy`.
- **A11 Rounding point [ASSUMPTION].** VAT is computed per line and rounded half-up to 3 decimals; invoice totals are the sums of rounded lines. Isolated in `IRoundingPolicy`. Final rule must follow TEIF **[OPEN: question 1]**.
- **A12 Content hash [ASSUMPTION].** SHA-256 over a versioned (`V1`), length-prefixed canonical string of business content (ids, number, kind, date, parties, lines, VAT summaries, totals). Signed bytes and TTN data are excluded. This is a business seal only, not a legal signature.
- **A13 Series [ASSUMPTION].** `FAC` for invoices, `AV` for credit notes. The legal rule for credit-note series is **[OPEN: question 7]**.
- **A14 Yearly reset [ASSUMPTION].** Sequence restarts at 1 each year. Format `{SERIES}-{YYYY}-{NNNNNN}`, max 999,999 per series per year. **[OPEN: question 9]**.
- **A15 Credit notes [ASSUMPTION].** Only an issued, signed, submitted or registered invoice can be credited (not Draft or Rejected, not another credit note). Same tenant, supplier and customer as the original. Cumulative credits must not exceed the original total. **[OPEN: questions 5 and 7]**.
- **A16 Stamp on credit notes [OPEN].** Whether the fiscal stamp applies to, or is refunded on, a credit note is unknown. Current behaviour is a placeholder.
- **A17 Fiscal year [ASSUMPTION].** Fiscal year = calendar year; it must equal the issue date's year, and the number's series must match the document kind.
- **A18 Precision [ASSUMPTION].** Quantity and unit price are limited to 3 decimals (millime precision) so that line, summary and total rounding stay consistent.
- **A19 Tenant isolation in persistence [ASSUMPTION].** Tenant isolation is enforced at the query level by EF Core global query filters on `Invoice`, `InvoiceLine`, and `User` (keyed on `TenantId`), supplied by `ITenantContext`. Bypassing the filter (`IgnoreQueryFilters`) is confined by an architecture test (Rule 5) to an allow-list (the administrative handler and the Identity login lookup). PostgreSQL row-level security was considered and not implemented (ADR 0004); this is a deliberate trade-off, not a legal requirement **[OPEN: whether regulators or customers require database-level isolation]**. `ClaimsTenantContext` resolves `TenantId` strictly from the validated `tenant_id` claim; an unauthenticated `Development` request falls back to `DevTenantContext.DefaultTenantId` (and the Docker Compose demo/smoke stack runs in `Development`); `Production` and other non-Development environments fail closed when unauthenticated, and any authenticated principal with a missing, non-GUID, or empty `tenant_id` fails closed in all environments (never falling back to `DevTenantContext`).
- **A20 Aggregate breakdown storage [ASSUMPTION].** Per-line tax results (`line_results`) and per-rate VAT summaries (`vat_summaries`) are stored as `jsonb` columns on `invoicing.invoices`, next to the scalar totals (`numeric(18,3)`). This is a storage choice, not a legal format; the final structure must follow TEIF **[OPEN: question 1]**. The content hash (A12) is computed from domain values, not from the stored JSON.
- **A21 Shared transaction coordination [ASSUMPTION].** A scoped `IUnitOfWork` in Infrastructure.Shared owns one database connection and transaction that all module DbContexts join, so an Issue operation can persist the invoice, audit entry and outbox row in a single PostgreSQL commit (ADR 0003, ADR 0004). This relies on all modules using one PostgreSQL database with one schema per module; splitting modules across databases would require a different mechanism.
- **A22 Gapless sequence locking [ASSUMPTION].** Numbers are allocated from `invoicing.number_sequences` (tenant, series, fiscal year) with `INSERT … ON CONFLICT DO UPDATE … RETURNING` inside the Issue transaction; the row lock holds until commit and a rollback undoes the increment. Gaplessness is by design and verified by concurrent integration tests; it does not cover a database restore or manual SQL.
- **A23 Transactional outbox [ASSUMPTION].** Issue writes an `invoicing.outbox_messages` row (jsonb payload) in the same transaction as the invoice and audit entry. No worker exists yet.
- **A24 Append-only audit [ASSUMPTION].** `audit.audit_logs` rejects UPDATE and DELETE by trigger. The audit and invoice immutability triggers protect against application bugs and mistaken SQL, not against a superuser or table owner; the app should connect as a non-owner role (Phase 11 hardening).
- **A25 Effective-dated tax data [ASSUMPTION].** VAT rates and fiscal stamps live in the `taxation` schema with GiST exclusion constraints against overlapping periods (requires the `btree_gist` extension). Seed data is development sample only (see A02).
- **A26 Credit-note totals [ASSUMPTION / OPEN].** The cumulative credit check compares `total_payable` of issued (non-Draft, non-Rejected) credit notes against the original invoice's `total_payable`. Whether the fiscal stamp should be credited, and whether rejected credit notes count, is **[OPEN: question 7]**.
- **A27 Single-tenant user association and globally unique email [ASSUMPTION].** In this phase, each user is strictly associated with exactly one tenant (`identity.users.tenant_id NOT NULL`), and normalized email is globally unique across all tenants (`identity.users.email`, unique index `IX_users_email`). Multi-tenant users (e.g. accounting firm staff managing multiple clients) are deferred to a later iteration **[OPEN: question 12]**.
- **A28 Unknown user login security logging [ASSUMPTION].** When a login attempt fails for an email address not present in the database, the system executes a dummy PBKDF2 hash verification to mitigate timing enumeration, and logs the failed event to application security logs only, without inserting an entry into `audit.audit_logs`. `audit.audit_logs` requires a non-null `tenant_id`, and unknown users have no authenticated tenant. This prevents unauthenticated attackers from flooding or exhausting storage in the append-only audit table.
- **A29 Password complexity and length policy [ASSUMPTION].** Minimum 8 characters, maximum 128 characters; requires at least one uppercase letter, one lowercase letter, one digit, and one non-alphanumeric character. Validated in domain logic (`PasswordPolicy`) and enforced by the dev user seeder. No Tunisian regulatory requirement for password complexity was identified in the baseline sources [OPEN].
- **A30 Account lockout denial-of-service trade-off [ASSUMPTION].** 5 consecutive failed login attempts trigger a 15-minute account lockout without per-IP rate limiting in Part A, accepting the trade-off that an attacker who knows an email can temporarily deny access to that user. In Part B, per-IP sliding-window (10 req/min) and concurrency (3 in-flight) rate limiting (`CompositeRateLimiter`, wired on the `"LoginPolicy"` endpoint policy) reduces automated burst/parallel lockout-DoS risk **but does not remove it**: counters live in-process (single instance), keyed per `RemoteIpAddress` (pooling shared NAT/proxy users), and cannot stop slow-rate guessing or distributed attackers.
- **A31 Reverse-proxy client IP & HTTPS forwarding for rate limiting and transport [ASSUMPTION / OPEN].** Login rate limiting (`POST /api/v1/auth/login` via `CompositeRateLimiter`: 10 req/min sliding window + max 3 concurrent in-flight per client `RemoteIpAddress`) does **not** trust `X-Forwarded-For` or `X-Forwarded-Proto` by default. Behind a TLS-terminating reverse proxy or ingress, trusting proxy headers safely requires explicit `ForwardedHeadersOptions` (`KnownProxies` / `KnownNetworks`) and edge header sanitization so attackers cannot spoof `X-Forwarded-For` to bypass rate limits **[OPEN: question 13]**.
- **A32 Audit log user pseudonymization and PII exclusion [ASSUMPTION].** `audit.audit_logs` records for identity events (`UserLoginSuccess`, `UserLoginFailed`) record the internal `user.Id` (`Guid`) rather than `user.Email`, avoiding unnecessary email PII duplication in the append-only audit log table. No Tunisian regulatory requirement specifies internal audit log column PII vs pseudonym formatting **[OPEN]**.
- **A33 Container HTTP-only transport, HSTS, and security headers [ASSUMPTION / OPEN].** The container runs on HTTP port `8080` (`ASPNETCORE_HTTP_PORTS=8080`) behind a TLS-terminating edge proxy; `UseHttpsRedirection()` is enabled only when an explicit HTTPS port or `https://` URL is configured, while HSTS (non-Development) relies on edge/forwarded HTTPS. Baseline security headers (`X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy: strict-origin-when-cross-origin`, `Content-Security-Policy: default-src 'none'; frame-ancestors 'none'`, suppressed Kestrel `Server` header) apply uniformly.
- **A34 Default-deny CORS [ASSUMPTION].** Cross-Origin Resource Sharing (CORS) is disabled (none configured by default) until explicit browser client origins are introduced in a future UI phase.

---

## 3. Open questions, in priority order

1. **Official TEIF XSD and implementation guide** (TTN El Fatoora technical dossier, usually obtained via TTN or an integrator). Note: the "Schémas XSD" pages on finances.gov.tn appear to cover other fiscal declarations, not TEIF; confirm before using.
2. **TTN gateway API**: endpoints, auth (mTLS?), message envelopes, error catalogue, rejection semantics.
3. **Signature profile** required by TTN/TunTrust (XAdES level, canonicalisation, digest, certificate chain).
4. **Visible electronic seal / QR content** (decree art. 11).
5. **Rejected invoices**: correct-and-resubmit vs cancel; effect on the number series.
6. **Matricule fiscal check-letter algorithm** with 5+ real examples.
7. **Credit notes**: legal rules and TEIF document type.
8. **Text of LF 2026 art. 54 and LF 2025 art. 71**: exact scope, dates, penalties.
9. **Numbering**: series structure, yearly reset, allowed prefixes.
10. **Isolation requirements**: whether database-level tenant isolation (row-level security) is required beyond application-level filters (A19).
11. **JWT Refresh tokens**: whether refresh tokens with secure rotation and database revocation should be added for long-lived sessions or whether short-lived access tokens alone suffice.
12. **Multi-tenant users**: whether external accountants or group finance officers need access to multiple tenant entities under a single identity with tenant-switching semantics.
13. **Trusted reverse-proxy topology and forwarded headers**: exact load balancer/ingress IP CIDRs (`KnownProxies`/`KnownNetworks`) for `X-Forwarded-For` and `X-Forwarded-Proto`, and edge vs application rate-limiting responsibilities.

## 4. Sources

- Code de la TVA, art. 18 (consolidated text, supplied by the project owner; predates 2025/2026 amendments).
- Décret gouvernemental n° 2016-1066 du 15 août 2016 (supplied by the project owner; JORT of Aug 2016, starting p. 2654; **[OPEN]** confirm the JORT issue number and page range on your copy).
- Secondary, unverified: Edicom (state of e-invoicing in Tunisia), Business News (2026-01-07), Sage Tunisia, Idaraty, vendor/tooling sites on TEIF and matricule fiscal, Odoo `l10n_tn_teif_inbound` module description.