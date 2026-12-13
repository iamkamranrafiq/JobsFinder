import { HttpErrorResponse } from '@angular/common/http';
import { computed, inject } from '@angular/core';
import { Router } from '@angular/router';
import { tapResponse } from '@ngrx/operators';
import {
  patchState,
  signalStore,
  withComputed,
  withHooks,
  withMethods,
  withState,
} from '@ngrx/signals';
import { rxMethod } from '@ngrx/signals/rxjs-interop';
import {
  EMPTY,
  Observable,
  catchError,
  defer,
  exhaustMap,
  finalize,
  firstValueFrom,
  from,
  of,
  pipe,
  shareReplay,
  switchMap,
  tap,
  throwError,
} from 'rxjs';

import { ProblemDetails, toErrorMessage } from '../http/problem-details';
import { AuthApi } from './auth.api';
import {
  AuthResult,
  Credentials,
  LoginResponse,
  MfaChallenge,
  SESSION_STORAGE_KEY,
  isMfaChallenge,
} from './auth.model';

interface AuthState {
  session: AuthResult | null;
  /**
   * F1.1-AC6: the password was right and a TOTP code is needed. Kept in memory only: a reload goes back to the
   * password step.
   */
  mfaChallenge: MfaChallenge | null;
  pending: boolean;
  error: string | null;
}

/** A TOTP code for the pending MFA sign-in, plus where to go afterwards. */
export interface MfaCodeRequest {
  code: string;
  returnUrl?: string | null;
}

export const MFA_CHALLENGE_EXPIRED_MESSAGE = 'Your sign-in attempt expired. Sign in again.';

/** Errors after which the challenge is useless, so the user starts again with the password. */
const CHALLENGE_ENDING_CODES = ['auth_mfa_challenge_expired', 'auth_locked_out'];

function endsChallenge(error: unknown): boolean {
  const code =
    error instanceof HttpErrorResponse ? (error.error as ProblemDetails | null)?.code : undefined;
  return !!code && CHALLENGE_ENDING_CODES.includes(code);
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

function isFresh(session: AuthResult | null): session is AuthResult {
  return !!session && Date.parse(session.expiresAt) > Date.now();
}

/** Name of the cross-tab lock: tabs share the refresh cookie, so only one may rotate it at a time. */
export const REFRESH_LOCK = 'jobsfinder.refresh';

/**
 * Runs `work` while holding the cross-tab refresh lock. Two tabs presenting the same refresh token would look like
 * a reuse and revoke every session (F1.1-AC5). Without the Web Locks API it runs unguarded.
 */
function withRefreshLock<T>(work: () => Observable<T>): Observable<T> {
  const locks = globalThis.navigator?.locks;
  if (!locks) {
    return defer(work);
  }
  // request() resolves with what the callback resolves with; its typing does not unwrap the promise.
  return from(locks.request(REFRESH_LOCK, () => firstValueFrom(defer(work))) as Promise<T>);
}

/** F1.1-BR4: the refresh was rate-limited (429), which says nothing about the session. */
function isRateLimited(error: unknown): boolean {
  return error instanceof HttpErrorResponse && error.status === 429;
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
 * The signed-in session (F1.1). App-wide, so it is provided in root. The 15-min access token is kept in
 * localStorage so a reload and other tabs reuse it; the 7-day refresh token is an httpOnly cookie the page never
 * sees. An expired access token is swapped for a new pair through `refreshSession` (F1.1-AC4).
 */
export const AuthStore = signalStore(
  { providedIn: 'root' },
  withState<AuthState>(() => ({
    session: readSession(),
    mfaChallenge: null,
    pending: false,
    error: null,
  })),
  withComputed(({ session }) => ({
    user: computed(() => session()?.user ?? null),
    accessToken: computed(() => session()?.accessToken ?? null),
  })),
  withMethods((store, api = inject(AuthApi), router = inject(Router)) => {
    const setSession = (session: AuthResult | null) => {
      writeSession(session);
      patchState(store, { session });
    };

    // One refresh at a time in this tab; concurrent callers share it.
    let refreshing: Observable<AuthResult | null> | null = null;

    const signIn = (call: (credentials: Credentials) => Observable<LoginResponse>) =>
      rxMethod<SignInRequest>(
        pipe(
          tap(() => patchState(store, { pending: true, error: null, mfaChallenge: null })),
          switchMap(({ returnUrl, ...credentials }) =>
            call(credentials).pipe(
              tapResponse({
                next: (response) => {
                  // F1.1-AC6: MFA is on, so the password only earned a challenge; the code step follows.
                  if (isMfaChallenge(response)) {
                    patchState(store, { mfaChallenge: response });
                    return;
                  }
                  setSession(response);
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
        return isFresh(store.session());
      },
      /** True if a session was ever stored here, expired or not: a refresh may restore it. */
      hasSession(): boolean {
        return store.session() !== null;
      },
      /**
       * F1.1-AC4: swaps the refresh cookie for a new pair and stores it. Emits the new session, or null when the
       * API refuses (signed out, expired, or revoked for reuse, F1.1-AC5); the session is then dropped.
       * A rate-limited refresh (429, F1.1-BR4) says nothing about the session: it is kept and the error is passed
       * on, so the user is not signed out and sees why the call failed. Any other failure drops the session.
       */
      refreshSession(): Observable<AuthResult | null> {
        if (refreshing) {
          return refreshing;
        }
        const staleToken = store.session()?.accessToken ?? null;
        refreshing = withRefreshLock(() => {
          // Another tab may have refreshed while this one waited for the lock: use its token, don't rotate again.
          const stored = readSession();
          return isFresh(stored) && stored.accessToken !== staleToken ? of(stored) : api.refresh();
        }).pipe(
          tap((session) => setSession(session)),
          catchError((error: unknown) => {
            if (isRateLimited(error)) {
              return throwError(() => error);
            }
            setSession(null);
            return of(null);
          }),
          finalize(() => (refreshing = null)),
          shareReplay({ bufferSize: 1, refCount: false }),
        );
        return refreshing;
      },
      /** F1.1-AC1: creates the account and its tenant, then the user is signed in. */
      register: signIn((c) => api.register(c)),
      login: signIn((c) => api.login(c)),
      /**
       * F1.1-AC6: sends the TOTP code for the pending challenge; on success the user is signed in. An expired
       * challenge or a lockout ends it, so the password form shows again with the reason.
       */
      verifyMfa: rxMethod<MfaCodeRequest>(
        pipe(
          tap(() => patchState(store, { pending: true, error: null })),
          // One code check at a time: a second submit must not reach the API as a replay of the same code.
          exhaustMap(({ code, returnUrl }) => {
            const challenge = store.mfaChallenge();
            if (!challenge) {
              patchState(store, { pending: false, error: MFA_CHALLENGE_EXPIRED_MESSAGE });
              return EMPTY;
            }
            return api.verifyMfa(challenge.mfaToken, code).pipe(
              tapResponse({
                next: (session) => {
                  patchState(store, { mfaChallenge: null });
                  setSession(session);
                  void router.navigateByUrl(safeReturnUrl(returnUrl));
                },
                error: (err) => {
                  if (endsChallenge(err)) {
                    patchState(store, { mfaChallenge: null });
                  }
                  patchState(store, { error: toAuthErrorMessage(err) });
                },
                finalize: () => patchState(store, { pending: false }),
              }),
            );
          }),
        ),
      ),
      /** Leaves the code step and goes back to the password form. */
      cancelMfa(): void {
        patchState(store, { mfaChallenge: null, error: null });
      },
      logout(): void {
        if (store.session()) {
          // Revokes this device's session and clears the refresh cookie; the token is dropped either way.
          api.logout().subscribe({ error: () => undefined });
        }
        setSession(null);
        patchState(store, { mfaChallenge: null });
        void router.navigateByUrl('/login');
      },
      /** Forgets a session the API no longer accepts (expired or revoked). */
      clearSession(): void {
        setSession(null);
      },
      clearError(): void {
        patchState(store, { error: null });
      },
      /** Picks up a session another tab stored or removed. */
      syncFromStorage(): void {
        patchState(store, { session: readSession() });
      },
    };
  }),
  withHooks((store) => {
    const onStorage = (event: StorageEvent) => {
      if (event.key === SESSION_STORAGE_KEY || event.key === null) {
        store.syncFromStorage();
      }
    };
    return {
      onInit: () => globalThis.addEventListener?.('storage', onStorage),
      onDestroy: () => globalThis.removeEventListener?.('storage', onStorage),
    };
  }),
);
