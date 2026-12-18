/**
 * AUTO-GENERATED FILE — DO NOT EDIT MANUALLY.
 * Generated from openapi/v1.json by scripts/generate-api-types.mjs.
 * Run "npm run api:types" after refreshing openapi/v1.json; verified by "npm run api:types:check".
 */

export interface AuditChainVerificationResponse {
  readonly tenantId: string;
  readonly isValid: boolean;
  readonly entryCount: number | string;
  readonly firstSequenceNumber: null | number | string;
  readonly lastSequenceNumber: null | number | string;
  readonly headHash: null | string;
  readonly brokenSequenceNumber: null | number | string;
  readonly failureReason: null | string;
}
export interface ConflictingTenantBody {
  readonly tenantId: null | string;
  readonly payload: null | string;
}
export interface CreateCreditNoteDraftHttpRequest {
  readonly issueDate: null | string;
  readonly lines: null | readonly ({
    readonly description: null | string;
    readonly quantity: null | number | string;
    readonly unitPriceExclTax: null | number | string;
    readonly vatRate: null | number | string;
  })[];
}
export interface CreateDraftInvoiceHttpRequest {
  readonly issueDate: null | string;
  readonly customer: {
    readonly name: null | string;
    readonly address: null | string;
    readonly matriculeFiscal: null | string;
  };
  readonly lines: null | readonly ({
    readonly description: null | string;
    readonly quantity: null | number | string;
    readonly unitPriceExclTax: null | number | string;
    readonly vatRate: null | number | string;
  })[];
}
export interface InvoiceDetailResponse {
  readonly id: string;
  readonly kind: string;
  readonly status: string;
  readonly number: null | string;
  readonly originalInvoiceNumber: null | string;
  readonly issueDate: string;
  readonly issuedAt: null | string;
  readonly supplierMatriculeFiscal: string;
  readonly customer: {
    readonly name: string;
    readonly address: string;
    readonly matriculeFiscal: null | string;
  };
  readonly lines: readonly ({
    readonly id: string;
    readonly description: string;
    readonly quantity: number | string;
    readonly unitPriceExclTax: number | string;
    readonly vatRate: number | string;
    readonly netAmount: number | string;
    readonly vatAmount: number | string;
  })[];
  readonly totals: {
    readonly vatSummaries: readonly ({
      readonly vatRate: number | string;
      readonly taxableAmount: number | string;
      readonly vatAmount: number | string;
    })[];
    readonly totalExclTax: number | string;
    readonly totalVat: number | string;
    readonly fiscalStamp: number | string;
    readonly totalPayable: number | string;
  };
  readonly contentHash: null | string;
  readonly supplierLegalName?: null | string;
  readonly supplierAddress?: null | string;
  readonly signedAt?: null | string;
  readonly submittedAt?: null | string;
  readonly registeredAt?: null | string;
  readonly registrationReference?: null | string;
  readonly rejectionCode?: null | string;
}
export interface InvoiceSummaryResponse {
  readonly id: string;
  readonly kind: string;
  readonly status: string;
  readonly number: null | string;
  readonly originalInvoiceNumber: null | string;
  readonly issueDate: string;
  readonly issuedAt: null | string;
  readonly supplierMatriculeFiscal: string;
  readonly customer: {
    readonly name: string;
    readonly address: string;
    readonly matriculeFiscal: null | string;
  };
  readonly totals: {
    readonly vatSummaries: readonly ({
      readonly vatRate: number | string;
      readonly taxableAmount: number | string;
      readonly vatAmount: number | string;
    })[];
    readonly totalExclTax: number | string;
    readonly totalVat: number | string;
    readonly fiscalStamp: number | string;
    readonly totalPayable: number | string;
  };
  readonly supplierLegalName?: null | string;
  readonly supplierAddress?: null | string;
  readonly signedAt?: null | string;
  readonly submittedAt?: null | string;
  readonly registeredAt?: null | string;
  readonly registrationReference?: null | string;
  readonly rejectionCode?: null | string;
}
export interface LoginRequest {
  readonly email: string;
  readonly password: string;
}
export interface LoginResponse {
  readonly accessToken: string;
  readonly tokenType: string;
  readonly expiresIn: number | string;
  readonly user: {
    readonly id: string;
    readonly tenantId: string;
    readonly email: string;
    readonly role: "Admin" | "Accountant" | "Auditor";
    readonly isActive: boolean;
    readonly createdAt: string;
  };
}
export interface PagedResponseOfAuditLogItemResponse {
  readonly items: readonly ({
    readonly id: string;
    readonly entityType: string;
    readonly entityId: string;
    readonly action: string;
    readonly details: null | string;
    readonly timestamp: string;
  })[];
  readonly page: number | string;
  readonly pageSize: number | string;
  readonly total: number | string;
}
export interface PagedResponseOfInvoiceSummaryResponse {
  readonly items: readonly ({
    readonly id: string;
    readonly kind: string;
    readonly status: string;
    readonly number: null | string;
    readonly originalInvoiceNumber: null | string;
    readonly issueDate: string;
    readonly issuedAt: null | string;
    readonly supplierMatriculeFiscal: string;
    readonly customer: {
      readonly name: string;
      readonly address: string;
      readonly matriculeFiscal: null | string;
    };
    readonly totals: {
      readonly vatSummaries: readonly ({
        readonly vatRate: number | string;
        readonly taxableAmount: number | string;
        readonly vatAmount: number | string;
      })[];
      readonly totalExclTax: number | string;
      readonly totalVat: number | string;
      readonly fiscalStamp: number | string;
      readonly totalPayable: number | string;
    };
    readonly supplierLegalName?: null | string;
    readonly supplierAddress?: null | string;
    readonly signedAt?: null | string;
    readonly submittedAt?: null | string;
    readonly registeredAt?: null | string;
    readonly registrationReference?: null | string;
    readonly rejectionCode?: null | string;
  })[];
  readonly page: number | string;
  readonly pageSize: number | string;
  readonly total: number | string;
}
export interface ProblemDetails {
  readonly type?: null | string;
  readonly title?: null | string;
  readonly status?: null | number | string;
  readonly detail?: null | string;
  readonly instance?: null | string;
}
export interface RegistrationReceiptResponse {
  readonly registrationReference: string;
  readonly registeredAt: string;
  readonly documentSha256: string;
  readonly gatewayKeyId: string;
  readonly receipt: string;
}
export interface ReplaceDraftInvoiceHttpRequest {
  readonly issueDate: null | string;
  readonly customer: {
    readonly name: null | string;
    readonly address: null | string;
    readonly matriculeFiscal: null | string;
  };
  readonly lines: null | readonly ({
    readonly description: null | string;
    readonly quantity: null | number | string;
    readonly unitPriceExclTax: null | number | string;
    readonly vatRate: null | number | string;
  })[];
}
export interface ResubmitSubmissionResponse {
  readonly invoiceId: string;
  readonly submissionId: string;
  readonly status: string;
  readonly submissionState: string;
  readonly resubmitCount: number | string;
  readonly resubmittedAt: string;
  readonly resubmittedByUserId: string;
}
export interface SignInvoiceResponse {
  readonly invoiceId: string;
  readonly status: string;
  readonly signedAt: string;
  readonly signerKind: string;
  readonly signerCertificateThumbprint: string;
}
export interface SubmissionStatusResponse {
  readonly invoiceId: string;
  readonly submissionId: string;
  readonly state: string;
  readonly attemptCount: number | string;
  readonly nextAttemptAt: null | string;
  readonly lastErrorCode: null | string;
  readonly queuedAt: string;
  readonly updatedAt: string;
  readonly registrationReference: null | string;
  readonly registeredAt: null | string;
  readonly rejectionCode: null | string;
  readonly resubmitCount?: number | string;
  readonly lastResubmittedAt?: null | string;
  readonly lastResubmittedByUserId?: null | string;
}
export interface SubmitInvoiceResponse {
  readonly invoiceId: string;
  readonly submissionId: string;
  readonly status: string;
  readonly submissionState: string;
  readonly queuedAt: string;
}
export interface TenantProfileResponse {
  readonly tenantId: string;
  readonly legalName: string;
  readonly matriculeFiscal: string;
  readonly address: string;
  readonly createdAt: string;
  readonly updatedAt: string;
}
export interface UpsertTenantProfileHttpRequest {
  readonly legalName: null | string;
  readonly matriculeFiscal: null | string;
  readonly address: null | string;
}

export interface OpenApiPaths {
  readonly "/": "GET";
  readonly "/api/v1/audit": "GET";
  readonly "/api/v1/audit/verify": "GET";
  readonly "/api/v1/auth/login": "POST";
  readonly "/api/v1/auth/me": "GET";
  readonly "/api/v1/invoices": "GET" | "POST";
  readonly "/api/v1/invoices/{id}": "GET" | "PUT";
  readonly "/api/v1/invoices/{id}/credit-notes": "POST";
  readonly "/api/v1/invoices/{id}/issue": "POST";
  readonly "/api/v1/invoices/{id}/pdf": "GET";
  readonly "/api/v1/invoices/{id}/registration-receipt": "GET";
  readonly "/api/v1/invoices/{id}/sign": "POST";
  readonly "/api/v1/invoices/{id}/signed-document": "GET";
  readonly "/api/v1/invoices/{id}/submission": "GET";
  readonly "/api/v1/invoices/{id}/submission/resubmit": "POST";
  readonly "/api/v1/invoices/{id}/submit": "POST";
  readonly "/api/v1/tenant/profile": "GET" | "PUT";
  readonly "/api/v1/verification/no-policy": "GET";
  readonly "/api/v1/verification/permissions/audit-read": "GET";
  readonly "/api/v1/verification/permissions/invoice-create": "POST";
  readonly "/api/v1/verification/permissions/invoice-issue": "POST";
  readonly "/api/v1/verification/permissions/invoice-read": "GET";
  readonly "/api/v1/verification/permissions/user-manage": "GET";
  readonly "/api/v1/verification/tenant-echo": "GET" | "POST";
  readonly "/api/v1/verification/users/{userId}": "GET";
  readonly "/api/v1/verification/users/{userId}/deactivate": "POST";
}
