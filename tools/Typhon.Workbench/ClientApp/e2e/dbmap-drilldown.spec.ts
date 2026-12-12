import { test, expect } from '@playwright/test';
import { openDemo } from './_session';

// The initial map is a centred square with margins. Aim inside its populated upper-left quadrant.
function populatedCell(box: { width: number; height: number }) {
  const offset = Math.min(box.width, box.height) / 8;
  return { x: box.width / 2 - offset, y: box.height / 2 - offset };
}

test.describe('Module 15 — Database File Map (A2 drill-down canary)', () => {
  test('open → detail encoding fetches tiles → zoom drills into the page band', async ({ page, request }) => {
    await openDemo(page, request);

    await page.keyboard.press('Control+k');
    await page.getByPlaceholder(/search commands/i).fill('Database File Map');
    await page.getByText(/Toggle View Database File Map/i).first().click();

    const panel = page.getByTestId('dbmap-panel');
    await expect(panel).toBeVisible();
    const canvas = page.getByTestId('dbmap-canvas');
    await expect(canvas).toBeVisible();
    await expect(page.getByTestId('dbmap-breadcrumb')).toContainText(/pages/i, { timeout: 10_000 });

    // Switching to a detail encoding must trigger an on-demand detail-tile fetch (the A2 detail tier).
    const detailFetch = page.waitForResponse(
      (r) => r.url().includes('/dbmap/region/detail') && r.status() === 200,
      { timeout: 10_000 },
    );
    await page.getByTestId('dbmap-encoding').selectOption('fillDensity');
    await detailFetch;
    await expect(canvas).toBeVisible();

    // Zoom in hard toward the chunk band — the drill must not throw, and crossing into L3 must trigger an
    // on-demand per-page detail fetch (the L3 chunk-grid tier).
    const pageFetch = page.waitForResponse((r) => /\/dbmap\/page\/\d+/.test(r.url()), { timeout: 15_000 });
    const box = await canvas.boundingBox();
    expect(box).not.toBeNull();
    if (box) {
      const target = populatedCell(box);
      await page.mouse.move(box.x + target.x, box.y + target.y);
      for (let i = 0; i < 30; i++) {
        await page.mouse.wheel(0, -240);
      }
    }
    const pageResponse = await pageFetch;
    expect(pageResponse.status()).toBe(200);
    await expect(canvas).toBeVisible();

    // Back to a coarse encoding — recolor must still be error-free.
    await page.getByTestId('dbmap-encoding').selectOption('pageType');
    await expect(canvas).toBeVisible();
  });

  test('A3 — entropy encoding fetches detail, the fragmentation lens, and the region table fly-to', async ({
    page,
    request,
  }) => {
    await openDemo(page, request);

    await page.keyboard.press('Control+k');
    await page.getByPlaceholder(/search commands/i).fill('Database File Map');
    await page.getByText(/Toggle View Database File Map/i).first().click();

    const panel = page.getByTestId('dbmap-panel');
    await expect(panel).toBeVisible();
    const canvas = page.getByTestId('dbmap-canvas');
    await expect(canvas).toBeVisible();
    await expect(page.getByTestId('dbmap-breadcrumb')).toContainText(/pages/i, { timeout: 10_000 });

    // Entropy is a decode-free detail-tier encoding — selecting it must trigger an on-demand detail fetch.
    const entropyFetch = page.waitForResponse(
      (r) => r.url().includes('/dbmap/region/detail') && r.status() === 200,
      { timeout: 10_000 },
    );
    await page.getByTestId('dbmap-encoding').selectOption('entropy');
    await entropyFetch;
    await expect(canvas).toBeVisible();

    // The fragmentation lens dims the map — selecting it must not throw and the canvas keeps rendering.
    await page.getByTestId('dbmap-lens').selectOption('fragmentation');
    await expect(canvas).toBeVisible();

    // The Regions side-rail tab lists the RLE region runs; a row click flies the camera (must not throw).
    await page.getByRole('tab', { name: /regions/i }).click();
    const firstRegion = page.getByTestId('dbmap-region-row').first();
    await expect(firstRegion).toBeVisible({ timeout: 10_000 });
    await firstRegion.click();
    await expect(canvas).toBeVisible();

    // Search by page index — the toolbar search box resolves the query and the camera flies to it.
    await page.getByTestId('dbmap-search').fill('page:0');
    await page.getByTestId('dbmap-search').press('Enter');
    await expect(page.getByTestId('dbmap-search-count')).toContainText('1/1');
    await expect(canvas).toBeVisible();

    // Back to a coarse encoding under the free-space lens — recolor + lens compositing stay error-free.
    await page.getByTestId('dbmap-encoding').selectOption('pageType');
    await page.getByTestId('dbmap-lens').selectOption('freeSpace');
    await expect(canvas).toBeVisible();
  });

  test('A4 — bookmarks list, filter-to-dim, CSV export downloads, context menu opens', async ({
    page,
    request,
  }) => {
    await openDemo(page, request);

    await page.keyboard.press('Control+k');
    await page.getByPlaceholder(/search commands/i).fill('Database File Map');
    await page.getByText(/Toggle View Database File Map/i).first().click();

    const panel = page.getByTestId('dbmap-panel');
    await expect(panel).toBeVisible();
    const canvas = page.getByTestId('dbmap-canvas');
    await expect(canvas).toBeVisible();
    await expect(page.getByTestId('dbmap-breadcrumb')).toContainText(/pages/i, { timeout: 10_000 });

    // Bookmarks — add the current viewport; the side-rail tab lists it (AC3).
    await page.getByRole('tab', { name: /bookmarks/i }).click();
    await page.getByTestId('dbmap-bookmark-add').click();
    await expect(page.getByTestId('dbmap-bookmark-list').getByRole('listitem')).toHaveCount(1);

    // Filter-to-dim — exclude a page type; the toolbar button reports the filter is active (AC4).
    await page.getByTestId('dbmap-filter').click();
    await page.getByTestId('dbmap-filter-type-1').uncheck();
    await expect(page.getByTestId('dbmap-filter')).toContainText('(');
    await page.keyboard.press('Escape');
    await expect(canvas).toBeVisible();

    // Export — the region-table CSV triggers a file download (AC5).
    const download = page.waitForEvent('download');
    await page.getByTestId('dbmap-export').click();
    await page.getByText('CSV — region table').click();
    expect((await download).suggestedFilename()).toMatch(/regions\.csv$/);

    // Context menu — right-clicking a populated cell opens the copy / reveal menu (AC5).
    const box = await canvas.boundingBox();
    expect(box).not.toBeNull();
    if (box) {
      await canvas.click({ button: 'right', position: populatedCell(box) });
    }
    await expect(page.getByTestId('dbmap-context-menu')).toBeVisible();
  });
});
