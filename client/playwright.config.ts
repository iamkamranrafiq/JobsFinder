import { defineConfig, devices } from '@playwright/test';

// Two projects:
// - `chromium`: the specs in e2e/ that stub the API per test with page.route, so the backend does not need to run.
//   They run against `ng serve`, which Playwright starts itself.
// - `qa`: the QA specs in e2e/qa/, which run against the REAL compose stack (web :4200, api :5080, db container).
// `npm run e2e` runs both, as before. CI runs them separately (.github/workflows/ci.yml): the `qa` project with
// E2E_EXTERNAL_SERVER=1, so Playwright uses the compose web container on :4200 instead of starting `ng serve`.
const externalServer = process.env['E2E_EXTERNAL_SERVER'] === '1';
const qaSpecs = /[\\/]qa[\\/][^\\/]+\.spec\.ts$/;

export default defineConfig({
  testDir: './e2e',
  fullyParallel: true,
  forbidOnly: !!process.env['CI'],
  retries: process.env['CI'] ? 2 : 0,
  reporter: 'list',
  use: {
    baseURL: 'http://localhost:4200',
    trace: 'on-first-retry',
  },
  projects: [
    { name: 'chromium', testIgnore: qaSpecs, use: { ...devices['Desktop Chrome'] } },
    { name: 'qa', testMatch: qaSpecs, use: { ...devices['Desktop Chrome'] } },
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
