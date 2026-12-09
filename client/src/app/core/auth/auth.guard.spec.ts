import { TestBed } from '@angular/core/testing';
import {
  ActivatedRouteSnapshot,
  Router,
  RouterStateSnapshot,
  UrlTree,
  provideRouter,
} from '@angular/router';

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

function run(guard: typeof authGuard, url = '/cv') {
  TestBed.configureTestingModule({
    providers: [provideRouter([]), { provide: AuthApi, useValue: {} }],
  });
  return TestBed.runInInjectionContext(() =>
    guard({} as ActivatedRouteSnapshot, { url } as RouterStateSnapshot),
  );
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

  it('F1.1-BR5 treats an expired session as signed out', () => {
    signIn(-1);

    expect(run(authGuard)).toBeInstanceOf(UrlTree);
    expect(localStorage.getItem(SESSION_STORAGE_KEY)).toBeNull();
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
