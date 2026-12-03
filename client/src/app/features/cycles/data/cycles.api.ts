import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';

import { Cycle } from './cycle.model';

/** Thin HTTP wrapper. No state here; the cycle store calls it. */
@Injectable({ providedIn: 'root' })
export class CyclesApi {
  private readonly http = inject(HttpClient);

  /** F0.4-BR1: answers 202 at once with the queued cycle; the worker runs it. */
  run(jobPostingId: string): Observable<Cycle> {
    return this.http.post<Cycle>('/api/cycles/run', { jobPostingId });
  }

  get(id: string): Observable<Cycle> {
    return this.http.get<Cycle>(`/api/cycles/${id}`);
  }

  screenshotUrl(id: string, step: number): string {
    return `/api/cycles/${id}/screenshots/${step}`;
  }
}
