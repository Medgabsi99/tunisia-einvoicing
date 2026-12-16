import { ChangeDetectionStrategy, Component, computed, inject, OnInit, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { finalize } from 'rxjs';
import { TenantProfileResponse } from '../../api/api.models';
import { AuthService } from '../../core/auth/auth.service';
import { ApiErrorMapper } from '../../core/errors/api-error-mapper';
import { MappedUiError } from '../../core/errors/problem-details';
import { I18nService } from '../../core/i18n/i18n.service';
import {
  isValidMatriculeFiscalFormat,
  MATRICULE_FISCAL_EXAMPLE,
  MAX_ADDRESS_LENGTH,
  MAX_MATRICULE_LENGTH,
  MAX_NAME_LENGTH,
} from '../../core/validation/invoice-validation';
import { TenantApiService } from './tenant-api.service';

@Component({
  selector: 'app-tenant-profile',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [FormsModule],
  template: `
    <section class="tenant-page" [attr.aria-busy]="loading() || saving()">
      <div class="tenant-page__head">
        <h1>{{ i18n.messages().tenantProfileTitle }}</h1>
        <p class="muted">{{ i18n.messages().tenantProfileSubtitle }}</p>
      </div>

      @if (loading()) {
        <div class="card" role="status">{{ i18n.messages().stateLoading }}</div>
      } @else {
        @if (error(); as err) {
          <div class="alert alert--error" role="alert" data-testid="tenant-error-alert">
            <p class="alert__title">{{ err.message }}</p>
            @if (err.code === 'invoice.precondition_failed' || err.code === 'invoice.precondition_required') {
              <button type="button" class="btn" (click)="loadProfile()">
                {{ i18n.messages().formReloadLatest }}
              </button>
            }
          </div>
        }

        @if (savedBanner()) {
          <div class="alert alert--success" role="status" data-testid="tenant-saved-alert">
            {{ i18n.messages().tenantProfileSaved }}
          </div>
        }

        @if (notConfigured() && !canEdit()) {
          <div class="card" role="status">
            {{ i18n.messages().tenantProfileMissingNotice }}
          </div>
        } @else if (!canEdit() && profile(); as prof) {
          <article class="card" data-testid="tenant-readonly-card">
            <p class="alert alert--info">{{ i18n.messages().tenantProfileReadOnlyNotice }}</p>
            <dl class="kv">
              <dt>{{ i18n.messages().detailLegalName }}</dt>
              <dd>{{ prof.legalName }}</dd>
              <dt>{{ i18n.messages().detailMatriculeFiscal }}</dt>
              <dd class="mono">{{ prof.matriculeFiscal }}</dd>
              <dt>{{ i18n.messages().detailAddress }}</dt>
              <dd>{{ prof.address }}</dd>
              <dt>{{ i18n.messages().tenantProfileUpdatedAt }}</dt>
              <dd class="mono">{{ prof.updatedAt }}</dd>
            </dl>
          </article>
        } @else if (canEdit()) {
          @if (notConfigured()) {
            <p class="alert alert--info">{{ i18n.messages().tenantProfileMissingNotice }}</p>
          }

          <form class="card form-stack" novalidate (ngSubmit)="saveProfile()">
            <p class="field-hint">{{ i18n.messages().tenantProfileMatriculeLockedHint }}</p>

            @if (etag()) {
              <p class="field-hint">
                {{ i18n.messages().detailEtagLabel }}:
                <span class="mono">{{ etag() }}</span>
              </p>
            }

            <div class="field">
              <label for="tenantLegalName">{{ i18n.messages().detailLegalName }}</label>
              <input
                id="tenantLegalName"
                name="legalName"
                type="text"
                [maxlength]="maxNameLength"
                required
                [ngModel]="legalName()"
                (ngModelChange)="legalName.set($event)"
              />
              @if (showClientErrors() && !legalNameValid()) {
                <p class="field-error">{{ i18n.messages().formErrCustomerName }}</p>
              }
            </div>

            <div class="field">
              <label for="tenantMf">{{ i18n.messages().detailMatriculeFiscal }}</label>
              <input
                id="tenantMf"
                name="matriculeFiscal"
                type="text"
                [maxlength]="maxMatriculeLength"
                [placeholder]="mfExample"
                [readonly]="matriculeLocked()"
                [attr.disabled]="matriculeLocked() ? '' : null"
                [attr.aria-disabled]="matriculeLocked() ? 'true' : null"
                required
                [ngModel]="matriculeFiscal()"
                (ngModelChange)="matriculeFiscal.set($event)"
              />
              <p class="field-hint">{{ i18n.messages().formMfHint }}</p>
              @if (showClientErrors() && !matriculeValid()) {
                <p class="field-error">{{ i18n.messages().formErrMfFormat }}</p>
              }
            </div>

            <div class="field">
              <label for="tenantAddress">{{ i18n.messages().detailAddress }}</label>
              <input
                id="tenantAddress"
                name="address"
                type="text"
                [maxlength]="maxAddressLength"
                required
                [ngModel]="address()"
                (ngModelChange)="address.set($event)"
              />
              @if (showClientErrors() && !addressValid()) {
                <p class="field-error">{{ i18n.messages().formErrCustomerAddress }}</p>
              }
            </div>

            <div class="form-actions">
              <button
                type="submit"
                class="btn btn--primary"
                [disabled]="saving()"
                data-testid="tenant-save-btn"
              >
                {{ saving() ? i18n.messages().tenantProfileSaving : i18n.messages().tenantProfileSave }}
              </button>
            </div>
          </form>
        }
      }
    </section>
  `,
  styles: `
    .tenant-page { display: flex; flex-direction: column; gap: 1rem; max-width: 44rem; }
    .tenant-page__head h1 { margin: 0 0 0.2rem; font-size: 1.35rem; }
    .tenant-page__head p { margin: 0; }
    .form-stack { display: flex; flex-direction: column; gap: 0.9rem; }
    .field { display: flex; flex-direction: column; gap: 0.25rem; }
    .field label { font-size: 0.82rem; font-weight: 600; color: var(--muted); }
    .field input { padding: 0.48rem 0.65rem; border: 1px solid var(--border); border-radius: 6px; }
    .form-actions { display: flex; justify-content: flex-end; }
    .kv { display: grid; grid-template-columns: minmax(9rem, auto) 1fr; gap: 0.4rem 1rem; margin: 1rem 0 0; font-size: 0.9rem; }
    .kv dt { font-weight: 600; color: var(--muted); }
    .kv dd { margin: 0; }
    .alert__title { margin: 0 0 0.45rem; font-weight: 600; }
  `,
})
export class TenantProfileComponent implements OnInit {
  private readonly tenantApi = inject(TenantApiService);
  private readonly auth = inject(AuthService);
  private readonly errorMapper = inject(ApiErrorMapper);
  protected readonly i18n = inject(I18nService);

  protected readonly maxNameLength = MAX_NAME_LENGTH;
  protected readonly maxAddressLength = MAX_ADDRESS_LENGTH;
  protected readonly maxMatriculeLength = MAX_MATRICULE_LENGTH;
  protected readonly mfExample = MATRICULE_FISCAL_EXAMPLE;

  protected readonly canEdit = computed(() => this.auth.hasAnyRole(['Admin']));
  protected readonly loading = signal(false);
  protected readonly saving = signal(false);
  protected readonly notConfigured = signal(false);
  protected readonly savedBanner = signal(false);
  protected readonly matriculeLocked = signal(false);
  protected readonly showClientErrors = signal(false);

  protected readonly profile = signal<TenantProfileResponse | null>(null);
  protected readonly etag = signal<string | null>(null);
  protected readonly error = signal<MappedUiError | null>(null);

  protected readonly legalName = signal('');
  protected readonly matriculeFiscal = signal('');
  protected readonly address = signal('');

  ngOnInit(): void {
    this.loadProfile();
  }

  protected loadProfile(): void {
    this.loading.set(true);
    this.error.set(null);
    this.savedBanner.set(false);

    this.tenantApi
      .getProfile()
      .pipe(finalize(() => this.loading.set(false)))
      .subscribe({
        next: (res) => {
          this.notConfigured.set(false);
          this.profile.set(res.data);
          this.etag.set(res.etag);
          this.legalName.set(res.data.legalName);
          this.matriculeFiscal.set(res.data.matriculeFiscal);
          this.address.set(res.data.address);
        },
        error: (err: unknown) => {
          const mapped = this.errorMapper.mapError(err);
          if (mapped.code === 'tenant.profile_not_found') {
            this.notConfigured.set(true);
            this.profile.set(null);
            this.etag.set(null);
            return;
          }
          this.error.set(mapped);
        },
      });
  }

  protected legalNameValid(): boolean {
    const len = this.legalName().trim().length;
    return len > 0 && len <= MAX_NAME_LENGTH;
  }

  protected matriculeValid(): boolean {
    return isValidMatriculeFiscalFormat(this.matriculeFiscal());
  }

  protected addressValid(): boolean {
    const len = this.address().trim().length;
    return len > 0 && len <= MAX_ADDRESS_LENGTH;
  }

  protected saveProfile(): void {
    if (!this.canEdit() || this.saving()) {
      return;
    }

    this.showClientErrors.set(true);
    this.error.set(null);
    this.savedBanner.set(false);

    if (!this.legalNameValid() || !this.matriculeValid() || !this.addressValid()) {
      return;
    }

    this.saving.set(true);
    this.tenantApi
      .upsertProfile(
        {
          legalName: this.legalName().trim(),
          matriculeFiscal: this.matriculeFiscal().trim(),
          address: this.address().trim(),
        },
        this.etag(),
      )
      .pipe(finalize(() => this.saving.set(false)))
      .subscribe({
        next: (res) => {
          this.notConfigured.set(false);
          this.profile.set(res.data);
          this.etag.set(res.etag);
          this.legalName.set(res.data.legalName);
          this.matriculeFiscal.set(res.data.matriculeFiscal);
          this.address.set(res.data.address);
          this.savedBanner.set(true);
        },
        error: (err: unknown) => {
          const mapped = this.errorMapper.mapError(err);
          if (mapped.code === 'tenant.matricule_locked') {
            this.matriculeLocked.set(true);
            const originalMf = this.profile()?.matriculeFiscal;
            if (originalMf) {
              this.matriculeFiscal.set(originalMf);
            }
          }
          this.error.set(mapped);
        },
      });
  }
}
