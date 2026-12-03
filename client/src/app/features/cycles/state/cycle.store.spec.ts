import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { Observable, of, throwError } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

import { CvApi } from '../../cv/data/cv.api';
import { Cv } from '../../cv/data/cv.model';
import { JobPosting } from '../../sourcing/data/posting.model';
import { Cycle } from '../data/cycle.model';
import { CyclesApi } from '../data/cycles.api';
import {
  CYCLE_POLL_INTERVAL_MS,
  CycleStore,
  MAX_CYCLE_POLL_FAILURES,
  WORKER_WAIT_MS,
} from './cycle.store';

const posting: JobPosting = {
  id: 'p1',
  source: 'apify',
  company: 'Acme',
  title: 'Engineer',
  location: null,
  isRemote: false,
  applyUrl: 'https://job-boards.greenhouse.io/acme/jobs/1',
  applyPath: 'AtsUrl',
  postedAt: null,
  createdAt: '2026-12-03T10:00:00Z',
};

const cv = {
  document: { id: 'd1', fileName: 'ada.pdf' },
  profile: { id: 'v1', version: 1 },
} as unknown as Cv;

function cycle(change: Partial<Cycle> = {}): Cycle {
  return {
    id: 'c1',
    jobPostingId: 'p1',
    mode: 'DryRun',
    status: 'Queued',
    stage: 'Queued',
    reason: null,
    createdAt: '2026-12-03T10:00:00Z',
    startedAt: null,
    completedAt: null,
    applyRunId: null,
    screenshotSteps: [],
    fields: [],
    ...change,
  };
}

const running = cycle({ status: 'Running', stage: 'Apply' });
const prepared = cycle({
  status: 'Prepared',
  stage: 'Record',
  applyRunId: 'r1',
  screenshotSteps: [1],
});
const serverError = () => throwError(() => new HttpErrorResponse({ status: 500 }));

/** Cycle answers are used in order; the last one repeats. */
function setup(options: {
  answers?: (() => Observable<Cycle>)[];
  run?: () => Observable<Cycle>;
  active?: () => Observable<Cv>;
}) {
  const answers = options.answers ?? [() => of(prepared)];
  let call = 0;
  const get = vi.fn(() => answers[Math.min(call++, answers.length - 1)]());
  const run = vi.fn(options.run ?? (() => of(cycle())));
  TestBed.configureTestingModule({
    providers: [
      CycleStore,
      {
        provide: CyclesApi,
        useValue: { get, run, screenshotUrl: (id: string, step: number) => `/shots/${id}/${step}` },
      },
      {
        provide: CvApi,
        useValue: { getActive: options.active ?? (() => of(cv)), upload: () => of(cv) },
      },
    ],
  });
  const store = TestBed.inject(CycleStore);
  store.enter();
  return { store, get, run };
}

describe('CycleStore', () => {
  beforeEach(() => void vi.useFakeTimers());
  afterEach(() => void vi.useRealTimers());

  it('F0.4-AC1 polls a queued cycle until it is Prepared, then stops', async () => {
    const { store, get } = setup({ answers: [() => of(running), () => of(prepared)] });
    store.pick(posting);

    store.run();
    expect(store.cycle()?.status).toBe('Queued');
    expect(store.active()).toBe(true);
    expect(store.canRun()).toBe(false);

    await vi.advanceTimersByTimeAsync(CYCLE_POLL_INTERVAL_MS);
    expect(store.cycle()?.stage).toBe('Apply');
    await vi.advanceTimersByTimeAsync(CYCLE_POLL_INTERVAL_MS);
    expect(store.cycle()?.status).toBe('Prepared');
    expect(store.final()).toBe(true);
    expect(store.reasonText()).toBeNull();
    // The page shows the screenshots through the store; it never builds API URLs itself.
    expect(store.screenshots()).toEqual([{ step: 1, url: '/shots/c1/1' }]);

    await vi.advanceTimersByTimeAsync(CYCLE_POLL_INTERVAL_MS * 5);
    expect(get).toHaveBeenCalledTimes(2);
    expect(store.canRun()).toBe(true);
  });

  it('F0.4-AC1 has no screenshots before the cycle has a run', async () => {
    const { store } = setup({ answers: [() => of(running)] });
    expect(store.screenshots()).toEqual([]);
    store.pick(posting);

    store.run();
    await vi.advanceTimersByTimeAsync(CYCLE_POLL_INTERVAL_MS);

    expect(store.screenshots()).toEqual([]);
  });

  it('F0.4-BR1 runs the picked job and ignores a second run while one is on its way', async () => {
    const { store, run } = setup({ answers: [() => of(running)] });
    store.pick(posting);

    store.run();
    store.run();

    expect(run).toHaveBeenCalledTimes(1);
    expect(run).toHaveBeenCalledWith('p1');
  });

  it('F0.4-AC1 cannot run without a CV, and no CV yet is not an error', () => {
    const { store, run } = setup({
      active: () => throwError(() => new HttpErrorResponse({ status: 404 })),
    });
    store.pick(posting);

    store.run();

    expect(run).not.toHaveBeenCalled();
    expect(store.cv()).toBeNull();
    expect(store.cvError()).toBeNull();
  });

  it('F0.4-AC1 cannot run without a picked job', () => {
    const { store, run } = setup({});

    store.run();

    expect(store.cv()).not.toBeNull();
    expect(run).not.toHaveBeenCalled();
  });

  it('F0.4-AC2 gives the reason of a hand-off in words', async () => {
    const { store } = setup({
      answers: [() => of(cycle({ status: 'NeedsYou', stage: 'Record', reason: 'Captcha' }))],
    });
    store.pick(posting);

    store.run();
    await vi.advanceTimersByTimeAsync(CYCLE_POLL_INTERVAL_MS);

    expect(store.cycle()?.status).toBe('NeedsYou');
    expect(store.reasonText()).toContain('CAPTCHA');
  });

  it('F0.4-AC2 lists the fields left for the candidate', async () => {
    const fields = [
      {
        step: 1,
        label: 'Email*',
        required: true,
        outcome: 'Filled' as const,
        evidence: 'contact.email',
        reason: null,
      },
      {
        step: 1,
        label: 'Llamas?*',
        required: true,
        outcome: 'NeedsHuman' as const,
        evidence: null,
        reason: 'UnknownQuestion' as const,
      },
    ];
    const { store } = setup({
      answers: [
        () => of(cycle({ status: 'NeedsYou', stage: 'Record', reason: 'UnknownField', fields })),
      ],
    });
    store.pick(posting);

    store.run();
    await vi.advanceTimersByTimeAsync(CYCLE_POLL_INTERVAL_MS);

    expect(store.fieldsForYou().map((f) => f.label)).toEqual(['Llamas?*']);
  });

  it('F0.4-BR2 gives the reason of a failure in words', async () => {
    const { store } = setup({
      answers: [() => of(cycle({ status: 'Failed', stage: 'Apply', reason: 'Interrupted' }))],
    });
    store.pick(posting);

    store.run();
    await vi.advanceTimersByTimeAsync(CYCLE_POLL_INTERVAL_MS);

    expect(store.reasonText()).toContain('worker stopped');
  });

  it('F0.4-BR1 says that no worker seems to run when the cycle stays queued', async () => {
    const { store } = setup({ answers: [() => of(cycle())] });
    store.pick(posting);

    store.run();
    await vi.advanceTimersByTimeAsync(CYCLE_POLL_INTERVAL_MS);
    expect(store.waitingForWorker()).toBe(false);

    await vi.advanceTimersByTimeAsync(WORKER_WAIT_MS);
    expect(store.waitingForWorker()).toBe(true);
  });

  it('F0.4-AC1 shows the API error of a refused run', async () => {
    const { store } = setup({
      run: () =>
        throwError(
          () =>
            new HttpErrorResponse({
              status: 409,
              error: { title: 'Upload a CV before preparing an application.' },
            }),
        ),
    });
    store.pick(posting);

    store.run();

    expect(store.error()).toBe('Upload a CV before preparing an application.');
    expect(store.cycle()).toBeNull();
    expect(store.canRun()).toBe(true);
  });

  it('F0.4-AC1 keeps polling through a few failed requests, then reports the error', async () => {
    const { store, get } = setup({ answers: [serverError] });
    store.pick(posting);

    store.run();
    await vi.advanceTimersByTimeAsync(CYCLE_POLL_INTERVAL_MS * (MAX_CYCLE_POLL_FAILURES - 1));
    expect(store.error()).toBeNull();
    await vi.advanceTimersByTimeAsync(CYCLE_POLL_INTERVAL_MS);

    expect(store.error()).toBe('Something went wrong.');
    await vi.advanceTimersByTimeAsync(CYCLE_POLL_INTERVAL_MS * 5);
    expect(get).toHaveBeenCalledTimes(MAX_CYCLE_POLL_FAILURES);
  });

  it('F0.4-AC1 stops polling when the page is left and resumes on return', async () => {
    const { store, get } = setup({ answers: [() => of(running)] });
    store.pick(posting);
    store.run();
    await vi.advanceTimersByTimeAsync(CYCLE_POLL_INTERVAL_MS);
    const calls = get.mock.calls.length;

    store.leave();
    await vi.advanceTimersByTimeAsync(CYCLE_POLL_INTERVAL_MS * 5);
    expect(get).toHaveBeenCalledTimes(calls);

    store.enter();
    await vi.advanceTimersByTimeAsync(CYCLE_POLL_INTERVAL_MS);
    expect(get).toHaveBeenCalledTimes(calls + 1);
  });

  it('F0.1 rejects a file that is not a CV before uploading it', () => {
    const { store } = setup({});

    store.uploadCv(new File(['x'], 'cv.txt'));

    expect(store.cvError()).toBe('Only PDF or DOCX files are accepted.');
    expect(store.cvUploading()).toBe(false);
  });
});
