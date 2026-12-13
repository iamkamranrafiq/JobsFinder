import { expect, Page, test } from '@playwright/test';

import { stubSourceStatus } from './support/stub-source-status';
import { SIGNED_OUT } from './support/signed-in-state';

// F1.1 (JF-21): register, sign in, sign out and route protection. The API is stubbed.

const session = {
  accessToken: 'token-from-api',
  expiresAt: '2099-01-01T00:00:00Z',
  user: { id: 'u1', tenantId: 't1', email: 'ada@example.com' },
};

const emptyJobs = { items: [], page: 1, pageSize: 20, totalCount: 0 };

async function stubJobs(page: Page, authHeaders: (string | undefined)[] = []): Promise<void> {
  await page.route('**/api/jobs?**', async (route) => {
    authHeaders.push(route.request().headers()['authorization']);
    await route.fulfill({ json: emptyJobs });
  });
}

test.describe('signed out', () => {
  test.use({ storageState: SIGNED_OUT });

  test('F1.1-BR5 a protected page sends the visitor to sign in, keeping the return URL', async ({
    page,
  }) => {
    await page.goto('/cv');

    await expect(page).toHaveURL(/\/login\?returnUrl=%2Fcv$/);
    await expect(page.getByRole('heading', { name: 'Sign in', level: 1 })).toBeVisible();
    await expect(page.getByRole('navigation', { name: 'Main' })).toHaveCount(0);
  });

  test('F1.1-AC1 registering signs the user in and sends the token to the API', async ({
    page,
  }) => {
    await stubSourceStatus(page);
    const authHeaders: (string | undefined)[] = [];
    await stubJobs(page, authHeaders);
    let body: unknown;
    await page.route('**/api/auth/register', async (route) => {
      body = route.request().postDataJSON();
      await route.fulfill({ status: 201, json: session });
    });

    await page.goto('/register?returnUrl=%2Fjobs');
    await page.getByLabel('Email').fill('ada@example.com');
    await page.getByLabel('Password').fill('correct horse battery');
    await page.getByRole('button', { name: 'Create account' }).click();

    await expect(page).toHaveURL(/\/jobs$/);
    expect(body).toEqual({ email: 'ada@example.com', password: 'correct horse battery' });
    await expect(page.getByTestId('signed-in-email')).toHaveText('ada@example.com');
    await expect(page.getByRole('navigation', { name: 'Main' })).toBeVisible();
    await expect.poll(() => authHeaders).toContain('Bearer token-from-api');
  });

  test('F1.1-AC2 a password under 10 characters is refused with the reason before sending', async ({
    page,
  }) => {
    let sent = false;
    await page.route('**/api/auth/register', async (route) => {
      sent = true;
      await route.fulfill({ status: 201, json: session });
    });

    await page.goto('/register');
    await page.getByLabel('Email').fill('ada@example.com');
    await page.getByLabel('Password').fill('short');
    await page.getByRole('button', { name: 'Create account' }).click();

    await expect(page.getByText('Password must be at least 10 characters.')).toBeVisible();
    expect(sent).toBe(false);
    await expect(page).toHaveURL(/\/register$/);
  });

  test('F1.1-AC2 a breached password is refused with the reason from the API', async ({ page }) => {
    const reason = 'This password appears in a known data breach. Choose a different one.';
    await page.route('**/api/auth/register', (route) =>
      route.fulfill({
        status: 400,
        contentType: 'application/problem+json',
        body: JSON.stringify({
          title: 'One or more validation errors occurred.',
          status: 400,
          code: 'validation_failed',
          errors: { Password: [reason] },
        }),
      }),
    );

    await page.goto('/register');
    await page.getByLabel('Email').fill('ada@example.com');
    await page.getByLabel('Password').fill('password123');
    await page.getByRole('button', { name: 'Create account' }).click();

    await expect(page.getByRole('alert')).toHaveText(reason);
    await expect(page).toHaveURL(/\/register$/);
  });

  test('F1.1-AC1 a wrong password shows the API message and stays on sign-in', async ({ page }) => {
    await page.route('**/api/auth/login', (route) =>
      route.fulfill({
        status: 401,
        contentType: 'application/problem+json',
        body: JSON.stringify({
          title: 'The email or password is incorrect.',
          status: 401,
          code: 'auth_invalid_credentials',
        }),
      }),
    );

    await page.goto('/login');
    await page.getByLabel('Email').fill('ada@example.com');
    await page.getByLabel('Password').fill('not the password');
    await page.getByRole('button', { name: 'Sign in' }).click();

    await expect(page.getByRole('alert')).toHaveText('The email or password is incorrect.');
    await expect(page).toHaveURL(/\/login$/);
  });

  for (const refusal of [
    {
      req: 'F1.1-AC3',
      name: 'a locked account shows the lockout message',
      status: 401,
      title:
        'Too many failed sign-in attempts. Your account is locked for up to 15 minutes; try again later.',
      code: 'auth_locked_out',
    },
    {
      req: 'F1.1-BR4',
      name: 'a rate-limited sign-in shows the wait message',
      status: 429,
      title: 'Too many attempts. Wait a minute and try again.',
      code: 'auth_rate_limited',
    },
  ]) {
    test(`${refusal.req} ${refusal.name} and stays on sign-in`, async ({ page }) => {
      await page.route('**/api/auth/login', (route) =>
        route.fulfill({
          status: refusal.status,
          contentType: 'application/problem+json',
          headers: refusal.status === 429 ? { 'Retry-After': '42' } : {},
          body: JSON.stringify({
            title: refusal.title,
            status: refusal.status,
            code: refusal.code,
          }),
        }),
      );

      await page.goto('/login');
      await page.getByLabel('Email').fill('ada@example.com');
      await page.getByLabel('Password').fill('correct horse battery staple');
      await page.getByRole('button', { name: 'Sign in' }).click();

      await expect(page.getByRole('alert')).toHaveText(refusal.title);
      await expect(page).toHaveURL(/\/login$/);
    });
  }

  test('F1.1-AC1 signing in returns to the page that was asked for', async ({ page }) => {
    await stubSourceStatus(page);
    await stubJobs(page);
    await page.route('**/api/auth/login', (route) => route.fulfill({ json: session }));

    await page.goto('/jobs');
    await expect(page).toHaveURL(/\/login\?returnUrl=%2Fjobs$/);
    await page.getByLabel('Email').fill('ada@example.com');
    await page.getByLabel('Password').fill('correct horse battery');
    await page.getByRole('button', { name: 'Sign in' }).click();

    await expect(page).toHaveURL(/\/jobs$/);
    await expect(page.getByTestId('signed-in-email')).toHaveText('ada@example.com');
  });
});

test.describe('signed in', () => {
  test('F1.1-AC7 a 401 from the API ends the session and goes to sign in', async ({ page }) => {
    await stubSourceStatus(page);
    await page.route('**/api/jobs?**', (route) =>
      route.fulfill({
        status: 401,
        contentType: 'application/problem+json',
        body: JSON.stringify({ title: 'Sign-in required.', status: 401, code: 'unauthenticated' }),
      }),
    );

    await page.goto('/jobs');

    await expect(page).toHaveURL(/\/login\?returnUrl=%2Fjobs$/);
    expect(await page.evaluate(() => localStorage.getItem('jobsfinder.session'))).toBeNull();
  });

  test('F1.1-AC1 signing out forgets the session', async ({ page }) => {
    await stubSourceStatus(page);
    await stubJobs(page);
    let loggedOut = false;
    await page.route('**/api/auth/logout', async (route) => {
      loggedOut = true;
      await route.fulfill({ status: 204 });
    });

    await page.goto('/jobs');
    await page.getByRole('button', { name: 'Sign out' }).click();

    await expect(page).toHaveURL(/\/login$/);
    await expect.poll(() => loggedOut).toBe(true);
    await page.goto('/cv');
    await expect(page).toHaveURL(/\/login\?returnUrl=%2Fcv$/);
  });
});
