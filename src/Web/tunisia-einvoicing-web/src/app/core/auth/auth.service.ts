import { HttpClient } from '@angular/common/http';
import { computed, inject, Injectable, signal } from '@angular/core';
import { map, Observable, tap } from 'rxjs';
import {
  LoginRequest,
  LoginResponse,
  normalizeUserRole,
  UserRoleName,
} from '../../api/api.models';
import { AUTH_NOW_MS } from './auth.tokens';

export interface AuthenticatedUser {
  readonly id: string;
  readonly tenantId: string;
  readonly email: string;
  readonly role: UserRoleName;
}

export interface AuthSession {
  readonly accessToken: string;
  readonly expiresAtMs: number;
  readonly user: AuthenticatedUser;
}

@Injectable({ providedIn: 'root' })
export class AuthService {
  private readonly http = inject(HttpClient);
  private readonly nowMs = inject(AUTH_NOW_MS);

  // Security ASSUMPTION A81: Access JWT lives solely in browser memory (Angular signal),
  // never written to localStorage/sessionStorage/cookies/console/URLs.
  private readonly sessionSignal = signal<AuthSession | null>(null);

  readonly session = this.sessionSignal.asReadonly();
  readonly currentUser = computed<AuthenticatedUser | null>(() => {
    const active = this.sessionSignal();
    if (!active || this.isExpired(active)) {
      return null;
    }
    return active.user;
  });
  readonly isAuthenticated = computed<boolean>(() => this.currentUser() !== null);

  login(email: string, password: string): Observable<AuthSession> {
    const payload: LoginRequest = {
      email: email.trim(),
      password,
    };

    return this.http.post<LoginResponse>('/api/v1/auth/login', payload).pipe(
      map((response) => this.buildSessionFromLogin(response)),
      tap((session) => {
        this.sessionSignal.set(session);
      }),
    );
  }

  logout(): void {
    this.clearSession();
  }

  clearSession(): void {
    this.sessionSignal.set(null);
  }

  ensureValidSession(): boolean {
    const active = this.sessionSignal();
    if (!active) {
      return false;
    }

    if (this.isExpired(active)) {
      this.sessionSignal.set(null);
      return false;
    }

    return true;
  }

  getValidToken(): string | null {
    if (!this.ensureValidSession()) {
      return null;
    }

    return this.sessionSignal()?.accessToken ?? null;
  }

  hasAnyRole(allowedRoles: readonly UserRoleName[]): boolean {
    if (!this.ensureValidSession()) {
      return false;
    }

    const user = this.sessionSignal()?.user;
    return user !== undefined && allowedRoles.includes(user.role);
  }

  private buildSessionFromLogin(response: LoginResponse): AuthSession {
    const token = typeof response.accessToken === 'string' ? response.accessToken.trim() : '';
    if (!token) {
      throw new Error('Authentication response omitted accessToken.');
    }

    const parsedRole =
      normalizeUserRole(response.user?.role) ?? extractRoleClaimFromJwt(token);
    if (!parsedRole) {
      throw new Error('Authentication response carried an unrecognized role.');
    }

    const expiresInSeconds = Number(response.expiresIn);
    const jwtExpMs = extractExpMsFromJwt(token);
    const fallbackExpMs =
      Number.isFinite(expiresInSeconds) && expiresInSeconds > 0
        ? this.nowMs() + expiresInSeconds * 1000
        : 0;
    const expiresAtMs = jwtExpMs ?? fallbackExpMs;

    if (expiresAtMs <= this.nowMs()) {
      throw new Error('Authentication token is already expired.');
    }

    return {
      accessToken: token,
      expiresAtMs,
      user: {
        id: response.user.id,
        tenantId: response.user.tenantId,
        email: response.user.email,
        role: parsedRole,
      },
    };
  }

  private isExpired(session: AuthSession): boolean {
    return this.nowMs() >= session.expiresAtMs;
  }
}

function decodeJwtPayload(token: string): Record<string, unknown> | null {
  const parts = token.split('.');
  if (parts.length !== 3 || !parts[1]) {
    return null;
  }

  try {
    const base64 = parts[1].replace(/-/g, '+').replace(/_/g, '/');
    const padded = base64.padEnd(base64.length + ((4 - (base64.length % 4)) % 4), '=');
    const json = atob(padded);
    const parsed: unknown = JSON.parse(json);
    return parsed && typeof parsed === 'object' ? (parsed as Record<string, unknown>) : null;
  } catch {
    return null;
  }
}

function extractExpMsFromJwt(token: string): number | null {
  const payload = decodeJwtPayload(token);
  if (!payload) {
    return null;
  }
  const exp = payload['exp'];
  if (typeof exp === 'number' && Number.isFinite(exp) && exp > 0) {
    return exp * 1000;
  }
  return null;
}

function extractRoleClaimFromJwt(token: string): UserRoleName | null {
  const payload = decodeJwtPayload(token);
  if (!payload) {
    return null;
  }
  const claim = payload['role'];
  if (typeof claim === 'string' || typeof claim === 'number') {
    return normalizeUserRole(claim);
  }
  return null;
}
