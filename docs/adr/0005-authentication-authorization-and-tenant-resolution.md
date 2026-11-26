# ADR 0005: Authentication, authorization and tenant resolution

## Status
Accepted (2026-11-25: Phase 4 Part A)

## Context
Phases 0-3 established a modular monolith with domain invariants, multi-schema persistence (`invoicing`, `taxation`, `audit`), gapless numbering, transactional outbox, and append-only auditing. However, until Phase 4:
- Tenants were resolved via a development-only stub (`DevTenantContext`) that supplied a hard-coded tenant ID.
- No authentication or authorization existed; anyone reaching the HTTP endpoints operated without credentials.
- Invoicing operations had no authenticated user context for access control or auditing.

To transition from a development prototype to an authenticatable system, we must establish:
1. An identity store and credential verification mechanism.
2. A cryptographically sound token issuance and validation model.
3. A strict mapping from validated credentials to tenant identity (`ITenantContext`).
4. Role-based and permission-based authorization with default-deny policies.
5. Strict adherence to ADR 0001 modular monolith boundaries (no leakage of ASP.NET Core or EF Core into contracts, encapsulated internal module implementations, and controlled query filter bypass).

**Legal & Regulatory Note**:
Tunisian legislation (Code TVA art. 18 § II ter; decree 2016-1066) defines requirements for invoice content, electronic signatures, and TTN registration **[SOURCED]**. It does **not** prescribe application-level user authentication or RBAC standards for internal ERP/invoicing software **[ASSUMPTION]**. Authentication and authorization design choices herein are architectural assumptions **[ASSUMPTION]** and do not claim to represent specific DGI or TTN regulatory mandates. TTN transmission credentials, mTLS, and qualified signing certificates are governed by Phases 6-7 and remain **[OPEN]**.

---

## Decisions

### 1. Identity Source: In-App User Store vs. External OIDC Provider
- **Decision**: For this self-contained portfolio project, we implement an **in-app user store** in an `identity` database schema with PBKDF2 password hashing and short-lived JWT access tokens.
- **Trade-offs**:
  - *Option A (External OIDC - Keycloak / Entra ID)*: Standard in enterprise deployments. Delegates credential management, MFA, brute-force protection, and federation. However, it introduces heavy external runtime dependencies, complicates offline local execution and Testcontainers integration tests, and demands external container orchestration.
  - *Option B (In-app Identity Schema - Chosen)*: Enables zero-dependency local runs, deterministic and fast Testcontainers test execution, direct relational integrity, and seamless cross-module auditing within the same PostgreSQL instance.
  - *Production Path*: Option A is recorded as the recommended enterprise production migration. The boundary is encapsulated behind `IAuthenticationService` in `Identity.Contracts`, allowing future replacement with an external OIDC provider without affecting calling modules.

### 2. Token Design & Cryptography
- **Signing Algorithm**: Asymmetric **RS256** (RSA with SHA-256, 2048-bit key minimum).
  - *Why asymmetric over HS256*: Symmetric HMAC (HS256) requires all token validators to share the same secret key, enabling any verifier to forge tokens. Asymmetric RS256 ensures that only the `Identity` module holds the private signing key, while validators need only the public key. In this monolith the host validates through `ITokenService` in the same process, so this separation is available for a future split, not yet exercised.
  - *Algorithm Pinning*: Token validation strictly pins `SecurityAlgorithms.RsaSha256`. Tokens specifying `alg: "none"` or attempting algorithm substitution (e.g. HMAC with the RSA public key) are explicitly rejected.
- **Token Parameters**:
  - `Issuer`: `tunisia-einvoicing` (configurable).
  - `Audience`: `tunisia-einvoicing-api` (configurable).
  - `Lifetime`: 15 minutes (short-lived access tokens to mitigate stolen token risk, configurable between 1 and 60 minutes).
  - `Clock Skew`: 5 seconds (tight skew to prevent premature or extended validity windows).
- **Token Claims**:
  - `sub`: User ID (`Guid`).
  - `tenant_id`: Associated Tenant ID (`Guid`).
  - `email`: User email address (`string`).
  - `role`: Assigned role name (`Admin`, `Accountant`, `Auditor`) emitted as a single claim named `"role"`.
  - `jti`: Unique token identifier (`Guid`) for traceability; no replay detection or revocation list is implemented (see OPEN question 11).
  - Standard JWT temporal claims: `iat`, `nbf`, `exp`.
- **Key Material Management**:
  - The RSA private key is loaded from configuration or environment variable (`Identity:Jwt:PrivateKeyPem`). The public key used for token verification is derived directly from the loaded private key parameters.
  - Any environment other than `Development` or `Testing` must have `Identity:Jwt:PrivateKeyPem` configured, otherwise application startup throws `InvalidOperationException`.
  - In `Development` and `Testing`, if key material is omitted, an ephemeral 2048-bit RSA key pair is generated in memory and a clear warning is logged.
  - Keys smaller than 2048 bits are rejected with an `ArgumentException`.
  - No secret keys are committed to source control or repository templates.
- **Refresh Tokens**: Omitted in Phase 4 Part A to maintain a focused attack surface. Users re-authenticate upon token expiration. Refresh tokens and rotation are recorded as **[OPEN: question 11]**.

### 3. Users and Tenants
- **Single-Tenant Association and Globally Unique Email [ASSUMPTION A27]**: Each user belongs to exactly one tenant (`TenantId` column on `identity.users`, NOT NULL). Normalized email is globally unique across the system (`IX_users_email` unique index on `email`). Multi-tenant users and cross-tenant switching are recorded as **[OPEN: question 12]**.
- **Sole Source of Tenant Identity**: `TenantId` is derived **exclusively** from the validated `tenant_id` claim in the authenticated JWT. It is **never** accepted from HTTP request headers, query parameters, route segments, or request bodies.

### 4. Authorization Model: Roles, Permissions, and Default-Deny
- **Roles & Permissions Matrix**:
  We define three primary roles mapped to fine-grained permission claims:

| Permission | Description | Admin | Accountant | Auditor (Read-Only) |
|---|---|:---:|:---:|:---:|
| `invoice:create` | Create draft invoices and credit notes | Yes | Yes | No |
| `invoice:issue` | Issue invoices (allocate numbers, seal hash) | Yes | Yes | No |
| `invoice:read` | View invoices, summaries, and legal XML | Yes | Yes | Yes |
| `audit:read` | Read append-only audit trail logs | Yes | No | Yes |
| `user:manage` | Manage users and view tenant user lists | Yes | No | No |

- **Default-Deny Policy**:
  - The fallback authorization policy in ASP.NET Core requires an authenticated user for all endpoints.
  - Only `/health/live`, `/health/ready`, and `POST /api/v1/auth/login` are explicitly marked with `AllowAnonymous`.

### 5. Code Structure and ADR 0001 Boundary Adherence
- **`TunisiaEInvoicing.Modules.Identity.Contracts`**:
  - Declares contract interfaces (`IAuthenticationService`, `ITokenService`), DTOs (`LoginCommand`, `LoginResult`, `UserDto`), and enums (`UserRole`).
  - Contains **zero** references to ASP.NET Core, EF Core, or `Infrastructure.Shared` (ADR 0001 Rule 2).
- **`TunisiaEInvoicing.Modules.Identity`**:
  - Implements persistence (`IdentityDbContext`), domain entities (`User`), password hashing, and token issuance.
  - All types are `internal` except `IdentityModuleExtensions` (ADR 0001 Rule 4).
  - Modules never reference the API host (ADR 0001 Rule 3).
- **`TunisiaEInvoicing.Api`**:
  - Registers JWT Bearer authentication, configures authorization policies, and exposes HTTP endpoints (e.g., `POST /api/v1/auth/login`) (authentication middleware and policies: Part B; only the login endpoint exists in Part A).
- **Tenant Context Resolution (`ITenantContext`)**:
  - In `Infrastructure.Shared`, `ClaimsTenantContext` extracts `tenant_id` from `IHttpContextAccessor.HttpContext.User` (implemented in Part B).
  - `DevTenantContext` is restricted to `Development` environments and disabled when an authenticated principal is present (implemented in Part B).
- **Tenant Query Filter & Login Bypass (ADR 0001 Rule 5)**:
  - `identity.users` has an EF Core global query filter (`u => u.TenantId == _tenantContext.CurrentTenantId`).
  - During login, the user is unauthenticated, so the tenant is not yet established.
  - The login lookup is strictly confined to `AuthenticationService.LoginAsync`, which calls `.IgnoreQueryFilters()` to look up the user by normalized email.
  - `AuthenticationService` is explicitly allow-listed in Architecture Test Rule 5. The IL scan verifies that no other identity or application class bypasses tenant query filters.

### 6. Login Hardening & Defense in Depth
- **No User Enumeration**: Invalid email, non-existent user, and incorrect password return the exact same generic error: `"Invalid email or password."`.
- **Input Limits Before Hashing**: Emails exceeding 254 characters, passwords exceeding 128 characters, or empty/whitespace values are rejected immediately with the generic error before calling the password hasher or database.
- **Uniform Timing Mitigation**: Every login path (unknown user, inactive user, locked user, wrong password) performs exactly one password hash verification using `Microsoft.AspNetCore.Identity.PasswordHasher<User>`: a dummy hash for the first three and the real hash otherwise, so the hashing work is equal on every path. This equalises hashing work only. Small residual timing differences remain, because known users incur database and audit writes that unknown users do not. Rate limiting on the login endpoint (Part B) is the mitigation for timing-based probing.
- **Atomic Account Lockout Policy**:
  - 5 consecutive failed login attempts lock the account (`failed_attempt_count >= 5`).
  - Lockout duration: 15 minutes (`lockout_end = UtcNow.AddMinutes(15)`).
  - Lockout updates and resets are performed via a single atomic SQL statement (`UPDATE ... RETURNING ...` and `UPDATE ... SET failed_attempt_count = 0`), eliminating read-modify-write race conditions under concurrent requests.
  - Locked accounts receive the generic error response to prevent account state enumeration.
  - The failure counter is not reset when the lockout expires. The first failed attempt after expiry therefore re-locks the account for another 15 minutes; only a successful login resets the counter.
- **Lockout-DoS Trade-off**:
  - Because 5 consecutive failed attempts lock the account for 15 minutes, an attacker who knows or discovers a valid user's email address can intentionally submit 5 invalid passwords every 15 minutes to persistently lock out a legitimate user.
  - This is an accepted trade-off in Part A to prioritize brute-force password resistance over availability.
  - Mitigation via IP-based and endpoint rate limiting (preventing the attacker from issuing automated repeated bursts) will be implemented in Part B.
- **Password Policy**: Minimum 8 characters, maximum 128 characters; must contain at least one uppercase letter, one lowercase letter, one digit, and one non-alphanumeric character. Validated via `PasswordPolicy` domain class and enforced by seeder.
- **Password Hashing**: Utilizes `Microsoft.AspNetCore.Identity.PasswordHasher<User>` implementing ASP.NET Core Identity's documented V3 format:
  - Format marker byte `0x01` (V3 format).
  - 4 bytes big-endian `KeyDerivationPrf` set to 2 (`KeyDerivationPrf.HMACSHA512` in .NET 10).
  - 4 bytes big-endian iteration count defaulting to 100,000 iterations in .NET 10 (>= 10,000).
  - 4 bytes big-endian salt length (16 bytes = 128 bits).
  - 16 bytes cryptographic random salt.
  - 32 bytes derived subkey (256 bits).
  - Total binary length = 61 bytes (before base64 encoding).
  - Verified by header and subkey structure decoding in `PasswordHasherTests`. Hand-rolled hashing algorithms are strictly prohibited.

### 7. Audit Trail Integration
- **Success & Failure for Known Users**:
  - When a user matching a known record successfully logs in or fails password verification, an audit record is dispatched via `IAuditLogWriter` (from `Audit.Contracts`).
  - Includes `TenantId = user.TenantId`, `EntityType = "User"`, `EntityId = user.Id.ToString()`, `Action = "UserLoginSuccess"` or `"UserLoginFailed"`.
  - Account lockouts trigger an audit event: `"UserAccountLocked"`.
- **Unknown Users**:
  - When an email does not match any user in the system, no tenant can be attributed (`audit.audit_logs.tenant_id` is NOT NULL), so no entry is written to `audit.audit_logs`.
  - To prevent username enumeration and protect user privacy, application security logs record a generic warning with EventId 101 (`UnknownUserFailed`: "Failed login attempt for non-existent user email.") without including the requested email or the client IP address **[ASSUMPTION A28]**.

### 8. Logging Redaction
- Access tokens, authorization headers, passwords, and secrets must never be written to application logs.
- The Serilog `SensitiveDataEnricher` recursively redacts sensitive properties (e.g., `Password`, `Token`, `Authorization`, `BearerToken`, `RefreshToken`, `ClientSecret`, `PrivateKey`) on structured log events.

---

## Consequences

### Positive
- Fully self-contained authentication and authorization system capable of running in CI, Docker Compose, and offline developer environments.
- Asymmetric RS256 prevents token forgery across architectural boundaries.
- Strict tenant isolation enforced from the cryptographically validated token claim down to EF global query filters.
- Mitigations against brute-force attacks, timing analysis and user enumeration (hashing parity, atomic lockout, generic errors); rate limiting follows in Part B.
- Full compliance with ADR 0001 architecture rules and modular boundaries.

### Negative & Trade-offs
- The application owns user credential tables and password hashing operations, requiring maintenance of lockout states and migration scripts.
- Absence of refresh tokens in Phase 4 requires users to re-login every 15 minutes; refresh tokens will be evaluated in future phases.
- Single-tenant user association limits cross-tenant administrative delegation without re-authenticating under separate accounts.
- Account lockout policy introduces a temporary denial-of-service vector against known accounts until rate limiting is introduced in Part B.