import { TestBed } from '@angular/core/testing';
import { InvoiceStatus } from '../../api/api.models';
import { I18nService } from '../../core/i18n/i18n.service';
import { StatusBadgeComponent } from './status-badge.component';

describe('StatusBadgeComponent', () => {
  it('renders localized label and CSS modifier class for every InvoiceStatus enum value', () => {
    const statuses: readonly InvoiceStatus[] = [
      'Draft',
      'Issued',
      'Signed',
      'Submitted',
      'Registered',
      'Rejected',
    ];

    const i18n = TestBed.inject(I18nService);

    for (const status of statuses) {
      i18n.setLocale('en');
      const fixture = TestBed.createComponent(StatusBadgeComponent);
      fixture.componentRef.setInput('status', status);
      fixture.detectChanges();

      const badge = (fixture.nativeElement as HTMLElement).querySelector('span');
      expect(badge?.className).toContain(`badge--${status.toLowerCase()}`);
      expect(badge?.textContent?.trim()).toBe(status);

      i18n.setLocale('fr');
      fixture.detectChanges();
      expect(badge?.textContent?.trim()).toBe(i18n.statusLabel(status));
    }
  });
});
