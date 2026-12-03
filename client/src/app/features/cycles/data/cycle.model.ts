// Mirrors JobsFinder.Application.Cycles.CycleDto. Enums are serialized as strings by the API.
export type CycleMode = 'DryRun';

/** F0.4-BR2: the last three are the outcome. There is no submitted state in Phase 0. */
export type CycleStatus = 'Queued' | 'Running' | 'Prepared' | 'NeedsYou' | 'Failed';

export type CycleStage = 'Queued' | 'Load' | 'Apply' | 'Record';

export type CycleReason =
  | 'UnknownField'
  | 'CvNotAttached'
  | 'PageLoad'
  | 'UrlNotAllowed'
  | 'FormNotRecognised'
  | 'StepNotReached'
  | 'Screenshot'
  | 'TimedOut'
  | 'BrowserUnavailable'
  | 'BrowserError'
  | 'Captcha'
  | 'LoginWall'
  | 'Interrupted'
  | 'Unexpected'
  | 'PostingNotFound'
  | 'NoProfile';

export type ApplyFieldOutcome = 'Filled' | 'NeedsHuman';

export type NeedsHumanReason =
  | 'UnknownQuestion'
  | 'NoEvidence'
  | 'Ambiguous'
  | 'NeverAnswered'
  | 'DoesNotFit'
  | 'NoMatchingOption'
  | 'NotApplied'
  | 'NotCleared'
  | 'AppearedLater'
  | 'NotKept';

/** Mirrors JobsFinder.Domain.Applying.ApplyFieldResult. The label is page text: show it as plain text only. */
export interface ApplyFieldResult {
  step: number;
  label: string;
  required: boolean;
  outcome: ApplyFieldOutcome;
  evidence: string | null;
  reason: NeedsHumanReason | null;
}

export interface Cycle {
  id: string;
  jobPostingId: string;
  mode: CycleMode;
  status: CycleStatus;
  stage: CycleStage;
  reason: CycleReason | null;
  createdAt: string;
  startedAt: string | null;
  completedAt: string | null;
  applyRunId: string | null;
  screenshotSteps: number[];
  fields: ApplyFieldResult[];
}

export const FINAL_STATUSES: readonly CycleStatus[] = ['Prepared', 'NeedsYou', 'Failed'];

export function isFinal(cycle: Cycle | null): boolean {
  return cycle !== null && FINAL_STATUSES.includes(cycle.status);
}

export const STATUS_LABELS: Record<CycleStatus, string> = {
  Queued: 'Queued',
  Running: 'Running',
  Prepared: 'Prepared',
  NeedsYou: 'Needs you',
  Failed: 'Failed',
};

export const STAGE_LABELS: Record<CycleStage, string> = {
  Queued: 'Waiting for the worker…',
  Load: 'Checking the job and your CV…',
  Apply: 'Filling in the form… this can take up to two minutes.',
  Record: 'Saving the outcome…',
};

/** F0.4-AC2, BR2: the reason in words. */
export const REASON_TEXTS: Record<CycleReason, string> = {
  UnknownField:
    'A question on the form has no answer in your profile. Open the job and answer it yourself.',
  CvNotAttached: 'Your CV could not be attached. Open the job and attach it yourself.',
  PageLoad: 'The job page did not load.',
  UrlNotAllowed: 'This job is not on a public Greenhouse board, so it cannot be filled in.',
  FormNotRecognised: 'The page has no application form we recognise.',
  StepNotReached: 'The next step of the form could not be reached.',
  Screenshot: 'The screenshot of the form could not be taken.',
  TimedOut: 'Filling in the form took too long.',
  BrowserUnavailable: 'The browser could not be started.',
  BrowserError: 'The browser stopped working.',
  Captcha: 'The page has a CAPTCHA. Open the job and finish it yourself.',
  LoginWall: 'The page asks you to sign in. Open the job and finish it yourself.',
  Interrupted: 'The worker stopped while the cycle was running. Run it again.',
  Unexpected: 'Something went wrong while running the cycle.',
  PostingNotFound: 'The job no longer exists.',
  NoProfile: 'There is no CV to apply with. Upload one first.',
};

export const FIELD_REASON_TEXTS: Record<NeedsHumanReason, string> = {
  UnknownQuestion: 'Not a question we can answer',
  NoEvidence: 'Your profile has no answer',
  Ambiguous: 'More than one answer is possible',
  NeverAnswered: 'Always left to you',
  DoesNotFit: 'The answer does not fit the field',
  NoMatchingOption: 'No option matches your profile',
  NotApplied: 'The page did not take the answer',
  NotCleared: 'The page filled in something else',
  AppearedLater: 'Asked after the form was filled in',
  NotKept: 'The answer was lost',
};
