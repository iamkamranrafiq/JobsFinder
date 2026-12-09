import { expect, test, type Page } from '@playwright/test';

import { STUB_SESSION, storageStateFor } from './support/signed-in-state';
import { stubSourceStatus } from './support/stub-source-status';

// JF-21: the signed-in toolbar (brand, main navigation, the user's email and Sign out) must fit a 375px screen
// even for a long email, on every signed-in page (the QA throwaway users have long addresses). The API is stubbed.

const LONG_EMAIL = 'qa-1765230000000-k3j4h5g6f7d8s9a0-throwaway-account@example-company.co.uk';

test.use({
  viewport: { width: 375, height: 812 },
  storageState: storageStateFor({
    ...STUB_SESSION,
    user: { ...STUB_SESSION.user, email: LONG_EMAIL },
  }),
});

const profile = {
  identity: { fullName: 'Ada Lovelace', headline: 'Senior .NET Engineer' },
  contact: { email: 'ada@example.com', phone: null, location: 'London, UK' },
  summary: 'Backend engineer.',
  skills: [{ name: 'C#', proficiency: 'Expert', years: 10 }],
  experience: [
    {
      role: 'Lead Engineer',
      company: 'Analytical Engines Ltd',
      startDate: '2019-03',
      endDate: null,
      isCurrent: true,
      achievements: ['Built the difference engine'],
    },
  ],
  education: [],
  certifications: [],
  links: [],
  workAuthorisation: null,
  currentEmployer: 'Analytical Engines Ltd',
  preferences: {
    targetRoles: [],
    locations: [],
    remote: null,
    salaryMin: null,
    salaryMax: null,
    salaryCurrency: null,
    noticePeriod: null,
  },
};

const cv = {
  document: {
    id: 'doc-1',
    fileName: 'ada.pdf',
    contentType: 'application/pdf',
    format: 'Pdf',
    sizeBytes: 1234,
    uploadedAt: '2026-11-22T12:00:00Z',
  },
  profile: {
    id: 'p-1',
    cvDocumentId: 'doc-1',
    version: 1,
    createdAt: '2026-11-23T09:00:00Z',
    data: profile,
  },
};

test.beforeEach(async ({ page }) => {
  // Anything not stubbed below answers 404, so pages render their empty or error states.
  await page.route('**/api/**', (route) =>
    route.fulfill({
      status: 404,
      contentType: 'application/problem+json',
      body: JSON.stringify({ title: 'Not found.', status: 404, code: 'not_found' }),
    }),
  );
  await stubSourceStatus(page);
  await page.route('**/api/jobs?**', (route) =>
    route.fulfill({ json: { items: [], page: 1, pageSize: 20, totalCount: 0 } }),
  );
  await page.route('**/api/cv', (route) => route.fulfill({ status: 201, json: cv }));
});

async function expectToolbarFits(page: Page) {
  await expect(page.getByRole('button', { name: 'Sign out' })).toBeVisible();
  const { scrollWidth, innerWidth } = await page.evaluate(() => ({
    scrollWidth: document.documentElement.scrollWidth,
    innerWidth: window.innerWidth,
  }));
  expect(scrollWidth).toBeLessThanOrEqual(innerWidth);
  const toolbarRight = await page
    .locator('mat-toolbar')
    .evaluate((el) =>
      Math.max(...[...el.querySelectorAll('*')].map((c) => c.getBoundingClientRect().right)),
    );
  expect(toolbarRight).toBeLessThanOrEqual(375);
  // A wrapped second row stays inside the toolbar instead of covering the page.
  const toolbar = (await page.locator('mat-toolbar').boundingBox())!;
  const signOut = (await page.getByRole('button', { name: 'Sign out' }).boundingBox())!;
  expect(signOut.y + signOut.height).toBeLessThanOrEqual(toolbar.y + toolbar.height + 0.5);
}

test('JF-21 the signed-in toolbar fits 375px with a long email on /jobs', async ({ page }) => {
  await page.goto('/jobs');
  await expect(page.getByRole('heading', { level: 1 })).toBeVisible();
  await expectToolbarFits(page);
});

test('JF-21 the signed-in toolbar fits 375px with a long email on /cv and the CV edit form', async ({
  page,
}) => {
  await page.goto('/cv');
  await expect(page.getByRole('heading', { name: 'Your CV' })).toBeVisible();
  await expectToolbarFits(page);

  await page.getByLabel('CV file').setInputFiles({
    name: 'ada.pdf',
    mimeType: 'application/pdf',
    buffer: Buffer.from('%PDF-1.7 test'),
  });
  await page.getByRole('button', { name: 'Upload' }).click();
  await page.getByRole('button', { name: 'Edit profile' }).click();
  await expect(page.getByTestId('profile-form')).toBeVisible();
  await expectToolbarFits(page);
});

test('JF-21 the signed-in toolbar fits 375px with a long email on /dry-run', async ({ page }) => {
  await page.goto('/dry-run');
  await expect(page.getByRole('heading', { name: 'DryRun', level: 1 })).toBeVisible();
  await expectToolbarFits(page);
});

test('JF-21 the email stays available to assistive technology on a narrow screen', async ({
  page,
}) => {
  await page.goto('/jobs');

  await expect(page.getByTestId('signed-in-email')).toHaveText(LONG_EMAIL);
  await expect(page.getByRole('button', { name: 'Sign out' })).toHaveAttribute(
    'title',
    `Sign out ${LONG_EMAIL}`,
  );
});
