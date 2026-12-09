import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';

import { AuthResult, Credentials } from './auth.model';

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

  logout(): Observable<void> {
    return this.http.post<void>('/api/auth/logout', null);
  }
}
