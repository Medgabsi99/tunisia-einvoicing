# ADR 0002: Anti-corruption layer for TEIF and the TTN gateway

## Status
Accepted (revised 2026-11-23: UBL claim removed; TTN countersignature and reference modelled)

## Context
- Invoices are exchanged with TTN as electronic messages whose **registration with the authorised body is required by Code TVA art. 18 § II ter [SOURCED]**. That the format is called TEIF and is XML validated by an XSD fixed by TTN comes from secondary sources **[REPORTED / OPEN]** (Décret n° 2016-1066 article-level text is unverified).
- Code TVA art. 18 § II ter requires e-signature(s) and a unique registration reference **[SOURCED]**; TTN countersignature and archiving duties (`OPEN question 18`) come from secondary sources while Décret n° 2016-1066 remains unread **[REPORTED / OPEN]**.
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
| `ITtnSealProvider` | Visible seal / QR content | Mock; generator/payload unverified (`OPEN question 19`, Decree 2016-1066 unread) |

**Honesty rules**

1. The placeholder lives in its own namespace (`urn:example:einvoicing:placeholder:v0`), its types are named `Placeholder*`, and no document, log or README calls it "TEIF-compliant".
2. It is **not modelled on UBL**. Its shape is only what our domain needs, to be replaced wholesale when the XSD arrives.
3. The domain stores, per invoice: the **issuer-signed XML bytes**, the **TTN-countersigned XML bytes**, the **TTN unique reference** and the **seal payload**, each immutable once written.
4. PDF generation (with the seal/QR) runs only for invoices in state `Registered`, because compliant paper copies must carry the registration reference (**Code TVA art. 18 § II ter [SOURCED]**; paper-copy and QR specifics under Décret n° 2016-1066 remain unverified — `OPEN questions 4, 19`).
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
