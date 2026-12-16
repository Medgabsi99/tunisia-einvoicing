import { HttpHeaders, provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { SubmissionStatusResponse } from '../../api/api.models';
import { DocumentSaverService, extractSafeDownloadFilename, OBJECT_URL_REVOKE_DELAY_MS } from './document-saver.service';
import {
  InvoiceApiService,
  SUBMISSION_POLL_MAX_DURATION_MS,
  SubmissionPollingTimeoutError,
} from './invoice-api.service';

describe('InvoiceApiService write, polling, and blob download cleanup', () => {
  let api: InvoiceApiService;
  let saver: DocumentSaverService;
  let httpMock: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });

    api = TestBed.inject(InvoiceApiService);
    saver = TestBed.inject(DocumentSaverService);
    httpMock = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
    httpMock.verify();
  });

  it('sends Idempotency-Key on POST draft and If-Match header on PUT draft', () => {
    let createdEtag: string | null = null;
    api
      .createDraft(
        {
          issueDate: '2026-12-09',
          customer: { name: 'Client A', address: 'Tunis', matriculeFiscal: null },
          lines: [{ description: 'Item', quantity: 1, unitPriceExclTax: 100, vatRate: 0.19 }],
        },
        'ui-idem-key-12345678',
      )
      .subscribe((res) => {
        createdEtag = res.etag;
      });

    const createReq = httpMock.expectOne('/api/v1/invoices');
    expect(createReq.request.method).toBe('POST');
    expect(createReq.request.headers.get('Idempotency-Key')).toBe('ui-idem-key-12345678');
    createReq.flush(
      { id: 'inv-1', status: 'Draft' },
      { headers: new HttpHeaders({ ETag: '"1"' }) },
    );
    expect(createdEtag).toBe('"1"');

    let updatedEtag: string | null = null;
    api
      .replaceDraft(
        'inv-1',
        {
          issueDate: '2026-12-09',
          customer: { name: 'Client B', address: 'Sfax', matriculeFiscal: null },
          lines: [{ description: 'Updated', quantity: 2, unitPriceExclTax: 50, vatRate: 0.19 }],
        },
        '"1"',
      )
      .subscribe((res) => {
        updatedEtag = res.etag;
      });

    const putReq = httpMock.expectOne('/api/v1/invoices/inv-1');
    expect(putReq.request.method).toBe('PUT');
    expect(putReq.request.headers.get('If-Match')).toBe('"1"');
    putReq.flush(
      { id: 'inv-1', status: 'Draft' },
      { headers: new HttpHeaders({ ETag: '"2"' }) },
    );
    expect(updatedEtag).toBe('"2"');
  });

  it('polls GET /submission with backoff and stops cleanly on Succeeded terminal state', () => {
    vi.useFakeTimers();

    const observedStates: string[] = [];
    let completed = false;

    const sub = api.pollSubmissionStatus('inv-99', [1000, 2000]).subscribe({
      next: (s) => observedStates.push(s.state),
      complete: () => {
        completed = true;
      },
    });

    const p1 = httpMock.expectOne('/api/v1/invoices/inv-99/submission');
    p1.flush({
      invoiceId: 'inv-99',
      submissionId: 'sub-1',
      state: 'Pending',
      attemptCount: 0,
      nextAttemptAt: null,
      lastErrorCode: null,
      queuedAt: '2026-12-09T00:00:00Z',
      updatedAt: '2026-12-09T00:00:00Z',
      registrationReference: null,
      registeredAt: null,
      rejectionCode: null,
    } satisfies SubmissionStatusResponse);

    expect(observedStates).toEqual(['Pending']);
    expect(completed).toBe(false);

    vi.advanceTimersByTime(1000);

    const p2 = httpMock.expectOne('/api/v1/invoices/inv-99/submission');
    p2.flush({
      invoiceId: 'inv-99',
      submissionId: 'sub-1',
      state: 'InFlight',
      attemptCount: 1,
      nextAttemptAt: null,
      lastErrorCode: null,
      queuedAt: '2026-12-09T00:00:00Z',
      updatedAt: '2026-12-09T00:00:01Z',
      registrationReference: null,
      registeredAt: null,
      rejectionCode: null,
    } satisfies SubmissionStatusResponse);

    expect(observedStates).toEqual(['Pending', 'InFlight']);
    expect(completed).toBe(false);

    vi.advanceTimersByTime(2000);

    const p3 = httpMock.expectOne('/api/v1/invoices/inv-99/submission');
    p3.flush({
      invoiceId: 'inv-99',
      submissionId: 'sub-1',
      state: 'Succeeded',
      attemptCount: 1,
      nextAttemptAt: null,
      lastErrorCode: null,
      queuedAt: '2026-12-09T00:00:00Z',
      updatedAt: '2026-12-09T00:00:03Z',
      registrationReference: 'MOCK-0123456789ABCDEF',
      registeredAt: '2026-12-09T00:00:03Z',
      rejectionCode: null,
    } satisfies SubmissionStatusResponse);

    expect(observedStates).toEqual(['Pending', 'InFlight', 'Succeeded']);
    expect(completed).toBe(true);

    // Advancing timers after completion must NOT schedule or issue any further polls
    vi.advanceTimersByTime(10_000);
    httpMock.expectNone('/api/v1/invoices/inv-99/submission');
    sub.unsubscribe();
  });

  it('stops polling and leaks zero requests when cancelled mid-backoff on navigation', () => {
    vi.useFakeTimers();

    const sub = api.pollSubmissionStatus('inv-cancel', [1500, 3000]).subscribe();
    httpMock.expectOne('/api/v1/invoices/inv-cancel/submission').flush({
      invoiceId: 'inv-cancel',
      submissionId: 'sub-2',
      state: 'Pending',
      attemptCount: 0,
      nextAttemptAt: null,
      lastErrorCode: null,
      queuedAt: '2026-12-09T00:00:00Z',
      updatedAt: '2026-12-09T00:00:00Z',
      registrationReference: null,
      registeredAt: null,
      rejectionCode: null,
    } satisfies SubmissionStatusResponse);

    sub.unsubscribe();
    vi.advanceTimersByTime(10_000);
    httpMock.expectNone('/api/v1/invoices/inv-cancel/submission');
  });

  it('stops polling with SubmissionPollingTimeoutError when max duration is reached', () => {
    vi.useFakeTimers();

    TestBed.resetTestingModule();
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: SUBMISSION_POLL_MAX_DURATION_MS, useValue: 2500 },
      ],
    });
    const scopedApi = TestBed.inject(InvoiceApiService);
    const scopedHttp = TestBed.inject(HttpTestingController);

    const states: string[] = [];
    let caughtError: unknown = null;

    const sub = scopedApi.pollSubmissionStatus('inv-cap', [1000, 1000, 1000]).subscribe({
      next: (s) => states.push(s.state),
      error: (err) => {
        caughtError = err;
      },
    });

    const pendingPayload: SubmissionStatusResponse = {
      invoiceId: 'inv-cap',
      submissionId: 'sub-cap',
      state: 'Pending',
      attemptCount: 0,
      nextAttemptAt: null,
      lastErrorCode: null,
      queuedAt: '2026-12-09T00:00:00Z',
      updatedAt: '2026-12-09T00:00:00Z',
      registrationReference: null,
      registeredAt: null,
      rejectionCode: null,
    };

    // t = 0
    scopedHttp.expectOne('/api/v1/invoices/inv-cap/submission').flush(pendingPayload);
    expect(states).toEqual(['Pending']);
    expect(caughtError).toBeNull();

    // t = 1000
    vi.advanceTimersByTime(1000);
    scopedHttp.expectOne('/api/v1/invoices/inv-cap/submission').flush(pendingPayload);
    expect(states).toEqual(['Pending', 'Pending']);
    expect(caughtError).toBeNull();

    // t = 2000
    vi.advanceTimersByTime(1000);
    scopedHttp.expectOne('/api/v1/invoices/inv-cap/submission').flush(pendingPayload);
    expect(states).toEqual(['Pending', 'Pending', 'Pending']);
    expect(caughtError).toBeNull();

    // t = 2500 -> cap reached without issuing another GET
    vi.advanceTimersByTime(500);
    scopedHttp.expectNone('/api/v1/invoices/inv-cap/submission');
    expect(caughtError).toBeInstanceOf(SubmissionPollingTimeoutError);

    vi.advanceTimersByTime(10_000);
    scopedHttp.expectNone('/api/v1/invoices/inv-cap/submission');
    sub.unsubscribe();
    scopedHttp.verify();
  });

  it('downloads blobs via HttpClient, extracts MOCK headers + safe filenames, and defers object URL revocation', () => {
    vi.useFakeTimers();

    expect(
      extractSafeDownloadFilename('attachment; filename="../../secret/FAC-2026-000001.pdf"', 'fallback', 'pdf'),
    ).toBe('FAC-2026-000001.pdf');

    let downloadResultFilename = '';
    let mockProfile: string | null = null;
    let mockNotice: string | null = null;
    let downloadedBlob: Blob | null = null;

    api.downloadDocument('inv-1', 'registration-receipt', 'FAC-2026-000001').subscribe((res) => {
      downloadResultFilename = res.filename;
      mockProfile = res.mockProfile;
      mockNotice = res.mockNotice;
      downloadedBlob = res.blob;
    });

    const req = httpMock.expectOne('/api/v1/invoices/inv-1/registration-receipt');
    expect(req.request.responseType).toBe('blob');
    req.flush(new Blob(['{"receipt":"mock"}'], { type: 'application/json' }), {
      headers: new HttpHeaders({
        'X-Mock-Ttn-Profile': 'mock-v0',
        'X-Mock-Ttn-Notice': 'MOCK receipt, not a TTN countersignature',
      }),
    });

    expect(downloadResultFilename).toBe('FAC-2026-000001-receipt.json');
    expect(mockProfile).toBe('mock-v0');
    expect(mockNotice).toBe('MOCK receipt, not a TTN countersignature');

    const createUrlSpy = vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:mock-1');
    const revokeUrlSpy = vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => undefined);
    const clickSpy = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined);

    const removeChildSpy = vi.spyOn(document.body, 'removeChild');

    const saved = saver.saveBlob(downloadedBlob!, downloadResultFilename);
    expect(saved).toBe('FAC-2026-000001-receipt.json');
    expect(createUrlSpy).toHaveBeenCalledOnce();
    expect(clickSpy).toHaveBeenCalledOnce();
    expect(removeChildSpy).toHaveBeenCalledOnce();
    expect(revokeUrlSpy).not.toHaveBeenCalled();

    vi.advanceTimersByTime(OBJECT_URL_REVOKE_DELAY_MS - 1);
    expect(revokeUrlSpy).not.toHaveBeenCalled();

    vi.advanceTimersByTime(1);
    expect(revokeUrlSpy).toHaveBeenCalledOnce();
    expect(revokeUrlSpy).toHaveBeenCalledWith('blob:mock-1');
  });
});
