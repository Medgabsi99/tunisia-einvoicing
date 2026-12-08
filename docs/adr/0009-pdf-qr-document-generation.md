# ADR 0009: On-Demand Informative PDF & MOCK QR Generation (`Documents`)

- **Status:** Accepted (Phase 8 Part A; **MOCK QR & informative layout only — NOT TTN-validated**)
- **Date:** 2026-12-07
- **Deciders:** Tunisia E-Invoicing Engineering

---

## 1. Context

Phase 8 introduces human-readable invoice PDF generation with an embedded QR code while keeping modular monolith isolation (`ADR 0001`), fail-closed tenant boundaries (`ADR 0004`, `ADR 0005`), and regulatory honesty.

At this phase:
- Décret gouvernemental n° 2016-1066 arts. 9–11 establish that a paper copy must carry TTN registration wording and either issuer signature/stamp or a *cachet électronique visible* whose format TTN fixes, **but TTN's official QR / visible electronic seal payload specification remains unknown (`OPEN question 19`, `OPEN question 27`)**.
- **Phase 8 Part A** delivers PDF + MOCK QR generation only (`Documents` and `Documents.Contracts`); audit trail expansion and compliance reporting are deferred beyond Part A.

---

## 2. Decisions

### 2.1 Library Selection & Licensing

| Package | Version | License | Purpose | Rationale |
|---|---|---|---|---|
| `QuestPDF` | `2025.1.0` | **QuestPDF License (`PackageLicense.md` in `2025.1.0`: Community MIT / Professional / Enterprise)** *(newer QuestPDF releases use Community License v3.0)* | Production PDF layout & pagination | Declarative pagination, repeating table headers across page breaks, built-in bundled `Lato` font (`OFL.txt`, with OpenType ligatures disabled so Latin/French text extracts cleanly without `.notdef`/CMap gaps in minimal Linux containers). Chosen over `PDFsharp` / `PdfSharpCore` for multi-page table layout ergonomics, and isolated behind `IInvoicePdfService` so a commercial or alternative renderer can swap in later without changing callers. |
| `QRCoder` | `1.6.0` | **MIT** | Production QR PNG generation | Pure managed `.NET` generation via `PngByteQRCode` (`ECCLevel.M`, explicit quiet zone) without any `System.Drawing` / GDI+ dependency on Linux containers. |
| `PdfPig` | `0.1.16` | **Apache-2.0** | Test-only PDF text/metadata/image verification | Permissive Apache-2.0 parser (`UglyToad.PdfPig`) used in `Documents.UnitTests` and `Api.IntegrationTests` to assert rendered row text, pagination, metadata hygiene, and embedded image extraction. |
| `ZXing.Net` | `0.16.11` | **Apache-2.0** | Test-only QR pixel decoding | Pure managed `BarcodeReaderGeneric` + `RGBLuminanceSource` verifying end-to-end round-trip QR readability from generated PDF image streams without `System.Drawing`. |

#### Governing License for Pinned `QuestPDF` `2025.1.0` (`PackageLicense.md` / NuGet)

Pinned **`QuestPDF` (`2025.1.0`)** ships `<license type="file">PackageLicense.md</license>` inside `questpdf.2025.1.0.nupkg`, displayed identically at [`https://www.nuget.org/packages/QuestPDF/2025.1.0/License`](https://www.nuget.org/packages/QuestPDF/2025.1.0/License). That bundled `PackageLicense.md` (`# QuestPDF License` — *License Selection Guide*, *QuestPDF Community MIT License*, and *QuestPDF Professional and Enterprise Use License*) governs the pinned `2025.1.0` release (`QuestPDF.Settings.License = LicenseType.Community` must still be configured at runtime):

- **Overview (`License Selection Guide`):** *"The licensing options for QuestPDF include the MIT license (which is free), and two tiers of paid licenses: the Professional License and the Enterprise License."*
- **Community MIT eligibility (`License Selection Guide`):**
  - **Transitive Dependency Usage:** *"If you're using QuestPDF as a transitive dependency, you're free to use it under the MIT license without any cost."*
  - **Non-profit Usage:** *"If you represent an open-source project, a charitable organization, or are using QuestPDF for educational purposes or training courses, you can also use QuestPDF for free under the MIT license."*
  - **Small Businesses:** *"For companies generating less than \$1M USD in annual gross revenue, you can use QuestPDF under the MIT license for free."*
  - **Larger Businesses:** *"Companies with an annual gross revenue exceeding \$1M USD are required to purchase a paid license. The type of license you need depends on the number of developers working on projects that use QuestPDF: Professional License - If there are up to 10 developers in your company who are using QuestPDF, you need to purchase the Professional License. Enterprise License - If your company has more than 10 developers using QuestPDF, the Enterprise License is the right choice."*
- **Community MIT operative grant (`## QuestPDF Community MIT License`):** Standard MIT terms — *"Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions: The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software."* Bundled third-party components inside `2025.1.0` carry their own notices (`LatoFont/OFL.txt`, `ExternalDependencyLicenses/*`).
- **Paid tier (`## QuestPDF Professional and Enterprise Use License`):** *"If you wish to use the Software in a production environment, the purchase of a license is required."* Non-production testing/evaluation is permitted at no charge (*"If you wish to use the Software in a non-production environment, such as for testing and evaluation purposes, you may download and access the source and/or binaries at no charge"*); paid terms grant *"the right to distribute the Software (without royalty) as part of packaged commercial products"*, keep ownership/IP with QuestPDF, include a *"Do No Harm"* restriction (*"not to utilize the software in a manner which is disparaging to QuestPDF, and not to rent, lease or otherwise transfer rights to the Software"*), and pair a perpetual release-revision license with an annual update subscription.

#### How Later QuestPDF Releases Differ (`Community License v3.0`, Effective Date 6 July 2026)

Newer QuestPDF releases on [`questpdf.com/license/community.html`](https://www.questpdf.com/license/community.html) and [`questpdf.com/license/guide.html`](https://www.questpdf.com/license/guide.html) moved to **Version `3.0`** (Effective Date `6 July 2026`), which **does not apply** to pinned `2025.1.0` (under v3.0's own *Applicable Version* clause: *"The version of this Community License distributed or published with a given release of the Software governs your use of that release. A later version of this Community License applies to a release only if it was distributed with that release or you expressly accept the later version."*), but **would apply if `QuestPDF` is upgraded later**:

- **Non-MIT source-available commercial license:** v3.0 states *"This is a source-available commercial license. It is not an OSI-approved open-source license, and the MIT License does not govern use of the Software under this Community License."*
- **Stricter eligibility & exclusions:** Retains *"annual gross revenue under USD 1,000,000 in its most recently completed fiscal year, measured on a consolidated basis across entities under common control"*, restricts OSS eligibility to *"an open-source project distributed under an OSI-approved license"*, and excludes *"Public-sector entities and government agencies — other than academic institutions covered by category (4) — and publicly traded companies... regardless of revenue."*
- **Transition, redistribution, paid tiers & ML training:** Adds a *"90-day transition period"* if eligibility ends, permits redistribution *"only as a compiled component of your own Derivative Applications"* (not source form), caps paid-license non-production evaluation to **60 days**, drops developer-count tiering (`Professional` vs `Enterprise` instead covers single entity vs `Affiliates`), and adds a restriction not to *"use the Software or QuestPDF source code as training data for a machine learning model, except for ordinary developer use of code assistants or similar tools in connection with your own integration work."*

Because this repository itself uses the MIT License model, downstream operators running QuestPDF in commercial production outside `2025.1.0`'s Community MIT eligibility (or after any future upgrade to `v3.0`-governed releases) must purchase a Professional/Enterprise license or replace the internal renderer behind `IInvoicePdfService`.

All package versions are centrally pinned in `Directory.Packages.props`.

---

### 2.2 Modular Boundary & Data Flow (Rules R1–R8)

- **New projects:** `TunisiaEInvoicing.Modules.Documents.Contracts` (pure DTOs/interfaces/exceptions; zero EF/ASP.NET/`Infrastructure.Shared` refs per **R2**) and `TunisiaEInvoicing.Modules.Documents` (references `Documents.Contracts`, `Invoicing.Contracts`, `Infrastructure.Shared`, `QuestPDF`, `QRCoder`; **R1** & **R3** preserved).
- **Encapsulation (R4):** Only `DocumentsModuleExtensions` is `public`; renderers, formatters, QR payload builders, options, and `InvoicePdfService` are `internal`.
- **Read-only projection & positional line pairing (`IInvoicePdfReadService`):**
  - Added to `Invoicing.Contracts` and implemented by `InvoicePdfReadService` (`Invoicing`) using `_dbContext.Invoices.AsNoTracking().Include(i => i.Lines)` (zero `IgnoreQueryFilters()` per **R5**).
  - Loads lines with the exact `Include(i => i.Lines)` query pattern used by `IssueInvoiceService`, `ContentHashCalculator`, and `SignInvoiceService` (never resorting lines separately by `Guid` `Id`) and pairs `invoice.Lines[i]` directly with `invoice.Totals.LineResults[i]` by positional index.
  - Verifies non-Draft integrity invariants (`Number` present, `Totals` non-null, `Lines.Count > 0`, `Totals.LineResults.Count == Lines.Count`, and `invoice.VerifyContentHash()`); any mismatch or missing `Totals` on a non-Draft row logs `InvoiceId` and `TenantId` only and throws `InvoiceIntegrityException` (`500 invoice.integrity_check_failed`) with **zero** silent `?? 0m` fallback.
- **SHA-256 projection:** `DocumentSha256` uses `TtnDocumentSha256` when registered, or `SHA-256(SignedDocumentBytes)` when signed/submitted; `Issued` invoices omit `documentSha256` and `registrationReference`.

---

### 2.3 HTTP Endpoint, Line Cap Reconciliation, Draft 409 & Error Mapping

- **Route:** `GET /api/v1/invoices/{id}/pdf`, authorization policy `invoice:read` (`Admin`, `Accountant`, and `Auditor` allowed; unauthenticated -> `401`).
- **On-demand / non-persistent:** PDFs are rendered exclusively from persisted database state on each request (never client body/query inputs, zero binary storage in PostgreSQL or disk).
- **Reconciled 500-line limit:** Domain (`Invoice.MaxLines = 500`), API request validation (`InvoiceRequestValidator.MaxLinesPerDocument = 500`), placeholder TEIF (`PlaceholderTeifXmlSerializer` 500), and `DocumentsOptions.MaxLines = 500` all share the same ceiling so no valid domain/API invoice can become undownloadable. If an operator lowers `Documents:MaxLines` or a legacy row exceeds it, `InvoicePdfService` throws `InvoicePdfLineLimitExceededException` -> **`422 Unprocessable Entity`** (`code = "documents.pdf_line_limit_exceeded"`), never a generic 500.
- **Missing or cross-tenant:** Returns `404 Not Found` (`code = "invoice.not_found"`, identical body for both cases).
- **Draft policy (`409` vs non-Draft integrity `500`):** `Draft` invoices (`Status == InvoiceStatus.Draft`) return **`409 Conflict`** with `code = "invoice.draft_pdf_not_allowed"` (`InvoiceDraftPdfNotAllowedException`), because a draft has not been assigned an uninterrupted legal number (`FAC-...` / `AV-...`). Non-Draft rows missing `Totals` or failing `VerifyContentHash()` never masquerade as `Draft` `409`; they fail closed with **`500 invoice.integrity_check_failed`**.
- **Headers:**
  - `Content-Type: application/pdf`
  - `Content-Disposition: attachment; filename="<invoiceNumber>.pdf"` (number re-validated against `^[A-Z0-9-]+$`)
  - `Cache-Control: no-store`
  - `X-Content-Type-Options: nosniff`

---

### 2.4 Honesty Notice & MOCK QR Payload (`mock-v0`)

Because TTN's official visible electronic seal / QR specification is **UNKNOWN (`OPEN questions 19, 27`)**:
1. The QR encodes a strictly labelled **MOCK** compact JSON payload (`v = "mock-v0"`, `mock = true`, `notice = "MOCK payload - not official El Fatoora / TTN QR"`), containing `number`, `kind`, `supplierMf`, `currency` (`"TND"`), `totalTtc` (3 decimals `"0.000"`), `issueDate` (`yyyy-MM-dd`), plus optional `documentSha256` (when signed) and `registrationReference` (when `Registered`).
2. **Every page** of every generated PDF displays a prominent high-contrast header banner and footer carrying:
   - **French:** `Document informatif – non validé par TTN / MOCK`
   - **English:** `Informative document – not validated by TTN / MOCK`

---

### 2.5 Layout, Resilience Bounds, Security & Failure Handling

- **Formatting:** Reuses the system convention (`TND`, `0.000` millime precision with `CultureInfo.InvariantCulture`, `yyyy-MM-dd`, UTC timestamps).
- **Layout:** Displays supplier snapshot (`LegalName`, `MatriculeFiscal`, `Address`), customer details, lifecycle timestamps/references (`issuedAt`, `signedAt`, `submittedAt`, `registeredAt`, `registrationReference`, `rejectionCode`, `documentSha256`), credit-note `originalInvoiceNumber` when applicable, paginated lines table with repeating header across pages, VAT summary table + fiscal stamp + totals, and the MOCK QR image. Disables OpenType ligatures (`liga`, `clig`, `dlig`, `calt`, `rlig`) on `DefaultTextStyle` so text selection and PDF text extractors preserve exact ASCII/French characters cleanly.
- **Bounds & honest timeout semantics:** Enforces `MaxLines = 500`, ASCII control-character stripping, deterministic field truncation (`MaxPartyTextLength = 240`, `MaxLineDescriptionLength = 500` with `...`), and `MaxPdfBytes = 10 MiB`. Because QuestPDF's `GeneratePdf()` API is **synchronous and accepts no `CancellationToken`**, `InvoicePdfService` runs rendering via `Task.Run(() => _renderPdf(...), CancellationToken.None).WaitAsync(cfg.MaxGenerationTime, cancellationToken)`: if `MaxGenerationTime` (`10s`) elapses, `WaitAsync` throws `TimeoutException` so the HTTP request fails promptly with a generic `500 server.internal_error` ProblemDetails (or cancels on client disconnect), **while the abandoned synchronous Skia render task continues executing on the thread pool until `GeneratePdf()` finishes**.
- **Metadata & log hygiene:** PDF metadata uses only neutral fixed strings and deterministic timestamps derived from `IssuedAt` / `IssueDate` — never tenant IDs, user IDs, machine names, OS usernames, or wall-clock defaults. Any unexpected render error or timeout wraps into `InvoicePdfGenerationException`, logs only `InvoiceId`, `TenantId`, and `ExceptionType`, and returns generic HTTP `500 server.internal_error` (`"An unexpected error occurred."`).

---

## 3. Known Limitations (Deferred Beyond Phase 8 Part A)

1. **Latin/French character scope only:** `Lato` covers Latin/French diacritics (`é, è, ê, ç, œ, ...`). Arabic RTL shaping, bidirectional (`BiDi`) text ordering, and Arabic font fallback are explicitly **out of scope** in Part A (`OPEN question 28`).
2. **MOCK QR only:** Does **not** satisfy Décret 2016-1066 arts. 9–11 official *cachet électronique visible* or paper-copy legal equivalence until TTN publishes the real payload/signing spec (`OPEN questions 19, 27`).
3. **Uncancellable synchronous rendering after `WaitAsync` timeout:** Once QuestPDF `GeneratePdf()` enters native Skia rendering, a request timeout (`10s`) or client disconnect stops awaiting the result and releases the HTTP request, but cannot abort the underlying synchronous thread-pool render mid-call.
4. **In-memory per-request rendering:** High-volume batch PDF export would warrant background caching/rate limiting later (`500`-line, truncation, and `10 MiB` bounds mitigate per-request spikes).
