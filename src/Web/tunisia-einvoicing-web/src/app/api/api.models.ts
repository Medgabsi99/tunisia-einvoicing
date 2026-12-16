import {
  AuditChainVerificationResponse,
  CreateDraftInvoiceHttpRequest,
  InvoiceDetailResponse,
  InvoiceSummaryResponse,
  LoginRequest,
  LoginResponse,
  PagedResponseOfAuditLogItemResponse,
  PagedResponseOfInvoiceSummaryResponse,
  ProblemDetails,
  RegistrationReceiptResponse,
  ReplaceDraftInvoiceHttpRequest,
  SignInvoiceResponse,
  SubmissionStatusResponse,
  SubmitInvoiceResponse,
  TenantProfileResponse,
  UpsertTenantProfileHttpRequest,
} from './openapi.generated';

export type AuditLogItemResponse = PagedResponseOfAuditLogItemResponse['items'][number];
export type InvoiceCustomerRequest = NonNullable<CreateDraftInvoiceHttpRequest['customer']>;
export type InvoiceLineRequest = NonNullable<CreateDraftInvoiceHttpRequest['lines']>[number];
export type InvoiceLineResponse = InvoiceDetailResponse['lines'][number];
export type InvoiceTotalsResponse = NonNullable<InvoiceDetailResponse['totals']>;
export type VatRateSummaryResponse = InvoiceTotalsResponse['vatSummaries'][number];

export type {
  AuditChainVerificationResponse,
  CreateDraftInvoiceHttpRequest,
  InvoiceDetailResponse,
  InvoiceSummaryResponse,
  LoginRequest,
  LoginResponse,
  PagedResponseOfAuditLogItemResponse,
  ProblemDetails,
  RegistrationReceiptResponse,
  ReplaceDraftInvoiceHttpRequest,
  SignInvoiceResponse,
  SubmissionStatusResponse,
  SubmitInvoiceResponse,
  TenantProfileResponse,
  UpsertTenantProfileHttpRequest,
};

export type UserRoleName = 'Admin' | 'Accountant' | 'Auditor';

export type InvoiceStatus =
  | 'Draft'
  | 'Issued'
  | 'Signed'
  | 'Submitted'
  | 'Registered'
  | 'Rejected';

export type InvoiceKind = 'Invoice' | 'CreditNote';

export type SubmissionState =
  | 'Pending'
  | 'InFlight'
  | 'Succeeded'
  | 'Rejected'
  | 'DeadLettered';

export const TERMINAL_SUBMISSION_STATES: ReadonlySet<string> = new Set<SubmissionState>([
  'Succeeded',
  'Rejected',
  'DeadLettered',
]);

export interface EntityWithEtag<T> {
  readonly data: T;
  readonly etag: string | null;
}

export interface DownloadedDocumentResult {
  readonly filename: string;
  readonly blob: Blob;
  readonly mockProfile: string | null;
  readonly mockNotice: string | null;
  readonly documentProfile: string | null;
}

/**
 * OpenAPI emits `totals` as non-nullable object from record metadata,
 * whereas `InvoiceHttpModels.cs` / `InvoiceApplicationService.ListAsync`
 * can return `null` on Draft rows when preview calculation is absent.
 */
export type InvoiceSummaryDto = Omit<InvoiceSummaryResponse, 'totals'> & {
  readonly totals: InvoiceSummaryResponse['totals'] | null;
};

export interface PagedInvoiceListResponse
  extends Omit<PagedResponseOfInvoiceSummaryResponse, 'items'> {
  readonly items: readonly InvoiceSummaryDto[];
}

export interface InvoiceListQueryParams {
  readonly page?: number;
  readonly pageSize?: number;
  readonly status?: InvoiceStatus | '';
  readonly kind?: InvoiceKind | '';
  readonly customerName?: string;
}

export interface AuditListQueryParams {
  readonly page?: number;
  readonly pageSize?: number;
  readonly entityType?: string;
  readonly entityId?: string;
}

export interface ProblemDetailsPayload extends ProblemDetails {
  readonly code?: string;
  readonly errors?: Readonly<Record<string, readonly string[]>>;
}

/**
 * Normalizes `UserDto.role` (`"Admin" | "Accountant" | "Auditor"` from API / JWT) and
 * defensively accepts legacy numeric `UserRole` enum values (`1/2/3`) to canonical strings.
 */
export function normalizeUserRole(rawRole: number | string | null | undefined): UserRoleName | null {
  if (rawRole === 1 || rawRole === '1' || rawRole === 'Admin') {
    return 'Admin';
  }
  if (rawRole === 2 || rawRole === '2' || rawRole === 'Accountant') {
    return 'Accountant';
  }
  if (rawRole === 3 || rawRole === '3' || rawRole === 'Auditor') {
    return 'Auditor';
  }
  return null;
}

const KNOWN_STATUSES: ReadonlySet<string> = new Set<InvoiceStatus>([
  'Draft',
  'Issued',
  'Signed',
  'Submitted',
  'Registered',
  'Rejected',
]);

export function isKnownInvoiceStatus(value: string): value is InvoiceStatus {
  return KNOWN_STATUSES.has(value);
}
