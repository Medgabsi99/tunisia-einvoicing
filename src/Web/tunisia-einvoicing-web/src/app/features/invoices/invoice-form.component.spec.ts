import { HttpHeaders, provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter, Router } from '@angular/router';
import { BehaviorSubject } from 'rxjs';
import { I18nService } from '../../core/i18n/i18n.service';
import { MAX_INVOICE_LINES } from '../../core/validation/invoice-validation';
import { InvoiceFormComponent } from './invoice-form.component';

describe('InvoiceFormComponent', () => {
  let httpMock: HttpTestingController;
  let paramMap$: BehaviorSubject<ReturnType<typeof convertToParamMap>>;
  let navigateSpy: ReturnType<typeof vi.spyOn>;

  beforeEach(async () => {
    paramMap$ = new BehaviorSubject(convertToParamMap({}));

    await TestBed.configureTestingModule({
      imports: [InvoiceFormComponent],
      providers: [
        provideRouter([]),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: ActivatedRoute, useValue: { paramMap: paramMap$.asObservable() } },
      ],
    }).compileComponents();

    httpMock = TestBed.inject(HttpTestingController);
    TestBed.inject(I18nService).setLocale('en');
    navigateSpy = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
  });

  afterEach(() => {
    httpMock.verify();
  });

  it('creates draft with Idempotency-Key and handles line add/remove up to 500 lines cap', () => {
    const fixture = TestBed.createComponent(InvoiceFormComponent);
    fixture.detectChanges();

    const comp = fixture.componentInstance as unknown as {
      customerName: { set(v: string): void };
      customerAddress: { set(v: string): void };
      lines: {
        (): { description: string; quantity: number; unitPriceExclTax: number; vatRate: number }[];
        set(v: { description: string; quantity: number; unitPriceExclTax: number; vatRate: number }[]): void;
      };
      addLine(): void;
      removeLine(idx: number): void;
      submitForm(): void;
    };

    comp.lines.set(
      Array.from({ length: MAX_INVOICE_LINES }, (_, idx) => ({
        description: `Line ${idx + 1}`,
        quantity: 1,
        unitPriceExclTax: 10,
        vatRate: 0.19,
      })),
    );
    fixture.detectChanges();

    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('[data-testid="line-count-label"]')?.textContent).toContain('500 / 500');
    expect((el.querySelector('[data-testid="add-line-btn"]') as HTMLButtonElement).disabled).toBe(true);
    expect(el.querySelector('[data-testid="line-limit-warning"]')).not.toBeNull();

    // Trim back down cleanly and submit
    comp.lines.set([{ description: 'Consulting', quantity: 2, unitPriceExclTax: 120, vatRate: 0.19 }]);
    comp.customerName.set('Acme TN');
    comp.customerAddress.set('12 Avenue Bourguiba');
    comp.submitForm();
    fixture.detectChanges();

    const postReq = httpMock.expectOne('/api/v1/invoices');
    expect(postReq.request.method).toBe('POST');
    expect(postReq.request.headers.get('Idempotency-Key')).toMatch(/^[A-Za-z0-9_-]{16,64}$/);
    postReq.flush(
      { id: 'new-inv-1', status: 'Draft' },
      { status: 201, statusText: 'Created', headers: new HttpHeaders({ ETag: '"1"' }) },
    );

    expect(navigateSpy).toHaveBeenCalledWith(['/invoices', 'new-inv-1']);
  }, 20_000);

  it('sends If-Match header on Draft PUT and renders precondition_failed concurrency conflict reload', () => {
    paramMap$.next(convertToParamMap({ id: 'draft-42' }));
    const fixture = TestBed.createComponent(InvoiceFormComponent);
    fixture.detectChanges();

    const getReq = httpMock.expectOne('/api/v1/invoices/draft-42');
    getReq.flush(
      {
        id: 'draft-42',
        kind: 'Invoice',
        status: 'Draft',
        number: null,
        originalInvoiceNumber: null,
        issueDate: '2026-12-09',
        issuedAt: null,
        supplierMatriculeFiscal: '1234567/A/A/M/000',
        customer: { name: 'Initial Client', address: 'Tunis', matriculeFiscal: null },
        lines: [{ id: 'l1', description: 'Work', quantity: 1, unitPriceExclTax: 100, vatRate: 0.19, netAmount: 100, vatAmount: 19 }],
        totals: null,
        contentHash: null,
      },
      { headers: new HttpHeaders({ ETag: '"etag-v1"' }) },
    );
    fixture.detectChanges();

    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('[data-testid="draft-etag"]')?.textContent).toContain('"etag-v1"');

    (el.querySelector('[data-testid="save-draft-btn"]') as HTMLButtonElement).click();
    fixture.detectChanges();

    const putReq = httpMock.expectOne('/api/v1/invoices/draft-42');
    expect(putReq.request.method).toBe('PUT');
    expect(putReq.request.headers.get('If-Match')).toBe('"etag-v1"');
    putReq.flush(
      { code: 'invoice.precondition_failed', detail: 'Stale ETag' },
      { status: 412, statusText: 'Precondition Failed' },
    );
    fixture.detectChanges();

    const alert = el.querySelector('[data-testid="form-error-alert"]');
    expect(alert?.textContent).toContain('The resource changed since it was last fetched.');

    const reloadBtn = el.querySelector('[data-testid="reload-latest-btn"]') as HTMLButtonElement;
    expect(reloadBtn).not.toBeNull();
    reloadBtn.click();
    fixture.detectChanges();

    const reloadReq = httpMock.expectOne('/api/v1/invoices/draft-42');
    reloadReq.flush(
      {
        id: 'draft-42',
        kind: 'Invoice',
        status: 'Draft',
        number: null,
        originalInvoiceNumber: null,
        issueDate: '2026-12-09',
        issuedAt: null,
        supplierMatriculeFiscal: '1234567/A/A/M/000',
        customer: { name: 'Reloaded Client', address: 'Tunis', matriculeFiscal: null },
        lines: [{ id: 'l1', description: 'Work', quantity: 1, unitPriceExclTax: 100, vatRate: 0.19, netAmount: 100, vatAmount: 19 }],
        totals: null,
        contentHash: null,
      },
      { headers: new HttpHeaders({ ETag: '"etag-v2"' }) },
    );
    fixture.detectChanges();

    expect(el.querySelector('[data-testid="draft-etag"]')?.textContent).toContain('"etag-v2"');
  });

  it('rejects blank (null or empty) quantity and unit price, rejects zero quantity, and allows explicit zero unit price', () => {
    const fixture = TestBed.createComponent(InvoiceFormComponent);
    fixture.detectChanges();

    const comp = fixture.componentInstance as unknown as {
      customerName: { set(v: string): void };
      customerAddress: { set(v: string): void };
      lines: {
        set(
          v: {
            description: string;
            quantity: number | string | null;
            unitPriceExclTax: number | string | null;
            vatRate: number | string | null;
          }[],
        ): void;
      };
      submitForm(): void;
    };

    comp.customerName.set('Acme TN');
    comp.customerAddress.set('12 Avenue Bourguiba');

    // Blank price (null / empty string) and blank quantity must fail client validation and send no POST
    for (const invalidLine of [
      { description: 'Item', quantity: 1, unitPriceExclTax: null, vatRate: 0.19 },
      { description: 'Item', quantity: 1, unitPriceExclTax: '', vatRate: 0.19 },
      { description: 'Item', quantity: null, unitPriceExclTax: 100, vatRate: 0.19 },
      { description: 'Item', quantity: '', unitPriceExclTax: 100, vatRate: 0.19 },
      { description: 'Item', quantity: 0, unitPriceExclTax: 100, vatRate: 0.19 },
    ]) {
      comp.lines.set([invalidLine]);
      comp.submitForm();
      fixture.detectChanges();
      httpMock.expectNone('/api/v1/invoices');
    }

    // Explicit zero unit price (e.g. promotional free line) IS allowed when entered as 0
    comp.lines.set([{ description: 'Free sample', quantity: 1, unitPriceExclTax: 0, vatRate: 0.19 }]);
    comp.submitForm();
    fixture.detectChanges();

    const postReq = httpMock.expectOne('/api/v1/invoices');
    expect(postReq.request.method).toBe('POST');
    expect(postReq.request.body.lines[0].unitPriceExclTax).toBe(0);
    postReq.flush(
      { id: 'zero-price-inv', status: 'Draft' },
      { status: 201, statusText: 'Created', headers: new HttpHeaders({ ETag: '"1"' }) },
    );
  });
});
