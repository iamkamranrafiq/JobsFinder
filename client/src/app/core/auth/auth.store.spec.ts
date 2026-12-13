import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { Observable, firstValueFrom, of, throwError } from 'rxjs';

import { AuthApi } from './auth.api';
import { AuthResult, Credentials, MfaChallenge, SESSION_STORAGE_KEY } from './auth.model';
import {
  AuthStore,
  MFA_CHALLENGE_EXPIRED_MESSAGE,
  REFRESH_LOCK,
  safeReturnUrl,
  toAuthErrorMessage,
} from './auth.store';

const session = (minutes = 15): AuthResult => ({
  accessToken: 'token-1',
  expiresAt: new Date(Date.now() + minutes * 60_000).toISOString(),
  user: { id: 'u1', tenantId: 't1', email: 'ada@example.com' },
});

function setup(
  api: Partial<Record<keyof AuthApi, (c?: Credentials) => Observable<unknown>>> = {},
  verifyMfa: (mfaToken: string, code: string) => Observable<unknown> = () => of(session()),
) {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      {
        provide: AuthApi,
        useValue: {
          register: api.register ?? (() => of(session())),
          login: api.login ?? (() => of(session())),
          logout: api.logout ?? (() => of(undefined)),
          refresh: api.refresh ?? (() => of(session())),
          verifyMfa,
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
  it('F1.1-AC3 shows the lockout reason the API gives', () => {
    const title =
      'Too many failed sign-in attempts. Your account is locked for up to 15 minutes; try again later.';

    expect(
      toAuthErrorMessage(
        new HttpErrorResponse({ status: 401, error: { title, code: 'auth_locked_out' } }),
      ),
    ).toBe(title);
  });

  it('F1.1-BR4 shows the rate-limit reason the API gives', () => {
    const title = 'Too many attempts. Wait a minute and try again.';

    expect(
      toAuthErrorMessage(
        new HttpErrorResponse({ status: 429, error: { title, code: 'auth_rate_limited' } }),
      ),
    ).toBe(title);
  });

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

describe('AuthStore.refreshSession', () => {
  const realLocks = Object.getOwnPropertyDescriptor(globalThis.navigator, 'locks');

  beforeEach(() => localStorage.clear());
  afterEach(() => {
    if (realLocks) {
      Object.defineProperty(globalThis.navigator, 'locks', realLocks);
    } else {
      delete (globalThis.navigator as { locks?: unknown }).locks;
    }
  });

  function fakeLocks(beforeRun: () => void = () => undefined) {
    const names: string[] = [];
    Object.defineProperty(globalThis.navigator, 'locks', {
      configurable: true,
      value: {
        request: async (name: string, run: () => Promise<unknown>) => {
          names.push(name);
          beforeRun();
          return run();
        },
      },
    });
    return names;
  }

  it('F1.1-AC4 stores the new pair the API returns', async () => {
    localStorage.setItem(SESSION_STORAGE_KEY, JSON.stringify(session(-1)));
    const fresh = { ...session(), accessToken: 'token-2' };
    const { store } = setup({ refresh: () => of(fresh) });

    expect(await firstValueFrom(store.refreshSession())).toEqual(fresh);
    expect(store.accessToken()).toBe('token-2');
    expect(store.isSignedIn()).toBe(true);
    expect(JSON.parse(localStorage.getItem(SESSION_STORAGE_KEY)!).accessToken).toBe('token-2');
  });

  it('F1.1-AC5 a refused refresh drops the session', async () => {
    localStorage.setItem(SESSION_STORAGE_KEY, JSON.stringify(session(-1)));
    const { store } = setup({
      refresh: () => throwError(() => new HttpErrorResponse({ status: 401 })),
    });

    expect(await firstValueFrom(store.refreshSession())).toBeNull();
    expect(store.user()).toBeNull();
    expect(localStorage.getItem(SESSION_STORAGE_KEY)).toBeNull();
  });

  it('F1.1-BR4 a rate-limited refresh keeps the session and passes the error on', async () => {
    localStorage.setItem(SESSION_STORAGE_KEY, JSON.stringify(session(-1)));
    const limited = new HttpErrorResponse({
      status: 429,
      error: {
        title: 'Too many attempts. Wait a minute and try again.',
        code: 'auth_rate_limited',
      },
    });
    const { store } = setup({ refresh: () => throwError(() => limited) });

    await expect(firstValueFrom(store.refreshSession())).rejects.toBe(limited);
    expect(store.user()).not.toBeNull();
    expect(localStorage.getItem(SESSION_STORAGE_KEY)).not.toBeNull();
  });

  it('F1.1-BR4 only a rate-limited refresh keeps the session; a server error still drops it', async () => {
    localStorage.setItem(SESSION_STORAGE_KEY, JSON.stringify(session(-1)));
    const { store } = setup({
      refresh: () => throwError(() => new HttpErrorResponse({ status: 503 })),
    });

    expect(await firstValueFrom(store.refreshSession())).toBeNull();
    expect(store.hasSession()).toBe(false);
  });

  it('F1.1-AC4 calls made while a refresh is running share it', async () => {
    localStorage.setItem(SESSION_STORAGE_KEY, JSON.stringify(session(-1)));
    let calls = 0;
    const { store } = setup({
      refresh: () => {
        calls++;
        return of({ ...session(), accessToken: 'token-2' });
      },
    });
    fakeLocks();

    const [a, b] = await Promise.all([
      firstValueFrom(store.refreshSession()),
      firstValueFrom(store.refreshSession()),
    ]);

    expect(calls).toBe(1);
    expect(a?.accessToken).toBe('token-2');
    expect(b?.accessToken).toBe('token-2');
  });

  it('F1.1-AC5 holds the cross-tab lock and reuses a token another tab just stored', async () => {
    localStorage.setItem(SESSION_STORAGE_KEY, JSON.stringify(session(-1)));
    let calls = 0;
    const { store } = setup({
      refresh: () => {
        calls++;
        return of(session());
      },
    });
    // While this tab waits for the lock, another tab rotates the cookie and stores its new token.
    const names = fakeLocks(() =>
      localStorage.setItem(
        SESSION_STORAGE_KEY,
        JSON.stringify({ ...session(), accessToken: 'from-other-tab' }),
      ),
    );

    const result = await firstValueFrom(store.refreshSession());

    expect(names).toEqual([REFRESH_LOCK]);
    expect(calls).toBe(0);
    expect(result?.accessToken).toBe('from-other-tab');
    expect(store.accessToken()).toBe('from-other-tab');
  });

  it('F1.1-AC4 picks up a session another tab stored', () => {
    const { store } = setup();
    localStorage.setItem(
      SESSION_STORAGE_KEY,
      JSON.stringify({ ...session(), accessToken: 'tab-2' }),
    );

    globalThis.dispatchEvent(new StorageEvent('storage', { key: SESSION_STORAGE_KEY }));

    expect(store.accessToken()).toBe('tab-2');
  });
});

describe('AuthStore MFA sign-in (F1.1-AC6)', () => {
  beforeEach(() => localStorage.clear());

  const challenge: MfaChallenge = {
    mfaToken: 'challenge-1',
    expiresAt: new Date(Date.now() + 5 * 60_000).toISOString(),
  };

  const problem = (status: number, code: string, title: string) =>
    throwError(() => new HttpErrorResponse({ status, error: { title, code } }));

  it('F1.1-AC6 a password sign-in that needs a code keeps the user on the page, signed out', () => {
    const { store, navigated } = setup({ login: () => of(challenge) });

    store.login({ email: 'ada@example.com', password: 'correct horse battery', returnUrl: '/cv' });

    expect(store.mfaChallenge()).toEqual(challenge);
    expect(store.user()).toBeNull();
    expect(store.isSignedIn()).toBe(false);
    expect(localStorage.getItem(SESSION_STORAGE_KEY)).toBeNull();
    expect(navigated).toEqual([]);
  });

  it('F1.1-AC6 a valid code signs the user in and goes to the return URL', () => {
    const sent: [string, string][] = [];
    const { store, navigated } = setup({ login: () => of(challenge) }, (token, code) => {
      sent.push([token, code]);
      return of(session());
    });
    store.login({ email: 'ada@example.com', password: 'correct horse battery' });

    store.verifyMfa({ code: '123456', returnUrl: '/cv' });

    expect(sent).toEqual([['challenge-1', '123456']]);
    expect(store.mfaChallenge()).toBeNull();
    expect(store.accessToken()).toBe('token-1');
    expect(JSON.parse(localStorage.getItem(SESSION_STORAGE_KEY)!).accessToken).toBe('token-1');
    expect(navigated).toEqual(['/cv']);
  });

  it('F1.1-AC6 a wrong code shows the reason and keeps the code step', () => {
    const { store, navigated } = setup({ login: () => of(challenge) }, () =>
      problem(401, 'auth_mfa_invalid_code', 'The verification code is incorrect.'),
    );
    store.login({ email: 'ada@example.com', password: 'correct horse battery' });

    store.verifyMfa({ code: '000000' });

    expect(store.error()).toBe('The verification code is incorrect.');
    expect(store.mfaChallenge()).toEqual(challenge);
    expect(store.user()).toBeNull();
    expect(store.pending()).toBe(false);
    expect(navigated).toEqual([]);
  });

  it.each([
    ['auth_mfa_challenge_expired', 'Your sign-in attempt expired. Sign in again.'],
    ['auth_locked_out', 'Too many failed sign-in attempts.'],
  ])('F1.1-AC6 %s ends the code step and goes back to the password', (code, title) => {
    const { store } = setup({ login: () => of(challenge) }, () => problem(401, code, title));
    store.login({ email: 'ada@example.com', password: 'correct horse battery' });

    store.verifyMfa({ code: '123456' });

    expect(store.mfaChallenge()).toBeNull();
    expect(store.error()).toBe(title);
  });

  it('F1.1-AC6 a code without a pending challenge asks to sign in again, without calling the API', () => {
    let calls = 0;
    const { store } = setup({}, () => {
      calls++;
      return of(session());
    });

    store.verifyMfa({ code: '123456' });

    expect(calls).toBe(0);
    expect(store.error()).toBe(MFA_CHALLENGE_EXPIRED_MESSAGE);
  });

  it('F1.1-AC6 Back leaves the code step', () => {
    const { store } = setup({ login: () => of(challenge) });
    store.login({ email: 'ada@example.com', password: 'correct horse battery' });

    store.cancelMfa();

    expect(store.mfaChallenge()).toBeNull();
    expect(store.error()).toBeNull();
  });

  it('F1.1-AC6 the challenge is never written to storage', () => {
    const { store } = setup({ login: () => of(challenge) });

    store.login({ email: 'ada@example.com', password: 'correct horse battery' });

    expect(JSON.stringify({ ...localStorage })).not.toContain('challenge-1');
  });
});
