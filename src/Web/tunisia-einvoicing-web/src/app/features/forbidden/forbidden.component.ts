import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { RouterLink } from '@angular/router';
import { I18nService } from '../../core/i18n/i18n.service';

@Component({
  selector: 'app-forbidden',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [RouterLink],
  template: `
    <section class="forbidden-card" aria-labelledby="forbidden-title">
      <h1 id="forbidden-title">{{ i18n.messages().forbiddenTitle }}</h1>
      <p>{{ i18n.messages().forbiddenMessage }}</p>
      <a class="btn btn--primary" routerLink="/invoices">
        {{ i18n.messages().forbiddenBack }}
      </a>
    </section>
  `,
  styles: `
    .forbidden-card {
      max-width: 34rem;
      margin: 2rem auto;
      padding: 1.75rem;
      background: var(--surface);
      border: 1px solid var(--border);
      border-radius: var(--radius);
    }

    h1 {
      margin-top: 0;
      font-size: 1.25rem;
    }

    p {
      color: var(--muted);
      margin-bottom: 1.25rem;
    }
  `,
})
export class ForbiddenComponent {
  protected readonly i18n = inject(I18nService);
}
