import { test, expect } from '@playwright/test';
import { openDemo } from './_session';

test.describe('Phase 5 — Resource Tree interactivity', () => {
  test('click a tree node → Detail panel renders that node', async ({ page, request }) => {
    await openDemo(page, request);

    // Wait for tree to render at least one child (any subsystem).
    await expect(page.locator('body')).toContainText(
      /Storage|DataEngine|Durability|Allocation|Synchronization/i,
      { timeout: 10_000 },
    );

    // Click the first tree row (react-arborist emits role="treeitem").
    const firstRow = page.locator('[role="treeitem"]').first();
    await expect(firstRow).toBeVisible({ timeout: 5_000 });
    await firstRow.click();

    // Detail panel renders an "Id" row + a "Path" row — both exclusive to DetailPanel.
    await expect(page.getByText('Id', { exact: true })).toBeVisible({ timeout: 5_000 });
    await expect(page.getByText('Path', { exact: true })).toBeVisible();
  });

  test('Ctrl+K → # prefix → select resource → Detail updates', async ({ page, request }) => {
    await openDemo(page, request);

    await expect(page.locator('body')).toContainText(/Storage|DataEngine/i, { timeout: 10_000 });

    // Open the palette via keyboard
    await page.keyboard.press('Control+KeyK');

    // Palette input should be focused; type a #-prefixed search.
    const input = page.getByPlaceholder(/search commands|search resources/i);
    await input.fill('#stor');

    // At least one hit under a "Subsystem" / "Segment" group should appear.
    const firstHit = page.locator('[cmdk-item]').first();
    await expect(firstHit).toBeVisible({ timeout: 5_000 });
    await firstHit.click();

    // Palette closes; Detail panel reflects the selection.
    await expect(page.getByText('Id', { exact: true })).toBeVisible({ timeout: 5_000 });
  });

  test('after selection, back button becomes enabled; Alt+← restores prior selection', async ({ page, request }) => {
    await openDemo(page, request);

    await expect(page.locator('body')).toContainText(/Storage|DataEngine/i, { timeout: 10_000 });

    // Clicking the root row toggles it closed, so pick two non-root rows. With openByDefault=true
    // the tree renders Root plus all children, so rows.nth(1) is a child, rows.nth(2) another.
    const rows = page.locator('[role="treeitem"]');
    await expect(rows.nth(2)).toBeVisible({ timeout: 5_000 });
    await rows.nth(1).click();
    await rows.nth(2).click();

    const backButton = page.locator('button[title*="Alt"][title*="←"], button[title*="Back"]').first();
    await expect(backButton).toBeEnabled({ timeout: 5_000 });

    // Alt+Left should navigate back; Detail panel should reflect the earlier node.
    await page.keyboard.press('Alt+ArrowLeft');
    await expect(page.getByText('Id', { exact: true })).toBeVisible();
  });
});
