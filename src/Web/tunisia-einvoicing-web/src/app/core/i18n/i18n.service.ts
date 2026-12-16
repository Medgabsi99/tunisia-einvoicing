import { DOCUMENT } from '@angular/common';
import { computed, inject, Injectable, signal } from '@angular/core';
import { InvoiceStatus, SubmissionState, UserRoleName } from '../../api/api.models';
import { SupportedLocale, TRANSLATIONS, TranslationCatalog } from './translations';

@Injectable({ providedIn: 'root' })
export class I18nService {
  private readonly document = inject(DOCUMENT);
  private readonly localeSignal = signal<SupportedLocale>('fr');

  readonly locale = this.localeSignal.asReadonly();
  readonly messages = computed<TranslationCatalog>(() => TRANSLATIONS[this.localeSignal()]);

  constructor() {
    this.syncDocumentLang(this.localeSignal());
  }

  setLocale(locale: SupportedLocale): void {
    this.localeSignal.set(locale);
    this.syncDocumentLang(locale);
  }

  toggleLocale(): void {
    this.setLocale(this.localeSignal() === 'fr' ? 'en' : 'fr');
  }

  statusLabel(status: InvoiceStatus | string): string {
    const m = this.messages();
    switch (status) {
      case 'Draft':
        return m.statusDraft;
      case 'Issued':
        return m.statusIssued;
      case 'Signed':
        return m.statusSigned;
      case 'Submitted':
        return m.statusSubmitted;
      case 'Registered':
        return m.statusRegistered;
      case 'Rejected':
        return m.statusRejected;
      default:
        return status;
    }
  }

  submissionStateLabel(state: SubmissionState | string): string {
    const m = this.messages();
    switch (state) {
      case 'Pending':
        return m.submissionStatePending;
      case 'InFlight':
        return m.submissionStateInFlight;
      case 'Succeeded':
        return m.submissionStateSucceeded;
      case 'Rejected':
        return m.submissionStateRejected;
      case 'DeadLettered':
        return m.submissionStateDeadLettered;
      default:
        return state;
    }
  }

  roleLabel(role: UserRoleName | null): string {
    const m = this.messages();
    switch (role) {
      case 'Admin':
        return m.roleAdmin;
      case 'Accountant':
        return m.roleAccountant;
      case 'Auditor':
        return m.roleAuditor;
      default:
        return '';
    }
  }

  formatSummary(page: number, totalPages: number, total: number): string {
    return this.messages()
      .paginationSummary.replace('{page}', String(page))
      .replace('{totalPages}', String(totalPages))
      .replace('{total}', String(total));
  }

  formatLineCount(count: number): string {
    return this.messages().formLineCountLabel.replace('{count}', String(count));
  }

  private syncDocumentLang(locale: SupportedLocale): void {
    if (this.document?.documentElement) {
      this.document.documentElement.lang = locale;
    }
  }
}
