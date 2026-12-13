import { HttpClient, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';

import { SESSION_STORAGE_KEY } from './auth.model';
import { authInterceptor } from './auth.interceptor';
import { AuthStore } from './auth.store';

const UNAUTHORIZED = { title: 'Sign-in required.' };
const SESSION_ENDED = {
  title: 'Your session has ended. Sign in again.',
  code: 'auth_session_expired',
};
const UNAUTHORIZED_STATUS = { status: 401, statusText: 'Unauthorized' };

function freshSession(accessToken: string) {
  return {
    accessToken,
    expiresAt: new Date(Date.now() + 15 * 60_000).toISOString(),
    user: { id: 'u', tenantId: 't', email: 'ada@example.com' },
  };
}

/** Lets promise-based steps (the cross-tab refresh lock) run. */
const settle = () => new Promise((resolve) => setTimeout(resolve));

function setup(signedIn: boolean) {
  localStorage.clear();
  if (signedIn) {
    localStorage.setItem(
      SESSION_STORAGE_KEY,
      JSON.stringify({
        accessToken: 'token-1',
        expiresAt: new Date(Date.now() + 60_000).toISOString(),
        user: { id: 'u', tenantId: 't', email: 'ada@example.com' },
      }),
    );
  }
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      provideHttpClient(withInterceptors([authInterceptor])),
      provideHttpClientTesting(),
    ],
  });
  const router = TestBed.inject(Router);
  const navigations: unknown[] = [];
  router.navigate = ((commands: unknown[], extras: unknown) => {
    navigations.push([commands, extras]);
    return Promise.resolve(true);
  }) as Router['navigate'];
  return {
    http: TestBed.inject(HttpClient),
    backend: TestBed.inject(HttpTestingController),
    store: TestBed.inject(AuthStore),
    navigations,
  };
}

describe('authInterceptor', () => {
  it('F1.1-AC1 sends the access token to the API', () => {
    const { http, backend } = setup(true);

    http.get('/api/jobs').subscribe();

    expect(backend.expectOne('/api/jobs').request.headers.get('Authorization')).toBe(
      'Bearer token-1',
    );
  });

  it('F1.1-AC6 the MFA code step is sent without a token and a 401 there never triggers a refresh', () => {
    const { http, backend, store } = setup(true);
    let failed = false;

    http.post('/api/auth/mfa/verify', { mfaToken: 'c', code: '123456' }).subscribe({
      error: () => (failed = true),
    });
    const request = backend.expectOne('/api/auth/mfa/verify');
    expect(request.request.headers.has('Authorization')).toBe(false);
    request.flush(
      { title: 'The verification code is incorrect.', code: 'auth_mfa_invalid_code' },
      UNAUTHORIZED_STATUS,
    );

    expect(failed).toBe(true);
    backend.expectNone('/api/auth/refresh');
    expect(store.accessToken()).toBe('token-1');
  });

  it('never sends the token to other hosts', () => {
    const { http, backend } = setup(true);

    http.get('https://example.com/api/x').subscribe();

    expect(
      backend.expectOne('https://example.com/api/x').request.headers.has('Authorization'),
    ).toBe(false);
  });

  it('F1.1-AC7 a 401 whose refresh is refused drops the session and sends the user to sign in', async () => {
    const { http, backend, store, navigations } = setup(true);
    let failed = false;

    http.get('/api/cv/active').subscribe({ error: () => (failed = true) });
    backend.expectOne('/api/cv/active').flush(UNAUTHORIZED, UNAUTHORIZED_STATUS);
    await settle();
    backend.expectOne('/api/auth/refresh').flush(SESSION_ENDED, UNAUTHORIZED_STATUS);
    await settle();

    expect(failed).toBe(true);
    expect(store.user()).toBeNull();
    expect(localStorage.getItem(SESSION_STORAGE_KEY)).toBeNull();
    expect(navigations).toHaveLength(1);
  });

  it('F1.1-BR4 a rate-limited refresh passes its error on and keeps the user signed in', async () => {
    const { http, backend, store, navigations } = setup(true);
    let failure: unknown;

    http.get('/api/cv/active').subscribe({ error: (e: unknown) => (failure = e) });
    backend.expectOne('/api/cv/active').flush(UNAUTHORIZED, UNAUTHORIZED_STATUS);
    await settle();
    backend
      .expectOne('/api/auth/refresh')
      .flush(
        { title: 'Too many attempts. Wait a minute and try again.', code: 'auth_rate_limited' },
        { status: 429, statusText: 'Too Many Requests' },
      );
    await settle();

    expect((failure as { status?: number }).status).toBe(429);
    expect(store.user()).not.toBeNull();
    expect(localStorage.getItem(SESSION_STORAGE_KEY)).not.toBeNull();
    expect(navigations).toHaveLength(0);
  });

  it('F1.1-AC4 a 401 refreshes the session once and retries the request with the new token', async () => {
    const { http, backend, store, navigations } = setup(true);
    let body: unknown;

    http.get('/api/jobs').subscribe((b) => (body = b));
    backend.expectOne('/api/jobs').flush(UNAUTHORIZED, UNAUTHORIZED_STATUS);
    await settle();
    const refresh = backend.expectOne('/api/auth/refresh');
    expect(refresh.request.method).toBe('POST');
    expect(refresh.request.headers.get('X-JobsFinder-Client')).toBe('web');
    expect(refresh.request.headers.has('Authorization')).toBe(false);
    refresh.flush(freshSession('token-2'));
    await settle();

    const retry = backend.expectOne('/api/jobs');
    expect(retry.request.headers.get('Authorization')).toBe('Bearer token-2');
    retry.flush({ items: [] });

    expect(body).toEqual({ items: [] });
    expect(store.accessToken()).toBe('token-2');
    expect(JSON.parse(localStorage.getItem(SESSION_STORAGE_KEY)!).accessToken).toBe('token-2');
    expect(navigations).toHaveLength(0);
  });

  it('F1.1-AC4 concurrent 401s share one refresh', async () => {
    const { http, backend } = setup(true);

    http.get('/api/jobs').subscribe();
    http.get('/api/cv/active').subscribe();
    backend.expectOne('/api/jobs').flush(UNAUTHORIZED, UNAUTHORIZED_STATUS);
    backend.expectOne('/api/cv/active').flush(UNAUTHORIZED, UNAUTHORIZED_STATUS);
    await settle();

    backend.expectOne('/api/auth/refresh').flush(freshSession('token-2'));
    await settle();

    expect(backend.expectOne('/api/jobs').request.headers.get('Authorization')).toBe(
      'Bearer token-2',
    );
    expect(backend.expectOne('/api/cv/active').request.headers.get('Authorization')).toBe(
      'Bearer token-2',
    );
    backend.verify();
  });

  it('F1.1-AC5 a 401 on the retried request signs the user out without refreshing again', async () => {
    const { http, backend, store, navigations } = setup(true);

    http.get('/api/jobs').subscribe({ error: () => undefined });
    backend.expectOne('/api/jobs').flush(UNAUTHORIZED, UNAUTHORIZED_STATUS);
    await settle();
    backend.expectOne('/api/auth/refresh').flush(freshSession('token-2'));
    await settle();
    backend.expectOne('/api/jobs').flush(UNAUTHORIZED, UNAUTHORIZED_STATUS);
    await settle();

    backend.verify();
    expect(store.user()).toBeNull();
    expect(navigations).toHaveLength(1);
  });

  it('F1.1-AC4 a 401 on sign-out does not refresh', async () => {
    const { http, backend } = setup(true);

    http.post('/api/auth/logout', null).subscribe({ error: () => undefined });
    backend.expectOne('/api/auth/logout').flush(UNAUTHORIZED, UNAUTHORIZED_STATUS);
    await settle();

    backend.verify();
  });

  it('F1.1-AC4 other errors are passed on without a refresh', async () => {
    const { http, backend } = setup(true);
    let status = 0;

    http.get('/api/jobs').subscribe({ error: (e) => (status = e.status) });
    backend.expectOne('/api/jobs').flush({ title: 'Boom' }, { status: 500, statusText: 'Error' });
    await settle();

    backend.verify();
    expect(status).toBe(500);
  });

  it('F1.1-AC1 a wrong password on login is not treated as an expired session', () => {
    const { http, backend, navigations } = setup(false);

    http.post('/api/auth/login', {}).subscribe({ error: () => undefined });
    const request = backend.expectOne('/api/auth/login');
    expect(request.request.headers.has('Authorization')).toBe(false);
    request.flush(
      { title: 'The email or password is incorrect.' },
      { status: 401, statusText: 'Unauthorized' },
    );

    expect(navigations).toHaveLength(0);
  });
});
