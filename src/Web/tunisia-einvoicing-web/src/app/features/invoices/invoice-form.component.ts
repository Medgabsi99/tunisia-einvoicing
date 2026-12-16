import {
  ChangeDetectionStrategy,
  Component,
  computed,
  DestroyRef,
  inject,
  OnInit,
  signal,
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { finalize } from 'rxjs';
import { CreateDraftInvoiceHttpRequest, InvoiceDetailResponse } from '../../api/api.models';
import { ApiErrorMapper } from '../../core/errors/api-error-mapper';
import { MappedUiError } from '../../core/errors/problem-details';
import { I18nService } from '../../core/i18n/i18n.service';
import {
  generateIdempotencyKey,
  hasAtMostThreeDecimals,
  isValidIsoDateString,
  isValidMatriculeFiscalFormat,
  MATRICULE_FISCAL_EXAMPLE,
  MAX_ADDRESS_LENGTH,
  MAX_INVOICE_LINES,
  MAX_LINE_DESCRIPTION_LENGTH,
  MAX_MATRICULE_LENGTH,
  MAX_MONETARY_VALUE,
  MAX_NAME_LENGTH,
  SEEDED_VAT_RATES,
  todayUtcIsoDate,
} from '../../core/validation/invoice-validation';
import { InvoiceApiService } from './invoice-api.service';

export interface DraftLineFormItem {
  description: string;
  quantity: number | string | null;
  unitPriceExclTax: number | string | null;
  vatRate: number | string | null;
}

function parseStrictDecimal(raw: number | string | null | undefined): number | null {
  if (raw === null || raw === undefined) {
    return null;
  }
  if (typeof raw === 'string' && raw.trim() === '') {
    return null;
  }
  const parsed = Number(raw);
  return Number.isFinite(parsed) ? parsed : null;
}

const CONCURRENCY_CONFLICT_CODES: ReadonlySet<string> = new Set([
  'invoice.precondition_failed',
  'invoice.precondition_required',
  'invoice.concurrency_conflict',
  'invoice.not_draft',
]);

@Component({
  selector: 'app-invoice-form',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [FormsModule, RouterLink],
  template: `
    <section class="form-page" [attr.aria-busy]="loading() || saving()">
      <div class="form-page__head">
        <a [routerLink]="isEditMode() ? ['/invoices', invoiceId()] : ['/invoices']" class="back-link">
          ← {{ i18n.messages().stateBackToList }}
        </a>
        <h1>
          {{ isEditMode() ? i18n.messages().formEditTitle : i18n.messages().formCreateTitle }}
        </h1>
        <p class="field-hint">{{ i18n.messages().formAuthoritativeHint }}</p>
      </div>

      @if (loading()) {
        <div class="card" role="status">{{ i18n.messages().stateLoading }}</div>
      } @else if (nonDraftBlocked()) {
        <div class="alert alert--warning" role="alert">
          <p>{{ i18n.messages().formNotDraftNotice }}</p>
          <a [routerLink]="['/invoices', invoiceId()]" class="btn">
            {{ i18n.messages().stateBackToList }}
          </a>
        </div>
      } @else {
        @if (error(); as err) {
          <div class="alert alert--error" role="alert" data-testid="form-error-alert">
            <p class="alert__title">{{ err.message }}</p>
            @if (isConcurrencyConflict()) {
              <p class="alert__sub">{{ i18n.messages().formConcurrencyBanner }}</p>
              <button
                type="button"
                class="btn"
                data-testid="reload-latest-btn"
                (click)="reloadLatest()"
              >
                {{ i18n.messages().formReloadLatest }}
              </button>
            }
            @if (serverFieldErrors().length > 0) {
              <ul class="server-err-list">
                @for (entry of serverFieldErrors(); track entry.field) {
                  <li>
                    <span class="mono">{{ entry.field }}</span>: {{ entry.messages.join(' ') }}
                  </li>
                }
              </ul>
            }
          </div>
        }

        <form class="draft-form" novalidate (ngSubmit)="submitForm()">
          <article class="card">
            <div class="field-row">
              <div class="field">
                <label for="issueDate">{{ i18n.messages().formIssueDateLabel }}</label>
                <input
                  id="issueDate"
                  name="issueDate"
                  type="date"
                  required
                  [ngModel]="issueDate()"
                  (ngModelChange)="onIssueDateChange($event)"
                />
                @if (showClientErrors() && !issueDateValid()) {
                  <p class="field-error">{{ i18n.messages().formErrIssueDate }}</p>
                }
              </div>

              @if (etag()) {
                <div class="field">
                  <span class="meta-label">{{ i18n.messages().detailEtagLabel }}</span>
                  <span class="mono" data-testid="draft-etag">{{ etag() }}</span>
                </div>
              }
            </div>
          </article>

          <article class="card">
            <h2 class="card-title">{{ i18n.messages().formCustomerSection }}</h2>
            <div class="field-grid">
              <div class="field">
                <label for="customerName">{{ i18n.messages().formCustomerNameLabel }}</label>
                <input
                  id="customerName"
                  name="customerName"
                  type="text"
                  [maxlength]="maxNameLength"
                  required
                  [ngModel]="customerName()"
                  (ngModelChange)="onFieldChanged(customerName, $event)"
                />
                @if (showClientErrors() && !customerNameValid()) {
                  <p class="field-error">{{ i18n.messages().formErrCustomerName }}</p>
                }
              </div>

              <div class="field">
                <label for="customerMf">{{ i18n.messages().formCustomerMfLabel }}</label>
                <input
                  id="customerMf"
                  name="customerMatriculeFiscal"
                  type="text"
                  [maxlength]="maxMatriculeLength"
                  [placeholder]="mfExample"
                  [ngModel]="customerMatriculeFiscal()"
                  (ngModelChange)="onFieldChanged(customerMatriculeFiscal, $event)"
                />
                <p class="field-hint">{{ i18n.messages().formMfHint }}</p>
                @if (showClientErrors() && !customerMfValid()) {
                  <p class="field-error">{{ i18n.messages().formErrMfFormat }}</p>
                }
              </div>

              <div class="field field--full">
                <label for="customerAddress">{{ i18n.messages().formCustomerAddressLabel }}</label>
                <input
                  id="customerAddress"
                  name="customerAddress"
                  type="text"
                  [maxlength]="maxAddressLength"
                  required
                  [ngModel]="customerAddress()"
                  (ngModelChange)="onFieldChanged(customerAddress, $event)"
                />
                @if (showClientErrors() && !customerAddressValid()) {
                  <p class="field-error">{{ i18n.messages().formErrCustomerAddress }}</p>
                }
              </div>
            </div>
          </article>

          <article class="card">
            <div class="lines-head">
              <div>
                <h2 class="card-title">{{ i18n.messages().formLinesSection }}</h2>
                <span class="field-hint" data-testid="line-count-label">
                  {{ i18n.formatLineCount(lines().length) }}
                </span>
              </div>
              <button
                type="button"
                class="btn"
                [disabled]="lines().length >= maxLines"
                data-testid="add-line-btn"
                (click)="addLine()"
              >
                + {{ i18n.messages().formAddLine }}
              </button>
            </div>

            @if (lines().length >= maxLines) {
              <p class="alert alert--warning" role="status" data-testid="line-limit-warning">
                {{ i18n.messages().formLineLimitReached }}
              </p>
            }

            <div class="lines-list">
              @for (line of lines(); track $index) {
                <div class="line-item" [attr.data-testid]="'line-row-' + $index">
                  <div class="field field--desc">
                    <label [for]="'desc-' + $index">{{ i18n.messages().lineDescription }}</label>
                    <input
                      [id]="'desc-' + $index"
                      [name]="'desc-' + $index"
                      type="text"
                      [maxlength]="maxDescLength"
                      required
                      [ngModel]="line.description"
                      (ngModelChange)="updateLine($index, 'description', $event)"
                    />
                    @if (showClientErrors() && !isDescValid(line.description)) {
                      <p class="field-error">{{ i18n.messages().formErrLineDesc }}</p>
                    }
                  </div>

                  <div class="field">
                    <label [for]="'qty-' + $index">{{ i18n.messages().lineQty }}</label>
                    <input
                      [id]="'qty-' + $index"
                      [name]="'qty-' + $index"
                      type="number"
                      step="0.001"
                      min="0.001"
                      required
                      [ngModel]="line.quantity"
                      (ngModelChange)="updateLine($index, 'quantity', $event)"
                    />
                    @if (showClientErrors() && !isQuantityValid(line.quantity)) {
                      <p class="field-error">{{ i18n.messages().formErrLineQty }}</p>
                    }
                  </div>

                  <div class="field">
                    <label [for]="'price-' + $index">{{ i18n.messages().lineUnitPrice }}</label>
                    <input
                      [id]="'price-' + $index"
                      [name]="'price-' + $index"
                      type="number"
                      step="0.001"
                      min="0"
                      required
                      [ngModel]="line.unitPriceExclTax"
                      (ngModelChange)="updateLine($index, 'unitPriceExclTax', $event)"
                    />
                    @if (showClientErrors() && !isPriceValid(line.unitPriceExclTax)) {
                      <p class="field-error">{{ i18n.messages().formErrLinePrice }}</p>
                    }
                  </div>

                  <div class="field">
                    <label [for]="'vat-' + $index">{{ i18n.messages().lineVatRate }}</label>
                    <select
                      [id]="'vat-' + $index"
                      [name]="'vat-' + $index"
                      [ngModel]="line.vatRate"
                      (ngModelChange)="updateLine($index, 'vatRate', $event)"
                    >
                      @for (rate of vatRates; track rate.value) {
                        <option [ngValue]="rate.value">{{ rate.label }}</option>
                      }
                    </select>
                    @if (showClientErrors() && !isVatValid(line.vatRate)) {
                      <p class="field-error">{{ i18n.messages().formErrLineVat }}</p>
                    }
                  </div>

                  <div class="line-item__remove">
                    <button
                      type="button"
                      class="btn"
                      [disabled]="lines().length <= 1"
                      [attr.data-testid]="'remove-line-' + $index"
                      (click)="removeLine($index)"
                    >
                      {{ i18n.messages().formRemoveLine }}
                    </button>
                  </div>
                </div>
              }
            </div>
          </article>

          <div class="form-actions">
            <a [routerLink]="isEditMode() ? ['/invoices', invoiceId()] : ['/invoices']" class="btn">
              {{ i18n.messages().confirmCancel }}
            </a>
            <button
              type="submit"
              class="btn btn--primary"
              [disabled]="saving()"
              data-testid="save-draft-btn"
            >
              @if (saving()) {
                {{ i18n.messages().formSaving }}
              } @else {
                {{ isEditMode() ? i18n.messages().formSaveUpdate : i18n.messages().formSaveCreate }}
              }
            </button>
          </div>
        </form>
      }
    </section>
  `,
  styles: `
    .form-page { display: flex; flex-direction: column; gap: 1rem; }
    .form-page__head h1 { margin: 0.35rem 0 0.25rem; font-size: 1.35rem; }
    .back-link { font-size: 0.88rem; font-weight: 600; text-decoration: none; }
    .draft-form { display: flex; flex-direction: column; gap: 1rem; }
    .field-row, .field-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(14rem, 1fr)); gap: 0.9rem; }
    .field { display: flex; flex-direction: column; gap: 0.25rem; }
    .field--full { grid-column: 1 / -1; }
    .field label, .meta-label { font-size: 0.82rem; font-weight: 600; color: var(--muted); }
    .field input, .field select { padding: 0.48rem 0.65rem; border: 1px solid var(--border); border-radius: 6px; background: var(--surface); }
    .lines-head { display: flex; flex-wrap: wrap; justify-content: space-between; align-items: center; gap: 0.75rem; margin-bottom: 0.9rem; }
    .lines-head .card-title { margin: 0; }
    .lines-list { display: flex; flex-direction: column; gap: 0.75rem; }
    .line-item { display: grid; grid-template-columns: minmax(12rem, 2fr) repeat(3, minmax(6.5rem, 1fr)) auto; gap: 0.65rem; align-items: end; padding: 0.75rem; background: var(--surface-subtle); border: 1px solid var(--border); border-radius: 6px; }
    .form-actions { display: flex; justify-content: flex-end; gap: 0.65rem; }
    .alert__title { margin: 0 0 0.3rem; font-weight: 700; }
    .alert__sub { margin: 0 0 0.6rem; }
    .server-err-list { margin: 0.5rem 0 0; padding-left: 1.2rem; }
    @media (max-width: 780px) { .line-item { grid-template-columns: 1fr; } }
  `,
})
export class InvoiceFormComponent implements OnInit {
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly destroyRef = inject(DestroyRef);
  private readonly invoiceApi = inject(InvoiceApiService);
  private readonly errorMapper = inject(ApiErrorMapper);
  protected readonly i18n = inject(I18nService);

  protected readonly maxLines = MAX_INVOICE_LINES;
  protected readonly maxDescLength = MAX_LINE_DESCRIPTION_LENGTH;
  protected readonly maxNameLength = MAX_NAME_LENGTH;
  protected readonly maxAddressLength = MAX_ADDRESS_LENGTH;
  protected readonly maxMatriculeLength = MAX_MATRICULE_LENGTH;
  protected readonly mfExample = MATRICULE_FISCAL_EXAMPLE;
  protected readonly vatRates = SEEDED_VAT_RATES;

  protected readonly invoiceId = signal<string>('');
  protected readonly isEditMode = computed(() => this.invoiceId().length > 0);
  protected readonly loading = signal(false);
  protected readonly saving = signal(false);
  protected readonly nonDraftBlocked = signal(false);
  protected readonly etag = signal<string | null>(null);
  protected readonly error = signal<MappedUiError | null>(null);
  protected readonly serverFieldErrors = signal<
    readonly { readonly field: string; readonly messages: readonly string[] }[]
  >([]);
  protected readonly showClientErrors = signal(false);

  protected readonly issueDate = signal(todayUtcIsoDate());
  protected readonly customerName = signal('');
  protected readonly customerAddress = signal('');
  protected readonly customerMatriculeFiscal = signal('');
  protected readonly lines = signal<readonly DraftLineFormItem[]>([
    { description: '', quantity: 1, unitPriceExclTax: 100, vatRate: 0.19 },
  ]);

  private idempotencyKey = generateIdempotencyKey();

  protected readonly isConcurrencyConflict = computed(() => {
    const err = this.error();
    return err !== null && CONCURRENCY_CONFLICT_CODES.has(err.code);
  });

  ngOnInit(): void {
    this.route.paramMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((params) => {
      const id = params.get('id')?.trim() ?? '';
      this.invoiceId.set(id);
      this.error.set(null);
      this.serverFieldErrors.set([]);
      this.showClientErrors.set(false);
      this.nonDraftBlocked.set(false);

      if (id) {
        this.loadExistingDraft(id);
      } else {
        this.etag.set(null);
        this.idempotencyKey = generateIdempotencyKey();
      }
    });
  }

  protected reloadLatest(): void {
    const id = this.invoiceId();
    if (id) {
      this.loadExistingDraft(id);
    }
  }

  protected onIssueDateChange(value: string): void {
    this.issueDate.set(value);
    this.rotateIdempotencyKey();
  }

  protected onFieldChanged(target: { set(v: string): void }, value: string): void {
    target.set(value);
    this.rotateIdempotencyKey();
  }

  protected addLine(): void {
    const current = this.lines();
    if (current.length >= MAX_INVOICE_LINES) {
      return;
    }
    this.lines.set([
      ...current,
      { description: '', quantity: 1, unitPriceExclTax: 100, vatRate: 0.19 },
    ]);
    this.rotateIdempotencyKey();
  }

  protected removeLine(index: number): void {
    const current = this.lines();
    if (current.length <= 1) {
      return;
    }
    this.lines.set(current.filter((_, idx) => idx !== index));
    this.rotateIdempotencyKey();
  }

  protected updateLine<K extends keyof DraftLineFormItem>(
    index: number,
    field: K,
    value: DraftLineFormItem[K],
  ): void {
    const next = this.lines().map((item, idx) =>
      idx === index ? { ...item, [field]: value } : item,
    );
    this.lines.set(next);
    this.rotateIdempotencyKey();
  }

  protected issueDateValid(): boolean {
    return isValidIsoDateString(this.issueDate());
  }

  protected customerNameValid(): boolean {
    const len = this.customerName().trim().length;
    return len > 0 && len <= MAX_NAME_LENGTH;
  }

  protected customerAddressValid(): boolean {
    const len = this.customerAddress().trim().length;
    return len > 0 && len <= MAX_ADDRESS_LENGTH;
  }

  protected customerMfValid(): boolean {
    const raw = this.customerMatriculeFiscal().trim();
    if (!raw) {
      return true;
    }
    return isValidMatriculeFiscalFormat(raw);
  }

  protected isDescValid(desc: string): boolean {
    const len = desc.trim().length;
    return len > 0 && len <= MAX_LINE_DESCRIPTION_LENGTH;
  }

  protected isQuantityValid(qtyRaw: number | string | null | undefined): boolean {
    const val = parseStrictDecimal(qtyRaw);
    return val !== null && val > 0 && val <= MAX_MONETARY_VALUE && hasAtMostThreeDecimals(val);
  }

  protected isPriceValid(priceRaw: number | string | null | undefined): boolean {
    const val = parseStrictDecimal(priceRaw);
    return val !== null && val >= 0 && val <= MAX_MONETARY_VALUE && hasAtMostThreeDecimals(val);
  }

  protected isVatValid(vatRaw: number | string | null | undefined): boolean {
    const val = parseStrictDecimal(vatRaw);
    return val !== null && val >= 0 && val <= 1 && hasAtMostThreeDecimals(val);
  }

  protected submitForm(): void {
    if (this.saving()) {
      return;
    }

    this.showClientErrors.set(true);
    this.error.set(null);
    this.serverFieldErrors.set([]);

    if (!this.isFormValid()) {
      return;
    }

    const mfTrimmed = this.customerMatriculeFiscal().trim();
    const payload: CreateDraftInvoiceHttpRequest = {
      issueDate: this.issueDate().trim(),
      customer: {
        name: this.customerName().trim(),
        address: this.customerAddress().trim(),
        matriculeFiscal: mfTrimmed ? mfTrimmed : null,
      },
      lines: this.lines().map((l) => ({
        description: l.description.trim(),
        quantity: Number(l.quantity),
        unitPriceExclTax: Number(l.unitPriceExclTax),
        vatRate: Number(l.vatRate),
      })),
    };

    this.saving.set(true);

    const request$ = this.isEditMode()
      ? this.invoiceApi.replaceDraft(this.invoiceId(), payload, this.etag() ?? '')
      : this.invoiceApi.createDraft(payload, this.idempotencyKey);

    request$.pipe(finalize(() => this.saving.set(false))).subscribe({
      next: (res) => {
        this.etag.set(res.etag);
        void this.router.navigate(['/invoices', res.data.id]);
      },
      error: (err: unknown) => {
        this.error.set(this.errorMapper.mapError(err));
        this.serverFieldErrors.set(this.errorMapper.extractFieldErrors(err));
      },
    });
  }

  private isFormValid(): boolean {
    if (!this.issueDateValid() || !this.customerNameValid() || !this.customerAddressValid() || !this.customerMfValid()) {
      return false;
    }
    const lineItems = this.lines();
    if (lineItems.length < 1 || lineItems.length > MAX_INVOICE_LINES) {
      return false;
    }
    return lineItems.every(
      (l) =>
        this.isDescValid(l.description) &&
        this.isQuantityValid(l.quantity) &&
        this.isPriceValid(l.unitPriceExclTax) &&
        this.isVatValid(l.vatRate),
    );
  }

  private loadExistingDraft(id: string): void {
    this.loading.set(true);
    this.error.set(null);
    this.serverFieldErrors.set([]);

    this.invoiceApi
      .getInvoice(id)
      .pipe(
        takeUntilDestroyed(this.destroyRef),
        finalize(() => this.loading.set(false)),
      )
      .subscribe({
        next: (res) => {
          this.populateFromDetail(res.data, res.etag);
        },
        error: (err: unknown) => {
          this.error.set(this.errorMapper.mapError(err));
        },
      });
  }

  private populateFromDetail(detail: InvoiceDetailResponse, etag: string | null): void {
    this.etag.set(etag);
    if (detail.status !== 'Draft') {
      this.nonDraftBlocked.set(true);
      return;
    }

    this.nonDraftBlocked.set(false);
    this.issueDate.set(detail.issueDate);
    this.customerName.set(detail.customer.name);
    this.customerAddress.set(detail.customer.address);
    this.customerMatriculeFiscal.set(detail.customer.matriculeFiscal ?? '');
    this.lines.set(
      detail.lines.map((l) => ({
        description: l.description,
        quantity: Number(l.quantity),
        unitPriceExclTax: Number(l.unitPriceExclTax),
        vatRate: Number(l.vatRate),
      })),
    );
  }

  private rotateIdempotencyKey(): void {
    if (!this.isEditMode()) {
      this.idempotencyKey = generateIdempotencyKey();
    }
  }
}
