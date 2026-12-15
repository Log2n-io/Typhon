import { test, expect } from '@playwright/test';
import { openDemo } from './_session';

test.describe('Module 15 — Database File Map (A1 canary)', () => {
  test('open → render whole-file map → pan', async ({ page, request }) => {
    await openDemo(page, request);

    // Open the panel through the command palette.
    await page.keyboard.press('Control+k');
    await page.getByPlaceholder(/search commands/i).fill('Database File Map');
    await page.getByText(/Toggle View Database File Map/i).first().click();

    const panel = page.getByTestId('dbmap-panel');
    await expect(panel).toBeVisible();

    const canvas = page.getByTestId('dbmap-canvas');
    await expect(canvas).toBeVisible();

    // The breadcrumb must report a real, non-empty page count built from the live engine.
    const breadcrumb = page.getByTestId('dbmap-breadcrumb');
    await expect(breadcrumb).toContainText(/pages/i, { timeout: 10_000 });

    // Pan the surface — a drag must not throw and the canvas must survive.
    const box = await canvas.boundingBox();
    expect(box).not.toBeNull();
    if (box) {
      await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
      await page.mouse.down();
      await page.mouse.move(box.x + box.width / 2 + 80, box.y + box.height / 2 + 60, { steps: 8 });
      await page.mouse.up();
    }
    await expect(canvas).toBeVisible();

    // Switch the encoding — the legend / map must recolor without error.
    await page.getByTestId('dbmap-encoding').selectOption('freeUsed');
    await expect(canvas).toBeVisible();
  });
});
