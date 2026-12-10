import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';

import { AuthApi } from './auth.api';

function setup() {
  TestBed.configureTestingModule({
    providers: [provideHttpClient(), provideHttpClientTesting()],
  });
  return { api: TestBed.inject(AuthApi), backend: TestBed.inject(HttpTestingController) };
}

describe('AuthApi', () => {
  it('F1.1-AC4 refresh posts with the anti-CSRF client header and no body', () => {
    const { api, backend } = setup();

    api.refresh().subscribe();

    const request = backend.expectOne('/api/auth/refresh');
    expect(request.request.method).toBe('POST');
    expect(request.request.body).toBeNull();
    expect(request.request.headers.get('X-JobsFinder-Client')).toBe('web');
  });

  it('F1.1-AC5 sign-out sends the client header so an expired session is still revoked by its cookie', () => {
    const { api, backend } = setup();

    api.logout().subscribe();

    const request = backend.expectOne('/api/auth/logout');
    expect(request.request.method).toBe('POST');
    expect(request.request.headers.get('X-JobsFinder-Client')).toBe('web');
  });
});
