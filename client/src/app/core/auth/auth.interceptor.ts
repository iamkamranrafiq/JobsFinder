import { HttpErrorResponse, HttpInterceptorFn, HttpRequest } from '@angular/common/http';
import { inject } from '@angular/core';
import { Router } from '@angular/router';
import { catchError, switchMap, throwError } from 'rxjs';

import { AuthStore } from './auth.store';

/** Called without an access token. */
const ANONYMOUS_API = [
  '/api/auth/login',
  '/api/auth/register',
  '/api/auth/refresh',
  '/api/auth/mfa/verify',
];

/** A 401 here never triggers a refresh: sign-out has already dropped the session. */
const NO_REFRESH_API = [...ANONYMOUS_API, '/api/auth/logout'];

function withToken(req: HttpRequest<unknown>, token: string | null): HttpRequest<unknown> {
  return token ? req.clone({ setHeaders: { Authorization: `Bearer ${token}` } }) : req;
}

function isUnauthorized(error: unknown): boolean {
  return error instanceof HttpErrorResponse && error.status === 401;
}

/**
 * Sends the access token with every /api request. A 401 from a protected endpoint means the access token has
 * expired or its session was revoked: the session is refreshed once and the request retried with the new token
 * (F1.1-AC4). If the refresh is refused, the session is dropped and the user is sent to sign in (F1.1-AC7).
 * If the refresh is rate-limited (429, F1.1-BR4), its error is passed on and the user stays signed in.
 */
export const authInterceptor: HttpInterceptorFn = (req, next) => {
  if (!req.url.startsWith('/api/')) {
    return next(req);
  }

  const store = inject(AuthStore);
  const router = inject(Router);
  const anonymous = ANONYMOUS_API.includes(req.url);
  const canRefresh = !NO_REFRESH_API.includes(req.url);

  const signOut = () => {
    store.clearSession();
    void router.navigate(['/login'], { queryParams: { returnUrl: router.url } });
  };

  return next(anonymous ? req : withToken(req, store.accessToken())).pipe(
    catchError((error: unknown) => {
      if (!canRefresh || !isUnauthorized(error)) {
        return throwError(() => error);
      }
      return store.refreshSession().pipe(
        switchMap((session) => {
          if (!session) {
            signOut();
            return throwError(() => error);
          }
          return next(withToken(req, session.accessToken)).pipe(
            catchError((retryError: unknown) => {
              if (isUnauthorized(retryError)) {
                signOut();
              }
              return throwError(() => retryError);
            }),
          );
        }),
      );
    }),
  );
};
