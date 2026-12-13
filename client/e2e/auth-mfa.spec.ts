import AxeBuilder from '@axe-core/playwright';
import { expect, test, type Page } from '@playwright/test';

import { SIGNED_OUT } from './support/signed-in-state';
import { stubSourceStatus } from './support/stub-source-status';

// F1.1-AC6 (JF-24): with MFA on, sign-in asks for a TOTP code; the Security page turns MFA on and off. The API
// is stubbed.

const session = {
  accessToken: 'token-after-mfa',
  expiresAt: '2099-01-01T00:00:00Z',
  user: { id: 'u1', tenantId: 't1', email: 'ada@example.com' },
};

const challenge = { mfaToken: 'challenge-token', expiresAt: '2099-01-01T00:05:00Z' };

const setup = {
  sharedKey: 'JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP',
  authenticatorUri:
    'otpauth://totp/JobsFinder:ada%40example.com?secret=JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP&issuer=JobsFinder',
};

const problem = (status: number, code: string, title: string, errors?: Record<string, string[]>) => ({
  status,
  contentType: 'application/problem+json',
  body: JSON.stringify({ title, status, code, ...(errors ? { errors } : {}) }),
});

async function stubJobs(page: Page, authHeaders: (string | undefined)[] = []) {
  await stubSourceStatus(page);
  await page.route('**/api/jobs?**', async (route) => {
    authHeaders.push(route.request().headers()['authorization']);
    await route.fulfill({ json: { items: [], page: 1, pageSize: 20, totalCount: 0 } });
  });
}

async function enterPassword(page: Page) {
  await page.goto('/login?returnUrl=%2Fjobs');
  await page.getByLabel('Email').fill('ada@example.com');
  await page.getByLabel('Password').fill('correct horse battery');
  await page.getByRole('button', { name: 'Sign in' }).click();
}

async function expectNoHorizontalScroll(page: Page) {
  const { scrollWidth, clientWidth } = await page.evaluate(() => ({
    scrollWidth: document.documentElement.scrollWidth,
    clientWidth: document.documentElement.clientWidth,
  }));
  expect(scrollWidth).toBeLessThanOrEqual(clientWidth);
}

const scan = (page: Page) =>
  new AxeBuilder({ page }).withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa']).analyze();

test.describe('MFA sign-in', () => {
  test.use({ storageState: SIGNED_OUT });

  test('F1.1-AC6 with MFA on, sign-in asks for a code and signs in only after a valid one', async ({
    page,
  }) => {
    const authHeaders: (string | undefined)[] = [];
    await stubJobs(page, authHeaders);
    await page.route('**/api/auth/login', (route) =>
      route.fulfill({ status: 202, json: challenge }),
    );
    let verifyBody: unknown;
    let verifyAuth: string | undefined;
    await page.route('**/api/auth/mfa/verify', async (route) => {
      verifyBody = route.request().postDataJSON();
      verifyAuth = route.request().headers()['authorization'];
      await route.fulfill({ json: session });
    });

    await enterPassword(page);

    await expect(page.getByRole('heading', { name: 'Enter your verification code' })).toBeVisible();
    await expect(page).toHaveURL(/\/login\?returnUrl=%2Fjobs$/);
    await expect(page.getByTestId('signed-in-email')).toHaveCount(0);

    await page.getByLabel('Verification code').fill('123 456');
    await page.getByRole('button', { name: 'Verify' }).click();

    await expect(page).toHaveURL(/\/jobs$/);
    expect(verifyBody).toEqual({ mfaToken: 'challenge-token', code: '123456' });
    expect(verifyAuth).toBeUndefined();
    await expect(page.getByTestId('signed-in-email')).toHaveText('ada@example.com');
    await expect.poll(() => authHeaders).toContain('Bearer token-after-mfa');
  });

  test('F1.1-AC6 a wrong code shows the reason and stays on the code step', async ({ page }) => {
    await page.route('**/api/auth/login', (route) =>
      route.fulfill({ status: 202, json: challenge }),
    );
    await page.route('**/api/auth/mfa/verify', (route) =>
      route.fulfill(problem(401, 'auth_mfa_invalid_code', 'The verification code is incorrect.')),
    );

    await enterPassword(page);
    await page.getByLabel('Verification code').fill('000000');
    await page.getByRole('button', { name: 'Verify' }).click();

    await expect(page.getByRole('alert')).toHaveText('The verification code is incorrect.');
    await expect(page.getByRole('heading', { name: 'Enter your verification code' })).toBeVisible();
    await expect(page).toHaveURL(/\/login/);
  });

  test('F1.1-AC6 an expired attempt goes back to the password with the reason', async ({
    page,
  }) => {
    await page.route('**/api/auth/login', (route) =>
      route.fulfill({ status: 202, json: challenge }),
    );
    await page.route('**/api/auth/mfa/verify', (route) =>
      route.fulfill(
        problem(
          401,
          'auth_mfa_challenge_expired',
          'Your sign-in attempt expired. Sign in again.',
        ),
      ),
    );

    await enterPassword(page);
    await page.getByLabel('Verification code').fill('123456');
    await page.getByRole('button', { name: 'Verify' }).click();

    await expect(page.getByRole('heading', { name: 'Sign in', level: 1 })).toBeVisible();
    await expect(page.getByRole('alert')).toHaveText(
      'Your sign-in attempt expired. Sign in again.',
    );
  });

  test('F1.1-AC6 a code that is not 6 digits is not sent', async ({ page }) => {
    await page.route('**/api/auth/login', (route) =>
      route.fulfill({ status: 202, json: challenge }),
    );
    let sent = false;
    await page.route('**/api/auth/mfa/verify', async (route) => {
      sent = true;
      await route.fulfill({ json: session });
    });

    await enterPassword(page);
    await page.getByLabel('Verification code').fill('12345');
    await page.getByRole('button', { name: 'Verify' }).click();

    await expect(page.getByText('The code has 6 digits.')).toBeVisible();
    expect(sent).toBe(false);
  });

  test('F1.1-AC6 Back returns to the password form', async ({ page }) => {
    await page.route('**/api/auth/login', (route) =>
      route.fulfill({ status: 202, json: challenge }),
    );

    await enterPassword(page);
    await page.getByRole('button', { name: 'Back' }).click();

    await expect(page.getByRole('heading', { name: 'Sign in', level: 1 })).toBeVisible();
    await expect(page.getByLabel('Password')).toBeVisible();
  });

  for (const colorScheme of ['light', 'dark'] as const) {
    test(`F1.1-AC6 the code step meets WCAG 2.1 AA in the ${colorScheme} theme`, async ({
      page,
    }) => {
      await page.emulateMedia({ colorScheme });
      await page.route('**/api/auth/login', (route) =>
        route.fulfill({ status: 202, json: challenge }),
      );

      await enterPassword(page);
      await expect(page.getByLabel('Verification code')).toBeVisible();

      expect((await scan(page)).violations).toEqual([]);
    });
  }
});

test.describe('Security page', () => {
  async function stubMfa(page: Page, enabled: boolean) {
    const calls: { path: string; body: unknown }[] = [];
    let on = enabled;
    await page.route('**/api/auth/mfa', (route) => route.fulfill({ json: { enabled: on } }));
    await page.route('**/api/auth/mfa/setup', async (route) => {
      calls.push({ path: 'setup', body: null });
      await route.fulfill({ json: setup });
    });
    await page.route('**/api/auth/mfa/enable', async (route) => {
      const body = route.request().postDataJSON() as { code: string };
      calls.push({ path: 'enable', body });
      if (body.code === '000000') {
        await route.fulfill(
          problem(400, 'validation_failed', 'One or more validation errors occurred.', {
            Code: ['The verification code is incorrect.'],
          }),
        );
        return;
      }
      on = true;
      await route.fulfill({ json: { enabled: true } });
    });
    await page.route('**/api/auth/mfa/disable', async (route) => {
      calls.push({ path: 'disable', body: route.request().postDataJSON() });
      on = false;
      await route.fulfill({ json: { enabled: false } });
    });
    return calls;
  }

  test('F1.1-AC6 sets up MFA with a QR code and the key, and turns it on with a code', async ({
    page,
  }) => {
    const calls = await stubMfa(page, false);

    await page.goto('/');
    await page.getByRole('link', { name: 'Security' }).click();

    await expect(page).toHaveURL(/\/account\/security$/);
    await expect(page.getByTestId('mfa-status')).toContainText('Off.');
    await page.getByRole('button', { name: 'Set up' }).click();

    await expect(page.getByRole('img', { name: /QR code/ })).toBeVisible();
    await expect(page.getByTestId('mfa-shared-key')).toHaveText(
      'JBSW Y3DP EHPK 3PXP JBSW Y3DP EHPK 3PXP',
    );
    await expect(page.getByTestId('mfa-warning')).toContainText('no recovery codes');

    await page.getByLabel('Verification code').fill('000000');
    await page.getByRole('button', { name: 'Turn on' }).click();
    await expect(page.getByRole('alert')).toHaveText('The verification code is incorrect.');

    await page.getByLabel('Verification code').fill('123456');
    await page.getByRole('button', { name: 'Turn on' }).click();

    await expect(page.getByRole('status')).toHaveText(
      'Two-factor authentication is on. Signing in will now ask for a code.',
    );
    await expect(page.getByTestId('mfa-status')).toContainText('On.');
    await expect(page.getByTestId('mfa-shared-key')).toHaveCount(0);
    expect(calls.map((c) => c.path)).toEqual(['setup', 'enable', 'enable']);
  });

  test('F1.1-AC6 turning MFA off needs a current code', async ({ page }) => {
    const calls = await stubMfa(page, true);

    await page.goto('/account/security');
    await expect(page.getByTestId('mfa-status')).toContainText('On.');
    await page.getByRole('button', { name: 'Turn off' }).click();
    await page.getByLabel('Verification code').fill('654321');
    await page.getByRole('button', { name: 'Turn off' }).click();

    await expect(page.getByRole('status')).toHaveText('Two-factor authentication is off.');
    await expect(page.getByTestId('mfa-status')).toContainText('Off.');
    expect(calls).toEqual([{ path: 'disable', body: { code: '654321' } }]);
  });

  for (const colorScheme of ['light', 'dark'] as const) {
    test(`F1.1-AC6 the Security page meets WCAG 2.1 AA in the ${colorScheme} theme`, async ({
      page,
    }) => {
      await page.emulateMedia({ colorScheme });
      await stubMfa(page, false);

      await page.goto('/account/security');
      await expect(page.getByTestId('mfa-status')).toBeVisible();
      expect((await scan(page)).violations).toEqual([]);

      await page.getByRole('button', { name: 'Set up' }).click();
      await expect(page.getByRole('img', { name: /QR code/ })).toBeVisible();
      expect((await scan(page)).violations).toEqual([]);
    });
  }

  test('F1.1-AC6 the Security page fits a 375px screen', async ({ page }) => {
    await page.setViewportSize({ width: 375, height: 812 });
    await stubMfa(page, false);

    await page.goto('/account/security');
    await page.getByRole('button', { name: 'Set up' }).click();
    await expect(page.getByRole('img', { name: /QR code/ })).toBeVisible();

    await expectNoHorizontalScroll(page);
  });
});
