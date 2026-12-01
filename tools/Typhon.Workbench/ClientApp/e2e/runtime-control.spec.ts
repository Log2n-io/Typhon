import { test, expect, type APIRequestContext } from '@playwright/test';

/**
 * Tier-0 canary for runtime control (ADR-078, design Runtime/17 §7.5, AC 3.4 / 3.8): attach to an engine that allows control, then pause, step
 * and run it from the Context Bar transport — and check the transport only ever shows what the engine echoed.
 *
 * Backing engine is the DEBUG-only `POST /api/fixtures/mock-profiler` with `control: true`: the MockTcpProfilerServer's control responder, which
 * writes its token where an engine would (per-user runtime directory, keyed by its bound port), parses control frames, keeps a fake run state and
 * echoes `ControlState`. Step advances its tick by exactly n; while running its tick advances once per second.
 */

interface SessionSummary {
  sessionId: string;
}

async function closeAllSessions(request: APIRequestContext): Promise<void> {
  const list = await request.get('http://localhost:5173/api/sessions');
  if (!list.ok()) return;
  const { sessions = [] } = await list.json();
  for (const s of sessions as SessionSummary[]) {
    await request.delete(`http://localhost:5173/api/sessions/${s.sessionId}`, {
      headers: { 'X-Session-Token': s.sessionId },
    });
  }
}

async function startMock(request: APIRequestContext, control: boolean, wrongControlToken = false): Promise<number> {
  const start = await request.post('http://localhost:5173/api/fixtures/mock-profiler', {
    data: { blockIntervalMs: 50, maxBlocks: 200, control, wrongControlToken },
  });
  expect(start.ok(), 'fixture endpoint should respond 200').toBeTruthy();
  const { port } = (await start.json()) as { port: number };
  return port;
}

async function attach(page: import('@playwright/test').Page, port: number): Promise<void> {
  await page.addInitScript(() => {
    try {
      localStorage.clear();
    } catch {
      /* ignore */
    }
  });
  await page.goto('/');
  await page.getByRole('button', { name: /^attach to engine$/i }).click();
  await expect(page.getByRole('dialog')).toBeVisible();
  await page.getByPlaceholder('localhost:9100').fill(`127.0.0.1:${port}`);
  await page.getByRole('button', { name: /^attach$/i }).click();
  await expect(page.getByRole('dialog')).not.toBeVisible({ timeout: 10_000 });
}

const tickOf = async (page: import('@playwright/test').Page): Promise<number> =>
  Number(((await page.getByTestId('runtime-tick').textContent()) ?? '#0').replace(/[#,\s]/g, ''));

test.describe('Runtime control — pause / step / run (Tier-0 canary)', () => {
  test('pause → step one tick → run, rendered from the engine echo', async ({ page, request }) => {
    await closeAllSessions(request);
    const port = await startMock(request, true);
    try {
      await attach(page, port);

      const state = page.getByTestId('runtime-state');
      await expect(state).toHaveText('Running', { timeout: 10_000 });

      // Pause — the button flips to Resume only once the engine reports Paused.
      await page.getByTestId('runtime-pause').click();
      await expect(state).toHaveText('Paused', { timeout: 2_000 });
      await expect(page.getByTestId('runtime-resume')).toBeVisible();
      await expect(page.getByTestId('runtime-lease-warning')).toHaveAttribute('title', /Disconnect resumes the engine/);

      // Step — exactly one tick, still held.
      const before = await tickOf(page);
      await page.getByTestId('runtime-step').click();
      await expect.poll(() => tickOf(page), { timeout: 2_000 }).toBe(before + 1);
      await expect(state).toHaveText('Paused');

      // Run.
      await page.getByTestId('runtime-resume').click();
      await expect(state).toHaveText('Running', { timeout: 2_000 });
      await expect(page.getByTestId('runtime-lease-warning')).toHaveCount(0);
    } finally {
      await closeAllSessions(request);
      await request.delete(`http://localhost:5173/api/fixtures/mock-profiler/${port}`);
    }
  });

  test('an engine that refuses the token shows "token refused", no transport', async ({ page, request }) => {
    await closeAllSessions(request);
    const port = await startMock(request, true, true);
    try {
      await attach(page, port);
      await expect(page.getByTestId('runtime-token-refused')).toBeVisible({ timeout: 10_000 });
      await expect(page.getByTestId('runtime-token-refused')).toContainText('token refused');
      await expect(page.getByTestId('runtime-transport')).toHaveCount(0);
    } finally {
      await closeAllSessions(request);
      await request.delete(`http://localhost:5173/api/fixtures/mock-profiler/${port}`);
    }
  });

  test('an engine without control shows no transport', async ({ page, request }) => {
    await closeAllSessions(request);
    const port = await startMock(request, false);
    try {
      await attach(page, port);
      await expect(page.getByText(/^connected$/i).first()).toBeVisible({ timeout: 10_000 });
      await expect(page.getByTestId('runtime-transport')).toHaveCount(0);
    } finally {
      await closeAllSessions(request);
      await request.delete(`http://localhost:5173/api/fixtures/mock-profiler/${port}`);
    }
  });
});
