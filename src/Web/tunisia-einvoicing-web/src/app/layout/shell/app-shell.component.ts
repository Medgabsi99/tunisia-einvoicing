import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { Router, RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { AuthService } from '../../core/auth/auth.service';
import { I18nService } from '../../core/i18n/i18n.service';
import { MockBannerComponent } from './mock-banner.component';

@Component({
  selector: 'app-shell',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [RouterOutlet, RouterLink, RouterLinkActive, MockBannerComponent],
  template: `
    <div class="shell">
      <a class="skip-link" href="#main-content">{{ i18n.messages().skipToContent }}</a>
      <app-mock-banner />

      <header class="shell__header">
        <div class="shell__brand-group">
          <a routerLink="/invoices" class="shell__brand">
            {{ i18n.messages().appTitle }}
          </a>
          <nav class="shell__nav" aria-label="Navigation">
            <a
              routerLink="/invoices"
              routerLinkActive="shell__nav-link--active"
              class="shell__nav-link"
            >
              {{ i18n.messages().navInvoices }}
            </a>
            <a
              routerLink="/tenant-profile"
              routerLinkActive="shell__nav-link--active"
              class="shell__nav-link"
            >
              {{ i18n.messages().navTenantProfile }}
            </a>
            @if (canReadAudit()) {
              <a
                routerLink="/audit"
                routerLinkActive="shell__nav-link--active"
                class="shell__nav-link"
                data-testid="nav-audit-link"
              >
                {{ i18n.messages().navAudit }}
              </a>
            }
          </nav>
        </div>

        <div class="shell__controls">
          <div
            class="lang-switch"
            role="group"
            [attr.aria-label]="i18n.messages().languageToggleLabel"
          >
            <button
              type="button"
              class="lang-switch__btn"
              [class.lang-switch__btn--active]="i18n.locale() === 'fr'"
              [attr.aria-pressed]="i18n.locale() === 'fr'"
              (click)="i18n.setLocale('fr')"
            >
              {{ i18n.messages().languageFr }}
            </button>
            <button
              type="button"
              class="lang-switch__btn"
              [class.lang-switch__btn--active]="i18n.locale() === 'en'"
              [attr.aria-pressed]="i18n.locale() === 'en'"
              (click)="i18n.setLocale('en')"
            >
              {{ i18n.messages().languageEn }}
            </button>
          </div>

          @if (auth.currentUser(); as user) {
            <div class="shell__user">
              <span class="shell__email">{{ user.email }}</span>
              <span class="shell__role" [attr.aria-label]="i18n.messages().roleLabel">
                {{ i18n.roleLabel(user.role) }}
              </span>
            </div>
          }

          <button type="button" class="btn" (click)="onLogout()">
            {{ i18n.messages().navLogout }}
          </button>
        </div>
      </header>

      <main id="main-content" class="shell__main" tabindex="-1">
        <router-outlet />
      </main>
    </div>
  `,
  styles: `
    .shell {
      min-height: 100vh;
      display: flex;
      flex-direction: column;
    }

    .skip-link {
      position: absolute;
      left: -9999px;
      top: 0;
      z-index: 100;
      padding: 0.5rem 1rem;
      background: var(--primary);
      color: var(--primary-contrast);
      font-weight: 600;

      &:focus {
        left: 0.75rem;
        top: 0.75rem;
      }
    }

    .shell__header {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      justify-content: space-between;
      gap: 1rem;
      padding: 0.85rem 1.5rem;
      background: var(--surface);
      border-bottom: 1px solid var(--border);
    }

    .shell__brand-group {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: 1.5rem;
    }

    .shell__brand {
      font-size: 1.05rem;
      font-weight: 700;
      color: var(--ink);
      text-decoration: none;
    }

    .shell__nav {
      display: flex;
      align-items: center;
      gap: 0.75rem;
    }

    .shell__nav-link {
      padding: 0.35rem 0.7rem;
      border-radius: 6px;
      font-size: 0.9rem;
      font-weight: 600;
      color: var(--muted);
      text-decoration: none;

      &--active {
        background: #e6eff8;
        color: var(--primary);
      }
    }

    .shell__controls {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: 0.85rem;
    }

    .shell__user {
      display: flex;
      align-items: center;
      gap: 0.5rem;
      font-size: 0.85rem;
    }

    .shell__email {
      color: var(--muted);
      max-width: 14rem;
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }

    .shell__role {
      padding: 0.15rem 0.5rem;
      border-radius: 999px;
      background: #e2e8f0;
      color: #1e293b;
      font-size: 0.75rem;
      font-weight: 700;
    }

    .lang-switch {
      display: inline-flex;
      border: 1px solid var(--border);
      border-radius: 6px;
      overflow: hidden;
    }

    .lang-switch__btn {
      border: 0;
      background: var(--surface);
      color: var(--muted);
      padding: 0.3rem 0.6rem;
      font-size: 0.8rem;
      font-weight: 700;
      cursor: pointer;

      &--active {
        background: var(--primary);
        color: var(--primary-contrast);
      }
    }

    .shell__main {
      flex: 1;
      width: 100%;
      max-width: 1280px;
      margin: 0 auto;
      padding: 1.5rem;
    }

    @media (max-width: 640px) {
      .shell__header,
      .shell__main {
        padding: 1rem;
      }
    }
  `,
})
export class AppShellComponent {
  protected readonly auth = inject(AuthService);
  protected readonly i18n = inject(I18nService);
  protected readonly canReadAudit = computed(() => {
    const role = this.auth.currentUser()?.role;
    return role === 'Admin' || role === 'Auditor';
  });
  private readonly router = inject(Router);

  onLogout(): void {
    this.auth.logout();
    void this.router.navigate(['/login']);
  }
}
