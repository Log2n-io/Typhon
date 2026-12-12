import { test, expect } from '@playwright/test';
import { openDemo } from './_session';

// Conformance suite E (PC-6 — no broken affordances), Stage-0 slice. Scans the live DOM for any disabled
// control whose label reads like an unbuilt handoff verb — exactly the F3/F5 stubs Stage 0 removed.
// Returns the offending labels so a failure names them.
async function disabledHandoffLabels(page: import('@playwright/test').Page): Promise<string[]> {
  return page.evaluate(() => {
    const verb = /\b(open in|reveal in|go to)\b/i;
    const candidates = Array.from(
      document.querySelectorAll('button, [role="button"], [role="menuitem"], [role="option"]'),
    );
    return candidates
      .filter((el) => {
        const disabled =
          (el as HTMLButtonElement).disabled === true ||
          el.getAttribute('aria-disabled') === 'true' ||
          el.hasAttribute('disabled') ||
          el.getAttribute('data-disabled') != null;
        return disabled && verb.test(el.textContent ?? '');
      })
      .map((el) => (el.textContent ?? '').trim());
  });
}

test.describe('Conformance suite E (slice) — no broken affordances', () => {
  test('the shell exposes no disabled Open in / Reveal in / Go to control (AC0.3)', async ({ page, request }) => {
    await openDemo(page, request);

    // 1. Resting shell (inspector / navigator / status bar).
    expect(await disabledHandoffLabels(page)).toEqual([]);

    // 2. The resource-tree (navigator) context menu — historically the worst offender.
    const firstRow = page.locator('[role="treeitem"] > div').first();
    await firstRow.click({ button: 'right' });
    await expect(page.getByRole('menuitem', { name: /copy path/i })).toBeVisible({ timeout: 5_000 });
    expect(await disabledHandoffLabels(page)).toEqual([]);
    await page.keyboard.press('Escape');

    // 3. The View menu.
    await page.getByRole('menuitem', { name: /^view$/i }).click();
    await expect(page.getByRole('menuitem', { name: /^options$/i })).toBeVisible({ timeout: 5_000 });
    expect(await disabledHandoffLabels(page)).toEqual([]);
    await page.keyboard.press('Escape');
  });
});
