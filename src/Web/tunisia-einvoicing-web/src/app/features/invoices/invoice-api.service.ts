import { HttpClient, HttpHeaders, HttpParams } from '@angular/common/http';
import { inject, Injectable, InjectionToken } from '@angular/core';
import { concat, map, Observable, of, switchMap, throwError, timer } from 'rxjs';
import {
  CreateDraftInvoiceHttpRequest,
  DownloadedDocumentResult,
  EntityWithEtag,
  InvoiceDetailResponse,
  InvoiceListQueryParams,
  PagedInvoiceListResponse,
  ReplaceDraftInvoiceHttpRequest,
  SignInvoiceResponse,
  SubmissionStatusResponse,
  SubmitInvoiceResponse,
  TERMINAL_SUBMISSION_STATES,
} from '../../api/api.models';
import { extractSafeDownloadFilename } from './document-saver.service';

export const DEFAULT_PAGE_SIZE = 20;
export const MAX_PAGE_SIZE = 100;
export const DEFAULT_SUBMISSION_POLL_DELAYS_MS: readonly number[] = [1000, 1500, 2000, 3000, 5000];
export const DEFAULT_SUBMISSION_POLL_MAX_DURATION_MS = 5 * 60 * 1000;

export const SUBMISSION_POLL_MAX_DURATION_MS = new InjectionToken<number>(
  'SUBMISSION_POLL_MAX_DURATION_MS',
  {
    providedIn: 'root',
    factory: () => DEFAULT_SUBMISSION_POLL_MAX_DURATION_MS,
  },
);

export class SubmissionPollingTimeoutError extends Error {
  constructor(public readonly maxDurationMs: number) {
    super(`Submission polling stopped after ${maxDurationMs} ms.`);
    this.name = 'SubmissionPollingTimeoutError';
  }
}

export type DownloadableDocumentKind = 'pdf' | 'signed-document' | 'registration-receipt';

@Injectable({ providedIn: 'root' })
export class InvoiceApiService {
  private readonly http = inject(HttpClient);
  private readonly pollMaxDurationMs = inject(SUBMISSION_POLL_MAX_DURATION_MS);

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

  getInvoice(id: string): Observable<EntityWithEtag<InvoiceDetailResponse>> {
    return this.http
      .get<InvoiceDetailResponse>(`/api/v1/invoices/${encodeURIComponent(id)}`, {
        observe: 'response',
      })
      .pipe(
        map((resp) => ({
          data: resp.body as InvoiceDetailResponse,
          etag: resp.headers.get('ETag'),
        })),
      );
  }

  createDraft(
    payload: CreateDraftInvoiceHttpRequest,
    idempotencyKey?: string,
  ): Observable<EntityWithEtag<InvoiceDetailResponse>> {
    let headers = new HttpHeaders();
    const trimmedKey = idempotencyKey?.trim();
    if (trimmedKey) {
      headers = headers.set('Idempotency-Key', trimmedKey);
    }

    return this.http
      .post<InvoiceDetailResponse>('/api/v1/invoices', payload, {
        headers,
        observe: 'response',
      })
      .pipe(
        map((resp) => ({
          data: resp.body as InvoiceDetailResponse,
          etag: resp.headers.get('ETag'),
        })),
      );
  }

  replaceDraft(
    id: string,
    payload: ReplaceDraftInvoiceHttpRequest,
    ifMatchEtag: string,
  ): Observable<EntityWithEtag<InvoiceDetailResponse>> {
    let headers = new HttpHeaders();
    if (ifMatchEtag.trim()) {
      headers = headers.set('If-Match', ifMatchEtag.trim());
    }

    return this.http
      .put<InvoiceDetailResponse>(`/api/v1/invoices/${encodeURIComponent(id)}`, payload, {
        headers,
        observe: 'response',
      })
      .pipe(
        map((resp) => ({
          data: resp.body as InvoiceDetailResponse,
          etag: resp.headers.get('ETag'),
        })),
      );
  }

  issueInvoice(id: string): Observable<EntityWithEtag<InvoiceDetailResponse>> {
    return this.http
      .post<InvoiceDetailResponse>(
        `/api/v1/invoices/${encodeURIComponent(id)}/issue`,
        {},
        { observe: 'response' },
      )
      .pipe(
        map((resp) => ({
          data: resp.body as InvoiceDetailResponse,
          etag: resp.headers.get('ETag'),
        })),
      );
  }

  signInvoice(id: string): Observable<EntityWithEtag<SignInvoiceResponse>> {
    return this.http
      .post<SignInvoiceResponse>(
        `/api/v1/invoices/${encodeURIComponent(id)}/sign`,
        {},
        { observe: 'response' },
      )
      .pipe(
        map((resp) => ({
          data: resp.body as SignInvoiceResponse,
          etag: resp.headers.get('ETag'),
        })),
      );
  }

  submitInvoice(id: string): Observable<EntityWithEtag<SubmitInvoiceResponse>> {
    return this.http
      .post<SubmitInvoiceResponse>(
        `/api/v1/invoices/${encodeURIComponent(id)}/submit`,
        {},
        { observe: 'response' },
      )
      .pipe(
        map((resp) => ({
          data: resp.body as SubmitInvoiceResponse,
          etag: resp.headers.get('ETag'),
        })),
      );
  }

  getSubmissionStatus(id: string): Observable<SubmissionStatusResponse> {
    return this.http.get<SubmissionStatusResponse>(
      `/api/v1/invoices/${encodeURIComponent(id)}/submission`,
    );
  }

  pollSubmissionStatus(
    id: string,
    backoffDelaysMs: readonly number[] = DEFAULT_SUBMISSION_POLL_DELAYS_MS,
    maxDurationMs: number = this.pollMaxDurationMs,
  ): Observable<SubmissionStatusResponse> {
    const effectiveMaxMs = Math.max(1, maxDurationMs);
    const startedAtMs = Date.now();

    const step = (attemptIndex: number): Observable<SubmissionStatusResponse> =>
      this.getSubmissionStatus(id).pipe(
        switchMap((status) => {
          if (TERMINAL_SUBMISSION_STATES.has(status.state)) {
            return of(status);
          }

          const elapsedMs = Date.now() - startedAtMs;
          if (elapsedMs >= effectiveMaxMs) {
            return concat(
              of(status),
              throwError(() => new SubmissionPollingTimeoutError(effectiveMaxMs)),
            );
          }

          const delayMs =
            backoffDelaysMs[Math.min(attemptIndex, backoffDelaysMs.length - 1)] ?? 2000;
          const remainingMs = effectiveMaxMs - elapsedMs;
          if (delayMs >= remainingMs) {
            return concat(
              of(status),
              timer(remainingMs).pipe(
                switchMap(() => throwError(() => new SubmissionPollingTimeoutError(effectiveMaxMs))),
              ),
            );
          }

          return concat(
            of(status),
            timer(delayMs).pipe(switchMap(() => step(attemptIndex + 1))),
          );
        }),
      );

    return step(0);
  }

  downloadDocument(
    id: string,
    kind: DownloadableDocumentKind,
    fallbackNumber?: string | null,
  ): Observable<DownloadedDocumentResult> {
    const extension = kind === 'pdf' ? 'pdf' : kind === 'signed-document' ? 'xml' : 'json';
    const fallbackBase =
      kind === 'registration-receipt'
        ? `${fallbackNumber || id}-receipt`
        : fallbackNumber || id;

    return this.http
      .get(`/api/v1/invoices/${encodeURIComponent(id)}/${kind}`, {
        observe: 'response',
        responseType: 'blob',
      })
      .pipe(
        map((resp) => ({
          filename: extractSafeDownloadFilename(
            resp.headers.get('Content-Disposition'),
            fallbackBase,
            extension,
          ),
          blob: resp.body as Blob,
          mockProfile: resp.headers.get('X-Mock-Ttn-Profile'),
          mockNotice: resp.headers.get('X-Mock-Ttn-Notice'),
          documentProfile: resp.headers.get('X-Document-Profile'),
        })),
      );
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
