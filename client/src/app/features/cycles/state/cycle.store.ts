import { HttpErrorResponse } from '@angular/common/http';
import { computed, inject } from '@angular/core';
import {
  patchState,
  signalStore,
  withComputed,
  withMethods,
  withProps,
  withState,
} from '@ngrx/signals';
import { rxMethod } from '@ngrx/signals/rxjs-interop';
import { tapResponse } from '@ngrx/operators';
import {
  EMPTY,
  Subject,
  catchError,
  exhaustMap,
  filter,
  map,
  pipe,
  switchMap,
  takeUntil,
  takeWhile,
  tap,
  timer,
} from 'rxjs';

import { toErrorMessage } from '../../../core/http/problem-details';
import { CvApi } from '../../cv/data/cv.api';
import { Cv } from '../../cv/data/cv.model';
import { checkCvFile } from '../../cv/state/cv.store';
import { JobPosting } from '../../sourcing/data/posting.model';
import { CyclesApi } from '../data/cycles.api';
import { Cycle, REASON_TEXTS, isFinal } from '../data/cycle.model';

/** Pause between cycle requests while it runs (SignalR is F4.3). */
export const CYCLE_POLL_INTERVAL_MS = 2000;

/** Cycle requests that may fail in a row before the page stops asking. */
export const MAX_CYCLE_POLL_FAILURES = 3;

/** How long a cycle may stay queued before the page says that no worker seems to run. */
export const WORKER_WAIT_MS = 15000;

interface CycleState {
  cv: Cv | null;
  cvLoading: boolean;
  cvUploading: boolean;
  cvError: string | null;
  picked: JobPosting | null;
  cycle: Cycle | null;
  starting: boolean;
  /** When the followed cycle was queued, by this page's clock. */
  queuedAt: number | null;
  waitingForWorker: boolean;
  error: string | null;
}

const initialState: CycleState = {
  cv: null,
  cvLoading: false,
  cvUploading: false,
  cvError: null,
  picked: null,
  cycle: null,
  starting: false,
  queuedAt: null,
  waitingForWorker: false,
  error: null,
};

/** Feature store (F0.4): provide it on the DryRun route, not in root. */
export const CycleStore = signalStore(
  withState(initialState),
  withProps(() => ({ _left: new Subject<void>() })),
  withComputed(({ cycle, starting, cv, picked }, api = inject(CyclesApi)) => ({
    final: computed(() => isFinal(cycle())),
    /** A cycle of this page is on its way: it is starting, queued or running. */
    active: computed(() => starting() || (cycle() !== null && !isFinal(cycle()))),
    reasonText: computed(() => {
      const reason = cycle()?.reason;
      return reason ? REASON_TEXTS[reason] : null;
    }),
    canRun: computed(
      () =>
        cv() !== null && picked() !== null && !starting() && (cycle() === null || isFinal(cycle())),
    ),
    fieldsForYou: computed(() => (cycle()?.fields ?? []).filter((f) => f.outcome === 'NeedsHuman')),
    /** F0.4-AC1: the filled-form screenshots of the cycle's apply run, one per step, with the URL to show each. */
    screenshots: computed(() => {
      const current = cycle();
      return (current?.screenshotSteps ?? []).map((step) => ({
        step,
        url: api.screenshotUrl(current!.id, step),
      }));
    }),
  })),
  withMethods((store, api = inject(CyclesApi)) => ({
    /** Polls until the cycle has its outcome (F0.4-AC1, AC2). */
    _follow: rxMethod<string>(
      pipe(
        switchMap((id) => {
          let failures = 0;
          return timer(CYCLE_POLL_INTERVAL_MS, CYCLE_POLL_INTERVAL_MS).pipe(
            exhaustMap(() =>
              api.get(id).pipe(
                tap(() => (failures = 0)),
                catchError((err: unknown) => {
                  if (++failures >= MAX_CYCLE_POLL_FAILURES) {
                    throw err;
                  }
                  return EMPTY;
                }),
              ),
            ),
            takeWhile((cycle) => !isFinal(cycle), true),
            takeUntil(store._left),
            tapResponse({
              next: (cycle) => {
                const queuedAt = store.queuedAt();
                patchState(store, {
                  cycle,
                  waitingForWorker:
                    cycle.status === 'Queued' &&
                    queuedAt !== null &&
                    Date.now() - queuedAt >= WORKER_WAIT_MS,
                });
              },
              error: (err) =>
                patchState(store, { error: toErrorMessage(err), waitingForWorker: false }),
            }),
          );
        }),
      ),
    ),
  })),
  withMethods((store, api = inject(CyclesApi), cvApi = inject(CvApi)) => ({
    /** The active CV, if there is one; 404 means none yet. */
    loadCv: rxMethod<void>(
      pipe(
        tap(() => patchState(store, { cvLoading: true, cvError: null })),
        switchMap(() =>
          cvApi.getActive().pipe(
            tapResponse({
              next: (cv) => patchState(store, { cv }),
              error: (err) =>
                patchState(store, {
                  cv: null,
                  cvError:
                    err instanceof HttpErrorResponse && err.status === 404
                      ? null
                      : toErrorMessage(err),
                }),
              finalize: () => patchState(store, { cvLoading: false }),
            }),
          ),
        ),
      ),
    ),

    /** F0.1: the same upload as the CV page; the new CV becomes the active one. */
    uploadCv: rxMethod<File>(
      pipe(
        map((file) => ({ file, problem: checkCvFile(file) })),
        tap(({ problem }) =>
          patchState(store, { cvError: problem, cvUploading: problem === null }),
        ),
        filter(({ problem }) => problem === null),
        switchMap(({ file }) =>
          cvApi.upload(file).pipe(
            tapResponse({
              next: (cv) => patchState(store, { cv }),
              error: (err) => patchState(store, { cvError: toErrorMessage(err) }),
              finalize: () => patchState(store, { cvUploading: false }),
            }),
          ),
        ),
      ),
    ),

    pick(posting: JobPosting): void {
      patchState(store, { picked: posting });
    },

    /** F0.4-BR1: queues a DryRun cycle on the picked job, then follows it. Ignored while one is on its way. */
    run: rxMethod<void>(
      pipe(
        exhaustMap(() => {
          const posting = store.picked();
          if (!store.canRun() || !posting) {
            return EMPTY;
          }
          patchState(store, { starting: true, error: null, cycle: null, waitingForWorker: false });
          return api.run(posting.id).pipe(
            takeUntil(store._left),
            tapResponse({
              next: (cycle) => {
                patchState(store, { cycle, queuedAt: Date.now() });
                store._follow(cycle.id);
              },
              error: (err) => patchState(store, { error: toErrorMessage(err) }),
              finalize: () => patchState(store, { starting: false }),
            }),
          );
        }),
      ),
    ),
  })),
  withMethods((store) => ({
    /** The page is shown: load the CV, and pick up the cycle this page was following. */
    enter(): void {
      store.loadCv();
      const cycle = store.cycle();
      if (cycle && !isFinal(cycle)) {
        store._follow(cycle.id);
      }
    },

    /** The page is left: stop asking. The cycle goes on in the worker. */
    leave(): void {
      store._left.next();
      patchState(store, { starting: false, waitingForWorker: false });
    },
  })),
);
