# Contributing

This repository is a personal prototype and portfolio project modeling Tunisian e-invoicing (El Fatoora / TTN). Contributions should preserve modularity, honesty about regulatory unknowns, and zero secret leakage.

## Build & Verify Locally

- **Full pipeline (recommended on Windows):** `powershell -ExecutionPolicy Bypass -File scripts/verify-all.ps1` (see [README.md](README.md#verification)).
- **`.NET` only:**
  ```bash
  dotnet restore TunisiaEInvoicing.sln
  dotnet format TunisiaEInvoicing.sln --verify-no-changes --no-restore
  dotnet build TunisiaEInvoicing.sln -c Release --no-restore   # TreatWarningsAsErrors=true
  dotnet test TunisiaEInvoicing.sln -c Release --no-build
  dotnet list TunisiaEInvoicing.sln package --vulnerable --include-transitive
  ```
- **Web UI (`src/Web/tunisia-einvoicing-web`, Node `>= 26.0.0`):**
  `npm ci && npm run api:types:check && npm run test:codegen && npm run lint && npm test && npm run build && npm audit --audit-level=high`

## Conventions & Rules

1. **Commit style:** Short imperative summaries scoped cleanly (e.g., `docs: add ADR index and architecture overview`, `fix(api): resolve migrate environment name`).
2. **Architecture rules (`R1`–`R8`):** Do not add module-to-module implementation references, public types outside `*ModuleExtensions`, or unapproved `IgnoreQueryFilters()` / `BackgroundTenantContext.SetTenant()` calls. `TunisiaEInvoicing.ArchitectureTests` enforces these on every run.
3. **API & Web contract sync:** Changes to `ProblemDetails` `code` values must update `src/Web/tunisia-einvoicing-web/openapi/problem-codes.json` and `problem-details.ts`; endpoint/DTO changes must regenerate `openapi/v1.json` and run `npm run api:types`.
4. **No secrets or fake compliance claims:** Never commit `.env` files, keys, `.pfx` certs, or real credentials. Tag unverified Tunisian regulatory claims as `[ASSUMPTION]` or `[OPEN]` in [docs/specifications/regulatory-baseline-and-assumptions.md](docs/specifications/regulatory-baseline-and-assumptions.md), and never label placeholder XML, interim XMLDSig, or `MockTtnGateway` as TTN-compliant or production-accredited.
