import { InjectionToken } from '@angular/core';

export const AUTH_NOW_MS = new InjectionToken<() => number>('AUTH_NOW_MS', {
  providedIn: 'root',
  factory: () => () => Date.now(),
});

export const APP_ORIGIN = new InjectionToken<string>('APP_ORIGIN', {
  providedIn: 'root',
  factory: () => globalThis.location?.origin ?? 'http://localhost',
});

/**
 * Returns true strictly when `rawUrl` resolves to the same-origin login endpoint
 * (`/api/v1/auth/login`, allowing optional trailing slash and query string, while
 * rejecting cross-origin or backslash-smuggled URLs).
 */
export function isLoginRequest(rawUrl: string, currentOrigin: string): boolean {
  const trimmed = rawUrl.trim();
  if (!trimmed || trimmed.includes('\\')) {
    return false;
  }

  try {
    const base = new URL(currentOrigin);
    const resolved = new URL(trimmed, base);
    if (resolved.origin !== base.origin) {
      return false;
    }

    const normalizedPath = resolved.pathname.replace(/\/+$/, '');
    return normalizedPath === '/api/v1/auth/login';
  } catch {
    return false;
  }
}

/**
 * Returns true strictly when `rawUrl` resolves to the exact same origin
 * and targets a `/api` endpoint path other than login (never cross-origin,
 * protocol-relative, backslash-smuggled, login, or non-API static paths).
 */
export function isSameOriginApiUrl(rawUrl: string, currentOrigin: string): boolean {
  if (isLoginRequest(rawUrl, currentOrigin)) {
    return false;
  }

  const trimmed = rawUrl.trim();
  if (!trimmed || trimmed.includes('\\')) {
    return false;
  }

  try {
    const base = new URL(currentOrigin);
    const resolved = new URL(trimmed, base);
    if (resolved.origin !== base.origin) {
      return false;
    }

    return resolved.pathname === '/api' || resolved.pathname.startsWith('/api/');
  } catch {
    return false;
  }
}

/**
 * Prevents open redirects in `?returnUrl=` by accepting strictly single-slash
 * internal application paths outside `/login`.
 */
export function sanitizeReturnUrl(rawUrl: string | null | undefined): string {
  if (!rawUrl) {
    return '/invoices';
  }

  const trimmed = rawUrl.trim();
  if (
    !trimmed.startsWith('/') ||
    trimmed.startsWith('//') ||
    trimmed.includes('\\') ||
    /[\r\n]/.test(trimmed)
  ) {
    return '/invoices';
  }

  if (trimmed === '/login' || trimmed.startsWith('/login?') || trimmed.startsWith('/login/')) {
    return '/invoices';
  }

  return trimmed;
}
