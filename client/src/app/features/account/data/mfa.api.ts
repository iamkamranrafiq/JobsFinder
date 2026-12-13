import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';

import { MfaSetup, MfaStatus } from './mfa.model';

/** Thin HTTP wrapper for the signed-in user's MFA settings (F1.1-AC6). No state here; MfaStore calls it. */
@Injectable({ providedIn: 'root' })
export class MfaApi {
  private readonly http = inject(HttpClient);

  status(): Observable<MfaStatus> {
    return this.http.get<MfaStatus>('/api/auth/mfa');
  }

  setup(): Observable<MfaSetup> {
    return this.http.post<MfaSetup>('/api/auth/mfa/setup', null);
  }

  enable(code: string): Observable<MfaStatus> {
    return this.http.post<MfaStatus>('/api/auth/mfa/enable', { code });
  }

  disable(code: string): Observable<MfaStatus> {
    return this.http.post<MfaStatus>('/api/auth/mfa/disable', { code });
  }
}
