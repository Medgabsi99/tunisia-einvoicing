import { ChangeDetectionStrategy, Component, computed, inject, OnInit, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { finalize } from 'rxjs';
import { AuditChainVerificationResponse, AuditLogItemResponse } from '../../api/api.models';
import { ApiErrorMapper } from '../../core/errors/api-error-mapper';
import { MappedUiError } from '../../core/errors/problem-details';
import { I18nService } from '../../core/i18n/i18n.service';
import { DEFAULT_PAGE_SIZE } from '../invoices/invoice-api.service';
import { AuditApiService } from './audit-api.service';

@Component({
  selector: 'app-audit-log',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [FormsModule],
  template: `
    <section class="audit" [attr.aria-busy]="loading() || verifying()">
      <div class="audit__header">
        <div>
          <h1>{{ i18n.messages().auditTitle }}</h1>
          <p class="muted">{{ i18n.messages().auditSubtitle }}</p>
        </div>
        <button
          type="button"
          class="btn btn--primary"
          [disabled]="verifying()"
          data-testid="verify-chain-btn"
          (click)="onVerifyChain()"
        >
          {{ verifying() ? i18n.messages().auditVerifying : i18n.messages().auditVerifyBtn }}
        </button>
      </div>

      @if (verifyResult(); as v) {
        <article
          class="alert"
          [class.alert--success]="v.isValid"
          [class.alert--error]="!v.isValid"
          role="status"
          data-testid="verify-result-card"
        >
          <p class="verify-title">
            {{ v.isValid ? i18n.messages().auditVerifyValid : i18n.messages().auditVerifyInvalid }}
          </p>
          <dl class="verify-kv">
            <dt>{{ i18n.messages().auditVerifyCountLabel }}</dt>
            <dd class="num">{{ v.entryCount }}</dd>
            @if (v.firstSequenceNumber !== null && v.lastSequenceNumber !== null) {
              <dt>{{ i18n.messages().auditVerifyRangeLabel }}</dt>
              <dd class="mono">{{ v.firstSequenceNumber }} .. {{ v.lastSequenceNumber }}</dd>
            }
            @if (v.headHash) {
              <dt>{{ i18n.messages().auditVerifyHeadHashLabel }}</dt>
              <dd class="mono hash-break" data-testid="audit-head-hash">{{ v.headHash }}</dd>
            }
            @if (v.brokenSequenceNumber !== null) {
              <dt>{{ i18n.messages().auditVerifyBrokenSeqLabel }}</dt>
              <dd class="mono">{{ v.brokenSequenceNumber }}</dd>
            }
            @if (v.failureReason) {
              <dt>{{ i18n.messages().auditVerifyReasonLabel }}</dt>
              <dd>{{ v.failureReason }}</dd>
            }
          </dl>
        </article>
      }

      <form class="card filters" (ngSubmit)="applyFilters()">
        <div class="field">
          <label for="auditEntityType">{{ i18n.messages().auditEntityTypeLabel }}</label>
          <input
            id="auditEntityType"
            name="entityType"
            type="text"
            maxlength="100"
            [placeholder]="i18n.messages().auditEntityTypePlaceholder"
            [ngModel]="entityTypeFilter()"
            (ngModelChange)="entityTypeFilter.set($event)"
          />
        </div>
        <div class="field field--grow">
          <label for="auditEntityId">{{ i18n.messages().auditEntityIdLabel }}</label>
          <input
            id="auditEntityId"
            name="entityId"
            type="text"
            maxlength="100"
            [placeholder]="i18n.messages().auditEntityIdPlaceholder"
            [ngModel]="entityIdFilter()"
            (ngModelChange)="entityIdFilter.set($event)"
          />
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
        <div class="alert alert--error" role="alert">
          {{ err.message }}
        </div>
      } @else if (loading()) {
        <div class="card" role="status">{{ i18n.messages().stateLoading }}</div>
      } @else if (items().length === 0) {
        <div class="card" role="status">{{ i18n.messages().auditEmpty }}</div>
      } @else {
        <div class="card table-wrap" tabindex="0">
          <table class="data-table">
            <caption class="sr-only">{{ i18n.messages().auditTableCaption }}</caption>
            <thead>
              <tr>
                <th scope="col">{{ i18n.messages().auditColTimestamp }}</th>
                <th scope="col">{{ i18n.messages().auditColAction }}</th>
                <th scope="col">{{ i18n.messages().auditColEntity }}</th>
                <th scope="col">{{ i18n.messages().auditColDetails }}</th>
              </tr>
            </thead>
            <tbody>
              @for (item of items(); track item.id) {
                <tr>
                  <td class="mono num">{{ item.timestamp }}</td>
                  <td class="mono">{{ item.action }}</td>
                  <td>
                    <span>{{ item.entityType }}</span>
                    <div class="mono muted">{{ item.entityId }}</div>
                  </td>
                  <td class="mono details-col">{{ item.details ?? '—' }}</td>
                </tr>
              }
            </tbody>
          </table>
        </div>

        <nav class="pagination" [attr.aria-label]="i18n.messages().auditTableCaption">
          <p class="muted">{{ i18n.formatSummary(page(), totalPages(), total()) }}</p>
          <div class="pagination__buttons">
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
          </div>
        </nav>
      }
    </section>
  `,
  styles: `
    .audit { display: flex; flex-direction: column; gap: 1rem; }
    .audit__header { display: flex; flex-wrap: wrap; justify-content: space-between; align-items: flex-start; gap: 0.75rem; }
    .audit__header h1 { margin: 0 0 0.2rem; font-size: 1.35rem; }
    .audit__header p { margin: 0; font-size: 0.9rem; }
    .verify-title { margin: 0 0 0.45rem; font-weight: 700; }
    .verify-kv { display: grid; grid-template-columns: minmax(9rem, auto) 1fr; gap: 0.25rem 1rem; margin: 0; font-size: 0.85rem; }
    .verify-kv dt { font-weight: 600; }
    .verify-kv dd { margin: 0; }
    .hash-break { word-break: break-all; }
    .filters { display: flex; flex-wrap: wrap; gap: 0.8rem; align-items: flex-end; }
    .field { display: flex; flex-direction: column; gap: 0.25rem; min-width: 11rem; }
    .field--grow { flex: 1 1 16rem; }
    .field label { font-size: 0.8rem; font-weight: 600; color: var(--muted); }
    .field input { padding: 0.45rem 0.65rem; border: 1px solid var(--border); border-radius: 6px; }
    .filters__actions { display: flex; gap: 0.5rem; }
    .table-wrap { padding: 0; overflow-x: auto; }
    .data-table { width: 100%; border-collapse: collapse; font-size: 0.86rem; }
    .data-table th, .data-table td { padding: 0.65rem 0.8rem; text-align: left; border-bottom: 1px solid var(--border); vertical-align: top; }
    .data-table th { color: var(--muted); font-size: 0.76rem; text-transform: uppercase; background: var(--surface-subtle); }
    .details-col { max-width: 24rem; word-break: break-word; }
    .pagination { display: flex; flex-wrap: wrap; justify-content: space-between; align-items: center; gap: 0.75rem; }
    .pagination__buttons { display: flex; gap: 0.5rem; }
  `,
})
export class AuditLogComponent implements OnInit {
  private readonly auditApi = inject(AuditApiService);
  private readonly errorMapper = inject(ApiErrorMapper);
  protected readonly i18n = inject(I18nService);

  protected readonly loading = signal(false);
  protected readonly verifying = signal(false);
  protected readonly error = signal<MappedUiError | null>(null);
  protected readonly items = signal<readonly AuditLogItemResponse[]>([]);
  protected readonly verifyResult = signal<AuditChainVerificationResponse | null>(null);

  protected readonly page = signal(1);
  protected readonly total = signal(0);
  protected readonly entityTypeFilter = signal('');
  protected readonly entityIdFilter = signal('');

  protected readonly totalPages = computed(() =>
    Math.max(1, Math.ceil(this.total() / DEFAULT_PAGE_SIZE)),
  );

  ngOnInit(): void {
    this.loadEntries();
  }

  protected applyFilters(): void {
    this.page.set(1);
    this.loadEntries();
  }

  protected resetFilters(): void {
    this.entityTypeFilter.set('');
    this.entityIdFilter.set('');
    this.page.set(1);
    this.loadEntries();
  }

  protected goToPage(target: number): void {
    const next = Math.min(this.totalPages(), Math.max(1, Math.trunc(target)));
    if (next !== this.page()) {
      this.page.set(next);
      this.loadEntries();
    }
  }

  protected onVerifyChain(): void {
    if (this.verifying()) {
      return;
    }

    this.verifying.set(true);
    this.error.set(null);

    this.auditApi
      .verifyChain()
      .pipe(finalize(() => this.verifying.set(false)))
      .subscribe({
        next: (result) => {
          this.verifyResult.set(result);
        },
        error: (err: unknown) => {
          this.error.set(this.errorMapper.mapError(err));
        },
      });
  }

  private loadEntries(): void {
    this.loading.set(true);
    this.error.set(null);

    this.auditApi
      .listAuditLogs({
        page: this.page(),
        pageSize: DEFAULT_PAGE_SIZE,
        entityType: this.entityTypeFilter(),
        entityId: this.entityIdFilter(),
      })
      .pipe(finalize(() => this.loading.set(false)))
      .subscribe({
        next: (resp) => {
          this.items.set(resp.items);
          this.page.set(Number(resp.page) || 1);
          this.total.set(Number(resp.total) || 0);
        },
        error: (err: unknown) => {
          this.items.set([]);
          this.error.set(this.errorMapper.mapError(err));
        },
      });
  }
}
