import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { I18nService } from '../../core/i18n/i18n.service';
import { AuditLogComponent } from './audit-log.component';

describe('AuditLogComponent', () => {
  let httpMock: HttpTestingController;

  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [AuditLogComponent],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();

    httpMock = TestBed.inject(HttpTestingController);
    TestBed.inject(I18nService).setLocale('en');
  });

  afterEach(() => {
    httpMock.verify();
  });

  it('loads paged audit logs with entity filters and verifies the hash chain cleanly', () => {
    const fixture = TestBed.createComponent(AuditLogComponent);
    fixture.detectChanges();

    const listReq = httpMock.expectOne('/api/v1/audit?page=1&pageSize=20');
    listReq.flush({
      items: [
        {
          id: 'aud-1',
          entityType: 'Invoice',
          entityId: 'inv-123',
          action: 'InvoiceRegistered',
          details: 'reg=MOCK-123',
          timestamp: '2026-12-09T12:00:00Z',
        },
      ],
      page: 1,
      pageSize: 20,
      total: 1,
    });
    fixture.detectChanges();

    const el = fixture.nativeElement as HTMLElement;
    expect(el.textContent).toContain('InvoiceRegistered');
    expect(el.textContent).toContain('inv-123');

    (el.querySelector('[data-testid="verify-chain-btn"]') as HTMLButtonElement).click();
    fixture.detectChanges();

    const verifyReq = httpMock.expectOne('/api/v1/audit/verify');
    verifyReq.flush({
      tenantId: 't-1',
      isValid: true,
      entryCount: 5,
      firstSequenceNumber: 1,
      lastSequenceNumber: 5,
      headHash: 'abc123headhash',
      brokenSequenceNumber: null,
      failureReason: null,
    });
    fixture.detectChanges();

    const card = el.querySelector('[data-testid="verify-result-card"]');
    expect(card?.textContent).toContain('Chain valid — integrity verified');
    expect(el.querySelector('[data-testid="audit-head-hash"]')?.textContent).toContain('abc123headhash');

    // Second verify returning tampered chain
    (el.querySelector('[data-testid="verify-chain-btn"]') as HTMLButtonElement).click();
    fixture.detectChanges();
    httpMock.expectOne('/api/v1/audit/verify').flush({
      tenantId: 't-1',
      isValid: false,
      entryCount: 5,
      firstSequenceNumber: 1,
      lastSequenceNumber: 5,
      headHash: 'badhash',
      brokenSequenceNumber: 3,
      failureReason: 'entry_hash_mismatch',
    });
    fixture.detectChanges();

    expect(card?.textContent).toContain('Chain invalid — discrepancy detected');
    expect(card?.textContent).toContain('entry_hash_mismatch');
  });
});
