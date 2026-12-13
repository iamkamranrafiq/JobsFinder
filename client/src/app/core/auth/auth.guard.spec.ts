import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import {
  ActivatedRouteSnapshot,
  Router,
  RouterStateSnapshot,
  UrlTree,
  provideRouter,
} from '@angular/router';

import { Observable, firstValueFrom, isObservable, of, throwError } from 'rxjs';

import { AuthApi } from './auth.api';
import { SESSION_STORAGE_KEY } from './auth.model';
import { authGuard, guestGuard } from './auth.guard';

function signIn(minutes: number): void {
  localStorage.setItem(
    SESSION_STORAGE_KEY,
    JSON.stringify({
      accessToken: 't',
      expiresAt: new Date(Date.now() + minutes * 60_000).toISOString(),
      user: { id: 'u', tenantId: 't', email: 'ada@example.com' },
    }),
  );
}

function run(guard: typeof authGuard, url = '/cv', api: Partial<AuthApi> = {}) {
  TestBed.configureTestingModule({
    providers: [provideRouter([]), { provide: AuthApi, useValue: api }],
  });
  return TestBed.runInInjectionContext(() =>
    guard({} as ActivatedRouteSnapshot, { url } as RouterStateSnapshot),
  );
}

async function resolve(result: ReturnType<typeof authGuard>) {
  return isObservable(result) ? firstValueFrom(result as Observable<boolean | UrlTree>) : result;
}

describe('authGuard', () => {
  beforeEach(() => localStorage.clear());

  it('F1.1-BR5 sends a signed-out visitor to sign in with the return URL', () => {
    const result = run(authGuard, '/cv');

    expect(result).toBeInstanceOf(UrlTree);
    expect(TestBed.inject(Router).serializeUrl(result as UrlTree)).toBe('/login?returnUrl=%2Fcv');
  });

  it('F1.1-BR5 lets a signed-in user through', () => {
    signIn(15);

    expect(run(authGuard)).toBe(true);
  });

  it('F1.1-AC4 refreshes an expired session and lets the user through', async () => {
    signIn(-1);
    let refreshed = 0;
    const api = {
      refresh: () => {
        refreshed++;
        return of({
          accessToken: 'new',
          expiresAt: new Date(Date.now() + 15 * 60_000).toISOString(),
          user: { id: 'u', tenantId: 't', email: 'ada@example.com' },
        });
      },
    };

    expect(await resolve(run(authGuard, '/cv', api))).toBe(true);
    expect(refreshed).toBe(1);
    expect(JSON.parse(localStorage.getItem(SESSION_STORAGE_KEY)!).accessToken).toBe('new');
  });

  it('F1.1-AC4 an expired session whose refresh is refused is signed out', async () => {
    signIn(-1);
    const api = { refresh: () => throwError(() => new Error('401')) };

    const result = await resolve(run(authGuard, '/cv', api));

    expect(result).toBeInstanceOf(UrlTree);
    expect(TestBed.inject(Router).serializeUrl(result as UrlTree)).toBe('/login?returnUrl=%2Fcv');
    expect(localStorage.getItem(SESSION_STORAGE_KEY)).toBeNull();
  });

  it('F1.1-BR4 a rate-limited refresh sends the user to sign in but keeps the session', async () => {
    signIn(-1);
    const api = { refresh: () => throwError(() => new HttpErrorResponse({ status: 429 })) };

    const result = await resolve(run(authGuard, '/cv', api));

    expect(result).toBeInstanceOf(UrlTree);
    expect(TestBed.inject(Router).serializeUrl(result as UrlTree)).toBe('/login?returnUrl=%2Fcv');
    expect(localStorage.getItem(SESSION_STORAGE_KEY)).not.toBeNull();
  });

  it('F1.1-AC4 a visitor who never signed in is not refreshed', () => {
    let refreshed = 0;
    const api = { refresh: () => (refreshed++, of()) };

    expect(run(authGuard, '/cv', api as Partial<AuthApi>)).toBeInstanceOf(UrlTree);
    expect(refreshed).toBe(0);
  });
});

describe('guestGuard', () => {
  beforeEach(() => localStorage.clear());

  it('keeps a signed-in user off the sign-in page', () => {
    signIn(15);

    expect(run(guestGuard)).toBeInstanceOf(UrlTree);
  });

  it('shows the sign-in page to a visitor', () => {
    expect(run(guestGuard)).toBe(true);
  });
});
