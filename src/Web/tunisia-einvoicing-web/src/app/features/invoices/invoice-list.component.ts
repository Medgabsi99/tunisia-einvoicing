import { ChangeDetectionStrategy, Component, computed, inject, OnInit, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { finalize } from 'rxjs';
import { InvoiceKind, InvoiceStatus, InvoiceSummaryDto } from '../../api/api.models';
import { AuthService } from '../../core/auth/auth.service';
import { ApiErrorMapper } from '../../core/errors/api-error-mapper';
import { MappedUiError } from '../../core/errors/problem-details';
import { formatTnd } from '../../core/i18n/formatters';
import { I18nService } from '../../core/i18n/i18n.service';
import { DEFAULT_PAGE_SIZE, InvoiceApiService } from './invoice-api.service';
import { StatusBadgeComponent } from './status-badge.component';

const INVOICE_STATUS_OPTIONS: readonly InvoiceStatus[] = [
  'Draft',
  'Issued',
  'Signed',
  'Submitted',
  'Registered',
  'Rejected',
];

const PAGE_SIZE_OPTIONS: readonly number[] = [10, 20, 50, 100];

@Component({
  selector: 'app-invoice-list',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [FormsModule, RouterLink, StatusBadgeComponent],
  template: `
    <section class="invoices" [attr.aria-busy]="loading()">
      <div class="invoices__header">
        <div>
          <h1 class="invoices__title">{{ i18n.messages().invoicesTitle }}</h1>
          <p class="invoices__subtitle">{{ i18n.messages().invoicesSubtitle }}</p>
        </div>
        @if (canWrite()) {
          <a routerLink="/invoices/new" class="btn btn--primary" data-testid="create-draft-link">
            {{ i18n.messages().invoicesCreateDraft }}
          </a>
        }
      </div>

      <form class="filters" (ngSubmit)="applyFilters()">
        <div class="filters__field">
          <label for="filter-status">{{ i18n.messages().filterStatusLabel }}</label>
          <select
            id="filter-status"
            name="status"
            [ngModel]="statusFilter()"
            (ngModelChange)="statusFilter.set($event)"
          >
            <option value="">{{ i18n.messages().filterAllOption }}</option>
            @for (st of statusOptions; track st) {
              <option [value]="st">{{ i18n.statusLabel(st) }}</option>
            }
          </select>
        </div>

        <div class="filters__field">
          <label for="filter-kind">{{ i18n.messages().filterKindLabel }}</label>
          <select
            id="filter-kind"
            name="kind"
            [ngModel]="kindFilter()"
            (ngModelChange)="kindFilter.set($event)"
          >
            <option value="">{{ i18n.messages().filterAllOption }}</option>
            <option value="Invoice">{{ i18n.messages().kindInvoice }}</option>
            <option value="CreditNote">{{ i18n.messages().kindCreditNote }}</option>
          </select>
        </div>

        <div class="filters__field filters__field--grow">
          <label for="filter-customer">{{ i18n.messages().filterCustomerLabel }}</label>
          <input
            id="filter-customer"
            name="customerName"
            type="search"
            maxlength="200"
            [placeholder]="i18n.messages().filterCustomerPlaceholder"
            [ngModel]="customerFilter()"
            (ngModelChange)="customerFilter.set($event)"
          />
        </div>

        <div class="filters__field">
          <label for="page-size">{{ i18n.messages().pageSizeLabel }}</label>
          <select
            id="page-size"
            name="pageSize"
            [ngModel]="pageSize()"
            (ngModelChange)="onPageSizeChange($event)"
          >
            @for (size of pageSizeOptions; track size) {
              <option [ngValue]="size">{{ size }}</option>
            }
          </select>
        </div>

        <div class="filters__actions">
          <button type="submit" class="btn btn--primary" [disabled]="loading()">
            {{ i18n.messages().filterApply }}
          </button>
          <button type="button" class="btn" [disabled]="loading()" (click)="resetFilters()">
            {{ i18n.messages().filterReset }}
          </button>
        </div>
      </form>

      @if (error(); as err) {
        <div class="alert alert--error state-box" role="alert">
          <p class="state-box__text">{{ err.message }}</p>
          <button type="button" class="btn" (click)="reload()">
            {{ i18n.messages().stateRetry }}
          </button>
        </div>
      } @else if (loading()) {
        <div class="state-card" role="status" aria-live="polite">
          {{ i18n.messages().stateLoading }}
        </div>
      } @else if (invoices().length === 0) {
        <div class="state-card" role="status">
          {{ i18n.messages().stateEmpty }}
        </div>
      } @else {
        <div
          class="table-wrapper"
          tabindex="0"
          role="region"
          [attr.aria-label]="i18n.messages().tableCaption"
        >
          <table class="invoice-table">
            <caption class="sr-only">{{ i18n.messages().tableCaption }}</caption>
            <thead>
              <tr>
                <th scope="col" class="col-num">{{ i18n.messages().colNumber }}</th>
                <th scope="col">{{ i18n.messages().colKind }}</th>
                <th scope="col">{{ i18n.messages().colStatus }}</th>
                <th scope="col" class="num">{{ i18n.messages().colIssueDate }}</th>
                <th scope="col">{{ i18n.messages().colCustomer }}</th>
                <th scope="col" class="num">{{ i18n.messages().colExclTax }}</th>
                <th scope="col" class="num">{{ i18n.messages().colVat }}</th>
                <th scope="col" class="num">{{ i18n.messages().colTotalTtc }}</th>
                <th scope="col" class="col-ref">{{ i18n.messages().colTtnRef }}</th>
                <th scope="col" class="col-actions">{{ i18n.messages().colActions }}</th>
              </tr>
            </thead>
            <tbody>
              @for (inv of invoices(); track inv.id) {
                <tr>
                  <td class="col-num">
                    <a [routerLink]="['/invoices', inv.id]" class="doc-link">
                      @if (inv.number) {
                        <span class="mono">{{ inv.number }}</span>
                      } @else {
                        <span>{{ i18n.messages().draftUnnumbered }}</span>
                      }
                    </a>
                    @if (inv.originalInvoiceNumber) {
                      <div class="subline mono">↳ {{ inv.originalInvoiceNumber }}</div>
                    }
                  </td>
                  <td>{{ formatKind(inv.kind) }}</td>
                  <td>
                    <app-status-badge [status]="inv.status" />
                  </td>
                  <td class="num">{{ inv.issueDate }}</td>
                  <td>
                    <div>{{ inv.customer.name }}</div>
                    @if (inv.customer.matriculeFiscal) {
                      <div class="subline mono">{{ inv.customer.matriculeFiscal }}</div>
                    }
                  </td>
                  <td class="num">{{ formatMoney(inv.totals?.totalExclTax) }}</td>
                  <td class="num">{{ formatMoney(inv.totals?.totalVat) }}</td>
                  <td class="num strong">{{ formatMoney(inv.totals?.totalPayable) }}</td>
                  <td class="col-ref">
                    @if (inv.registrationReference) {
                      <span class="mono ttn-ref">{{ inv.registrationReference }}</span>
                    } @else {
                      <span class="muted">—</span>
                    }
                  </td>
                  <td class="col-actions">
                    <a [routerLink]="['/invoices', inv.id]" class="btn btn--sm">
                      {{ i18n.messages().viewDetailAction }}
                    </a>
                  </td>
                </tr>
              }
            </tbody>
          </table>
        </div>

        <nav class="pagination" [attr.aria-label]="i18n.messages().tableCaption">
          <p class="pagination__info">
            {{ i18n.formatSummary(page(), totalPages(), total()) }}
          </p>
          <div class="pagination__buttons">
            <button type="button" class="btn" [disabled]="page() <= 1" (click)="goToPage(1)">
              {{ i18n.messages().paginationFirst }}
            </button>
            <button type="button" class="btn" [disabled]="page() <= 1" (click)="goToPage(page() - 1)">
              {{ i18n.messages().paginationPrev }}
            </button>
            <button
              type="button"
              class="btn"
              [disabled]="page() >= totalPages()"
              (click)="goToPage(page() + 1)"
            >
              {{ i18n.messages().paginationNext }}
            </button>
            <button
              type="button"
              class="btn"
              [disabled]="page() >= totalPages()"
              (click)="goToPage(totalPages())"
            >
              {{ i18n.messages().paginationLast }}
            </button>
          </div>
        </nav>
      }
    </section>
  `,
  styles: `
    .invoices {
      display: flex;
      flex-direction: column;
      gap: 1.25rem;
    }

    .invoices__header {
      display: flex;
      flex-wrap: wrap;
      align-items: flex-start;
      justify-content: space-between;
      gap: 0.75rem;
    }

    .invoices__title {
      margin: 0 0 0.2rem;
      font-size: 1.45rem;
    }

    .invoices__subtitle {
      margin: 0;
      color: var(--muted);
      font-size: 0.9rem;
    }

    .invoices__mode-pill {
      padding: 0.25rem 0.65rem;
      border-radius: 999px;
      background: #e2e8f0;
      color: #1e293b;
      font-size: 0.78rem;
      font-weight: 700;
    }

    .filters {
      display: flex;
      flex-wrap: wrap;
      align-items: flex-end;
      gap: 0.85rem;
      padding: 1rem;
      background: var(--surface);
      border: 1px solid var(--border);
      border-radius: var(--radius);
    }

    .filters__field {
      display: flex;
      flex-direction: column;
      gap: 0.3rem;
      min-width: 9.5rem;

      &--grow {
        flex: 1 1 14rem;
      }

      label {
        font-size: 0.8rem;
        font-weight: 600;
        color: var(--muted);
      }

      input,
      select {
        padding: 0.45rem 0.65rem;
        border: 1px solid var(--border);
        border-radius: 6px;
        background: var(--surface);
        color: var(--ink);
      }
    }

    .filters__actions {
      display: flex;
      gap: 0.5rem;
    }

    .state-card {
      padding: 2rem 1.25rem;
      background: var(--surface);
      border: 1px solid var(--border);
      border-radius: var(--radius);
      text-align: center;
      color: var(--muted);
      font-weight: 500;
    }

    .state-box {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      justify-content: space-between;
      gap: 1rem;
    }

    .state-box__text {
      margin: 0;
    }

    .table-wrapper {
      background: var(--surface);
      border: 1px solid var(--border);
      border-radius: var(--radius);
      overflow-x: auto;
    }

    .invoice-table {
      width: 100%;
      border-collapse: collapse;
      font-size: 0.85rem;

      th,
      td {
        padding: 0.65rem 0.55rem;
        text-align: left;
        border-bottom: 1px solid var(--border);
        vertical-align: top;
      }

      thead th {
        background: var(--surface-subtle);
        color: var(--muted);
        font-size: 0.74rem;
        font-weight: 700;
        text-transform: uppercase;
        letter-spacing: 0.025em;
        line-height: 1.25;
      }

      thead th.num {
        white-space: normal;
      }

      tbody tr:last-child td {
        border-bottom: 0;
      }

      tbody tr:hover {
        background: #f8fafc;
      }

      .num {
        text-align: right;
      }

      .col-num,
      .col-actions {
        white-space: nowrap;
      }

      .col-actions {
        text-align: right;
      }

      .col-ref {
        max-width: 11rem;
      }
    }

    .ttn-ref {
      overflow-wrap: anywhere;
    }

    .mono {
      font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace;
      font-size: 0.81rem;
    }

    .muted {
      color: var(--muted);
    }

    .strong {
      font-weight: 700;
    }

    .subline {
      margin-top: 0.15rem;
      font-size: 0.78rem;
      color: var(--muted);
    }

    .pagination {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      justify-content: space-between;
      gap: 0.75rem;
    }

    .pagination__info {
      margin: 0;
      font-size: 0.875rem;
      color: var(--muted);
    }

    .pagination__buttons {
      display: flex;
      flex-wrap: wrap;
      gap: 0.45rem;
    }
  `,
})
export class InvoiceListComponent implements OnInit {
  private readonly invoiceApi = inject(InvoiceApiService);
  private readonly errorMapper = inject(ApiErrorMapper);
  private readonly auth = inject(AuthService);
  protected readonly i18n = inject(I18nService);

  protected readonly canWrite = computed(() =>
    this.auth.hasAnyRole(['Admin', 'Accountant']),
  );

  protected readonly statusOptions = INVOICE_STATUS_OPTIONS;
  protected readonly pageSizeOptions = PAGE_SIZE_OPTIONS;

  protected readonly loading = signal(false);
  protected readonly error = signal<MappedUiError | null>(null);
  protected readonly invoices = signal<readonly InvoiceSummaryDto[]>([]);
  protected readonly page = signal(1);
  protected readonly pageSize = signal(DEFAULT_PAGE_SIZE);
  protected readonly total = signal(0);

  protected readonly statusFilter = signal<InvoiceStatus | ''>('');
  protected readonly kindFilter = signal<InvoiceKind | ''>('');
  protected readonly customerFilter = signal('');

  protected readonly totalPages = computed(() =>
    Math.max(1, Math.ceil(this.total() / this.pageSize())),
  );

  ngOnInit(): void {
    this.loadInvoices();
  }

  protected reload(): void {
    this.loadInvoices();
  }

  protected applyFilters(): void {
    this.page.set(1);
    this.loadInvoices();
  }

  protected resetFilters(): void {
    this.statusFilter.set('');
    this.kindFilter.set('');
    this.customerFilter.set('');
    this.pageSize.set(DEFAULT_PAGE_SIZE);
    this.page.set(1);
    this.loadInvoices();
  }

  protected onPageSizeChange(newSize: number | string): void {
    const parsed = Number(newSize);
    if (Number.isFinite(parsed) && parsed >= 1 && parsed <= 100) {
      this.pageSize.set(Math.trunc(parsed));
      this.page.set(1);
      this.loadInvoices();
    }
  }

  protected goToPage(targetPage: number): void {
    const bounded = Math.min(this.totalPages(), Math.max(1, Math.trunc(targetPage)));
    if (bounded !== this.page()) {
      this.page.set(bounded);
      this.loadInvoices();
    }
  }

  protected formatMoney(value: number | string | null | undefined): string {
    return formatTnd(value, this.i18n.locale());
  }

  protected formatKind(kind: string): string {
    return kind === 'CreditNote' ? this.i18n.messages().kindCreditNote : this.i18n.messages().kindInvoice;
  }

  private loadInvoices(): void {
    this.loading.set(true);
    this.error.set(null);

    this.invoiceApi
      .listInvoices({
        page: this.page(),
        pageSize: this.pageSize(),
        status: this.statusFilter(),
        kind: this.kindFilter(),
        customerName: this.customerFilter(),
      })
      .pipe(finalize(() => this.loading.set(false)))
      .subscribe({
        next: (response) => {
          this.invoices.set(response.items);
          this.page.set(Number(response.page) || 1);
          this.pageSize.set(Number(response.pageSize) || this.pageSize());
          this.total.set(Number(response.total) || 0);
        },
        error: (err: unknown) => {
          this.invoices.set([]);
          this.error.set(this.errorMapper.mapError(err));
        },
      });
  }
}
