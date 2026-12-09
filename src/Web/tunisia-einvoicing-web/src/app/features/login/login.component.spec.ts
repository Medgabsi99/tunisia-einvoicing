import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, provideRouter, Router } from '@angular/router';
import { I18nService } from '../../core/i18n/i18n.service';
import { LoginComponent } from './login.component';

describe('LoginComponent', () => {
  let httpMock: HttpTestingController;
  let router: Router;
  let returnUrlParam: string | null;

  beforeEach(async () => {
    returnUrlParam = '/invoices?page=3';

    await TestBed.configureTestingModule({
      imports: [LoginComponent],
      providers: [
        provideRouter([]),
        provideHttpClient(),
        provideHttpClientTesting(),
        {
          provide: ActivatedRoute,
          useValue: {
            snapshot: {
              queryParamMap: {
                get: (key: string) => (key === 'returnUrl' ? returnUrlParam : null),
              },
            },
          },
        },
      ],
    }).compileComponents();

    httpMock = TestBed.inject(HttpTestingController);
    router = TestBed.inject(Router);
    TestBed.inject(I18nService).setLocale('en');
  });

  afterEach(() => {
    httpMock.verify();
  });

  it('displays permanent MOCK banner and client validation errors when submitted empty', () => {
    const fixture = TestBed.createComponent(LoginComponent);
    fixture.detectChanges();

    const el = fixture.nativeElement as HTMLElement;
    expect(el.textContent).toContain('MOCK TTN environment – not the real El Fatoora / TTN');

    const form = el.querySelector('form')!;
    form.dispatchEvent(new Event('submit'));
    fixture.detectChanges();

    expect(el.textContent).toContain('Email address is required.');
    expect(el.textContent).toContain('Password is required.');
    httpMock.expectNone('/api/v1/auth/login');
  });

  it('submits credentials and redirects to sanitized returnUrl on 200', () => {
    const navByUrlSpy = vi.spyOn(router, 'navigateByUrl').mockResolvedValue(true);
    const fixture = TestBed.createComponent(LoginComponent);
    fixture.detectChanges();

    const component = fixture.componentInstance as unknown as {
      form: { setValue: (v: { email: string; password: string }) => void };
      onSubmit: () => void;
    };
    component.form.setValue({ email: 'admin@tenant.tn', password: 'Strong#Password2026!' });
    component.onSubmit();
    fixture.detectChanges();

    const req = httpMock.expectOne('/api/v1/auth/login');
    req.flush({
      accessToken: 'jwt-ok',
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

    expect(navByUrlSpy).toHaveBeenCalledWith('/invoices?page=3');
  });

  it('maps 401 ProblemDetails into safe text without rendering raw server markup', () => {
    const fixture = TestBed.createComponent(LoginComponent);
    fixture.detectChanges();

    const component = fixture.componentInstance as unknown as {
      form: { setValue: (v: { email: string; password: string }) => void };
      onSubmit: () => void;
    };
    component.form.setValue({ email: 'admin@tenant.tn', password: 'wrong' });
    component.onSubmit();

    const req = httpMock.expectOne('/api/v1/auth/login');
    req.flush(
      { status: 401, detail: '<img src=x onerror=alert(1)>' },
      { status: 401, statusText: 'Unauthorized' },
    );
    fixture.detectChanges();

    const el = fixture.nativeElement as HTMLElement;
    const alert = el.querySelector('[role="alert"]');
    expect(alert?.textContent).toContain('Invalid credentials or account temporarily locked.');
    expect(alert?.querySelector('img')).toBeNull();
    expect(alert?.textContent).not.toContain('<img');
  });
});
