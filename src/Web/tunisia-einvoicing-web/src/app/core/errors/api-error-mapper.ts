import { HttpErrorResponse } from '@angular/common/http';
import { inject, Injectable } from '@angular/core';
import { ProblemDetailsPayload } from '../../api/api.models';
import { I18nService } from '../i18n/i18n.service';
import { SupportedLocale } from '../i18n/translations';
import {
  formatRateLimitMessage,
  lookupProblemMessage,
  MappedUiError,
  PROBLEM_CODE_MESSAGES,
} from './problem-details';

export interface MapErrorOptions {
  readonly context?: 'login' | 'general';
}

const MAX_BLOB_ERROR_BYTES = 65_536;

@Injectable({ providedIn: 'root' })
export class ApiErrorMapper {
  private readonly i18n = inject(I18nService);

  async mapErrorAsync(
    error: unknown,
    options: MapErrorOptions = {},
    localeOverride?: SupportedLocale,
  ): Promise<MappedUiError> {
    if (
      error instanceof HttpErrorResponse &&
      error.error instanceof Blob &&
      error.error.size <= MAX_BLOB_ERROR_BYTES
    ) {
      try {
        const text = await error.error.text();
        const parsed = extractProblemBody(text);
        const unwrapped = new HttpErrorResponse({
          error: parsed,
          headers: error.headers,
          status: error.status,
          statusText: error.statusText,
          url: error.url ?? undefined,
        });
        return this.mapError(unwrapped, options, localeOverride);
      } catch {
        return this.mapError(error, options, localeOverride);
      }
    }

    return this.mapError(error, options, localeOverride);
  }

  mapError(
    error: unknown,
    options: MapErrorOptions = {},
    localeOverride?: SupportedLocale,
  ): MappedUiError {
    const locale = localeOverride ?? this.i18n.locale();
    const context = options.context ?? 'general';

    if (!(error instanceof HttpErrorResponse)) {
      return {
        code: 'client.unknown_error',
        message: lookupProblemMessage('client.unknown_error', locale),
      };
    }

    if (error.status === 0) {
      return {
        code: 'network.unreachable',
        status: 0,
        message: lookupProblemMessage('network.unreachable', locale),
      };
    }

    const body = extractProblemBody(error.error);
    const problemCode = typeof body?.code === 'string' ? body.code.trim() : '';
    const retryAfterSeconds = parseRetryAfterSeconds(error);

    // Handle 429 rate-limiting first when Retry-After is present so users always see wait guidance.
    if (problemCode === 'rate_limit.exceeded' || error.status === 429) {
      const resolvedCode = problemCode === 'rate_limit.exceeded'
        ? 'rate_limit.exceeded'
        : (context === 'login' ? 'auth.rate_limited' : 'rate_limit.exceeded');
      const isLogin = context === 'login' && resolvedCode === 'auth.rate_limited';
      return {
        code: resolvedCode,
        status: error.status,
        retryAfterSeconds,
        message: retryAfterSeconds !== undefined
          ? formatRateLimitMessage(locale, retryAfterSeconds, isLogin)
          : lookupProblemMessage(resolvedCode, locale),
      };
    }

    // Always prefer stable backend ProblemDetails `code` when recognized; never echo raw server text/HTML.
    if (problemCode && Object.hasOwn(PROBLEM_CODE_MESSAGES, problemCode)) {
      return {
        code: problemCode,
        status: error.status,
        message: lookupProblemMessage(problemCode, locale),
      };
    }

    if (error.status === 401) {
      const code = context === 'login' ? 'auth.invalid_credentials' : 'auth.unauthorized';
      return {
        code,
        status: 401,
        message: lookupProblemMessage(code, locale),
      };
    }

    if (error.status === 403) {
      return {
        code: 'auth.forbidden',
        status: 403,
        message: lookupProblemMessage('auth.forbidden', locale),
      };
    }

    if (error.status === 400) {
      return {
        code: 'request.validation_failed',
        status: 400,
        message: lookupProblemMessage('request.validation_failed', locale),
      };
    }

    if (error.status === 413) {
      return {
        code: 'request.payload_too_large',
        status: 413,
        message: lookupProblemMessage('request.payload_too_large', locale),
      };
    }

    if (error.status === 415) {
      return {
        code: 'request.unsupported_media_type',
        status: 415,
        message: lookupProblemMessage('request.unsupported_media_type', locale),
      };
    }

    if (error.status >= 500) {
      return {
        code: 'server.internal_error',
        status: error.status,
        message: lookupProblemMessage('server.internal_error', locale),
      };
    }

    return {
      code: 'client.unknown_error',
      status: error.status,
      message: lookupProblemMessage('client.unknown_error', locale),
    };
  }

  extractFieldErrors(error: unknown): readonly { readonly field: string; readonly messages: readonly string[] }[] {
    if (!(error instanceof HttpErrorResponse)) {
      return [];
    }

    const body = extractProblemBody(error.error);
    const errors = body?.errors;
    if (!errors || typeof errors !== 'object') {
      return [];
    }

    const entries: { field: string; messages: readonly string[] }[] = [];
    for (const [field, msgs] of Object.entries(errors)) {
      if (Array.isArray(msgs)) {
        const clean = msgs.filter((m): m is string => typeof m === 'string' && m.trim().length > 0);
        if (clean.length > 0) {
          entries.push({ field, messages: clean });
        }
      }
    }
    return entries;
  }
}

function extractProblemBody(raw: unknown): ProblemDetailsPayload | null {
  if (!raw) {
    return null;
  }

  if (typeof raw === 'string') {
    const trimmed = raw.trim();
    if (!trimmed.startsWith('{')) {
      return null;
    }

    try {
      const parsed: unknown = JSON.parse(trimmed);
      return parsed && typeof parsed === 'object' ? (parsed as ProblemDetailsPayload) : null;
    } catch {
      return null;
    }
  }

  if (typeof raw === 'object' && !(raw instanceof Blob)) {
    return raw as ProblemDetailsPayload;
  }

  return null;
}

function parseRetryAfterSeconds(error: HttpErrorResponse): number | undefined {
  const raw = error.headers?.get('Retry-After')?.trim();
  if (!raw || !/^\d+$/.test(raw)) {
    return undefined;
  }

  const parsed = Number.parseInt(raw, 10);
  if (!Number.isFinite(parsed) || parsed <= 0) {
    return undefined;
  }

  return parsed;
}
