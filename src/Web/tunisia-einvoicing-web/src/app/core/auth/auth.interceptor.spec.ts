import { HttpClient, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Router } from '@angular/router';
import { authErrorInterceptor, authInterceptor } from './auth.interceptor';
import { AuthService } from './auth.service';
import { APP_ORIGIN, isLoginRequest, isSameOriginApiUrl } from './auth.tokens';

describe('authInterceptor and authErrorInterceptor', () => {
  let http: HttpClient;
  let httpMock: HttpTestingController;
  let getValidTokenSpy: ReturnType<typeof vi.spyOn>;
  let clearSessionSpy: ReturnType<typeof vi.spyOn>;
  let navigateSpy: ReturnType<typeof vi.fn>;
  let currentUrl: string;

  beforeEach(() => {
    currentUrl = '/invoices?page=2';
    navigateSpy = vi.fn().mockResolvedValue(true);

    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([authInterceptor, authErrorInterceptor])),
        provideHttpClientTesting(),
        { provide: APP_ORIGIN, useValue: 'http://localhost:4200' },
        {
          provide: Router,
          useValue: {
            get url(): string {
              return currentUrl;
            },
            navigate: navigateSpy,
          },
        },
      ],
    });

    const authService = TestBed.inject(AuthService);
    getValidTokenSpy = vi.spyOn(authService, 'getValidToken').mockReturnValue('secret-jwt-token');
    clearSessionSpy = vi.spyOn(authService, 'clearSession');

    http = TestBed.inject(HttpClient);
    httpMock = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    httpMock.verify();
  });

  it('attaches Bearer token to same-origin relative and absolute /api requests', () => {
    http.get('/api/v1/invoices?page=1').subscribe();
    const relReq = httpMock.expectOne('/api/v1/invoices?page=1');
    expect(relReq.request.headers.get('Authorization')).toBe('Bearer secret-jwt-token');
    relReq.flush({});

    http.get('http://localhost:4200/api/v1/auth/me').subscribe();
    const absReq = httpMock.expectOne('http://localhost:4200/api/v1/auth/me');
    expect(absReq.request.headers.get('Authorization')).toBe('Bearer secret-jwt-token');
    absReq.flush({});
  });

  it('does NOT attach Bearer token to cross-origin, protocol-relative, backslash-smuggled, login, or non-api URLs', () => {
    const forbiddenUrls = [
      'https://evil.example/api/v1/invoices',
      'http://localhost:8080/api/v1/invoices',
      'https://localhost:4200/api/v1/invoices',
      '//evil.example/api/v1/invoices',
      'http://localhost:4200\\@evil.example/api/v1/invoices',
      '/api/../health/ready',
      '/health/ready',
      '/api/v1/auth/login',
    ];

    for (const url of forbiddenUrls) {
      http.get(url).subscribe();
      const req = httpMock.expectOne(url);
      expect(req.request.headers.has('Authorization'), `Token leaked to ${url}`).toBe(false);
      req.flush({});
    }
  });

  it('omits Authorization header when token is null/expired', () => {
    getValidTokenSpy.mockReturnValue(null);

    http.get('/api/v1/invoices').subscribe();
    const req = httpMock.expectOne('/api/v1/invoices');
    expect(req.request.headers.has('Authorization')).toBe(false);
    req.flush({});
  });

  it('clears session and redirects to /login with preserved returnUrl on protected 401', () => {
    let capturedStatus = 0;
    http.get('/api/v1/invoices').subscribe({
      error: (err: { status: number }) => {
        capturedStatus = err.status;
      },
    });

    const req = httpMock.expectOne('/api/v1/invoices');
    req.flush({ status: 401 }, { status: 401, statusText: 'Unauthorized' });

    expect(capturedStatus).toBe(401);
    expect(clearSessionSpy).toHaveBeenCalledOnce();
    expect(navigateSpy).toHaveBeenCalledWith(['/login'], {
      queryParams: { returnUrl: '/invoices?page=2' },
    });
  });

  it('sanitizes unsafe returnUrl and ignores 401 from /api/v1/auth/login or cross-origin URLs', () => {
    currentUrl = '//evil.example/phish';
    http.get('/api/v1/invoices').subscribe({ error: () => undefined });
    httpMock.expectOne('/api/v1/invoices').flush({}, { status: 401, statusText: 'Unauthorized' });

    expect(navigateSpy).toHaveBeenCalledWith(['/login'], {
      queryParams: { returnUrl: '/invoices' },
    });

    navigateSpy.mockClear();
    clearSessionSpy.mockClear();

    http.post('/api/v1/auth/login', {}).subscribe({ error: () => undefined });
    httpMock.expectOne('/api/v1/auth/login').flush({}, { status: 401, statusText: 'Unauthorized' });

    http.get('https://evil.example/api/v1/ping').subscribe({ error: () => undefined });
    httpMock.expectOne('https://evil.example/api/v1/ping').flush({}, { status: 401, statusText: 'Unauthorized' });

    expect(clearSessionSpy).not.toHaveBeenCalled();
    expect(navigateSpy).not.toHaveBeenCalled();
  });

  it('treats trailing-slash and query-string login URLs via isLoginRequest and does NOT clearSession or navigate on login 401 when a valid token exists', () => {
    const loginVariants = [
      '/api/v1/auth/login',
      '/api/v1/auth/login/',
      '/api/v1/auth/login?foo=bar',
      '/api/v1/auth/login/?next=/invoices',
      'http://localhost:4200/api/v1/auth/login/',
    ];

    for (const loginUrl of loginVariants) {
      expect(isLoginRequest(loginUrl, 'http://localhost:4200')).toBe(true);
      expect(isSameOriginApiUrl(loginUrl, 'http://localhost:4200')).toBe(false);

      navigateSpy.mockClear();
      clearSessionSpy.mockClear();

      let observedStatus = 0;
      http.post(loginUrl, {}).subscribe({
        error: (err: { status: number }) => {
          observedStatus = err.status;
        },
      });

      const req = httpMock.expectOne(loginUrl);
      expect(req.request.headers.has('Authorization')).toBe(false);
      req.flush({ status: 401, detail: 'Invalid email or password.' }, { status: 401, statusText: 'Unauthorized' });

      expect(observedStatus).toBe(401);
      expect(clearSessionSpy).not.toHaveBeenCalled();
      expect(navigateSpy).not.toHaveBeenCalled();
    }

    expect(isLoginRequest('https://evil.example/api/v1/auth/login', 'http://localhost:4200')).toBe(false);
    expect(isLoginRequest('//evil.example/api/v1/auth/login', 'http://localhost:4200')).toBe(false);
    expect(isLoginRequest('/api/v1/auth/me', 'http://localhost:4200')).toBe(false);
  });
});
