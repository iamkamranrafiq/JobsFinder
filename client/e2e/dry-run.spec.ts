import AxeBuilder from '@axe-core/playwright';
import { expect, test, type Page, type Route } from '@playwright/test';

// JF-12 (F0.4): run a DryRun cycle and view its outcome. The whole API is stubbed: no spec may start a real fetch,
// queue a real cycle or open a real job page.

const posting = {
  id: 'p1',
  source: 'apify',
  company: 'Acme',
  title: 'Backend Engineer',
  location: 'London',
  isRemote: true,
  applyUrl: 'https://job-boards.greenhouse.io/acme/jobs/1',
  applyPath: 'AtsUrl',
  postedAt: '2026-11-20T10:00:00Z',
  createdAt: '2026-11-24T10:00:00Z',
};

const emailPosting = {
  ...posting,
  id: 'p2',
  title: 'Support Engineer',
  applyUrl: 'mailto:jobs@example.com',
  applyPath: 'Email',
};

const cv = {
  document: {
    id: 'doc-1',
    fileName: 'ada.pdf',
    contentType: 'application/pdf',
    format: 'Pdf',
    sizeBytes: 1234,
    uploadedAt: '2026-12-03T09:00:00Z',
  },
  profile: {
    id: 'v-1',
    cvDocumentId: 'doc-1',
    version: 2,
    createdAt: '2026-12-03T09:00:00Z',
    data: {},
  },
};

function cycle(change: object = {}) {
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

const running = cycle({ status: 'Running', stage: 'Apply', startedAt: '2026-12-03T10:00:01Z' });
const prepared = cycle({
  status: 'Prepared',
  stage: 'Record',
  startedAt: '2026-12-03T10:00:01Z',
  completedAt: '2026-12-03T10:00:20Z',
  applyRunId: 'r1',
  screenshotSteps: [1],
  fields: [
    {
      step: 1,
      label: 'Email*',
      required: true,
      outcome: 'Filled',
      evidence: 'contact.email',
      reason: null,
    },
  ],
});

// A 1x1 PNG: the page only has to show whatever image the API returns.
const pixel = Buffer.from(
  'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==',
  'base64',
);

/** A stubbed backend. Tests change its fields while the page is open. */
class Backend {
  activeCv: object | null = cv;
  /** The answers of GET /api/cycles/c1, in order; the last one repeats. */
  answers: object[] = [prepared];
  onRun: (route: Route) => Promise<void> = (route) => route.fulfill({ status: 202, json: cycle() });
  readonly runBodies: (string | null)[] = [];
  readonly screenshotPaths: string[] = [];
  cycleCalls = 0;

  async install(page: Page) {
    await page.route('**/api/sourcing/status', (route) =>
      route.fulfill({ json: { state: 'Available', lastRun: null, currentFetchId: null } }),
    );
    await page.route('**/api/sourcing/fetches', (route) => route.abort());
    await page.route('**/api/sourcing/postings?**', (route) =>
      route.fulfill({
        json: { items: [posting, emailPosting], page: 1, pageSize: 20, totalCount: 2 },
      }),
    );
    await page.route('**/api/cv/active', (route) =>
      this.activeCv
        ? route.fulfill({ json: this.activeCv })
        : route.fulfill({ status: 404, json: { title: 'No CV.', code: 'cv_not_found' } }),
    );
    await page.route('**/api/cycles/run', (route) => {
      this.runBodies.push(route.request().postData());
      return this.onRun(route);
    });
    await page.route('**/api/cycles/c1', (route) => {
      const answer = this.answers[Math.min(this.cycleCalls++, this.answers.length - 1)];
      return route.fulfill({ json: answer });
    });
    await page.route('**/api/cycles/c1/screenshots/*', (route) => {
      this.screenshotPaths.push(new URL(route.request().url()).pathname);
      return route.fulfill({ contentType: 'image/png', body: pixel });
    });
  }
}

async function openAndPick(page: Page, backend: Backend) {
  await backend.install(page);
  await page.goto('/dry-run');
  await expect(page.getByTestId('active-cv')).toContainText('ada.pdf');
  await page.getByRole('button', { name: 'Pick Backend Engineer at Acme' }).click();
  await expect(page.getByTestId('picked-job')).toContainText('Backend Engineer');
}

test('F0.4-AC1 shows Prepared and the filled-form screenshot', async ({ page }) => {
  const backend = new Backend();
  backend.answers = [running, prepared];
  await openAndPick(page, backend);

  await page.getByRole('button', { name: 'Run DryRun' }).click();

  const outcome = page.getByTestId('cycle-outcome');
  await expect(outcome.getByTestId('cycle-status')).toHaveText('Queued');
  await expect(outcome.getByTestId('cycle-stage')).toContainText('Filling in the form');
  await expect(outcome.getByTestId('cycle-status')).toHaveText('Prepared', { timeout: 15_000 });
  await expect(outcome.getByRole('status')).toContainText('Nothing was sent');
  const screenshot = outcome.getByRole('img', { name: 'Filled form, step 1' });
  await expect(screenshot).toBeVisible();
  expect(await screenshot.evaluate((img: HTMLImageElement) => img.naturalWidth)).toBeGreaterThan(0);
  expect(backend.screenshotPaths).toContain('/api/cycles/c1/screenshots/1');
  expect(backend.runBodies).toEqual([JSON.stringify({ jobPostingId: 'p1' })]);
  await expect(page.getByTestId('cycle-stage')).toHaveCount(0);
});

test('F0.4-AC2 shows Needs you with the reason', async ({ page }) => {
  const backend = new Backend();
  backend.answers = [
    cycle({
      status: 'NeedsYou',
      stage: 'Record',
      reason: 'Captcha',
      completedAt: '2026-12-03T10:00:20Z',
      applyRunId: 'r1',
      screenshotSteps: [1],
    }),
  ];
  await openAndPick(page, backend);

  await page.getByRole('button', { name: 'Run DryRun' }).click();

  const outcome = page.getByTestId('cycle-outcome');
  await expect(outcome.getByTestId('cycle-status')).toHaveText('Needs you');
  await expect(outcome.getByTestId('cycle-reason')).toHaveText(
    'The page has a CAPTCHA. Open the job and finish it yourself.',
  );
  await expect(outcome.getByTestId('cycle-reason')).toHaveAttribute('role', 'status');
  await expect(outcome.getByRole('img', { name: 'Filled form, step 1' })).toBeVisible();
});

test('F0.4-AC2 lists the fields left for you on an unknown question', async ({ page }) => {
  const backend = new Backend();
  backend.answers = [
    cycle({
      status: 'NeedsYou',
      stage: 'Record',
      reason: 'UnknownField',
      applyRunId: 'r1',
      fields: [
        {
          step: 1,
          label: 'Email*',
          required: true,
          outcome: 'Filled',
          evidence: 'contact.email',
          reason: null,
        },
        {
          step: 1,
          label: '<b>How many llamas?</b>*',
          required: true,
          outcome: 'NeedsHuman',
          evidence: null,
          reason: 'UnknownQuestion',
        },
      ],
    }),
  ];
  await openAndPick(page, backend);

  await page.getByRole('button', { name: 'Run DryRun' }).click();

  await expect(page.getByTestId('cycle-status')).toHaveText('Needs you');
  await expect(page.getByTestId('cycle-reason')).toContainText('has no answer in your profile');
  const fields = page.getByTestId('fields-for-you');
  // Page text is shown as text, never as markup.
  await expect(fields).toContainText('<b>How many llamas?</b>*');
  await expect(fields).toContainText('Not a question we can answer');
  await expect(fields).not.toContainText('Email*');
});

test('F0.4-BR2 shows Failed with the reason', async ({ page }) => {
  const backend = new Backend();
  backend.answers = [cycle({ status: 'Failed', stage: 'Apply', reason: 'Interrupted' })];
  await openAndPick(page, backend);

  await page.getByRole('button', { name: 'Run DryRun' }).click();

  await expect(page.getByTestId('cycle-status')).toHaveText('Failed');
  await expect(page.getByRole('alert')).toHaveText(
    'The worker stopped while the cycle was running. Run it again.',
  );
  await expect(page.getByRole('img')).toHaveCount(0);
});

test('F0.4-BR1 disables Run while the cycle runs and allows it again once it has ended', async ({
  page,
}) => {
  const backend = new Backend();
  backend.answers = [running, running, prepared];
  await openAndPick(page, backend);
  const run = page.getByRole('button', { name: 'Run DryRun' });

  await run.click();

  await expect(run).toBeDisabled();
  await expect(page.getByTestId('cycle-status')).toHaveText('Prepared', { timeout: 15_000 });
  await expect(run).toBeEnabled();
  expect(backend.runBodies).toHaveLength(1);
});

test('F0.4-AC1 offers Pick only for jobs with an ATS link and needs a CV to run', async ({
  page,
}) => {
  const backend = new Backend();
  backend.activeCv = null;
  await backend.install(page);
  await page.goto('/dry-run');

  await expect(page.getByTestId('no-cv')).toBeVisible();
  await expect(page.getByRole('button', { name: /^Pick Support Engineer/ })).toHaveCount(0);
  await page.getByRole('button', { name: 'Pick Backend Engineer at Acme' }).click();
  await expect(page.getByRole('button', { name: 'Run DryRun' })).toBeDisabled();
});

test('F0.4-AC1 shows a refused run as an inline alert', async ({ page }) => {
  const backend = new Backend();
  backend.onRun = (route) =>
    route.fulfill({
      status: 404,
      contentType: 'application/problem+json',
      json: { title: 'The job posting does not exist.', status: 404, code: 'posting_not_found' },
    });
  await openAndPick(page, backend);

  await page.getByRole('button', { name: 'Run DryRun' }).click();

  await expect(page.getByRole('alert')).toHaveText('The job posting does not exist.');
  await expect(page.getByTestId('cycle-outcome')).toHaveCount(0);
});

test.describe('at 375px', () => {
  test.use({ viewport: { width: 375, height: 812 } });

  test('D4-AC5 the DryRun page does not scroll horizontally', async ({ page }) => {
    const backend = new Backend();
    await openAndPick(page, backend);
    await page.getByRole('button', { name: 'Run DryRun' }).click();
    await expect(page.getByRole('img', { name: 'Filled form, step 1' })).toBeVisible();

    const { scrollWidth, clientWidth } = await page.evaluate(() => ({
      scrollWidth: document.documentElement.scrollWidth,
      clientWidth: document.documentElement.clientWidth,
    }));
    expect(scrollWidth).toBeLessThanOrEqual(clientWidth);
  });
});

for (const colorScheme of ['light', 'dark'] as const) {
  test(`D4-AC6 the DryRun page meets WCAG 2.1 AA in the ${colorScheme} theme`, async ({ page }) => {
    await page.emulateMedia({ colorScheme });
    const backend = new Backend();
    backend.answers = [
      cycle({
        status: 'NeedsYou',
        stage: 'Record',
        reason: 'UnknownField',
        applyRunId: 'r1',
        screenshotSteps: [1],
        fields: [
          {
            step: 1,
            label: 'Llamas?*',
            required: true,
            outcome: 'NeedsHuman',
            evidence: null,
            reason: 'UnknownQuestion',
          },
        ],
      }),
    ];
    await openAndPick(page, backend);
    await page.getByRole('button', { name: 'Run DryRun' }).click();
    await expect(page.getByTestId('fields-for-you')).toBeVisible();

    const result = await new AxeBuilder({ page })
      .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa'])
      .analyze();
    expect(result.violations).toEqual([]);
  });
}
