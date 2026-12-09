import { HttpClient, HttpParams } from '@angular/common/http';
import { inject, Injectable } from '@angular/core';
import { Observable } from 'rxjs';
import { InvoiceListQueryParams, PagedInvoiceListResponse } from '../../api/api.models';

export const DEFAULT_PAGE_SIZE = 20;
export const MAX_PAGE_SIZE = 100;

@Injectable({ providedIn: 'root' })
export class InvoiceApiService {
  private readonly http = inject(HttpClient);

  listInvoices(query: InvoiceListQueryParams = {}): Observable<PagedInvoiceListResponse> {
    const safePage = clampPositiveInt(query.page, 1, 1, Number.MAX_SAFE_INTEGER);
    const safePageSize = clampPositiveInt(query.pageSize, DEFAULT_PAGE_SIZE, 1, MAX_PAGE_SIZE);

    let params = new HttpParams()
      .set('page', String(safePage))
      .set('pageSize', String(safePageSize));

    if (query.status) {
      params = params.set('status', query.status);
    }

    if (query.kind) {
      params = params.set('kind', query.kind);
    }

    const trimmedCustomer = query.customerName?.trim();
    if (trimmedCustomer) {
      params = params.set('customerName', trimmedCustomer.slice(0, 200));
    }

    return this.http.get<PagedInvoiceListResponse>('/api/v1/invoices', { params });
  }
}

function clampPositiveInt(
  value: number | undefined,
  fallback: number,
  min: number,
  max: number,
): number {
  if (value === undefined || !Number.isFinite(value)) {
    return fallback;
  }
  const intVal = Math.trunc(value);
  return Math.min(max, Math.max(min, intVal));
}
