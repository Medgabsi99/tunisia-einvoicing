import { SupportedLocale } from './translations';

const TND_FR_FORMATTER = new Intl.NumberFormat('fr-TN', {
  minimumFractionDigits: 3,
  maximumFractionDigits: 3,
});

const TND_EN_FORMATTER = new Intl.NumberFormat('en-US', {
  minimumFractionDigits: 3,
  maximumFractionDigits: 3,
});

/**
 * Formats monetary values in Tunisian Dinars (TND) with strictly 3 decimal places
 * matching backend precision conventions (ASSUMPTION A18 / ADR 0009).
 */
export function formatTnd(
  value: number | string | null | undefined,
  locale: SupportedLocale,
): string {
  if (value === null || value === undefined || value === '') {
    return '—';
  }

  const parsed = typeof value === 'number' ? value : Number(String(value).trim());
  if (!Number.isFinite(parsed)) {
    return '—';
  }

  const formatter = locale === 'fr' ? TND_FR_FORMATTER : TND_EN_FORMATTER;
  const normalized = Object.is(parsed, -0) ? 0 : parsed;
  return `${formatter.format(normalized)} TND`;
}
