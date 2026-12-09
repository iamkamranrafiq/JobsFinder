import { HttpErrorResponse } from '@angular/common/http';
import { computed, inject } from '@angular/core';
import { Router } from '@angular/router';
import { tapResponse } from '@ngrx/operators';
import { patchState, signalStore, withComputed, withMethods, withState } from '@ngrx/signals';
import { rxMethod } from '@ngrx/signals/rxjs-interop';
import { Observable, pipe, switchMap, tap } from 'rxjs';

import { ProblemDetails, toErrorMessage } from '../http/problem-details';
import { AuthApi } from './auth.api';
import { AuthResult, Credentials, SESSION_STORAGE_KEY } from './auth.model';

interface AuthState {
  session: AuthResult | null;
  pending: boolean;
  error: string | null;
}

/** A sign-in request plus where to go afterwards. */
export interface SignInRequest extends Credentials {
  returnUrl?: string | null;
}

function readSession(): AuthResult | null {
  try {
    const raw = globalThis.localStorage?.getItem(SESSION_STORAGE_KEY);
    const session = raw ? (JSON.parse(raw) as AuthResult) : null;
    return session?.accessToken && session.user && session.expiresAt ? session : null;
  } catch {
    return null;
  }
}

function writeSession(session: AuthResult | null): void {
  try {
    if (session) {
      globalThis.localStorage?.setItem(SESSION_STORAGE_KEY, JSON.stringify(session));
    } else {
      globalThis.localStorage?.removeItem(SESSION_STORAGE_KEY);
    }
  } catch {
    // Storage can be unavailable (private mode); the session then lasts for this page only.
  }
}

/** Only in-app paths, so a crafted link cannot send the user to another site after sign-in. */
export function safeReturnUrl(url: string | null | undefined): string {
  return url && url.startsWith('/') && !url.startsWith('//') && !url.startsWith('/\\') ? url : '/';
}

/**
 * F1.1-AC2: a refused password shows the API's reason, not the generic "validation errors" title.
 */
export function toAuthErrorMessage(error: unknown): string {
  if (error instanceof HttpErrorResponse && error.status === 400) {
    const reasons = Object.values((error.error as ProblemDetails | null)?.errors ?? {}).flat();
    if (reasons.length > 0) {
      return reasons.join(' ');
    }
  }
  return toErrorMessage(error);
}

/**
 * The signed-in session (F1.1). App-wide, so it is provided in root. The session is kept in localStorage so a
 * reload keeps the user signed in until the access token expires (refresh tokens come with JF-22).
 */
export const AuthStore = signalStore(
  { providedIn: 'root' },
  withState<AuthState>(() => ({ session: readSession(), pending: false, error: null })),
  withComputed(({ session }) => ({
    user: computed(() => session()?.user ?? null),
    accessToken: computed(() => session()?.accessToken ?? null),
  })),
  withMethods((store, api = inject(AuthApi), router = inject(Router)) => {
    const setSession = (session: AuthResult | null) => {
      writeSession(session);
      patchState(store, { session });
    };

    const signIn = (call: (credentials: Credentials) => Observable<AuthResult>) =>
      rxMethod<SignInRequest>(
        pipe(
          tap(() => patchState(store, { pending: true, error: null })),
          switchMap(({ returnUrl, ...credentials }) =>
            call(credentials).pipe(
              tapResponse({
                next: (session) => {
                  setSession(session);
                  void router.navigateByUrl(safeReturnUrl(returnUrl));
                },
                error: (err) => patchState(store, { error: toAuthErrorMessage(err) }),
                finalize: () => patchState(store, { pending: false }),
              }),
            ),
          ),
        ),
      );

    return {
      /** True while the stored access token has not expired. */
      isSignedIn(): boolean {
        const session = store.session();
        return !!session && Date.parse(session.expiresAt) > Date.now();
      },
      /** F1.1-AC1: creates the account and its tenant, then the user is signed in. */
      register: signIn((c) => api.register(c)),
      login: signIn((c) => api.login(c)),
      logout(): void {
        if (store.session()) {
          // Records the sign-out; the token is dropped either way.
          api.logout().subscribe({ error: () => undefined });
        }
        setSession(null);
        void router.navigateByUrl('/login');
      },
      /** Forgets a session the API no longer accepts (expired or revoked). */
      clearSession(): void {
        setSession(null);
      },
      clearError(): void {
        patchState(store, { error: null });
      },
    };
  }),
);
