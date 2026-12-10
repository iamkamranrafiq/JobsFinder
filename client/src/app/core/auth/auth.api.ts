import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';

import { AuthResult, CLIENT_HEADER, Credentials } from './auth.model';

/** Thin HTTP wrapper. No state here; the auth store calls it. */
@Injectable({ providedIn: 'root' })
export class AuthApi {
  private readonly http = inject(HttpClient);

  register(credentials: Credentials): Observable<AuthResult> {
    return this.http.post<AuthResult>('/api/auth/register', credentials);
  }

  login(credentials: Credentials): Observable<AuthResult> {
    return this.http.post<AuthResult>('/api/auth/login', credentials);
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
