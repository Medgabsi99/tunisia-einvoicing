import { HttpErrorResponse } from '@angular/common/http';
import { inject, Injectable } from '@angular/core';
import { ProblemDetailsPayload } from '../../api/api.models';
import { I18nService } from '../i18n/i18n.service';
import { SupportedLocale } from '../i18n/translations';
import { lookupProblemMessage, MappedUiError, PROBLEM_CODE_MESSAGES } from './problem-details';

export interface MapErrorOptions {
  readonly context?: 'login' | 'general';
}

@Injectable({ providedIn: 'root' })
export class ApiErrorMapper {
  private readonly i18n = inject(I18nService);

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

    if (error.status === 429) {
      return {
        code: 'auth.rate_limited',
        status: 429,
        message: lookupProblemMessage('auth.rate_limited', locale),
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
}

function extractProblemBody(rawError: unknown): ProblemDetailsPayload | null {
  if (!rawError) {
    return null;
  }

  if (typeof rawError === 'object') {
    return rawError as ProblemDetailsPayload;
  }

  if (typeof rawError === 'string') {
    try {
      const parsed: unknown = JSON.parse(rawError);
      if (parsed && typeof parsed === 'object') {
        return parsed as ProblemDetailsPayload;
      }
    } catch {
      return null;
    }
  }

  return null;
}
