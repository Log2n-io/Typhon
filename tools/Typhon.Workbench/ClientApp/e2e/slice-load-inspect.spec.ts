import { test, expect } from '@playwright/test';
import { openDemo } from './_session';

// Stage 1 load-a-file slice (Open kind): load → navigator (zone C) populates → select a navigator item →
// the unified bus re-targets the right-rail Inspector (zone E). The Trace/Attach kinds complete in Phase 3.
test.describe('Stage 1 slice — load → navigate → inspect (Open)', () => {
  test('selecting a resource in the navigator drives the Inspector via the bus', async ({ page, request }) => {
    await openDemo(page, request);

    // Inspector starts at its empty prompt (nothing on the bus yet).
    await expect(page.getByText(/select anything/i)).toBeVisible({ timeout: 5_000 });
    // The resource card's always-present "Children" row is our canary that it is NOT yet shown.
    await expect(page.getByText(/^Children$/)).toHaveCount(0);

    // Pick a navigator (Resource Tree) row.
    const firstRow = page.locator('[role="treeitem"] > div').first();
    await expect(firstRow).toBeVisible({ timeout: 10_000 });
    await firstRow.click();

    // The bus leaf flips to that resource → the Inspector renders its Resource card.
    await expect(page.getByText(/select anything/i)).toHaveCount(0);
    await expect(page.getByText(/^Children$/)).toBeVisible({ timeout: 5_000 });
    await expect(page.getByText(/^Path$/)).toBeVisible();
  });
});
