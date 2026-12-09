import {
  InvoiceDetailResponse,
  InvoiceSummaryResponse,
  LoginRequest,
  LoginResponse,
  PagedResponseOfInvoiceSummaryResponse,
  ProblemDetails,
} from './openapi.generated';

export type {
  InvoiceDetailResponse,
  LoginRequest,
  LoginResponse,
  ProblemDetails,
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

export interface ProblemDetailsPayload extends ProblemDetails {
  readonly code?: string;
  readonly errors?: Readonly<Record<string, readonly string[]>>;
}

/**
 * Maps numeric `UserRole` enum values (`Admin = 1, Accountant = 2, Auditor = 3` from
 * `LoginResponse.user.role`) or string role names (from JWT / `/api/v1/auth/me`)
 * to canonical role strings.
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
