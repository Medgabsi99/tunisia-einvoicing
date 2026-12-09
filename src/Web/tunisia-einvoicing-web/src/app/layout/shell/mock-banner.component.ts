import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { I18nService } from '../../core/i18n/i18n.service';

@Component({
  selector: 'app-mock-banner',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <div
      class="mock-banner"
      role="region"
      [attr.aria-label]="i18n.messages().mockBannerExact"
    >
      <span class="mock-banner__badge">MOCK</span>
      <span class="mock-banner__text">{{ i18n.messages().mockBannerExact }}</span>
      @if (i18n.locale() === 'fr') {
        <span class="mock-banner__sub">— {{ i18n.messages().mockBannerFrNote }}</span>
      }
    </div>
  `,
  styles: `
    .mock-banner {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      justify-content: center;
      gap: 0.5rem;
      padding: 0.5rem 1rem;
      background: var(--mock-bg);
      border-bottom: 2px solid var(--mock-border);
      color: var(--mock-ink);
      font-size: 0.85rem;
      font-weight: 700;
      text-align: center;
    }

    .mock-banner__badge {
      display: inline-block;
      padding: 0.1rem 0.45rem;
      border-radius: 4px;
      background: var(--mock-border);
      color: #ffffff;
      font-size: 0.72rem;
      letter-spacing: 0.06em;
    }

    .mock-banner__sub {
      font-weight: 500;
    }
  `,
})
export class MockBannerComponent {
  protected readonly i18n = inject(I18nService);
}
