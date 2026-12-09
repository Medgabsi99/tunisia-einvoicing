import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter, Router } from '@angular/router';
import { AuthSession, AuthService } from '../../core/auth/auth.service';
import { I18nService } from '../../core/i18n/i18n.service';
import { AppShellComponent } from './app-shell.component';

describe('AppShellComponent', () => {
  const sessionSig = signal<AuthSession | null>({
    accessToken: 'jwt',
    expiresAtMs: Date.now() + 60_000,
    user: {
      id: '11111111-1111-1111-1111-111111111111',
      tenantId: '22222222-2222-2222-2222-222222222222',
      email: 'auditor@tenant.tn',
      role: 'Auditor',
    },
  });

  let logoutSpy: ReturnType<typeof vi.fn>;
  let navigateSpy: ReturnType<typeof vi.spyOn>;

  beforeEach(async () => {
    logoutSpy = vi.fn(() => sessionSig.set(null));

    await TestBed.configureTestingModule({
      imports: [AppShellComponent],
      providers: [
        provideRouter([]),
        provideHttpClient(),
        provideHttpClientTesting(),
        {
          provide: AuthService,
          useValue: {
            currentUser: () => sessionSig()?.user ?? null,
            logout: logoutSpy,
          },
        },
      ],
    }).compileComponents();

    const router = TestBed.inject(Router);
    navigateSpy = vi.spyOn(router, 'navigate').mockResolvedValue(true);
  });

  it('renders the permanent MOCK TTN banner, user badge, FR/EN toggle, and logout flow', () => {
    const fixture = TestBed.createComponent(AppShellComponent);
    const i18n = TestBed.inject(I18nService);
    i18n.setLocale('en');
    fixture.detectChanges();

    const el = fixture.nativeElement as HTMLElement;
    expect(el.textContent).toContain('MOCK TTN environment – not the real El Fatoora / TTN');
    expect(el.textContent).toContain('auditor@tenant.tn');
    expect(el.textContent).toContain('Auditor');

    const frButton = Array.from(el.querySelectorAll('button')).find(
      (b) => b.textContent?.trim() === 'FR',
    );
    frButton?.click();
    fixture.detectChanges();
    expect(el.textContent).toContain('MOCK TTN environment – not the real El Fatoora / TTN');
    expect(el.textContent).toContain('Auditeur');

    const logoutBtn = Array.from(el.querySelectorAll('button')).find((b) =>
      b.textContent?.includes('Déconnexion'),
    );
    logoutBtn?.click();
    expect(logoutSpy).toHaveBeenCalledOnce();
    expect(navigateSpy).toHaveBeenCalledWith(['/login']);
  });
});
