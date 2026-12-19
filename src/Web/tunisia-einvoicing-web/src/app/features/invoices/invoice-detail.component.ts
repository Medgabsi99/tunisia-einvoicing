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
import { ActivatedRoute, RouterLink } from '@angular/router';
import { finalize, Subject, takeUntil } from 'rxjs';
import {
  DownloadedDocumentResult,
  InvoiceDetailResponse,
  SubmissionStatusResponse,
  TERMINAL_SUBMISSION_STATES,
} from '../../api/api.models';
import { AuthService } from '../../core/auth/auth.service';
import { ApiErrorMapper } from '../../core/errors/api-error-mapper';
import { MappedUiError } from '../../core/errors/problem-details';
import { formatTnd } from '../../core/i18n/formatters';
import { I18nService } from '../../core/i18n/i18n.service';
import { DocumentSaverService } from './document-saver.service';
import {
  DownloadableDocumentKind,
  InvoiceApiService,
  SubmissionPollingTimeoutError,
} from './invoice-api.service';
import { StatusBadgeComponent } from './status-badge.component';

type PendingConfirmAction = 'issue' | 'sign' | 'submit';

@Component({
  selector: 'app-invoice-detail',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [RouterLink, StatusBadgeComponent],
  template: `
    <section class="detail" [attr.aria-busy]="loading() || busyAction() !== null">
      <div class="detail__top">
        <div>
          <a routerLink="/invoices" class="back-link">← {{ i18n.messages().stateBackToList }}</a>
          <div class="detail__title-row">
            <h1>
              {{ i18n.messages().detailTitle }}
              @if (invoice(); as inv) {
                <span class="mono">
                  — {{ inv.number ?? i18n.messages().draftUnnumbered }}
                </span>
              }
            </h1>
            @if (invoice(); as inv) {
              <app-status-badge [status]="inv.status" />
            }
          </div>
        </div>
      </div>

      @if (error(); as err) {
        <div class="alert alert--error detail__alert" role="alert">
          <span>{{ err.message }}</span>
          <button type="button" class="btn" (click)="reload()">
            {{ i18n.messages().stateRetry }}
          </button>
        </div>
      }

      @if (loading() && !invoice()) {
        <div class="card" role="status" aria-live="polite">
          {{ i18n.messages().stateLoading }}
        </div>
      } @else if (invoice(); as inv) {
        <div class="detail__grid">
          <article class="card">
            <h2 class="card-title">{{ i18n.messages().detailMetadataSection }}</h2>
            <dl class="kv">
              <dt>{{ i18n.messages().colKind }}</dt>
              <dd>{{ inv.kind === 'CreditNote' ? i18n.messages().kindCreditNote : i18n.messages().kindInvoice }}</dd>
              <dt>{{ i18n.messages().colIssueDate }}</dt>
              <dd class="num">{{ inv.issueDate }}</dd>
              @if (inv.originalInvoiceNumber) {
                <dt>{{ i18n.messages().detailOriginalInvoice }}</dt>
                <dd class="mono">{{ inv.originalInvoiceNumber }}</dd>
              }
              @if (inv.issuedAt) {
                <dt>{{ i18n.messages().detailIssuedAt }}</dt>
                <dd class="mono">{{ inv.issuedAt }}</dd>
              }
              @if (inv.signedAt) {
                <dt>{{ i18n.messages().detailSignedAt }}</dt>
                <dd class="mono">{{ inv.signedAt }}</dd>
              }
              @if (inv.submittedAt) {
                <dt>{{ i18n.messages().detailSubmittedAt }}</dt>
                <dd class="mono">{{ inv.submittedAt }}</dd>
              }
              @if (inv.registeredAt) {
                <dt>{{ i18n.messages().detailRegisteredAt }}</dt>
                <dd class="mono">{{ inv.registeredAt }}</dd>
              }
              @if (inv.registrationReference) {
                <dt>{{ i18n.messages().colTtnRef }}</dt>
                <dd class="mono strong-ref" data-testid="registration-ref">{{ inv.registrationReference }}</dd>
              }
              @if (inv.rejectionCode) {
                <dt>{{ i18n.messages().detailRejectionCode }}</dt>
                <dd class="mono">{{ inv.rejectionCode }}</dd>
              }
              @if (inv.contentHash) {
                <dt>{{ i18n.messages().detailContentHash }}</dt>
                <dd class="mono hash-wrap">{{ inv.contentHash }}</dd>
              }
              @if (etag()) {
                <dt>{{ i18n.messages().detailEtagLabel }}</dt>
                <dd class="mono">{{ etag() }}</dd>
              }
            </dl>
          </article>

          <article class="card">
            <h2 class="card-title">{{ i18n.messages().detailSupplierSection }}</h2>
            <dl class="kv">
              <dt>{{ i18n.messages().detailLegalName }}</dt>
              <dd>{{ inv.supplierLegalName ?? '—' }}</dd>
              <dt>{{ i18n.messages().detailMatriculeFiscal }}</dt>
              <dd class="mono">{{ inv.supplierMatriculeFiscal }}</dd>
              <dt>{{ i18n.messages().detailAddress }}</dt>
              <dd>{{ inv.supplierAddress ?? '—' }}</dd>
            </dl>

            <h2 class="card-title section-gap">{{ i18n.messages().detailCustomerSection }}</h2>
            <dl class="kv">
              <dt>{{ i18n.messages().detailLegalName }}</dt>
              <dd>{{ inv.customer.name }}</dd>
              <dt>{{ i18n.messages().detailMatriculeFiscal }}</dt>
              <dd class="mono">{{ inv.customer.matriculeFiscal ?? '—' }}</dd>
              <dt>{{ i18n.messages().detailAddress }}</dt>
              <dd>{{ inv.customer.address }}</dd>
            </dl>
          </article>
        </div>

        @if (hasVisibleActions(inv)) {
          <article class="card" data-testid="actions-card">
            <h2 class="card-title">{{ i18n.messages().actionsSectionTitle }}</h2>
            @if (!canWrite()) {
              <p class="field-hint" data-testid="auditor-readonly-note">
                {{ i18n.messages().readOnlyAuditorNote }}
              </p>
            } @else {
              <div class="action-bar">
                @if (inv.status === 'Draft') {
                  <a
                    [routerLink]="['/invoices', inv.id, 'edit']"
                    class="btn"
                    data-testid="edit-draft-btn"
                  >
                    {{ i18n.messages().actionEditDraft }}
                  </a>
                  <button
                    type="button"
                    class="btn btn--primary"
                    [disabled]="busyAction() !== null"
                    data-testid="issue-btn"
                    (click)="requestConfirm('issue')"
                  >
                    {{ i18n.messages().actionIssue }}
                  </button>
                }
                @if (inv.status === 'Issued') {
                  <button
                    type="button"
                    class="btn btn--primary"
                    [disabled]="busyAction() !== null"
                    data-testid="sign-btn"
                    (click)="requestConfirm('sign')"
                  >
                    {{ i18n.messages().actionSign }}
                  </button>
                }
                @if (inv.status === 'Signed') {
                  <button
                    type="button"
                    class="btn btn--primary"
                    [disabled]="busyAction() !== null"
                    data-testid="submit-btn"
                    (click)="requestConfirm('submit')"
                  >
                    {{ i18n.messages().actionSubmit }}
                  </button>
                }
              </div>
            }

            @if (confirmingAction(); as pending) {
              <div class="alert alert--warning confirm-box" role="alertdialog" aria-labelledby="confirm-title" data-testid="confirm-dialog">
                <h3 id="confirm-title" class="confirm-box__title">{{ i18n.messages().confirmTitle }}</h3>
                <p class="confirm-box__body">{{ confirmBody(pending) }}</p>
                <div class="confirm-box__actions">
                  <button
                    type="button"
                    class="btn btn--danger"
                    [disabled]="busyAction() !== null"
                    data-testid="confirm-proceed-btn"
                    (click)="executeConfirmedAction()"
                  >
                    {{ busyAction() ? i18n.messages().actionBusy : i18n.messages().confirmProceed }}
                  </button>
                  <button
                    type="button"
                    class="btn"
                    [disabled]="busyAction() !== null"
                    data-testid="confirm-cancel-btn"
                    (click)="cancelConfirm()"
                  >
                    {{ i18n.messages().confirmCancel }}
                  </button>
                </div>
              </div>
            }
          </article>
        }

        @if (submissionStatus() || polling() || inv.status === 'Submitted' || inv.status === 'Registered' || inv.status === 'Rejected') {
          <article class="card" data-testid="submission-card">
            <div class="card-head-row">
              <h2 class="card-title">{{ i18n.messages().submissionSectionTitle }}</h2>
              <button type="button" class="btn" [disabled]="polling()" data-testid="submission-refresh-btn" (click)="refreshSubmission()">
                {{ i18n.messages().submissionRefreshBtn }}
              </button>
            </div>
            @if (polling()) {
              <p class="alert alert--info sub-banner" role="status" aria-live="polite">
                {{ i18n.messages().submissionPollingActive }}
              </p>
            }
            @if (pollingTimedOut()) {
              <p
                class="alert alert--warning sub-banner"
                role="status"
                aria-live="polite"
                data-testid="submission-polling-timeout"
              >
                {{ i18n.messages().submissionPollingTimeout }}
              </p>
            }
            @if (submissionStatus(); as sub) {
              <dl class="kv">
                <dt>{{ i18n.messages().submissionStateLabel }}</dt>
                <dd data-testid="submission-state">{{ i18n.submissionStateLabel(sub.state) }}</dd>
                <dt>{{ i18n.messages().submissionAttemptsLabel }}</dt>
                <dd class="num">{{ sub.attemptCount }}</dd>
                @if (sub.nextAttemptAt) {
                  <dt>{{ i18n.messages().submissionNextAttemptLabel }}</dt>
                  <dd class="mono">{{ sub.nextAttemptAt }}</dd>
                }
                @if (sub.lastErrorCode) {
                  <dt>{{ i18n.messages().submissionLastErrorLabel }}</dt>
                  <dd class="mono">{{ sub.lastErrorCode }}</dd>
                }
                @if (sub.registrationReference) {
                  <dt>{{ i18n.messages().colTtnRef }}</dt>
                  <dd class="mono">{{ sub.registrationReference }}</dd>
                }
                @if (sub.rejectionCode) {
                  <dt>{{ i18n.messages().detailRejectionCode }}</dt>
                  <dd class="mono">{{ sub.rejectionCode }}</dd>
                }
              </dl>
            }
          </article>
        }

        <article class="card" data-testid="downloads-card">
          <h2 class="card-title">{{ i18n.messages().downloadsSectionTitle }}</h2>
          <div class="action-bar">
            @if (inv.status !== 'Draft') {
              <button
                type="button"
                class="btn"
                [disabled]="downloadingKind() !== null"
                data-testid="download-pdf-btn"
                (click)="download('pdf')"
              >
                {{ downloadingKind() === 'pdf' ? i18n.messages().downloadBusy : i18n.messages().downloadPdfBtn }}
              </button>
            }
            @if (canDownloadSignedXml(inv)) {
              <button
                type="button"
                class="btn"
                [disabled]="downloadingKind() !== null"
                data-testid="download-xml-btn"
                (click)="download('signed-document')"
              >
                {{ downloadingKind() === 'signed-document' ? i18n.messages().downloadBusy : i18n.messages().downloadXmlBtn }}
              </button>
            }
            @if (inv.status === 'Registered') {
              <button
                type="button"
                class="btn"
                [disabled]="downloadingKind() !== null"
                data-testid="download-receipt-btn"
                (click)="download('registration-receipt')"
              >
                {{ downloadingKind() === 'registration-receipt' ? i18n.messages().downloadBusy : i18n.messages().downloadReceiptBtn }}
              </button>
            }
          </div>

          @if (lastDownload(); as dl) {
            <div class="alert alert--info dl-notice" role="status" data-testid="download-notice">
              <div>
                <strong>{{ i18n.messages().downloadSuccessPrefix }}</strong>
                <span class="mono">{{ dl.filename }}</span>
              </div>
              @if (dl.mockProfile) {
                <div>
                  {{ i18n.messages().downloadMockProfileLabel }}:
                  <span class="mono">{{ dl.mockProfile }}</span>
                </div>
              }
              @if (dl.mockNotice) {
                <div>
                  {{ i18n.messages().downloadMockNoticeLabel }}:
                  <span class="mono">{{ dl.mockNotice }}</span>
                </div>
              }
              @if (dl.documentProfile) {
                <div>
                  {{ i18n.messages().downloadDocProfileLabel }}:
                  <span class="mono">{{ dl.documentProfile }}</span>
                </div>
              }
            </div>
          }
        </article>

        <article class="card">
          <h2 class="card-title">{{ i18n.messages().detailLinesSection }}</h2>
          <div class="table-wrap" tabindex="0">
            <table class="data-table">
              <thead>
                <tr>
                  <th scope="col">{{ i18n.messages().lineDescription }}</th>
                  <th scope="col" class="num">{{ i18n.messages().lineQty }}</th>
                  <th scope="col" class="num">{{ i18n.messages().lineUnitPrice }}</th>
                  <th scope="col" class="num">{{ i18n.messages().lineVatRate }}</th>
                  <th scope="col" class="num">{{ i18n.messages().lineNetAmount }}</th>
                  <th scope="col" class="num">{{ i18n.messages().lineVatAmount }}</th>
                </tr>
              </thead>
              <tbody>
                @for (line of inv.lines; track line.id) {
                  <tr>
                    <td>{{ line.description }}</td>
                    <td class="num">{{ line.quantity }}</td>
                    <td class="num">{{ formatMoney(line.unitPriceExclTax) }}</td>
                    <td class="num">{{ formatVatPercent(line.vatRate) }}</td>
                    <td class="num">{{ formatMoney(line.netAmount) }}</td>
                    <td class="num">{{ formatMoney(line.vatAmount) }}</td>
                  </tr>
                }
              </tbody>
            </table>
          </div>
        </article>

        @if (inv.totals; as totals) {
          <article class="card">
            <h2 class="card-title">{{ i18n.messages().detailTotalsSection }}</h2>
            @if (totals.vatSummaries.length > 0) {
              <div class="table-wrap vat-gap">
                <table class="data-table">
                  <thead>
                    <tr>
                      <th scope="col">{{ i18n.messages().lineVatRate }}</th>
                      <th scope="col" class="num">{{ i18n.messages().totalsTaxableBase }}</th>
                      <th scope="col" class="num">{{ i18n.messages().lineVatAmount }}</th>
                    </tr>
                  </thead>
                  <tbody>
                    @for (vat of totals.vatSummaries; track vat.vatRate) {
                      <tr>
                        <td>{{ formatVatPercent(vat.vatRate) }}</td>
                        <td class="num">{{ formatMoney(vat.taxableAmount) }}</td>
                        <td class="num">{{ formatMoney(vat.vatAmount) }}</td>
                      </tr>
                    }
                  </tbody>
                </table>
              </div>
            }
            <dl class="kv totals-kv">
              <dt>{{ i18n.messages().colExclTax }}</dt>
              <dd class="num">{{ formatMoney(totals.totalExclTax) }}</dd>
              <dt>{{ i18n.messages().colVat }}</dt>
              <dd class="num">{{ formatMoney(totals.totalVat) }}</dd>
              <dt>{{ i18n.messages().totalsFiscalStamp }}</dt>
              <dd class="num">{{ formatMoney(totals.fiscalStamp) }}</dd>
              <dt><strong>{{ i18n.messages().colTotalTtc }}</strong></dt>
              <dd class="num"><strong>{{ formatMoney(totals.totalPayable) }}</strong></dd>
            </dl>
          </article>
        }
      }
    </section>
  `,
  styles: `
    .detail { display: flex; flex-direction: column; gap: 1rem; }
    .back-link { font-size: 0.88rem; font-weight: 600; text-decoration: none; }
    .detail__title-row { display: flex; flex-wrap: wrap; align-items: center; gap: 0.75rem; margin-top: 0.35rem; }
    .detail__title-row h1 { margin: 0; font-size: 1.35rem; }
    .detail__alert { display: flex; justify-content: space-between; align-items: center; gap: 0.75rem; }
    .detail__grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(18rem, 1fr)); gap: 1rem; }
    .kv { display: grid; grid-template-columns: minmax(8rem, auto) 1fr; gap: 0.35rem 1rem; margin: 0; font-size: 0.88rem; }
    .kv dt { color: var(--muted); font-weight: 600; }
    .kv dd { margin: 0; word-break: break-word; }
    .section-gap { margin-top: 1.15rem; }
    .strong-ref { font-weight: 700; color: var(--primary); }
    .hash-wrap { font-size: 0.76rem; }
    .action-bar { display: flex; flex-wrap: wrap; gap: 0.65rem; }
    .confirm-box { margin-top: 0.9rem; }
    .confirm-box__title { margin: 0 0 0.3rem; font-size: 0.95rem; }
    .confirm-box__body { margin: 0 0 0.75rem; }
    .confirm-box__actions { display: flex; gap: 0.5rem; }
    .card-head-row { display: flex; flex-wrap: wrap; justify-content: space-between; align-items: center; gap: 0.5rem; margin-bottom: 0.5rem; }
    .card-head-row .card-title { margin: 0; }
    .sub-banner, .dl-notice { margin-top: 0.75rem; display: flex; flex-direction: column; gap: 0.2rem; }
    .table-wrap { overflow-x: auto; }
    .vat-gap { margin-bottom: 0.85rem; }
    .data-table { width: 100%; border-collapse: collapse; font-size: 0.87rem; }
    .data-table th, .data-table td { padding: 0.6rem 0.75rem; text-align: left; border-bottom: 1px solid var(--border); }
    .data-table th { color: var(--muted); font-size: 0.76rem; text-transform: uppercase; background: var(--surface-subtle); }
    .data-table .num { text-align: right; }
    .totals-kv { max-width: 22rem; margin-left: auto; }
  `,
})
export class InvoiceDetailComponent implements OnInit {
  private readonly route = inject(ActivatedRoute);
  private readonly destroyRef = inject(DestroyRef);
  private readonly invoiceApi = inject(InvoiceApiService);
  private readonly saver = inject(DocumentSaverService);
  private readonly errorMapper = inject(ApiErrorMapper);
  private readonly auth = inject(AuthService);
  protected readonly i18n = inject(I18nService);

  private readonly stopPolling$ = new Subject<void>();
  private currentInvoiceId = '';

  protected readonly loading = signal(false);
  protected readonly error = signal<MappedUiError | null>(null);
  protected readonly invoice = signal<InvoiceDetailResponse | null>(null);
  protected readonly etag = signal<string | null>(null);
  protected readonly confirmingAction = signal<PendingConfirmAction | null>(null);
  protected readonly busyAction = signal<PendingConfirmAction | null>(null);
  protected readonly polling = signal(false);
  protected readonly pollingTimedOut = signal(false);
  protected readonly submissionStatus = signal<SubmissionStatusResponse | null>(null);
  protected readonly downloadingKind = signal<DownloadableDocumentKind | null>(null);
  protected readonly lastDownload = signal<DownloadedDocumentResult | null>(null);

  protected readonly canWrite = computed(() =>
    this.auth.hasAnyRole(['Admin', 'Accountant']),
  );

  protected hasVisibleActions(inv: InvoiceDetailResponse): boolean {
    if (!this.canWrite() || this.confirmingAction() !== null) {
      return true;
    }
    return inv.status === 'Draft' || inv.status === 'Issued' || inv.status === 'Signed';
  }

  constructor() {
    this.destroyRef.onDestroy(() => this.cancelPolling());
  }

  ngOnInit(): void {
    this.route.paramMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((params) => {
      const id = params.get('id')?.trim() ?? '';
      this.currentInvoiceId = id;
      this.cancelPolling();
      this.pollingTimedOut.set(false);
      this.submissionStatus.set(null);
      this.lastDownload.set(null);
      this.confirmingAction.set(null);
      if (id) {
        this.loadDetail(id);
      }
    });
  }

  protected reload(): void {
    if (this.currentInvoiceId) {
      this.loadDetail(this.currentInvoiceId);
    }
  }

  protected requestConfirm(action: PendingConfirmAction): void {
    this.error.set(null);
    this.confirmingAction.set(action);
  }

  protected cancelConfirm(): void {
    this.confirmingAction.set(null);
  }

  protected confirmBody(action: PendingConfirmAction): string {
    const m = this.i18n.messages();
    if (action === 'issue') {
      return m.confirmIssueBody;
    }
    if (action === 'sign') {
      return m.confirmSignBody;
    }
    return m.confirmSubmitBody;
  }

  protected executeConfirmedAction(): void {
    const action = this.confirmingAction();
    const inv = this.invoice();
    if (!action || !inv || this.busyAction() !== null) {
      return;
    }

    this.busyAction.set(action);
    this.error.set(null);

    if (action === 'issue') {
      this.invoiceApi
        .issueInvoice(inv.id)
        .pipe(finalize(() => this.busyAction.set(null)))
        .subscribe({
          next: (res) => {
            this.invoice.set(res.data);
            this.etag.set(res.etag);
            this.confirmingAction.set(null);
          },
          error: (err: unknown) => {
            this.confirmingAction.set(null);
            this.error.set(this.errorMapper.mapError(err));
          },
        });
      return;
    }

    if (action === 'sign') {
      this.invoiceApi
        .signInvoice(inv.id)
        .pipe(finalize(() => this.busyAction.set(null)))
        .subscribe({
          next: () => {
            this.confirmingAction.set(null);
            this.loadDetail(inv.id);
          },
          error: (err: unknown) => {
            this.confirmingAction.set(null);
            this.error.set(this.errorMapper.mapError(err));
          },
        });
      return;
    }

    this.invoiceApi
      .submitInvoice(inv.id)
      .pipe(finalize(() => this.busyAction.set(null)))
      .subscribe({
        next: () => {
          this.confirmingAction.set(null);
          this.loadDetail(inv.id, true);
        },
        error: (err: unknown) => {
          this.confirmingAction.set(null);
          this.error.set(this.errorMapper.mapError(err));
        },
      });
  }

  protected refreshSubmission(): void {
    const inv = this.invoice();
    if (inv) {
      this.startPolling(inv.id);
    }
  }

  protected canDownloadSignedXml(inv: InvoiceDetailResponse): boolean {
    return (
      Boolean(inv.signedAt) ||
      inv.status === 'Signed' ||
      inv.status === 'Submitted' ||
      inv.status === 'Registered'
    );
  }

  protected download(kind: DownloadableDocumentKind): void {
    const inv = this.invoice();
    if (!inv || this.downloadingKind() !== null) {
      return;
    }

    this.downloadingKind.set(kind);
    this.error.set(null);

    this.invoiceApi
      .downloadDocument(inv.id, kind, inv.number)
      .pipe(finalize(() => this.downloadingKind.set(null)))
      .subscribe({
        next: (result) => {
          const savedName = this.saver.saveBlob(result.blob, result.filename);
          this.lastDownload.set({
            ...result,
            filename: savedName,
          });
        },
        error: (err: unknown) => {
          void this.errorMapper.mapErrorAsync(err).then((mapped) => {
            this.error.set(mapped);
          });
        },
      });
  }

  protected formatMoney(value: number | string | null | undefined): string {
    return formatTnd(value, this.i18n.locale());
  }

  protected formatVatPercent(vatRate: number | string): string {
    const parsed = Number(vatRate);
    return Number.isFinite(parsed) ? `${(parsed * 100).toFixed(0)} %` : String(vatRate);
  }

  private loadDetail(id: string, forceStartPoll = false): void {
    this.loading.set(true);
    this.error.set(null);

    this.invoiceApi
      .getInvoice(id)
      .pipe(
        takeUntilDestroyed(this.destroyRef),
        finalize(() => this.loading.set(false)),
      )
      .subscribe({
        next: (res) => {
          this.invoice.set(res.data);
          this.etag.set(res.etag);
          if (forceStartPoll || res.data.status === 'Submitted') {
            this.startPolling(res.data.id);
          }
        },
        error: (err: unknown) => {
          this.invoice.set(null);
          this.error.set(this.errorMapper.mapError(err));
        },
      });
  }

  private startPolling(invoiceId: string): void {
    this.cancelPolling();
    this.pollingTimedOut.set(false);
    this.polling.set(true);

    this.invoiceApi
      .pollSubmissionStatus(invoiceId)
      .pipe(
        takeUntil(this.stopPolling$),
        takeUntilDestroyed(this.destroyRef),
        finalize(() => this.polling.set(false)),
      )
      .subscribe({
        next: (status) => {
          this.submissionStatus.set(status);
          if (TERMINAL_SUBMISSION_STATES.has(status.state)) {
            this.pollingTimedOut.set(false);
            this.polling.set(false);
            this.refreshDetailSilently(invoiceId);
          }
        },
        error: (err: unknown) => {
          if (err instanceof SubmissionPollingTimeoutError) {
            this.pollingTimedOut.set(true);
            return;
          }
          this.error.set(this.errorMapper.mapError(err));
        },
      });
  }

  private refreshDetailSilently(invoiceId: string): void {
    this.invoiceApi
      .getInvoice(invoiceId)
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: (res) => {
          this.invoice.set(res.data);
          this.etag.set(res.etag);
        },
        error: () => undefined,
      });
  }

  private cancelPolling(): void {
    this.stopPolling$.next();
    this.polling.set(false);
  }
}
