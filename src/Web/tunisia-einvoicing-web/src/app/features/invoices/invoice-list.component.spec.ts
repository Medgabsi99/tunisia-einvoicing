import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { InvoiceSummaryDto, UserRoleName } from '../../api/api.models';
import { AuthService } from '../../core/auth/auth.service';
import { I18nService } from '../../core/i18n/i18n.service';
import { InvoiceApiService } from './invoice-api.service';
import { InvoiceListComponent } from './invoice-list.component';

describe('InvoiceListComponent & InvoiceApiService', () => {
  let httpMock: HttpTestingController;
  let apiService: InvoiceApiService;

  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [InvoiceListComponent],
      providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();

    httpMock = TestBed.inject(HttpTestingController);
    apiService = TestBed.inject(InvoiceApiService);
    TestBed.inject(I18nService).setLocale('en');
  });

  afterEach(() => {
    httpMock.verify();
  });

  it('clamps pageSize strictly to <= 100 in InvoiceApiService', () => {
    apiService.listInvoices({ page: 0, pageSize: 500 }).subscribe();
    const req = httpMock.expectOne('/api/v1/invoices?page=1&pageSize=100');
    expect(req.request.method).toBe('GET');
    req.flush({ items: [], page: 1, pageSize: 100, total: 0 });
  });

  it('displays loading state initially, then empty state when 0 invoices match', () => {
    const fixture = TestBed.createComponent(InvoiceListComponent);
    fixture.detectChanges();

    const el = fixture.nativeElement as HTMLElement;
    expect(el.textContent).toContain('Loading invoices…');

    const req = httpMock.expectOne('/api/v1/invoices?page=1&pageSize=20');
    req.flush({ items: [], page: 1, pageSize: 20, total: 0 });
    fixture.detectChanges();

    expect(el.textContent).toContain('No invoices match the current filter criteria.');
    expect(el.querySelector('table')).toBeNull();
  });

  it('displays safe ProblemDetails error state and retries when retry is clicked', () => {
    const fixture = TestBed.createComponent(InvoiceListComponent);
    fixture.detectChanges();

    const req1 = httpMock.expectOne('/api/v1/invoices?page=1&pageSize=20');
    req1.flush(
      { code: 'request.validation_failed', detail: 'Raw technical message' },
      { status: 400, statusText: 'Bad Request' },
    );
    fixture.detectChanges();

    const el = fixture.nativeElement as HTMLElement;
    const alert = el.querySelector('[role="alert"]');
    expect(alert?.textContent).toContain('Some request parameters are invalid.');
    expect(alert?.textContent).not.toContain('Raw technical message');

    const retryBtn = Array.from(el.querySelectorAll('button')).find((b) =>
      b.textContent?.includes('Retry'),
    );
    retryBtn?.click();
    fixture.detectChanges();

    const req2 = httpMock.expectOne('/api/v1/invoices?page=1&pageSize=20');
    req2.flush({ items: [], page: 1, pageSize: 20, total: 0 });
    fixture.detectChanges();
    expect(el.querySelector('[role="alert"]')).toBeNull();
  });

  it('renders invoice table with all 6 InvoiceStatus badges, TND 3-decimal totals, and read-only layout', () => {
    const sampleItems: InvoiceSummaryDto[] = [
      {
        id: '10000000-0000-0000-0000-000000000001',
        kind: 'Invoice',
        status: 'Draft',
        number: null,
        originalInvoiceNumber: null,
        issueDate: '2026-12-09',
        issuedAt: null,
        supplierMatriculeFiscal: '1234567/A/A/M/000',
        customer: { name: 'Client Draft', address: 'Tunis', matriculeFiscal: null },
        totals: null,
      },
      {
        id: '10000000-0000-0000-0000-000000000002',
        kind: 'CreditNote',
        status: 'Registered',
        number: 'AV-2026-000001',
        originalInvoiceNumber: 'FAC-2026-000001',
        issueDate: '2026-12-08',
        issuedAt: '2026-12-08T10:00:00Z',
        supplierMatriculeFiscal: '1234567/A/A/M/000',
        customer: { name: 'Client Registered', address: 'Sfax', matriculeFiscal: '7654321/B/B/M/000' },
        totals: {
          vatSummaries: [],
          totalExclTax: 1000,
          totalVat: 190,
          fiscalStamp: 1,
          totalPayable: 1191,
        },
        registrationReference: 'MOCK-AABBCCDDEEFF0011',
      },
      {
        id: '10000000-0000-0000-0000-000000000003',
        kind: 'Invoice',
        status: 'Issued',
        number: 'FAC-2026-000002',
        originalInvoiceNumber: null,
        issueDate: '2026-12-07',
        issuedAt: '2026-12-07T10:00:00Z',
        supplierMatriculeFiscal: '1234567/A/A/M/000',
        customer: { name: 'Client Issued', address: 'Sousse', matriculeFiscal: null },
        totals: {
          vatSummaries: [],
          totalExclTax: '50.25',
          totalVat: '9.548',
          fiscalStamp: '1.000',
          totalPayable: '60.798',
        },
      },
      {
        id: '10000000-0000-0000-0000-000000000004',
        kind: 'Invoice',
        status: 'Signed',
        number: 'FAC-2026-000003',
        originalInvoiceNumber: null,
        issueDate: '2026-12-06',
        issuedAt: '2026-12-06T10:00:00Z',
        supplierMatriculeFiscal: '1234567/A/A/M/000',
        customer: { name: 'Client Signed', address: 'Tunis', matriculeFiscal: null },
        totals: null,
      },
      {
        id: '10000000-0000-0000-0000-000000000005',
        kind: 'Invoice',
        status: 'Submitted',
        number: 'FAC-2026-000004',
        originalInvoiceNumber: null,
        issueDate: '2026-12-05',
        issuedAt: '2026-12-05T10:00:00Z',
        supplierMatriculeFiscal: '1234567/A/A/M/000',
        customer: { name: 'Client Submitted', address: 'Tunis', matriculeFiscal: null },
        totals: null,
      },
      {
        id: '10000000-0000-0000-0000-000000000006',
        kind: 'Invoice',
        status: 'Rejected',
        number: 'FAC-2026-000005',
        originalInvoiceNumber: null,
        issueDate: '2026-12-04',
        issuedAt: '2026-12-04T10:00:00Z',
        supplierMatriculeFiscal: '1234567/A/A/M/000',
        customer: { name: 'Client Rejected', address: 'Tunis', matriculeFiscal: null },
        totals: null,
      },
    ];

    const fixture = TestBed.createComponent(InvoiceListComponent);
    fixture.detectChanges();

    httpMock.expectOne('/api/v1/invoices?page=1&pageSize=20').flush({
      items: sampleItems,
      page: 1,
      pageSize: 20,
      total: 42,
    });
    fixture.detectChanges();

    const el = fixture.nativeElement as HTMLElement;
    const rows = el.querySelectorAll('tbody tr');
    expect(rows.length).toBe(6);

    expect(el.textContent).toContain('Unnumbered draft');
    expect(el.textContent).toContain('1,191.000 TND');
    expect(el.textContent).toContain('60.798 TND');
    expect(el.textContent).toContain('MOCK-AABBCCDDEEFF0011');
    expect(el.textContent).toContain('Page 1 of 3 — 42 item(s)');

    for (const status of ['Draft', 'Issued', 'Signed', 'Submitted', 'Registered', 'Rejected']) {
      expect(el.querySelector(`.badge--${status.toLowerCase()}`)).not.toBeNull();
    }

    // Verify read-only UI has no mutating actions yet
    expect(el.textContent).not.toContain('Create Draft');
    expect(el.textContent).not.toContain('Issue Invoice');

    // Verify server-side Next page navigation fetches page=2
    const nextBtn = Array.from(el.querySelectorAll('button')).find(
      (b) => b.textContent?.trim() === 'Next',
    );
    nextBtn?.click();
    fixture.detectChanges();

    const page2Req = httpMock.expectOne('/api/v1/invoices?page=2&pageSize=20');
    page2Req.flush({ items: [], page: 2, pageSize: 20, total: 42 });
    fixture.detectChanges();
  });

  it('shows Create Draft link for Accountant/Admin and hides it for Auditor', () => {
    const authService = TestBed.inject(AuthService);
    const roleSpy = vi.spyOn(authService, 'hasAnyRole');

    roleSpy.mockImplementation((roles: readonly UserRoleName[]) => roles.includes('Accountant'));
    const acctFixture = TestBed.createComponent(InvoiceListComponent);
    acctFixture.detectChanges();
    httpMock.expectOne('/api/v1/invoices?page=1&pageSize=20').flush({
      items: [],
      page: 1,
      pageSize: 20,
      total: 0,
    });
    acctFixture.detectChanges();
    expect((acctFixture.nativeElement as HTMLElement).textContent).toContain('Create Draft');

    roleSpy.mockImplementation((roles: readonly UserRoleName[]) => roles.includes('Auditor'));
    const audFixture = TestBed.createComponent(InvoiceListComponent);
    audFixture.detectChanges();
    httpMock.expectOne('/api/v1/invoices?page=1&pageSize=20').flush({
      items: [],
      page: 1,
      pageSize: 20,
      total: 0,
    });
    audFixture.detectChanges();
    expect((audFixture.nativeElement as HTMLElement).textContent).not.toContain('Create Draft');
  });
});
