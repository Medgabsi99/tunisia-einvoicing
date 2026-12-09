import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { InvoiceStatus, isKnownInvoiceStatus } from '../../api/api.models';
import { I18nService } from '../../core/i18n/i18n.service';

@Component({
  selector: 'app-status-badge',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <span [class]="badgeClass()">
      {{ label() }}
    </span>
  `,
  styles: `
    .badge {
      display: inline-flex;
      align-items: center;
      padding: 0.18rem 0.6rem;
      border-radius: 999px;
      border: 1px solid transparent;
      font-size: 0.78rem;
      font-weight: 700;
      letter-spacing: 0.01em;
      white-space: nowrap;
    }

    .badge--draft {
      background: #f1f5f9;
      border-color: #cbd5e1;
      color: #334155;
    }

    .badge--issued {
      background: #eff6ff;
      border-color: #93c5fd;
      color: #1d4ed8;
    }

    .badge--signed {
      background: #eef2ff;
      border-color: #a5b4fc;
      color: #3730a3;
    }

    .badge--submitted {
      background: #fefce8;
      border-color: #fde047;
      color: #854d0e;
    }

    .badge--registered {
      background: #ecfdf5;
      border-color: #6ee7b7;
      color: #065f46;
    }

    .badge--rejected {
      background: #fef2f2;
      border-color: #fca5a5;
      color: #991b1b;
    }

    .badge--unknown {
      background: #f3f4f6;
      border-color: #d1d5db;
      color: #374151;
    }
  `,
})
export class StatusBadgeComponent {
  readonly status = input.required<InvoiceStatus | string>();
  private readonly i18n = inject(I18nService);

  protected readonly label = computed(() => this.i18n.statusLabel(this.status()));
  protected readonly badgeClass = computed(() => {
    const value = this.status();
    if (isKnownInvoiceStatus(value)) {
      return `badge badge--${value.toLowerCase()}`;
    }
    return 'badge badge--unknown';
  });
}
