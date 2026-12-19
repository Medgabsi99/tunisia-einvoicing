import { HttpHeaders, provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { BehaviorSubject } from 'rxjs';
import { InvoiceDetailResponse, UserRoleName } from '../../api/api.models';
import { AuthService } from '../../core/auth/auth.service';
import { I18nService } from '../../core/i18n/i18n.service';
import { DocumentSaverService } from './document-saver.service';
import { SUBMISSION_POLL_MAX_DURATION_MS } from './invoice-api.service';
import { InvoiceDetailComponent } from './invoice-detail.component';

function makeInvoiceDetail(overrides: Partial<InvoiceDetailResponse> = {}): InvoiceDetailResponse {
  return {
    id: 'inv-100',
    kind: 'Invoice',
    status: 'Draft',
    number: null,
    originalInvoiceNumber: null,
    issueDate: '2026-12-09',
    issuedAt: null,
    supplierMatriculeFiscal: '1234567/A/A/M/000',
    supplierLegalName: 'Fournisseur Test SARL',
    supplierAddress: 'Tunis',
    customer: {
      name: 'Client Test SARL',
      address: 'Sfax',
      matriculeFiscal: '7654321/B/B/M/000',
    },
    lines: [
      {
        id: 'line-1',
        description: 'Licence logicielle',
        quantity: 2,
        unitPriceExclTax: 500,
        vatRate: 0.19,
        netAmount: 1000,
        vatAmount: 190,
      },
    ],
    totals: {
      vatSummaries: [{ vatRate: 0.19, taxableAmount: 1000, vatAmount: 190 }],
      totalExclTax: 1000,
      totalVat: 190,
      fiscalStamp: 1,
      totalPayable: 1191,
    },
    contentHash: null,
    signedAt: null,
    submittedAt: null,
    registeredAt: null,
    registrationReference: null,
    rejectionCode: null,
    ...overrides,
  };
}

describe('InvoiceDetailComponent', () => {
  let httpMock: HttpTestingController;
  let paramMap$: BehaviorSubject<ReturnType<typeof convertToParamMap>>;
  let hasAnyRoleSpy: ReturnType<typeof vi.spyOn>;
  let saveBlobSpy: ReturnType<typeof vi.fn>;

  beforeEach(async () => {
    paramMap$ = new BehaviorSubject(convertToParamMap({ id: 'inv-100' }));
    saveBlobSpy = vi.fn().mockImplementation((_b: Blob, name: string) => name);

    await TestBed.configureTestingModule({
      imports: [InvoiceDetailComponent],
      providers: [
        provideRouter([]),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: ActivatedRoute, useValue: { paramMap: paramMap$.asObservable() } },
        { provide: DocumentSaverService, useValue: { saveBlob: saveBlobSpy } },
      ],
    }).compileComponents();

    httpMock = TestBed.inject(HttpTestingController);
    TestBed.inject(I18nService).setLocale('en');
    const authService = TestBed.inject(AuthService);
    hasAnyRoleSpy = vi.spyOn(authService, 'hasAnyRole').mockReturnValue(true);
  });

  afterEach(() => {
    vi.useRealTimers();
    httpMock.verify();
  });

  it('hides write buttons for Auditor and displays read-only notice on Draft', () => {
    hasAnyRoleSpy.mockImplementation((roles: readonly UserRoleName[]) => roles.includes('Auditor'));

    const fixture = TestBed.createComponent(InvoiceDetailComponent);
    fixture.detectChanges();

    httpMock.expectOne('/api/v1/invoices/inv-100').flush(makeInvoiceDetail({ status: 'Draft' }));
    fixture.detectChanges();

    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('[data-testid="auditor-readonly-note"]')).not.toBeNull();
    expect(el.querySelector('[data-testid="issue-btn"]')).toBeNull();
    expect(el.querySelector('[data-testid="edit-draft-btn"]')).toBeNull();
    expect(el.querySelector('[data-testid="download-pdf-btn"]')).toBeNull();
  });

  it('requires confirmation before irreversible Issue action and updates detail on confirm', () => {
    const fixture = TestBed.createComponent(InvoiceDetailComponent);
    fixture.detectChanges();

    httpMock.expectOne('/api/v1/invoices/inv-100').flush(makeInvoiceDetail({ status: 'Draft' }));
    fixture.detectChanges();

    const el = fixture.nativeElement as HTMLElement;
    (el.querySelector('[data-testid="issue-btn"]') as HTMLButtonElement).click();
    fixture.detectChanges();

    expect(el.querySelector('[data-testid="confirm-dialog"]')).not.toBeNull();
    httpMock.expectNone('/api/v1/invoices/inv-100/issue');

    (el.querySelector('[data-testid="confirm-proceed-btn"]') as HTMLButtonElement).click();
    fixture.detectChanges();

    const issueReq = httpMock.expectOne('/api/v1/invoices/inv-100/issue');
    expect(issueReq.request.method).toBe('POST');
    issueReq.flush(
      makeInvoiceDetail({ status: 'Issued', number: 'FAC-2026-000001', issuedAt: '2026-12-09T10:00:00Z' }),
      { headers: new HttpHeaders({ ETag: '"2"' }) },
    );
    fixture.detectChanges();

    expect(el.textContent).toContain('FAC-2026-000001');
    expect(el.querySelector('[data-testid="sign-btn"]')).not.toBeNull();
    expect(el.querySelector('[data-testid="download-pdf-btn"]')).not.toBeNull();
  });

  it('renders Registered receipt/PDF/XML downloads and displays X-Mock-Ttn headers', () => {
    const fixture = TestBed.createComponent(InvoiceDetailComponent);
    fixture.detectChanges();

    httpMock.expectOne('/api/v1/invoices/inv-100').flush(
      makeInvoiceDetail({
        status: 'Registered',
        number: 'FAC-2026-000007',
        signedAt: '2026-12-09T10:01:00Z',
        registeredAt: '2026-12-09T10:02:00Z',
        registrationReference: 'MOCK-ABCDEF0123456789',
      }),
    );
    fixture.detectChanges();

    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('[data-testid="registration-ref"]')?.textContent).toContain('MOCK-ABCDEF0123456789');

    (el.querySelector('[data-testid="download-receipt-btn"]') as HTMLButtonElement).click();
    fixture.detectChanges();

    const recReq = httpMock.expectOne('/api/v1/invoices/inv-100/registration-receipt');
    recReq.flush(new Blob(['{}'], { type: 'application/json' }), {
      headers: new HttpHeaders({
        'X-Mock-Ttn-Profile': 'mock-v0',
        'X-Mock-Ttn-Notice': 'MOCK receipt, not a TTN countersignature',
      }),
    });
    fixture.detectChanges();

    expect(saveBlobSpy).toHaveBeenCalledOnce();
    const notice = el.querySelector('[data-testid="download-notice"]')?.textContent;
    expect(notice).toContain('mock-v0');
    expect(notice).toContain('MOCK receipt, not a TTN countersignature');
  });

  it('cancels submission polling cleanly when navigating away (component destroy)', () => {
    vi.useFakeTimers();

    const fixture = TestBed.createComponent(InvoiceDetailComponent);
    fixture.detectChanges();

    httpMock.expectOne('/api/v1/invoices/inv-100').flush(
      makeInvoiceDetail({
        status: 'Submitted',
        number: 'FAC-2026-000009',
        signedAt: '2026-12-09T10:00:00Z',
      }),
    );

    const poll1 = httpMock.expectOne('/api/v1/invoices/inv-100/submission');
    poll1.flush({
      invoiceId: 'inv-100',
      submissionId: 'sub-9',
      state: 'Pending',
      attemptCount: 0,
      nextAttemptAt: null,
      lastErrorCode: null,
      queuedAt: '2026-12-09T10:00:00Z',
      updatedAt: '2026-12-09T10:00:00Z',
      registrationReference: null,
      registeredAt: null,
      rejectionCode: null,
    });

    // Destroy simulates route navigation away while timer backoff is pending
    fixture.destroy();
    vi.advanceTimersByTime(15_000);
    httpMock.expectNone('/api/v1/invoices/inv-100/submission');
  });

  it('shows localized timeout banner after polling cap and keeps manual refresh working', () => {
    vi.useFakeTimers();
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({
      imports: [InvoiceDetailComponent],
      providers: [
        provideRouter([]),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: ActivatedRoute, useValue: { paramMap: paramMap$.asObservable() } },
        { provide: DocumentSaverService, useValue: { saveBlob: saveBlobSpy } },
        { provide: SUBMISSION_POLL_MAX_DURATION_MS, useValue: 2500 },
      ],
    });
    const scopedHttp = TestBed.inject(HttpTestingController);
    const scopedI18n = TestBed.inject(I18nService);
    scopedI18n.setLocale('en');
    vi.spyOn(TestBed.inject(AuthService), 'hasAnyRole').mockReturnValue(true);

    const fixture = TestBed.createComponent(InvoiceDetailComponent);
    fixture.detectChanges();

    scopedHttp.expectOne('/api/v1/invoices/inv-100').flush(
      makeInvoiceDetail({
        status: 'Submitted',
        number: 'FAC-2026-000010',
        signedAt: '2026-12-09T10:00:00Z',
      }),
    );

    const pendingStatus = {
      invoiceId: 'inv-100',
      submissionId: 'sub-10',
      state: 'Pending',
      attemptCount: 0,
      nextAttemptAt: null,
      lastErrorCode: null,
      queuedAt: '2026-12-09T10:00:00Z',
      updatedAt: '2026-12-09T10:00:00Z',
      registrationReference: null,
      registeredAt: null,
      rejectionCode: null,
    };

    // t=0 -> Pending
    scopedHttp.expectOne('/api/v1/invoices/inv-100/submission').flush(pendingStatus);
    // t=1000 -> Pending
    vi.advanceTimersByTime(1000);
    scopedHttp.expectOne('/api/v1/invoices/inv-100/submission').flush(pendingStatus);
    // t=2500 (cap reached while waiting 1500ms second backoff)
    vi.advanceTimersByTime(1500);
    fixture.detectChanges();

    const el = fixture.nativeElement as HTMLElement;
    const timeoutBanner = el.querySelector('[data-testid="submission-polling-timeout"]');
    expect(timeoutBanner?.textContent).toContain('Submission is still pending — please refresh manually.');

    // Verify French localization of the timeout banner
    scopedI18n.setLocale('fr');
    fixture.detectChanges();
    expect(el.querySelector('[data-testid="submission-polling-timeout"]')?.textContent).toContain(
      'La soumission est toujours en attente',
    );
    scopedI18n.setLocale('en');
    fixture.detectChanges();

    const refreshBtn = el.querySelector('[data-testid="submission-refresh-btn"]') as HTMLButtonElement;
    expect(refreshBtn.disabled).toBe(false);

    // Manual refresh triggers a fresh poll and clears timeout banner on Succeeded
    refreshBtn.click();
    fixture.detectChanges();
    expect(el.querySelector('[data-testid="submission-polling-timeout"]')).toBeNull();

    scopedHttp.expectOne('/api/v1/invoices/inv-100/submission').flush({
      ...pendingStatus,
      state: 'Succeeded',
      attemptCount: 1,
      registrationReference: 'MOCK-REFRESH-OK',
      registeredAt: '2026-12-09T10:01:00Z',
    });
    scopedHttp.expectOne('/api/v1/invoices/inv-100').flush(
      makeInvoiceDetail({
        status: 'Registered',
        number: 'FAC-2026-000010',
        signedAt: '2026-12-09T10:00:00Z',
        registeredAt: '2026-12-09T10:01:00Z',
        registrationReference: 'MOCK-REFRESH-OK',
      }),
    );
    fixture.detectChanges();

    expect(refreshBtn.disabled).toBe(false);
    expect(el.querySelector('[data-testid="registration-ref"]')?.textContent).toContain('MOCK-REFRESH-OK');
    scopedHttp.verify();
  });

  it('omits Document Actions card when writer views Registered, Submitted, or Rejected invoice', () => {
    for (const status of ['Registered', 'Submitted', 'Rejected'] as const) {
      const fixture = TestBed.createComponent(InvoiceDetailComponent);
      fixture.detectChanges();

      httpMock.expectOne('/api/v1/invoices/inv-100').flush(
        makeInvoiceDetail({
          status,
          number: 'FAC-2026-000012',
          signedAt: '2026-12-09T10:00:00Z',
          ...(status === 'Registered'
            ? { registeredAt: '2026-12-09T10:01:00Z', registrationReference: 'MOCK-ABCDEF0123456789' }
            : {}),
        }),
      );
      if (status === 'Submitted') {
        httpMock.expectOne('/api/v1/invoices/inv-100/submission').flush({
          invoiceId: 'inv-100',
          submissionId: 'sub-12',
          state: 'Pending',
          attemptCount: 0,
          nextAttemptAt: null,
          lastErrorCode: null,
          queuedAt: '2026-12-09T10:00:00Z',
          updatedAt: '2026-12-09T10:00:00Z',
          registrationReference: null,
          registeredAt: null,
          rejectionCode: null,
        });
      }
      fixture.detectChanges();

      const el = fixture.nativeElement as HTMLElement;
      expect(el.querySelector('[data-testid="actions-card"]')).toBeNull();
      fixture.destroy();
    }
  });

  it('renders Submission state label once without duplicate state name in EN and FR', () => {
    const i18n = TestBed.inject(I18nService);
    const fixture = TestBed.createComponent(InvoiceDetailComponent);
    fixture.detectChanges();

    httpMock.expectOne('/api/v1/invoices/inv-100').flush(
      makeInvoiceDetail({
        status: 'Registered',
        number: 'FAC-2026-000013',
        signedAt: '2026-12-09T10:00:00Z',
        registeredAt: '2026-12-09T10:01:00Z',
        registrationReference: 'MOCK-1122334455667788',
      }),
    );
    fixture.detectChanges();

    const el = fixture.nativeElement as HTMLElement;
    (el.querySelector('[data-testid="submission-refresh-btn"]') as HTMLButtonElement).click();
    fixture.detectChanges();

    httpMock.expectOne('/api/v1/invoices/inv-100/submission').flush({
      invoiceId: 'inv-100',
      submissionId: 'sub-13',
      state: 'Succeeded',
      attemptCount: 1,
      nextAttemptAt: null,
      lastErrorCode: null,
      queuedAt: '2026-12-09T10:00:00Z',
      updatedAt: '2026-12-09T10:01:00Z',
      registrationReference: 'MOCK-1122334455667788',
      registeredAt: '2026-12-09T10:01:00Z',
      rejectionCode: null,
    });
    httpMock.expectOne('/api/v1/invoices/inv-100').flush(
      makeInvoiceDetail({
        status: 'Registered',
        number: 'FAC-2026-000013',
        signedAt: '2026-12-09T10:00:00Z',
        registeredAt: '2026-12-09T10:01:00Z',
        registrationReference: 'MOCK-1122334455667788',
      }),
    );
    fixture.detectChanges();

    expect(el.querySelector('[data-testid="submission-state"]')?.textContent?.trim()).toBe('Succeeded (MOCK)');

    i18n.setLocale('fr');
    fixture.detectChanges();
    expect(el.querySelector('[data-testid="submission-state"]')?.textContent?.trim()).toBe('Acceptée (MOCK)');
  });
});
