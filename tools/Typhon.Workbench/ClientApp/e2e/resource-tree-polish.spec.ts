import { test, expect } from '@playwright/test';
import { openDemo } from './_session';

test.describe('Phase 6 — Resource Tree polish', () => {
  test('right-click → context menu shows shell-local items only; no zone-D handoffs or stubs (Stage 0)', async ({ page, request }) => {
    await openDemo(page, request);

    // Right-click the inner div of the row (where our ContextMenuTrigger is mounted via asChild).
    // Targeting [role="treeitem"] directly can miss the trigger if arborist's wrapper captures the
    // event outside our child element.
    const firstRowInner = page.locator('[role="treeitem"] > div').first();
    await firstRowInner.click({ button: 'right' });

    // Shell-local items survive.
    await expect(page.getByRole('menuitem', { name: /^pin$/i })).toBeVisible();
    await expect(page.getByRole('menuitem', { name: /copy path/i })).toBeVisible();
    await expect(page.getByRole('menuitem', { name: /reveal in tree/i })).toBeVisible();
    await expect(page.getByRole('menuitem', { name: /refresh subtree/i })).toBeVisible();
    // The first row is a non-ComponentTable node (Root), so it shows NO cross-view handoffs at all — they are
    // component-only and hidden elsewhere (PC-6: no disabled stubs). Show-Component-Layout stays gated
    // (SchemaLayout not yet reintroduced); Show-in-File-Map appears only on a ComponentTable row (Stage 2 P3).
    await expect(page.getByRole('menuitem', { name: /show component layout/i })).toHaveCount(0);
    await expect(page.getByRole('menuitem', { name: /show in file map/i })).toHaveCount(0);
    await expect(page.getByRole('menuitem', { name: /open in data browser/i })).toHaveCount(0);
    await expect(page.getByRole('menuitem', { name: /open in query console/i })).toHaveCount(0);
    await expect(page.getByRole('menuitem', { name: /open in profiler/i })).toHaveCount(0);

    await page.keyboard.press('Escape');
  });

  test('pin via context menu persists; unpin removes it', async ({ page, request }) => {
    await openDemo(page, request);

    // Right-click the inner div of the row (where our ContextMenuTrigger is mounted via asChild).
    // Targeting [role="treeitem"] directly can miss the trigger if arborist's wrapper captures the
    // event outside our child element.
    const firstRowInner = page.locator('[role="treeitem"] > div').first();
    await firstRowInner.click({ button: 'right' });
    await page.getByRole('menuitem', { name: /^pin$/i }).click();

    // Re-open menu → entry should now say "Unpin"
    await firstRowInner.click({ button: 'right' });
    await expect(page.getByRole('menuitem', { name: /^unpin$/i })).toBeVisible();
    await page.getByRole('menuitem', { name: /^unpin$/i }).click();

    await firstRowInner.click({ button: 'right' });
    await expect(page.getByRole('menuitem', { name: /^pin$/i })).toBeVisible();
    await page.keyboard.press('Escape');
  });

  test('Ctrl+/ collapses the Resource Tree nav and toggles it back', async ({ page, request }) => {
    await openDemo(page, request);

    // Tree filter input is the canary — visible before the toggle.
    await expect(page.getByPlaceholder(/filter resources/i)).toBeVisible();

    // The Workbench revamp replaced the old "hide tree + status-bar restore button" with a dockview
    // edge-group collapse: Ctrl+/ collapses the left (Resource Tree) nav, hiding its content; the
    // collapsed rotated "Resources" strip is the new restore affordance (no status-bar button).
    await page.keyboard.press('Control+/');
    await expect(page.locator('.dv-groupview-header-left.dv-edge-collapsed')).toBeVisible({ timeout: 3_000 });
    await expect(page.getByPlaceholder(/filter resources/i)).toBeHidden();

    // Ctrl+/ again restores the nav.
    await page.keyboard.press('Control+/');
    await expect(page.locator('.dv-groupview-header-left.dv-edge-collapsed')).toHaveCount(0);
    await expect(page.getByPlaceholder(/filter resources/i)).toBeVisible();
  });
});
