import type { Page } from '@playwright/test';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import type { Demo, Scenario } from '../lib/types';
import { ACTIVE } from '../lib/fixtures';
import { allDesktops, IDLE } from './_shared';

// Selectors from viewer.spec.ts: OverlayStack.svelte → `.overlay-layer.viewer-layer`,
// ViewerOverlay.svelte → `.loading-state`, TreeViewer.svelte → `.tree-viewer`.
const viewerLayer = (page: Page) => page.locator(`${ACTIVE}.overlay-layer.viewer-layer`);
const everyViewer = (page: Page) => allDesktops(page).locator('.overlay-layer.viewer-layer');

async function openViewer(demo: Demo, file: string): Promise<void> {
  const { page, fx, expect } = demo;
  await fx.textarea(page).fill(`/view ${file}`);
  await fx.textarea(page).press('Enter');
  await expect(viewerLayer(page)).toBeVisible({ timeout: 10_000 });
  await expect(viewerLayer(page).locator('.loading-state')).toHaveCount(0, { timeout: 20_000 });
  await expect(viewerLayer(page).locator('.tree-viewer')).toBeVisible({ timeout: 15_000 });
}

/**
 * The fix: ViewerOverlay.svelte `ownsKey` — every mounted viewer listens for Escape on `window`
 * (desktops are CSS-hidden, not unmounted), so one Escape used to close the viewers of every
 * desktop. Now only the active desktop's topmost viewer reacts.
 */
export const escapeScopedViewer: Scenario = {
  id: 'escape-scoped-viewer',
  title: 'Escape closes only the viewer on the desktop in front',
  summary:
    'A file viewer (/view) is opened on two desktops. Escape is pressed on the second; the ' +
    'first desktop\'s viewer must still be open.',
  claim: 'Pressing Escape closes the file viewer of the active desktop only; a viewer open on another desktop stays open.',
  requires: ['local'],

  async run(demo) {
    const { page, fx, expect } = demo;

    // node:fs, not session commands: the session is local, so this is the same filesystem
    // (the viewer.spec.ts convention).
    const dir = mkdtempSync(join(tmpdir(), 'beagle-demo-view-'));
    demo.onCleanup(() => rmSync(dir, { recursive: true, force: true }));
    const fileOne = join(dir, 'demo-view-one.json');
    const fileTwo = join(dir, 'demo-view-two.json');
    writeFileSync(fileOne, JSON.stringify({ desktop: 'one', purpose: 'must stay open' }), 'utf8');
    writeFileSync(fileTwo, JSON.stringify({ desktop: 'two', purpose: 'closed by Escape' }), 'utf8');

    await demo.step('Desktop 1: open a file viewer with /view', async () => {
      await demo.openLocal();
      await openViewer(demo, fileOne);
      await expect(viewerLayer(page)).toContainText('demo-view-one.json');
      await demo.caption('Desktop 1 has a viewer open on demo-view-one.json.');
      await demo.pause(1500);
    });

    await demo.step('Desktop 2: open a second viewer', async () => {
      await fx.addDesktop(page, 'local');
      await expect(viewerLayer(page), 'the new desktop inherited desktop 1\'s viewer').toHaveCount(0);
      await openViewer(demo, fileTwo);
      await expect(viewerLayer(page)).toContainText('demo-view-two.json');
      await expect(everyViewer(page), 'expected one viewer per desktop').toHaveCount(2);
      await demo.caption('Desktop 2 has its own viewer. Two viewers are open, one per desktop.');
      await demo.pause(1500);
    });

    await demo.step('Press Escape on desktop 2: its viewer closes', async () => {
      await demo.caption('Escape pressed on desktop 2.');
      await page.keyboard.press('Escape');
      await expect(viewerLayer(page)).toHaveCount(0, { timeout: 10_000 });
      await expect(fx.textarea(page)).toHaveAttribute('placeholder', IDLE, { timeout: 15_000 });
      await expect(
        everyViewer(page),
        'Escape on desktop 2 also closed the viewer on desktop 1'
      ).toHaveCount(1);
      await demo.pause(1200);
    }, { note: 'Focus is in desktop 2\'s command input, where /view left it.' });

    await demo.step('Desktop 1: its viewer is still open on its own file', async () => {
      await fx.switchTo(page, 0);
      await expect(fx.tabs(page).nth(0)).toHaveClass(/active/);
      await expect(viewerLayer(page)).toBeVisible({ timeout: 10_000 });
      await expect(viewerLayer(page)).toContainText('demo-view-one.json');
      await expect(viewerLayer(page).locator('.tree-viewer')).toBeVisible();
      await demo.caption('Desktop 1\'s viewer survived the Escape pressed on desktop 2.');
      await demo.pause(2000);
    });
  },
};
