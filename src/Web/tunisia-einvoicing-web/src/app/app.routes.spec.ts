import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter, Router } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { UserRoleName } from './api/api.models';
import { routes } from './app.routes';
import { AuthService } from './core/auth/auth.service';
import { I18nService } from './core/i18n/i18n.service';

describe('Application routes and role permissions', () => {
  let router: Router;
  let ensureValidSpy: ReturnType<typeof vi.spyOn>;
  let hasAnyRoleSpy: ReturnType<typeof vi.spyOn>;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideRouter(routes), provideHttpClient(), provideHttpClientTesting()],
    });

    router = TestBed.inject(Router);
    TestBed.inject(I18nService).setLocale('en');
    const authService = TestBed.inject(AuthService);
    ensureValidSpy = vi.spyOn(authService, 'ensureValidSession');
    hasAnyRoleSpy = vi.spyOn(authService, 'hasAnyRole');
  });

  it('routes Accountant away from /audit to /forbidden while allowing Admin and Auditor', async () => {
    ensureValidSpy.mockReturnValue(true);

    // Accountant -> /forbidden
    hasAnyRoleSpy.mockImplementation((allowed: readonly UserRoleName[]) => allowed.includes('Accountant'));
    await router.navigateByUrl('/audit');
    expect(router.url).toBe('/forbidden');

    // Auditor -> /audit allowed
    hasAnyRoleSpy.mockImplementation((allowed: readonly UserRoleName[]) => allowed.includes('Auditor'));
    await router.navigateByUrl('/audit');
    expect(router.url).toBe('/audit');

    // Admin -> /audit allowed
    hasAnyRoleSpy.mockImplementation((allowed: readonly UserRoleName[]) => allowed.includes('Admin'));
    await router.navigateByUrl('/audit');
    expect(router.url).toBe('/audit');
  });

  it('redirects Auditor away from /invoices/new to /forbidden and renders 404 Not Found with MOCK banner', async () => {
    ensureValidSpy.mockReturnValue(true);
    hasAnyRoleSpy.mockImplementation((allowed: readonly UserRoleName[]) => allowed.includes('Auditor'));

    await router.navigateByUrl('/invoices/new');
    expect(router.url).toBe('/forbidden');

    const harness = await RouterTestingHarness.create('/this-route-does-not-exist');
    expect(harness.routeNativeElement?.textContent).toContain('Page not found (404)');
    expect(harness.routeNativeElement?.textContent).toContain('MOCK TTN environment – not the real El Fatoora / TTN');
  });
});
