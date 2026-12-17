import { HttpErrorResponse, HttpHeaders } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import problemCodes from '../../../../openapi/problem-codes.json';
import { ApiErrorMapper } from './api-error-mapper';
import { CLIENT_ONLY_CODES, PROBLEM_CODE_MESSAGES } from './problem-details';

describe('ApiErrorMapper', () => {
  let mapper: ApiErrorMapper;

  beforeEach(() => {
    TestBed.configureTestingModule({});
    mapper = TestBed.inject(ApiErrorMapper);
  });

  it('covers every API code in problem-codes.json with non-empty FR/EN messages and no orphans', () => {
    const apiCodes: readonly string[] = problemCodes;
    expect(apiCodes.length).toBeGreaterThan(0);

    for (const code of apiCodes) {
      const entry = PROBLEM_CODE_MESSAGES[code];
      expect(entry, `Missing PROBLEM_CODE_MESSAGES entry for API code "${code}"`).toBeDefined();
      expect(entry.fr.trim().length, `Empty FR message for "${code}"`).toBeGreaterThan(0);
      expect(entry.en.trim().length, `Empty EN message for "${code}"`).toBeGreaterThan(0);
    }

    const allowedCodes = new Set<string>([...apiCodes, ...CLIENT_ONLY_CODES]);
    for (const key of Object.keys(PROBLEM_CODE_MESSAGES)) {
      expect(
        allowedCodes.has(key),
        `Orphan PROBLEM_CODE_MESSAGES key "${key}" is in neither problem-codes.json nor CLIENT_ONLY_CODES`,
      ).toBe(true);
    }

    for (const clientCode of CLIENT_ONLY_CODES) {
      expect(apiCodes).not.toContain(clientCode);
      const entry = PROBLEM_CODE_MESSAGES[clientCode];
      expect(entry, `Missing PROBLEM_CODE_MESSAGES entry for CLIENT_ONLY_CODES "${clientCode}"`).toBeDefined();
      expect(entry.fr.trim().length, `Empty FR message for "${clientCode}"`).toBeGreaterThan(0);
      expect(entry.en.trim().length, `Empty EN message for "${clientCode}"`).toBeGreaterThan(0);
    }

    for (const code of Object.keys(PROBLEM_CODE_MESSAGES)) {
      const httpErr = new HttpErrorResponse({
        status: 400,
        error: {
          title: 'Bad Request',
          status: 400,
          detail: '<script>alert("xss")</script> raw exception stack',
          code,
        },
      });

      const fr = mapper.mapError(httpErr, {}, 'fr');
      const en = mapper.mapError(httpErr, {}, 'en');

      expect(fr.code).toBe(code);
      expect(en.code).toBe(code);
      expect(fr.message).toBe(PROBLEM_CODE_MESSAGES[code].fr);
      expect(en.message).toBe(PROBLEM_CODE_MESSAGES[code].en);
      expect(fr.message).not.toContain('<script>');
      expect(en.message).not.toContain('<script>');
      expect(fr.message).not.toContain('raw exception');
    }
  });

  it('handles status-only ProblemDetails responses (401 login vs protected, 403, 429, 500, 0)', () => {
    const login401 = mapper.mapError(
      new HttpErrorResponse({ status: 401, error: { detail: 'Invalid email or password.' } }),
      { context: 'login' },
      'en',
    );
    expect(login401.code).toBe('auth.invalid_credentials');

    const protected401 = mapper.mapError(
      new HttpErrorResponse({ status: 401 }),
      { context: 'general' },
      'en',
    );
    expect(protected401.code).toBe('auth.unauthorized');

    const rateLimited = mapper.mapError(
      new HttpErrorResponse({ status: 429, error: { detail: 'Rate limit exceeded.' } }),
      { context: 'login' },
      'fr',
    );
    expect(rateLimited.code).toBe('auth.rate_limited');
    expect(rateLimited.message).toContain('Trop de tentatives');

    const forbidden = mapper.mapError(new HttpErrorResponse({ status: 403 }), {}, 'en');
    expect(forbidden.code).toBe('auth.forbidden');

    const network = mapper.mapError(new HttpErrorResponse({ status: 0 }), {}, 'en');
    expect(network.code).toBe('network.unreachable');

    const htmlError = mapper.mapError(
      new HttpErrorResponse({ status: 502, error: '<html><body><script>bad()</script></body></html>' }),
      {},
      'en',
    );
    expect(htmlError.code).toBe('server.internal_error');
    expect(htmlError.message).not.toContain('<html>');
  });

  it('unwraps Blob-wrapped ProblemDetails JSON responses cleanly in mapErrorAsync and extracts field errors', async () => {
    const problemBlob = new Blob(
      [
        JSON.stringify({
          status: 409,
          code: 'invoice.draft_pdf_not_allowed',
          detail: 'Draft has no legal number.',
        }),
      ],
      { type: 'application/problem+json' },
    );

    const mapped = await mapper.mapErrorAsync(
      new HttpErrorResponse({ status: 409, error: problemBlob }),
      {},
      'en',
    );
    expect(mapped.code).toBe('invoice.draft_pdf_not_allowed');
    expect(mapped.message).toContain('Draft');

    const fieldErrors = mapper.extractFieldErrors(
      new HttpErrorResponse({
        status: 400,
        error: {
          code: 'request.validation_failed',
          errors: {
            'customer.name': ['Customer name is required.'],
            'lines[0].vatRate': ['VAT rate must be between 0 and 1.'],
          },
        },
      }),
    );
    expect(fieldErrors.length).toBe(2);
    expect(fieldErrors[0].field).toBe('customer.name');
  });

  it('formats 429 rate_limit.exceeded with Retry-After seconds in FR and EN and ignores non-numeric values', () => {
    const withHeader = new HttpErrorResponse({
      status: 429,
      headers: new HttpHeaders({ 'Retry-After': '42' }),
      error: {
        status: 429,
        code: 'rate_limit.exceeded',
        detail: 'Rate limit exceeded. <script>bad()</script>',
      },
    });

    const fr = mapper.mapError(withHeader, { context: 'general' }, 'fr');
    expect(fr.code).toBe('rate_limit.exceeded');
    expect(fr.status).toBe(429);
    expect(fr.retryAfterSeconds).toBe(42);
    expect(fr.message).toBe('Trop de requêtes. Veuillez réessayer dans 42 seconde(s).');
    expect(fr.message).not.toContain('<script>');

    const en = mapper.mapError(withHeader, { context: 'general' }, 'en');
    expect(en.code).toBe('rate_limit.exceeded');
    expect(en.retryAfterSeconds).toBe(42);
    expect(en.message).toBe('Too many requests. Please retry in 42 second(s).');

    const withInvalidHeader = new HttpErrorResponse({
      status: 429,
      headers: new HttpHeaders({ 'Retry-After': 'invalid-header' }),
      error: { code: 'rate_limit.exceeded' },
    });

    const fallback = mapper.mapError(withInvalidHeader, {}, 'en');
    expect(fallback.code).toBe('rate_limit.exceeded');
    expect(fallback.retryAfterSeconds).toBeUndefined();
    expect(fallback.message).toBe('Too many requests. Please wait before trying again.');
  });
});
