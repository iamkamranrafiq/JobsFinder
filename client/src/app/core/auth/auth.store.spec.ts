import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { Observable, of, throwError } from 'rxjs';

import { AuthApi } from './auth.api';
import { AuthResult, Credentials, SESSION_STORAGE_KEY } from './auth.model';
import { AuthStore, safeReturnUrl, toAuthErrorMessage } from './auth.store';

const session = (minutes = 15): AuthResult => ({
  accessToken: 'token-1',
  expiresAt: new Date(Date.now() + minutes * 60_000).toISOString(),
  user: { id: 'u1', tenantId: 't1', email: 'ada@example.com' },
});

function setup(api: Partial<Record<keyof AuthApi, (c?: Credentials) => Observable<unknown>>> = {}) {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      {
        provide: AuthApi,
        useValue: {
          register: api.register ?? (() => of(session())),
          login: api.login ?? (() => of(session())),
          logout: api.logout ?? (() => of(undefined)),
        },
      },
    ],
  });
  const router = TestBed.inject(Router);
  const navigated: string[] = [];
  router.navigateByUrl = ((url: string) => {
    navigated.push(url);
    return Promise.resolve(true);
  }) as Router['navigateByUrl'];
  return { store: TestBed.inject(AuthStore), navigated };
}

describe('AuthStore', () => {
  beforeEach(() => localStorage.clear());

  it('F1.1-AC1 register signs the new user in, keeps the session and goes to the return URL', () => {
    const sent: Credentials[] = [];
    const { store, navigated } = setup({
      register: (c) => {
        sent.push(c!);
        return of(session());
      },
    });

    store.register({
      email: 'ada@example.com',
      password: 'correct horse battery',
      returnUrl: '/cv',
    });

    expect(sent).toEqual([{ email: 'ada@example.com', password: 'correct horse battery' }]);
    expect(store.user()?.email).toBe('ada@example.com');
    expect(store.accessToken()).toBe('token-1');
    expect(store.isSignedIn()).toBe(true);
    expect(JSON.parse(localStorage.getItem(SESSION_STORAGE_KEY)!).accessToken).toBe('token-1');
    expect(navigated).toEqual(['/cv']);
    expect(store.pending()).toBe(false);
  });

  it('F1.1-AC2 a refused password shows the reason from the API', () => {
    const refused = new HttpErrorResponse({
      status: 400,
      error: {
        title: 'One or more validation errors occurred.',
        errors: {
          Password: ['This password appears in a known data breach. Choose a different one.'],
        },
      },
    });
    const { store, navigated } = setup({ register: () => throwError(() => refused) });

    store.register({ email: 'ada@example.com', password: 'password123' });

    expect(store.error()).toBe(
      'This password appears in a known data breach. Choose a different one.',
    );
    expect(store.isSignedIn()).toBe(false);
    expect(navigated).toEqual([]);
  });

  it('F1.1-AC1 a wrong password shows the API title and stays signed out', () => {
    const wrong = new HttpErrorResponse({
      status: 401,
      error: { title: 'The email or password is incorrect.' },
    });
    const { store } = setup({ login: () => throwError(() => wrong) });

    store.login({ email: 'ada@example.com', password: 'nope nope nope' });

    expect(store.error()).toBe('The email or password is incorrect.');
    expect(store.user()).toBeNull();
  });

  it('F1.1-AC1 restores a stored session, and treats an expired one as signed out', () => {
    localStorage.setItem(SESSION_STORAGE_KEY, JSON.stringify(session(-1)));
    const { store } = setup();

    expect(store.user()?.email).toBe('ada@example.com');
    expect(store.isSignedIn()).toBe(false);
  });

  it('F1.1-AC1 logout forgets the session and goes to sign-in', () => {
    localStorage.setItem(SESSION_STORAGE_KEY, JSON.stringify(session()));
    let loggedOut = 0;
    const { store, navigated } = setup({
      logout: () => {
        loggedOut++;
        return of(undefined);
      },
    });

    store.logout();

    expect(loggedOut).toBe(1);
    expect(store.user()).toBeNull();
    expect(localStorage.getItem(SESSION_STORAGE_KEY)).toBeNull();
    expect(navigated).toEqual(['/login']);
  });

  it('ignores a corrupt stored session', () => {
    localStorage.setItem(SESSION_STORAGE_KEY, '{not json');
    const { store } = setup();

    expect(store.user()).toBeNull();
  });
});

describe('safeReturnUrl', () => {
  it('keeps in-app paths and refuses other sites', () => {
    expect(safeReturnUrl('/cv?x=1')).toBe('/cv?x=1');
    expect(safeReturnUrl('//evil.example')).toBe('/');
    expect(safeReturnUrl('/\\evil.example')).toBe('/');
    expect(safeReturnUrl('https://evil.example')).toBe('/');
    expect(safeReturnUrl(undefined)).toBe('/');
  });
});

describe('toAuthErrorMessage', () => {
  it('F1.1-AC2 joins every field reason of a 400', () => {
    const error = new HttpErrorResponse({
      status: 400,
      error: { title: 'x', errors: { Password: ['Password must be at least 10 characters.'] } },
    });

    expect(toAuthErrorMessage(error)).toBe('Password must be at least 10 characters.');
  });

  it('falls back to the problem title', () => {
    expect(
      toAuthErrorMessage(
        new HttpErrorResponse({
          status: 409,
          error: { title: 'An account with this email already exists.' },
        }),
      ),
    ).toBe('An account with this email already exists.');
  });
});
