// F1.1-BR5: every page requires sign-in. The stubbed specs (chromium project) stub the API with page.route, so
// a fake session in localStorage is enough to get past the route guard. Specs about signing in opt out with
// `test.use({ storageState: SIGNED_OUT })`.

export const SESSION_STORAGE_KEY = 'jobsfinder.session';
export const APP_ORIGIN = 'http://localhost:4200';

export interface StubSession {
  accessToken: string;
  expiresAt: string;
  user: { id: string; tenantId: string; email: string };
}

export const STUB_SESSION: StubSession = {
  accessToken: 'e2e-stub-token',
  // Far in the future, so the guard never treats it as expired.
  expiresAt: '2099-01-01T00:00:00Z',
  user: { id: 'e2e-user', tenantId: 'e2e-tenant', email: 'e2e@example.com' },
};

export function storageStateFor(session: StubSession) {
  return {
    cookies: [],
    origins: [
      {
        origin: APP_ORIGIN,
        localStorage: [{ name: SESSION_STORAGE_KEY, value: JSON.stringify(session) }],
      },
    ],
  };
}

export const SIGNED_IN = storageStateFor(STUB_SESSION);
export const SIGNED_OUT = { cookies: [], origins: [] };
