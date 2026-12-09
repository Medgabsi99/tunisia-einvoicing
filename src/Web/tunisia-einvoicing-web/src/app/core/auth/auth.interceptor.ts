import { HttpErrorResponse, HttpInterceptorFn } from '@angular/common/http';
import { inject } from '@angular/core';
import { Router } from '@angular/router';
import { catchError, throwError } from 'rxjs';
import { AuthService } from './auth.service';
import { APP_ORIGIN, isLoginRequest, isSameOriginApiUrl, sanitizeReturnUrl } from './auth.tokens';

export const authInterceptor: HttpInterceptorFn = (req, next) => {
  const authService = inject(AuthService);
  const currentOrigin = inject(APP_ORIGIN);

  if (!isSameOriginApiUrl(req.url, currentOrigin)) {
    return next(req);
  }

  const token = authService.getValidToken();
  if (!token) {
    return next(req);
  }

  const authorizedReq = req.clone({
    setHeaders: {
      Authorization: `Bearer ${token}`,
    },
  });

  return next(authorizedReq);
};

export const authErrorInterceptor: HttpInterceptorFn = (req, next) => {
  const authService = inject(AuthService);
  const router = inject(Router);
  const currentOrigin = inject(APP_ORIGIN);

  return next(req).pipe(
    catchError((error: unknown) => {
      if (
        error instanceof HttpErrorResponse &&
        error.status === 401 &&
        isSameOriginApiUrl(req.url, currentOrigin) &&
        !isLoginRequest(req.url, currentOrigin)
      ) {
        authService.clearSession();
        const safeReturnUrl = sanitizeReturnUrl(router.url);
        void router.navigate(['/login'], {
          queryParams: { returnUrl: safeReturnUrl },
        });
      }

      return throwError(() => error);
    }),
  );
};
