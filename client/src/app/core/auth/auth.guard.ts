import { inject } from '@angular/core';
import { CanActivateFn, Router } from '@angular/router';
import { catchError, map, of } from 'rxjs';

import { AuthStore } from './auth.store';

/**
 * F1.1-BR5: signed-out visitors are sent to sign in, then back to the page they asked for. An expired session is
 * refreshed first (F1.1-AC4), so a user who comes back within 7 days stays signed in.
 */
export const authGuard: CanActivateFn = (_route, state) => {
  const store = inject(AuthStore);
  const router = inject(Router);
  const toLogin = () => router.createUrlTree(['/login'], { queryParams: { returnUrl: state.url } });

  if (store.isSignedIn()) {
    return true;
  }
  if (!store.hasSession()) {
    return toLogin();
  }
  // A refresh that failed for another reason (e.g. rate-limited, F1.1-BR4) keeps the session but cannot vouch for it.
  return store.refreshSession().pipe(
    map((session) => (session ? true : toLogin())),
    catchError(() => of(toLogin())),
  );
};

/** Keeps a signed-in user off the sign-in and register pages. */
export const guestGuard: CanActivateFn = () =>
  inject(AuthStore).isSignedIn() ? inject(Router).createUrlTree(['/']) : true;
