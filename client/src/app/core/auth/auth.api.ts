import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';

import { AuthResult, CLIENT_HEADER, Credentials, LoginResponse } from './auth.model';

/** Thin HTTP wrapper. No state here; the auth store calls it. */
@Injectable({ providedIn: 'root' })
export class AuthApi {
  private readonly http = inject(HttpClient);

  register(credentials: Credentials): Observable<AuthResult> {
    return this.http.post<AuthResult>('/api/auth/register', credentials);
  }

  /** A session, or (F1.1-AC6) a challenge when the account has MFA on. */
  login(credentials: Credentials): Observable<LoginResponse> {
    return this.http.post<LoginResponse>('/api/auth/login', credentials);
  }

  /** F1.1-AC6: the code step of an MFA sign-in. The refresh cookie is set when it succeeds. */
  verifyMfa(mfaToken: string, code: string): Observable<AuthResult> {
    return this.http.post<AuthResult>('/api/auth/mfa/verify', { mfaToken, code });
  }

  /** F1.1-AC4: the httpOnly refresh cookie goes along by itself (same origin); a new pair comes back. */
  refresh(): Observable<AuthResult> {
    return this.http.post<AuthResult>('/api/auth/refresh', null, {
      headers: { [CLIENT_HEADER.name]: CLIENT_HEADER.value },
    });
  }

  /**
   * Revokes this device's session. The header lets the API find it through the refresh cookie when the access
   * token has already expired.
   */
  logout(): Observable<void> {
    return this.http.post<void>('/api/auth/logout', null, {
      headers: { [CLIENT_HEADER.name]: CLIENT_HEADER.value },
    });
  }
}
