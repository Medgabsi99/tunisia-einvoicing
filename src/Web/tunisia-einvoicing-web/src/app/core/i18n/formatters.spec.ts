import { formatTnd } from './formatters';

describe('formatTnd', () => {
  it('formats numbers and numeric strings with strictly 3 decimal places and TND suffix', () => {
    expect(formatTnd(0, 'en')).toBe('0.000 TND');
    expect(formatTnd(-0, 'en')).toBe('0.000 TND');
    expect(formatTnd(125.5, 'en')).toBe('125.500 TND');
    expect(formatTnd('1234.567', 'en')).toBe('1,234.567 TND');

    const frFormatted = formatTnd(1234.5, 'fr');
    expect(frFormatted).toContain('500');
    expect(frFormatted).toMatch(/TND$/);
  });

  it('returns an em dash placeholder for null, undefined, empty, or invalid numbers', () => {
    expect(formatTnd(null, 'fr')).toBe('—');
    expect(formatTnd(undefined, 'en')).toBe('—');
    expect(formatTnd('', 'en')).toBe('—');
    expect(formatTnd('not-a-number', 'fr')).toBe('—');
  });
});
