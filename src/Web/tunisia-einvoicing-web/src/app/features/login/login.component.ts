import { ChangeDetectionStrategy, Component, inject, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { finalize } from 'rxjs';
import { AuthService } from '../../core/auth/auth.service';
import { sanitizeReturnUrl } from '../../core/auth/auth.tokens';
import { ApiErrorMapper } from '../../core/errors/api-error-mapper';
import { I18nService } from '../../core/i18n/i18n.service';
import { MockBannerComponent } from '../../layout/shell/mock-banner.component';

@Component({
  selector: 'app-login',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [ReactiveFormsModule, MockBannerComponent],
  template: `
    <div class="login-page">
      <app-mock-banner />

      <div class="login-page__topbar">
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
      </div>

      <main class="login-card" aria-labelledby="login-heading">
        <p class="login-card__eyebrow">{{ i18n.messages().appTitle }}</p>
        <h1 id="login-heading" class="login-card__title">{{ i18n.messages().loginHeading }}</h1>
        <p class="login-card__subtitle">{{ i18n.messages().loginSubtitle }}</p>

        @if (errorMessage()) {
          <div class="alert alert--error login-card__alert" role="alert">
            {{ errorMessage() }}
          </div>
        }

        <form [formGroup]="form" (ngSubmit)="onSubmit()" novalidate>
          <div class="field">
            <label for="login-email">{{ i18n.messages().loginEmailLabel }}</label>
            <input
              id="login-email"
              type="email"
              formControlName="email"
              autocomplete="email"
              [placeholder]="i18n.messages().loginEmailPlaceholder"
              [attr.aria-invalid]="showEmailError()"
            />
            @if (showEmailError()) {
              <p class="field__error">
                @if (form.controls.email.hasError('required')) {
                  {{ i18n.messages().loginEmailRequired }}
                } @else {
                  {{ i18n.messages().loginEmailInvalid }}
                }
              </p>
            }
          </div>

          <div class="field">
            <label for="login-password">{{ i18n.messages().loginPasswordLabel }}</label>
            <input
              id="login-password"
              type="password"
              formControlName="password"
              autocomplete="current-password"
              [attr.aria-invalid]="showPasswordError()"
            />
            @if (showPasswordError()) {
              <p class="field__error">{{ i18n.messages().loginPasswordRequired }}</p>
            }
          </div>

          <button
            type="submit"
            class="btn btn--primary login-card__submit"
            [disabled]="submitting()"
          >
            @if (submitting()) {
              {{ i18n.messages().loginSubmitting }}
            } @else {
              {{ i18n.messages().loginSubmit }}
            }
          </button>
        </form>

        <p class="login-card__note">{{ i18n.messages().loginSessionNote }}</p>
      </main>
    </div>
  `,
  styles: `
    .login-page {
      min-height: 100vh;
      display: flex;
      flex-direction: column;
    }

    .login-page__topbar {
      display: flex;
      justify-content: flex-end;
      padding: 1rem 1.5rem 0;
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

    .login-card {
      width: min(28rem, calc(100% - 2rem));
      margin: 2.5rem auto;
      padding: 2rem;
      background: var(--surface);
      border: 1px solid var(--border);
      border-radius: var(--radius);
      box-shadow: 0 4px 18px rgba(15, 23, 42, 0.06);
    }

    .login-card__eyebrow {
      margin: 0 0 0.25rem;
      font-size: 0.8rem;
      font-weight: 700;
      text-transform: uppercase;
      letter-spacing: 0.05em;
      color: var(--primary);
    }

    .login-card__title {
      margin: 0 0 0.4rem;
      font-size: 1.4rem;
    }

    .login-card__subtitle {
      margin: 0 0 1.25rem;
      color: var(--muted);
      font-size: 0.9rem;
    }

    .login-card__alert {
      margin-bottom: 1rem;
    }

    .field {
      display: flex;
      flex-direction: column;
      gap: 0.35rem;
      margin-bottom: 1rem;

      label {
        font-size: 0.875rem;
        font-weight: 600;
      }

      input {
        padding: 0.55rem 0.75rem;
        border: 1px solid var(--border);
        border-radius: 6px;
        background: var(--surface);
        color: var(--ink);
      }
    }

    .field__error {
      margin: 0;
      font-size: 0.8rem;
      color: var(--danger-ink);
    }

    .login-card__submit {
      width: 100%;
      margin-top: 0.25rem;
      padding: 0.65rem 1rem;
    }

    .login-card__note {
      margin: 1rem 0 0;
      font-size: 0.78rem;
      color: var(--muted);
    }
  `,
})
export class LoginComponent {
  private readonly fb = inject(FormBuilder);
  private readonly auth = inject(AuthService);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);
  private readonly errorMapper = inject(ApiErrorMapper);
  protected readonly i18n = inject(I18nService);

  protected readonly submitting = signal(false);
  protected readonly submitted = signal(false);
  protected readonly errorMessage = signal<string | null>(null);

  protected readonly form = this.fb.nonNullable.group({
    email: ['', [Validators.required, Validators.email, Validators.maxLength(254)]],
    password: ['', [Validators.required, Validators.maxLength(128)]],
  });

  protected showEmailError(): boolean {
    const ctrl = this.form.controls.email;
    return ctrl.invalid && (ctrl.touched || this.submitted());
  }

  protected showPasswordError(): boolean {
    const ctrl = this.form.controls.password;
    return ctrl.invalid && (ctrl.touched || this.submitted());
  }

  protected onSubmit(): void {
    this.submitted.set(true);
    this.errorMessage.set(null);

    if (this.form.invalid || this.submitting()) {
      return;
    }

    const { email, password } = this.form.getRawValue();
    this.submitting.set(true);

    this.auth
      .login(email, password)
      .pipe(finalize(() => this.submitting.set(false)))
      .subscribe({
        next: () => {
          const rawReturnUrl = this.route.snapshot.queryParamMap.get('returnUrl');
          const safeTarget = sanitizeReturnUrl(rawReturnUrl);
          void this.router.navigateByUrl(safeTarget);
        },
        error: (err: unknown) => {
          const mapped = this.errorMapper.mapError(err, { context: 'login' });
          this.errorMessage.set(mapped.message);
        },
      });
  }
}
