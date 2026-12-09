import { HttpErrorResponse, HttpInterceptorFn } from '@angular/common/http';
import { inject } from '@angular/core';
import { Router } from '@angular/router';
import { catchError, throwError } from 'rxjs';

import { AuthStore } from './auth.store';

const ANONYMOUS_API = ['/api/auth/login', '/api/auth/register'];

/**
 * Sends the access token with every /api request. A 401 from a protected endpoint means the session is no
 * longer accepted, so it is dropped and the user is sent to sign in (F1.1-AC7).
 */
export const authInterceptor: HttpInterceptorFn = (req, next) => {
  if (!req.url.startsWith('/api/')) {
    return next(req);
  }

  const store = inject(AuthStore);
  const router = inject(Router);
  const token = store.accessToken();
  const anonymous = ANONYMOUS_API.includes(req.url);
  const request =
    token && !anonymous ? req.clone({ setHeaders: { Authorization: `Bearer ${token}` } }) : req;

  return next(request).pipe(
    catchError((error: unknown) => {
      if (!anonymous && error instanceof HttpErrorResponse && error.status === 401) {
        store.clearSession();
        void router.navigate(['/login'], { queryParams: { returnUrl: router.url } });
      }
      return throwError(() => error);
    }),
  );
};
