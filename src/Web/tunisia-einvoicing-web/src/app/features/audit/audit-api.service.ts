import { HttpClient, HttpParams } from '@angular/common/http';
import { inject, Injectable } from '@angular/core';
import { Observable } from 'rxjs';
import {
  AuditChainVerificationResponse,
  AuditListQueryParams,
  PagedResponseOfAuditLogItemResponse,
} from '../../api/api.models';
import { DEFAULT_PAGE_SIZE, MAX_PAGE_SIZE } from '../invoices/invoice-api.service';

@Injectable({ providedIn: 'root' })
export class AuditApiService {
  private readonly http = inject(HttpClient);

  listAuditLogs(query: AuditListQueryParams = {}): Observable<PagedResponseOfAuditLogItemResponse> {
    const safePage = clampPositiveInt(query.page, 1, 1, Number.MAX_SAFE_INTEGER);
    const safePageSize = clampPositiveInt(query.pageSize, DEFAULT_PAGE_SIZE, 1, MAX_PAGE_SIZE);

    let params = new HttpParams()
      .set('page', String(safePage))
      .set('pageSize', String(safePageSize));

    const trimmedEntityType = query.entityType?.trim();
    if (trimmedEntityType) {
      params = params.set('entityType', trimmedEntityType.slice(0, 100));
    }

    const trimmedEntityId = query.entityId?.trim();
    if (trimmedEntityId) {
      params = params.set('entityId', trimmedEntityId.slice(0, 100));
    }

    return this.http.get<PagedResponseOfAuditLogItemResponse>('/api/v1/audit', { params });
  }

  verifyChain(): Observable<AuditChainVerificationResponse> {
    return this.http.get<AuditChainVerificationResponse>('/api/v1/audit/verify');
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
