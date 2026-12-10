import { FullConfig } from '@playwright/test';
import { mkdirSync, writeFileSync } from 'node:fs';
import { dirname } from 'node:path';

import { storageStateFor } from './signed-in-state';

// Global setup for the `qa` project (F1.1-BR5: the real API now requires sign-in). It registers a throwaway
// user against the real API once per run and hands every QA spec that session, without editing the specs:
// - the session is written as a storage state (localStorage), so the app's route guard lets the pages load;
// - the access token is put in QA_ACCESS_TOKEN, which playwright.config.ts turns into an Authorization header
//   for the qa project, so direct `request` / `page.request` calls are signed in as well.
// If the API is not reachable (e.g. only the stubbed chromium project runs), it does nothing.
// The refresh cookie (JF-22) is deliberately NOT put in the storage state: every worker gets a copy, and the
// first rotation would make the others' copies a reused token, which revokes the QA user (F1.1-AC5). CI raises the
// access-token lifetime for the stack instead (JF_ACCESS_TOKEN_MINUTES in ci.yml).

export const QA_STORAGE_STATE = 'e2e/.auth/qa-user.json';
const API = process.env['E2E_API_URL'] ?? 'http://localhost:5080';

export default async function qaAuthSetup(_config: FullConfig): Promise<void> {
  mkdirSync(dirname(QA_STORAGE_STATE), { recursive: true });
  writeFileSync(QA_STORAGE_STATE, JSON.stringify({ cookies: [], origins: [] }));

  let response: Response;
  try {
    response = await fetch(`${API}/api/auth/register`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        email: `qa-${Date.now()}-${Math.random().toString(36).slice(2)}@example.com`,
        password: `qa-${crypto.randomUUID()}`,
      }),
      signal: AbortSignal.timeout(10_000),
    });
  } catch {
    console.warn(`[qa-auth-setup] API not reachable at ${API}; QA specs will run signed out.`);
    return;
  }

  if (!response.ok) {
    throw new Error(`[qa-auth-setup] registering the QA user failed: HTTP ${response.status}`);
  }
  const session = await response.json();
  writeFileSync(QA_STORAGE_STATE, JSON.stringify(storageStateFor(session)));
  process.env['QA_ACCESS_TOKEN'] = session.accessToken;
}
