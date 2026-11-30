# ADR 0002: Anti-corruption layer for TEIF and the TTN gateway

## Status
Accepted (revised 2026-11-23: UBL claim removed; TTN countersignature and reference modelled)

## Context
- Invoices are exchanged with TTN (`Tunisie Tradenet`, **Décret 2016-1066 art. 2 [SOURCED]**) as electronic messages whose **format is fixed by TTN** (**Décret gouvernemental n° 2016-1066 du 15 août 2016, arts. 1 and 5, JORT n° 69, pp. 2653–2655 [SOURCED]**; registration under **Code TVA art. 18 § II ter [SOURCED]**). That the format is called TEIF and is XML validated by an XSD comes from secondary sources **[REPORTED / OPEN]**.
- Invoices carry the e-signature of the issuer or an authorised person, TTN's e-signature, and a unique readable reference (**Décret 2016-1066 art. 3 [SOURCED]**; `A53`), and TTN **registers and archives** them (**art. 6 [SOURCED]**; `A51`); XAdES technical profile and non-decree statutory retention rules remain **[REPORTED / OPEN]** (`OPEN questions 3, 20`).
- The official XSD, the gateway API, the signature profile and the visible-seal format are **not available to this project** (open questions 1-4). Secondary sources suggest TEIF is **not** UBL-like (EDIFACT-style segment names) **[REPORTED]**.
- The project must build, test and demo offline, in CI, without TTN credentials.

## Decision
Isolate everything TTN-specific behind interfaces in `Compliance.Teif` and `Submission`. The `Invoicing` domain knows nothing about XML, namespaces, XSD or HTTP.

| Port | Responsibility | Implementation now |
|---|---|---|
| `ITeifDocumentMapper` | Domain invoice → TEIF DTO | Placeholder mapper |
| `ITeifXmlSerializer` | DTO → XML | Placeholder serializer |
| `ITeifSchemaValidator` | XML against schema | Validates the placeholder XSD we author |
| `IInvoiceSigner` | Issuer signature | Software X.509 signer (dev/CI) |
| `ITtnGatewayClient` | Send, poll status | `MockTtnGateway` over HTTP |
| `ITtnSealProvider` | Visible seal / QR content | Mock; paper-copy seal form fixed by TTN (Décret 2016-1066 art. 11 **[SOURCED]**), generator/payload **[OPEN: question 19]** |

**Honesty rules**

1. The placeholder lives in its own namespace (`urn:example:einvoicing:placeholder:v0`), its types are named `Placeholder*`, and no document, log or README calls it "TEIF-compliant".
2. It is **not modelled on UBL**. Its shape is only what our domain needs, to be replaced wholesale when the XSD arrives.
3. The domain stores, per invoice: the **issuer-signed XML bytes**, the **TTN-countersigned XML bytes**, the **TTN unique reference** and the **seal payload**, each immutable once written.
4. PDF generation (with the statutory mention and optional seal/QR) runs only for invoices in state `Registered`, because paper copies require the registration reference mention plus issuer signature/stamp or visible electronic seal (**Décret 2016-1066 arts. 9–10 [SOURCED]**, **Code TVA art. 18 § II ter [SOURCED]**; PDF-rendering concern only per `A52`, seal generator/payload **[OPEN: question 19]**).
5. The mock's behaviours are invented (A07) and listed in the README as such.

## Consequences

**Positive**

- Swapping in the official XSD, gateway spec and signature profile changes only `Compliance.Teif` and `Submission`.
- The whole lifecycle (Issue → serialize → sign → submit → register) is testable offline and deterministic.
- The domain is shaped by the law (two signatures, a reference), not by a guessed schema.

**Negative / trade-offs**

- Mapping layer overhead (domain ↔ DTO ↔ XML).
- Mock fidelity is limited to what we know; contract tests against the real gateway are impossible until access exists.
- Risk that the real XSD requires data the domain does not yet hold. Mitigated by keeping domain fields minimal and extensible, and by listing required mentions from Code TVA art. 18 § II as the baseline.
