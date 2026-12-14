import { execFileSync } from 'node:child_process';
import AxeBuilder from '@axe-core/playwright';
import { expect, test } from '@playwright/test';

// QA tests for JF-12 (run a DryRun cycle, see the outcome), run against the REAL compose stack on :4200 (no page.route).
//
// The compose stack has no worker (the worker is a separate host that needs Chromium on the host), so a cycle stays
// Queued there. What the page does with a Prepared / NeedsYou outcome is shown by writing the outcome rows into the
// stack's own database with psql, as the worker would, and letting the real Api and the real page read them. That is a
// limitation: the rows are hand-made, not produced by a worker. The worker -> Api path is covered in-process by
// tests/JobsFinder.IntegrationTests/QA/JF-12 against fixture pages.

const DB = process.env['QA_DB_CONTAINER'] ?? 'jobsfinder-db-1';
const TINY_JPEG =
  '/9j/4AAQSkZJRgABAQEASABIAAD/2wBDAP//////////////////////////////////////////////////////////////////////////////////////wgALCAABAAEBAREA/8QAFBABAAAAAAAAAAAAAAAAAAAAAP/aAAgBAQABPxA=';

function psql(sql: string): string {
  return execFileSync(
    'docker',
    ['exec', DB, 'psql', '-U', 'jobsfinder', '-d', 'jobsfinder', '-tA', '-v', 'ON_ERROR_STOP=1', '-c', sql],
    { encoding: 'utf8' },
  ).trim();
}

const CONTENT = 'BT /F1 12 Tf 72 700 Td (Zelda QA Engineer zelda at example.com) Tj ET';

function minimalPdf(): Buffer {
  const objects = [
    '<< /Type /Catalog /Pages 2 0 R >>',
    '<< /Type /Pages /Kids [3 0 R] /Count 1 >>',
    '<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>',
    `<< /Length ${CONTENT.length} >>\nstream\n${CONTENT}\nendstream`,
    '<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>',
  ];
  let pdf = '%PDF-1.4\n';
  const offsets: number[] = [];
  objects.forEach((o, i) => {
    offsets.push(pdf.length);
    pdf += `${i + 1} 0 obj\n${o}\nendobj\n`;
  });
  const xref = pdf.length;
  pdf += `xref\n0 ${objects.length + 1}\n0000000000 65535 f \n`;
  offsets.forEach((o) => (pdf += `${String(o).padStart(10, '0')} 00000 n \n`));
  pdf += `trailer\n<< /Size ${objects.length + 1} /Root 1 0 R >>\nstartxref\n${xref}\n%%EOF\n`;
  return Buffer.from(pdf, 'latin1');
}

const KEY = `qa12${Date.now()}`;
const TITLE = `QA12 Engineer ${KEY}`;
let postingId = '';

test.describe.configure({ mode: 'serial' });

test.describe('JF-12 DryRun page (real stack)', () => {
  test.beforeAll(async ({ request }) => {
    // A CV through the real API (Stub AI in the stack), and a Greenhouse-style posting straight into the database
    // (the stack has no Apify settings, so it cannot source one).
    const upload = await request.post('/api/cv', {
      multipart: { file: { name: 'qa12-cv.pdf', mimeType: 'application/pdf', buffer: minimalPdf() } },
    });
    expect([200, 201, 422, 400]).toContain(upload.status());
    postingId = psql(
      `INSERT INTO job_postings ("Id","Source","ExternalId","Company","Title","Location","IsRemote","Description","ApplyUrl","ApplyPath","PostedAt","ContentHash","CreatedAt") ` +
        `VALUES (gen_random_uuid(),'qa12','${KEY}','QA Corp','${TITLE}','Leeds',false,'QA only','https://job-boards.greenhouse.io/qacorp/jobs/${Date.now()}','AtsUrl',NULL,md5('${KEY}a')||md5('${KEY}b'),now()) RETURNING "Id";`,
    ).split('\n')[0];
    expect(postingId).toMatch(/^[0-9a-f-]{36}$/);
  });

  test('JF-12-TC20 the nav links to DryRun and the page shows its sections, with Run disabled until a job is picked', async ({ page }) => {
    await page.goto('/');
    await page.getByRole('link', { name: 'DryRun' }).first().click();
    await expect(page).toHaveURL(/\/dry-run$/);
    await expect(page.getByRole('heading', { name: 'DryRun', level: 1 })).toBeVisible();
    await expect(page.getByRole('heading', { name: 'Your CV' })).toBeVisible();
    await expect(page.getByRole('heading', { name: 'Sourced postings' })).toBeVisible();
    await expect(page.getByRole('heading', { name: 'Run', exact: true })).toBeVisible();
    await expect(page.getByRole('button', { name: 'Run DryRun' })).toBeDisabled();
    await expect(page.getByText('Nothing is ever submitted.')).toBeVisible();
    await expect(page.getByTestId('cycle-outcome')).toHaveCount(0);
  });

  test('JF-12-TC23 the picked ATS job enables Run; other apply paths offer no Pick', async ({ page }) => {
    await page.goto('/dry-run');
    await expect(page.getByTestId('active-cv')).toBeVisible({ timeout: 30_000 });
    const pick = page.getByRole('button', { name: new RegExp(`Pick ${TITLE}`) });
    await expect(pick).toBeVisible({ timeout: 30_000 });
    await expect(page.getByRole('button', { name: 'Run DryRun' })).toBeDisabled();
    await pick.click();
    await expect(page.getByTestId('picked-job')).toContainText(TITLE);
    await expect(page.getByRole('button', { name: 'Run DryRun' })).toBeEnabled();
  });

  test('JF-12-TC21 Run posts to the real Api (202), shows Queued, and after 15 s says no worker has picked it up', async ({ page }) => {
    await page.goto('/dry-run');
    await page.getByRole('button', { name: new RegExp(`Pick ${TITLE}`) }).click({ timeout: 30_000 });
    const posted = page.waitForResponse((r) => r.url().endsWith('/api/cycles/run') && r.request().method() === 'POST');
    await page.getByRole('button', { name: 'Run DryRun' }).click();
    const response = await posted;
    expect(response.status()).toBe(202);
    const cycle = await response.json();
    expect(cycle.status).toBe('Queued');
    expect(response.headers()['location']).toBe(`/api/cycles/${cycle.id}`);

    await expect(page.getByTestId('cycle-status')).toHaveText(/Queued|Waiting/i);
    await expect(page.getByRole('button', { name: 'Run DryRun' })).toBeDisabled();
    await expect(page.getByTestId('waiting-for-worker')).toBeVisible({ timeout: 25_000 });
    await expect(page.getByTestId('waiting-for-worker')).toContainText('worker');
    // Still polling, nothing finished.
    expect((await (await page.request.get(`/api/cycles/${cycle.id}`)).json()).status).toBe('Queued');
  });

  test('JF-12-TC22a a hand-off outcome shows "Needs you" with the reason in words (outcome row written to the stack DB)', async ({ page }) => {
    await page.goto('/dry-run');
    await page.getByRole('button', { name: new RegExp(`Pick ${TITLE}`) }).click({ timeout: 30_000 });
    const posted = page.waitForResponse((r) => r.url().endsWith('/api/cycles/run') && r.request().method() === 'POST');
    await page.getByRole('button', { name: 'Run DryRun' }).click();
    const id = (await (await posted).json()).id as string;
    await expect(page.getByTestId('cycle-status')).toBeVisible();

    const runId = psql(
      `INSERT INTO apply_runs ("Id","TenantId","JobPostingId","CandidateProfileId","Status","Reason","StartedAt","CompletedAt","StepCount","CvAttached","Fields") ` +
        `SELECT gen_random_uuid(),c."TenantId",'${postingId}',(SELECT "Id" FROM candidate_profiles WHERE "TenantId"=c."TenantId" ORDER BY "CreatedAt" DESC LIMIT 1),'NeedsYou','Captcha',now(),now(),1,true,` +
        `'[{"step":1,"label":"<img src=x onerror=window.__qaxss=1>Llamas?","required":true,"outcome":"NeedsHuman","evidence":null,"reason":"NoEvidence"}]'::jsonb FROM cycles c WHERE c."Id"='${id}' RETURNING "Id";`,
    ).split('\n')[0];
    psql(`UPDATE cycles SET "Status"='NeedsYou',"Stage"='Record',"Reason"='Captcha',"ApplyRunId"='${runId}',"StartedAt"=now(),"CompletedAt"=now() WHERE "Id"='${id}';`);

    await expect(page.getByTestId('cycle-status')).toHaveText('Needs you', { timeout: 15_000 });
    await expect(page.getByTestId('cycle-reason')).toContainText('CAPTCHA');
    await expect(page.getByTestId('fields-for-you')).toContainText('Llamas?');
    // Page-controlled label text is shown as text, never as markup.
    expect(await page.evaluate(() => (window as unknown as Record<string, unknown>)['__qaxss'])).toBeUndefined();
    await expect(page.getByTestId('cycle-screenshot')).toHaveCount(0);
    await expect(page.getByRole('button', { name: 'Run DryRun' })).toBeEnabled();
    await expect(page.getByText(/Submitted/)).toHaveCount(0);
  });

  test('JF-12-TC22b a Prepared outcome shows the filled-form screenshot with alt text (outcome rows written to the stack DB)', async ({ page }) => {
    await page.goto('/dry-run');
    await page.getByRole('button', { name: new RegExp(`Pick ${TITLE}`) }).click({ timeout: 30_000 });
    const posted = page.waitForResponse((r) => r.url().endsWith('/api/cycles/run') && r.request().method() === 'POST');
    await page.getByRole('button', { name: 'Run DryRun' }).click();
    const id = (await (await posted).json()).id as string;

    const runId = psql(
      `INSERT INTO apply_runs ("Id","TenantId","JobPostingId","CandidateProfileId","Status","Reason","StartedAt","CompletedAt","StepCount","CvAttached","Fields") ` +
        `SELECT gen_random_uuid(),c."TenantId",'${postingId}',(SELECT "Id" FROM candidate_profiles WHERE "TenantId"=c."TenantId" ORDER BY "CreatedAt" DESC LIMIT 1),'Prepared',NULL,now(),now(),1,true,'[]'::jsonb FROM cycles c WHERE c."Id"='${id}' RETURNING "Id";`,
    ).split('\n')[0];
    psql(
      `INSERT INTO apply_screenshots ("Id","TenantId","ApplyRunId","Step","ContentType","SizeBytes","Content") SELECT gen_random_uuid(),r."TenantId",r."Id",1,'image/jpeg',${Buffer.from(TINY_JPEG, 'base64').length},decode('${TINY_JPEG}','base64') FROM apply_runs r WHERE r."Id"='${runId}';`,
    );
    psql(`UPDATE cycles SET "Status"='Prepared',"Stage"='Record',"Reason"=NULL,"ApplyRunId"='${runId}',"StartedAt"=now(),"CompletedAt"=now() WHERE "Id"='${id}';`);

    await expect(page.getByTestId('cycle-status')).toHaveText('Prepared', { timeout: 15_000 });
    const img = page.getByRole('img', { name: 'Filled form, step 1' });
    await expect(img).toBeVisible();
    await expect.poll(() => img.evaluate((el: HTMLImageElement) => el.complete && el.naturalWidth > 0)).toBe(true);
    await expect(page.getByTestId('cycle-reason')).toContainText('Nothing was sent');

    const shot = await page.request.get(`/api/cycles/${id}/screenshots/1`);
    expect(shot.status()).toBe(200);
    expect(shot.headers()['content-type']).toContain('image/jpeg');
    expect(shot.headers()['cache-control']).toContain('no-store');
    await expect(page.getByText(/Submitted/)).toHaveCount(0);
  });

  test('JF-12-TC24 at 375px the page does not scroll sideways and axe finds nothing serious', async ({ page }) => {
    await page.setViewportSize({ width: 375, height: 800 });
    await page.goto('/dry-run');
    await expect(page.getByRole('heading', { name: 'DryRun', level: 1 })).toBeVisible();
    await expect(page.getByRole('button', { name: 'Run DryRun' })).toBeVisible();
    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
    expect(overflow).toBeLessThanOrEqual(0);
    const results = await new AxeBuilder({ page }).withTags(['wcag2a', 'wcag2aa']).analyze();
    expect(results.violations.filter((v) => v.impact === 'serious' || v.impact === 'critical')).toEqual([]);
  });

  test('JF-12-TC12c the screenshot and cycle endpoints refuse bad ids through the nginx proxy', async ({ request }) => {
    expect((await request.get('/api/cycles/not-a-guid')).status()).toBe(404);
    expect((await request.get(`/api/cycles/${postingId}`)).status()).toBe(404);
    expect((await request.get(`/api/cycles/${postingId}/screenshots/1`)).status()).toBe(404);
    const bad = await request.post('/api/cycles/run', { data: { jobPostingId: '00000000-0000-0000-0000-000000000000' } });
    expect(bad.status()).toBe(400);
  });
});
