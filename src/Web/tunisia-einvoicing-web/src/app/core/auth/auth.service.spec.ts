import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { AuthService } from './auth.service';
import { AUTH_NOW_MS } from './auth.tokens';

function makeFakeJwt(payload: Record<string, unknown>): string {
  const encode = (obj: Record<string, unknown>): string =>
    btoa(JSON.stringify(obj)).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
  return `${encode({ alg: 'RS256', typ: 'JWT' })}.${encode(payload)}.signature`;
}

describe('AuthService', () => {
  let service: AuthService;
  let httpMock: HttpTestingController;
  let nowMs: number;

  beforeEach(() => {
    nowMs = 1_700_000_000_000;
    localStorage.clear();
    sessionStorage.clear();

    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: AUTH_NOW_MS, useValue: () => nowMs },
      ],
    });

    service = TestBed.inject(AuthService);
    httpMock = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    httpMock.verify();
    localStorage.clear();
    sessionStorage.clear();
  });

  it('stores JWT strictly in memory (never in WebStorage) and normalizes numeric roles', () => {
    const expSeconds = Math.floor((nowMs + 3_600_000) / 1000);
    const token = makeFakeJwt({ sub: 'u1', role: 'Admin', exp: expSeconds });

    let receivedRole = '';
    service.login(' admin@tenant.tn ', 'Pass#2026!').subscribe((session) => {
      receivedRole = session.user.role;
    });

    const req = httpMock.expectOne('/api/v1/auth/login');
    expect(req.request.method).toBe('POST');
    expect(req.request.body).toEqual({ email: 'admin@tenant.tn', password: 'Pass#2026!' });

    req.flush({
      accessToken: token,
      tokenType: 'Bearer',
      expiresIn: 3600,
      user: {
        id: '11111111-1111-1111-1111-111111111111',
        tenantId: '22222222-2222-2222-2222-222222222222',
        email: 'admin@tenant.tn',
        role: 1,
        isActive: true,
        createdAt: '2026-12-09T00:00:00Z',
      },
    });

    expect(receivedRole).toBe('Admin');
    expect(service.isAuthenticated()).toBe(true);
    expect(service.getValidToken()).toBe(token);
    expect(service.hasAnyRole(['Admin'])).toBe(true);
    expect(service.hasAnyRole(['Auditor'])).toBe(false);
    expect(localStorage.length).toBe(0);
    expect(sessionStorage.length).toBe(0);
  });

  it('maps Accountant (2) and Auditor (3) enum codes and expires automatically after exp', () => {
    const expSeconds = Math.floor((nowMs + 60_000) / 1000);
    const token = makeFakeJwt({ sub: 'u3', role: 'Auditor', exp: expSeconds });

    service.login('auditor@tenant.tn', 'Pass#2026!').subscribe();
    httpMock.expectOne('/api/v1/auth/login').flush({
      accessToken: token,
      tokenType: 'Bearer',
      expiresIn: 60,
      user: {
        id: '33333333-3333-3333-3333-333333333333',
        tenantId: '22222222-2222-2222-2222-222222222222',
        email: 'auditor@tenant.tn',
        role: 3,
        isActive: true,
        createdAt: '2026-12-09T00:00:00Z',
      },
    });

    expect(service.currentUser()?.role).toBe('Auditor');
    expect(service.hasAnyRole(['Admin', 'Auditor'])).toBe(true);
    expect(service.getValidToken()).toBe(token);

    // Advance clock past expiration
    nowMs = expSeconds * 1000 + 1;

    expect(service.getValidToken()).toBeNull();
    expect(service.isAuthenticated()).toBe(false);
    expect(service.session()).toBeNull();
    expect(service.hasAnyRole(['Auditor'])).toBe(false);
  });

  it('uses expiresIn fallback when token has no numeric exp claim and clears cleanly on logout', () => {
    service.login('acct@tenant.tn', 'Pass#2026!').subscribe();
    httpMock.expectOne('/api/v1/auth/login').flush({
      accessToken: 'opaque-non-jwt-test-token',
      tokenType: 'Bearer',
      expiresIn: 120,
      user: {
        id: '44444444-4444-4444-4444-444444444444',
        tenantId: '22222222-2222-2222-2222-222222222222',
        email: 'acct@tenant.tn',
        role: 2,
        isActive: true,
        createdAt: '2026-12-09T00:00:00Z',
      },
    });

    expect(service.currentUser()?.role).toBe('Accountant');
    expect(service.getValidToken()).toBe('opaque-non-jwt-test-token');

    service.logout();
    expect(service.isAuthenticated()).toBe(false);
    expect(service.getValidToken()).toBeNull();
  });

  it('accepts canonical string user.role ("Admin"/"Accountant"/"Auditor") from LoginResponse', () => {
    const expSeconds = Math.floor((nowMs + 3_600_000) / 1000);
    const roles: readonly ('Admin' | 'Accountant' | 'Auditor')[] = ['Admin', 'Accountant', 'Auditor'];

    for (const role of roles) {
      const token = makeFakeJwt({ sub: 'u-str', role, exp: expSeconds });
      service.login(`${role.toLowerCase()}@tenant.tn`, 'Pass#2026!').subscribe();
      httpMock.expectOne('/api/v1/auth/login').flush({
        accessToken: token,
        tokenType: 'Bearer',
        expiresIn: 3600,
        user: {
          id: '11111111-1111-1111-1111-111111111111',
          tenantId: '22222222-2222-2222-2222-222222222222',
          email: `${role.toLowerCase()}@tenant.tn`,
          role,
          isActive: true,
          createdAt: '2026-12-09T00:00:00Z',
        },
      });

      expect(service.currentUser()?.role).toBe(role);
    }
  });
});
