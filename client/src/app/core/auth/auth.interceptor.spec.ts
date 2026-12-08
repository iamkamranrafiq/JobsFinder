import { HttpClient, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';

import { SESSION_STORAGE_KEY } from './auth.model';
import { authInterceptor } from './auth.interceptor';
import { AuthStore } from './auth.store';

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

  it('never sends the token to other hosts', () => {
    const { http, backend } = setup(true);

    http.get('https://example.com/api/x').subscribe();

    expect(
      backend.expectOne('https://example.com/api/x').request.headers.has('Authorization'),
    ).toBe(false);
  });

  it('F1.1-AC7 a 401 drops the session and sends the user to sign in', () => {
    const { http, backend, store, navigations } = setup(true);
    let failed = false;

    http.get('/api/cv/active').subscribe({ error: () => (failed = true) });
    backend
      .expectOne('/api/cv/active')
      .flush({ title: 'Sign-in required.' }, { status: 401, statusText: 'Unauthorized' });

    expect(failed).toBe(true);
    expect(store.user()).toBeNull();
    expect(navigations).toHaveLength(1);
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
