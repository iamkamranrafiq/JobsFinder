import { defineConfig, devices } from '@playwright/test';

import { QA_STORAGE_STATE } from './e2e/support/qa-auth-setup';
import { SIGNED_IN } from './e2e/support/signed-in-state';

// Two projects:
// - `chromium`: the specs in e2e/ that stub the API per test with page.route, so the backend does not need to run.
//   They run against `ng serve`, which Playwright starts itself.
// - `qa`: the QA specs in e2e/qa/, which run against the REAL compose stack (web :4200, api :5080, db container).
// `npm run e2e` runs both, as before. CI runs them separately (.github/workflows/ci.yml): the `qa` project with
// E2E_EXTERNAL_SERVER=1, so Playwright uses the compose web container on :4200 instead of starting `ng serve`.
const externalServer = process.env['E2E_EXTERNAL_SERVER'] === '1';
const qaSpecs = /[\\/]qa[\\/][^\\/]+\.spec\.ts$/;

// F1.1-BR5: every page and API call requires sign-in.
// - chromium: a stub session in localStorage (the API is stubbed, so any token will do).
// - qa: globalSetup registers a real throwaway user; its session is the storage state and its token is sent on
//   every request. Workers load this file after globalSetup has run, so they see QA_ACCESS_TOKEN.
const qaToken = process.env['QA_ACCESS_TOKEN'];

export default defineConfig({
  testDir: './e2e',
  globalSetup: './e2e/support/qa-auth-setup.ts',
  fullyParallel: true,
  forbidOnly: !!process.env['CI'],
  retries: process.env['CI'] ? 2 : 0,
  reporter: 'list',
  use: {
    baseURL: 'http://localhost:4200',
    trace: 'on-first-retry',
  },
  projects: [
    {
      name: 'chromium',
      testIgnore: qaSpecs,
      use: { ...devices['Desktop Chrome'], storageState: SIGNED_IN },
    },
    {
      name: 'qa',
      testMatch: qaSpecs,
      use: {
        ...devices['Desktop Chrome'],
        storageState: QA_STORAGE_STATE,
        extraHTTPHeaders: qaToken ? { Authorization: `Bearer ${qaToken}` } : {},
      },
    },
  ],
  webServer: externalServer
    ? undefined
    : {
        command: 'npm start',
        url: 'http://localhost:4200',
        reuseExistingServer: !process.env['CI'],
        timeout: 120_000,
      },
});
