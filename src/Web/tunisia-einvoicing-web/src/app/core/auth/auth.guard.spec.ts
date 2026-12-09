import { TestBed } from '@angular/core/testing';
import {
  ActivatedRouteSnapshot,
  provideRouter,
  Router,
  RouterStateSnapshot,
  UrlTree,
} from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { authGuard, guestGuard } from './auth.guard';
import { AuthService } from './auth.service';
import { roleGuard } from './role.guard';

describe('Route guards (authGuard, guestGuard, roleGuard)', () => {
  let router: Router;
  let ensureValidSpy: ReturnType<typeof vi.spyOn>;
  let hasAnyRoleSpy: ReturnType<typeof vi.spyOn>;

  const dummyRoute = {} as ActivatedRouteSnapshot;

  function makeState(url: string): RouterStateSnapshot {
    return { url } as RouterStateSnapshot;
  }

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting()],
    });

    router = TestBed.inject(Router);
    const authService = TestBed.inject(AuthService);
    ensureValidSpy = vi.spyOn(authService, 'ensureValidSession');
    hasAnyRoleSpy = vi.spyOn(authService, 'hasAnyRole');
  });

  it('authGuard redirects unauthenticated users to /login with safe returnUrl', () => {
    ensureValidSpy.mockReturnValue(false);

    const result = TestBed.runInInjectionContext(() =>
      authGuard(dummyRoute, makeState('/invoices?status=Registered')),
    );

    expect(result instanceof UrlTree).toBe(true);
    expect(router.serializeUrl(result as UrlTree)).toBe(
      '/login?returnUrl=%2Finvoices%3Fstatus%3DRegistered',
    );
  });

  it('authGuard rejects unsafe protocol-relative returnUrl and defaults to /invoices', () => {
    ensureValidSpy.mockReturnValue(false);

    const result = TestBed.runInInjectionContext(() =>
      authGuard(dummyRoute, makeState('//evil.example/steal')),
    );

    expect(router.serializeUrl(result as UrlTree)).toBe('/login?returnUrl=%2Finvoices');
  });

  it('authGuard allows authenticated sessions', () => {
    ensureValidSpy.mockReturnValue(true);

    const result = TestBed.runInInjectionContext(() => authGuard(dummyRoute, makeState('/invoices')));
    expect(result).toBe(true);
  });

  it('roleGuard redirects unauthenticated callers to /login and wrong roles to /forbidden', () => {
    const adminOnly = roleGuard(['Admin']);

    ensureValidSpy.mockReturnValue(false);
    const unauthResult = TestBed.runInInjectionContext(() =>
      adminOnly(dummyRoute, makeState('/admin')),
    );
    expect(router.serializeUrl(unauthResult as UrlTree)).toBe('/login?returnUrl=%2Fadmin');

    ensureValidSpy.mockReturnValue(true);
    hasAnyRoleSpy.mockReturnValue(false);
    const wrongRoleResult = TestBed.runInInjectionContext(() =>
      adminOnly(dummyRoute, makeState('/admin')),
    );
    expect(router.serializeUrl(wrongRoleResult as UrlTree)).toBe('/forbidden');

    hasAnyRoleSpy.mockReturnValue(true);
    const okResult = TestBed.runInInjectionContext(() =>
      adminOnly(dummyRoute, makeState('/admin')),
    );
    expect(okResult).toBe(true);
  });

  it('guestGuard redirects already authenticated sessions to /invoices', () => {
    ensureValidSpy.mockReturnValue(false);
    expect(
      TestBed.runInInjectionContext(() => guestGuard(dummyRoute, makeState('/login'))),
    ).toBe(true);

    ensureValidSpy.mockReturnValue(true);
    const tree = TestBed.runInInjectionContext(() =>
      guestGuard(dummyRoute, makeState('/login')),
    );
    expect(router.serializeUrl(tree as UrlTree)).toBe('/invoices');
  });
});
