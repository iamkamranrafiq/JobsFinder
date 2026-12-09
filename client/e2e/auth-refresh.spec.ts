import { expect, Page, test } from '@playwright/test';

import { stubSourceStatus } from './support/stub-source-status';
import { storageStateFor } from './support/signed-in-state';

// F1.1 (JF-22): an expired access token is swapped for a new pair through the httpOnly refresh cookie, and a
// refused refresh ends the session. The API is stubbed; the cookie itself is the browser's and the API's business.

const user = { id: 'u1', tenantId: 't1', email: 'ada@example.com' };
const emptyJobs = { items: [], page: 1, pageSize: 20, totalCount: 0 };
const fresh = { accessToken: 'token-2', expiresAt: '2099-01-01T00:00:00Z', user };

const expiredSession = storageStateFor({
  accessToken: 'token-1',
  expiresAt: '2000-01-01T00:00:00Z',
  user,
});

async function stubJobs(page: Page, authHeaders: (string | undefined)[]): Promise<void> {
  await page.route('**/api/jobs?**', async (route) => {
    const auth = route.request().headers()['authorization'];
    authHeaders.push(auth);
    await (auth === 'Bearer token-2'
      ? route.fulfill({ json: emptyJobs })
      : route.fulfill({
          status: 401,
          contentType: 'application/problem+json',
          json: { title: 'Sign-in required.', code: 'unauthenticated' },
        }));
  });
}

test.describe('expired access token', () => {
  test.use({ storageState: expiredSession });

  test('F1.1-AC4 an expired session is refreshed and the page loads signed in', async ({
    page,
  }) => {
    await stubSourceStatus(page);
    const authHeaders: (string | undefined)[] = [];
    await stubJobs(page, authHeaders);
    const refreshHeaders: Record<string, string>[] = [];
    await page.route('**/api/auth/refresh', async (route) => {
      refreshHeaders.push(route.request().headers());
      await route.fulfill({ json: fresh, headers: { 'Cache-Control': 'no-store' } });
    });

    await page.goto('/jobs');

    // goto() already shows /jobs and the stored user, so wait for the refresh itself.
    await expect.poll(() => refreshHeaders.length).toBe(1);
    await expect(page).toHaveURL(/\/jobs$/);
    await expect(page.getByTestId('signed-in-email')).toHaveText('ada@example.com');
    expect(refreshHeaders[0]['x-jobsfinder-client']).toBe('web');
    await expect.poll(() => authHeaders).toContain('Bearer token-2');
    expect(authHeaders).not.toContain('Bearer token-1');
    const stored = await page.evaluate(() => localStorage.getItem('jobsfinder.session'));
    expect(JSON.parse(stored!).accessToken).toBe('token-2');
  });

  test('F1.1-AC5 a refused refresh sends the user to sign in', async ({ page }) => {
    await page.route('**/api/auth/refresh', (route) =>
      route.fulfill({
        status: 401,
        contentType: 'application/problem+json',
        json: { title: 'Your session has ended. Sign in again.', code: 'auth_session_expired' },
      }),
    );

    await page.goto('/jobs');

    await expect(page).toHaveURL(/\/login\?returnUrl=%2Fjobs$/);
    await expect(page.getByRole('heading', { name: 'Sign in', level: 1 })).toBeVisible();
    expect(await page.evaluate(() => localStorage.getItem('jobsfinder.session'))).toBeNull();
  });
});

test.describe('access token revoked mid-session', () => {
  test.use({
    storageState: storageStateFor({
      accessToken: 'token-1',
      expiresAt: '2099-01-01T00:00:00Z',
      user,
    }),
  });

  test('F1.1-AC4 a 401 from the API is refreshed once and the request retried', async ({
    page,
  }) => {
    await stubSourceStatus(page);
    const authHeaders: (string | undefined)[] = [];
    await stubJobs(page, authHeaders);
    let refreshes = 0;
    await page.route('**/api/auth/refresh', async (route) => {
      refreshes++;
      await route.fulfill({ json: fresh });
    });

    await page.goto('/jobs');

    await expect.poll(() => authHeaders).toEqual(['Bearer token-1', 'Bearer token-2']);
    expect(refreshes).toBe(1);
    await expect(page).toHaveURL(/\/jobs$/);
    await expect(page.getByRole('alert')).toHaveCount(0);
  });
});
