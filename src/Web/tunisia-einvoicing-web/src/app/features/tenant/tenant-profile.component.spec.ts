import { HttpHeaders, provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { UserRoleName } from '../../api/api.models';
import { AuthService } from '../../core/auth/auth.service';
import { I18nService } from '../../core/i18n/i18n.service';
import { TenantProfileComponent } from './tenant-profile.component';

describe('TenantProfileComponent', () => {
  let httpMock: HttpTestingController;
  let hasAnyRoleSpy: ReturnType<typeof vi.spyOn>;

  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [TenantProfileComponent],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();

    httpMock = TestBed.inject(HttpTestingController);
    TestBed.inject(I18nService).setLocale('en');
    hasAnyRoleSpy = vi.spyOn(TestBed.inject(AuthService), 'hasAnyRole');
  });

  afterEach(() => {
    httpMock.verify();
  });

  it('shows read-only profile without save controls for Accountant/Auditor', () => {
    hasAnyRoleSpy.mockReturnValue(false);

    const fixture = TestBed.createComponent(TenantProfileComponent);
    fixture.detectChanges();

    httpMock.expectOne('/api/v1/tenant/profile').flush({
      tenantId: 't-1',
      legalName: 'Societe Tunisie',
      matriculeFiscal: '1234567/A/A/M/000',
      address: 'Tunis',
      createdAt: '2026-12-01T00:00:00Z',
      updatedAt: '2026-12-01T00:00:00Z',
    });
    fixture.detectChanges();

    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('[data-testid="tenant-readonly-card"]')?.textContent).toContain('Societe Tunisie');
    expect(el.querySelector('[data-testid="tenant-save-btn"]')).toBeNull();
  });

  it('allows Admin update with If-Match and handles tenant.matricule_locked gracefully', () => {
    hasAnyRoleSpy.mockImplementation((roles: readonly UserRoleName[]) => roles.includes('Admin'));

    const fixture = TestBed.createComponent(TenantProfileComponent);
    fixture.detectChanges();

    httpMock.expectOne('/api/v1/tenant/profile').flush(
      {
        tenantId: 't-1',
        legalName: 'Societe Tunisie',
        matriculeFiscal: '1234567/A/A/M/000',
        address: 'Tunis',
        createdAt: '2026-12-01T00:00:00Z',
        updatedAt: '2026-12-01T00:00:00Z',
      },
      { headers: new HttpHeaders({ ETag: '"10"' }) },
    );
    fixture.detectChanges();

    const el = fixture.nativeElement as HTMLElement;
    const comp = fixture.componentInstance as unknown as {
      matriculeFiscal: { set(v: string): void };
      saveProfile(): void;
    };
    comp.matriculeFiscal.set('9999999/A/A/M/000');
    comp.saveProfile();
    fixture.detectChanges();

    const putReq = httpMock.expectOne('/api/v1/tenant/profile');
    expect(putReq.request.method).toBe('PUT');
    expect(putReq.request.headers.get('If-Match')).toBe('"10"');
    putReq.flush(
      { code: 'tenant.matricule_locked', detail: 'Locked after first invoice.' },
      { status: 409, statusText: 'Conflict' },
    );
    fixture.detectChanges();

    expect(el.querySelector('[data-testid="tenant-error-alert"]')?.textContent).toContain(
      'Matricule Fiscal is locked',
    );
    const mfInput = el.querySelector('#tenantMf') as HTMLInputElement;
    expect(mfInput.disabled).toBe(true);
  });
});
