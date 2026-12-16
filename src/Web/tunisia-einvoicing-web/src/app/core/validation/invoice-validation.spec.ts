import {
  generateIdempotencyKey,
  hasAtMostThreeDecimals,
  isValidIsoDateString,
  isValidMatriculeFiscalFormat,
} from './invoice-validation';

describe('invoice-validation helpers', () => {
  it('validates canonical slashed and compact Tunisian Matricule Fiscal hints cleanly', () => {
    expect(isValidMatriculeFiscalFormat('1234567/A/A/M/000')).toBe(true);
    expect(isValidMatriculeFiscalFormat('7654321/B/B/M/000')).toBe(true);
    expect(isValidMatriculeFiscalFormat('1234567AAM000')).toBe(true);

    // Disallowed check letters (I, O, U) and malformed formats
    expect(isValidMatriculeFiscalFormat('1234567/I/A/M/000')).toBe(false);
    expect(isValidMatriculeFiscalFormat('1234567/A/Z/M/000')).toBe(false);
    expect(isValidMatriculeFiscalFormat('123456/A/A/M/000')).toBe(false);
    expect(isValidMatriculeFiscalFormat('')).toBe(false);
  });

  it('validates decimal scale <= 3, ISO dates, and safe Idempotency-Key format', () => {
    expect(hasAtMostThreeDecimals(10)).toBe(true);
    expect(hasAtMostThreeDecimals(12.345)).toBe(true);
    expect(hasAtMostThreeDecimals(12.3456)).toBe(false);

    expect(isValidIsoDateString('2026-12-09')).toBe(true);
    expect(isValidIsoDateString('2026-02-30')).toBe(false);
    expect(isValidIsoDateString('1999-12-31')).toBe(false);

    const key = generateIdempotencyKey();
    expect(key).toMatch(/^[A-Za-z0-9_-]{16,64}$/);
  });
});
