export const MAX_INVOICE_LINES = 500;
export const MAX_LINE_DESCRIPTION_LENGTH = 500;
export const MAX_NAME_LENGTH = 200;
export const MAX_ADDRESS_LENGTH = 250;
export const MAX_MATRICULE_LENGTH = 20;
export const MAX_MONETARY_VALUE = 999_999_999;

export const SEEDED_VAT_RATES: readonly { readonly value: number; readonly label: string }[] = [
  { value: 0.19, label: '19 % (0.19)' },
  { value: 0.13, label: '13 % (0.13)' },
  { value: 0.07, label: '7 % (0.07)' },
];

export const MATRICULE_FISCAL_EXAMPLE = '1234567/A/A/M/000';

// Mirrors TunisiaEInvoicing.Modules.Taxation.MatriculeFiscal (slashed 17 chars or compact 13 chars; server remains authoritative)
const SLASHED_MF_REGEX = /^\d{7}\/[A-HJ-NP-TV-Z]\/[ABPDN]\/[MCPNE]\/\d{3}$/;
const COMPACT_MF_REGEX = /^\d{7}[A-HJ-NP-TV-Z][ABPDN][MCPNE]\d{3}$/;

export function isValidMatriculeFiscalFormat(raw: string): boolean {
  const normalized = raw.trim().toUpperCase();
  if (!normalized || normalized.length > MAX_MATRICULE_LENGTH) {
    return false;
  }
  return SLASHED_MF_REGEX.test(normalized) || COMPACT_MF_REGEX.test(normalized);
}

export function hasAtMostThreeDecimals(value: number): boolean {
  if (!Number.isFinite(value)) {
    return false;
  }
  return Math.abs(Math.round(value * 1000) - value * 1000) < 1e-6;
}

export function isValidIsoDateString(value: string): boolean {
  if (!/^\d{4}-\d{2}-\d{2}$/.test(value.trim())) {
    return false;
  }
  const year = Number(value.slice(0, 4));
  const month = Number(value.slice(5, 7));
  const day = Number(value.slice(8, 10));
  if (year < 2000 || year > 2999 || month < 1 || month > 12 || day < 1 || day > 31) {
    return false;
  }
  const date = new Date(Date.UTC(year, month - 1, day));
  return (
    date.getUTCFullYear() === year &&
    date.getUTCMonth() === month - 1 &&
    date.getUTCDate() === day
  );
}

export function todayUtcIsoDate(): string {
  return new Date().toISOString().slice(0, 10);
}

export function generateIdempotencyKey(): string {
  const randomUuid = globalThis.crypto?.randomUUID?.();
  if (randomUuid) {
    return `ui-${randomUuid.replace(/-/g, '')}`;
  }

  const bytes = new Uint8Array(16);
  if (globalThis.crypto?.getRandomValues) {
    globalThis.crypto.getRandomValues(bytes);
    const hex = Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('');
    return `ui-${hex}`;
  }

  return `ui-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 12)}`;
}
