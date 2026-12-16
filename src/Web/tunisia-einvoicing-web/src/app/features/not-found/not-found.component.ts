import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { RouterLink } from '@angular/router';
import { AuthService } from '../../core/auth/auth.service';
import { I18nService } from '../../core/i18n/i18n.service';
import { MockBannerComponent } from '../../layout/shell/mock-banner.component';

@Component({
  selector: 'app-not-found',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [RouterLink, MockBannerComponent],
  template: `
    <div class="not-found-shell">
      <app-mock-banner />
      <main class="not-found-card" aria-labelledby="not-found-title">
        <h1 id="not-found-title">{{ i18n.messages().notFoundTitle }}</h1>
        <p class="muted">{{ i18n.messages().notFoundMessage }}</p>
        @if (auth.isAuthenticated()) {
          <a class="btn btn--primary" routerLink="/invoices">
            {{ i18n.messages().notFoundBackInvoices }}
          </a>
        } @else {
          <a class="btn btn--primary" routerLink="/login">
            {{ i18n.messages().notFoundBackLogin }}
          </a>
        }
      </main>
    </div>
  `,
  styles: `
    .not-found-shell { min-height: 100vh; display: flex; flex-direction: column; }
    .not-found-card { max-width: 34rem; margin: 3rem auto; padding: 1.75rem; background: var(--surface); border: 1px solid var(--border); border-radius: var(--radius); }
    h1 { margin-top: 0; font-size: 1.25rem; }
  `,
})
export class NotFoundComponent {
  protected readonly auth = inject(AuthService);
  protected readonly i18n = inject(I18nService);
}
