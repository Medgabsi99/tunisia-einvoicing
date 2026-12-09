import { inject } from '@angular/core';
import { CanActivateFn, Router } from '@angular/router';
import { UserRoleName } from '../../api/api.models';
import { AuthService } from './auth.service';
import { sanitizeReturnUrl } from './auth.tokens';

export function roleGuard(allowedRoles: readonly UserRoleName[]): CanActivateFn {
  return (_route, state) => {
    const authService = inject(AuthService);
    const router = inject(Router);

    if (!authService.ensureValidSession()) {
      return router.createUrlTree(['/login'], {
        queryParams: { returnUrl: sanitizeReturnUrl(state.url) },
      });
    }

    if (authService.hasAnyRole(allowedRoles)) {
      return true;
    }

    return router.createUrlTree(['/forbidden']);
  };
}
