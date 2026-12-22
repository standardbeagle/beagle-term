import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { test, expect } from '../fixtures/shared';
import { cmContent, fileEditor, resetAppState, textarea } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

/**
 * The colours the browser really gives selected text in the editor. The contrast of each pair is a unit test
 * (rail-contrast.test.ts); here it is which rule wins: CodeMirror has its own for a focused editor.
 */
let root: string;
test.beforeAll(() => { root = mkdtempSync(join(e2eTmpdir(), 'beagle-editor-selection-')); });
test.afterAll(() => { rmSync(root, { recursive: true, force: true }); });
test.beforeEach(async ({ localPage }) => { await resetAppState(localPage); });

for (const [scheme, background, ink, match] of [
  ['dark', 'rgb(62, 68, 81)', 'rgb(212, 212, 212)', 'rgba(114, 161, 255, 0.2)'],
  ['light', 'rgb(173, 214, 255)', 'rgb(30, 30, 30)', 'rgb(253, 246, 227)']
] as const) {
  test(`selected text in the ${scheme} editor has the editor's colours, its search field the app's`, async ({ localPage: page }) => {
    const file = join(root, `${scheme}.ts`).replace(/\\/g, '/');
    writeFileSync(file, '// a needle in a comment\nconst needle = 1;\n');
    await page.emulateMedia({ colorScheme: scheme });
    try {
      await textarea(page).fill(`/edit ${file}`);
      await textarea(page).press('Enter');
      await expect(cmContent(page)).toContainText('needle', { timeout: 15_000 });
      await cmContent(page).click();
      await page.keyboard.press('Control+f');
      const field = fileEditor(page).locator('.cm-search input[name="search"]');
      await field.fill('needle');
      const found = cmContent(page).locator('.cm-searchMatch:not(.cm-searchMatch-selected)').first();
      await expect(found).toHaveCSS('background-color', match);

      const selection = (el: Element) => { const s = getComputedStyle(el, '::selection'); return [s.color, s.backgroundColor]; };
      expect(await field.evaluate(selection)).toEqual(await page.locator('body').evaluate(selection));

      await cmContent(page).click();
      await page.keyboard.press('Control+A');
      await expect(fileEditor(page).locator('.cm-editor.cm-focused')).toHaveCount(1);
      await expect(fileEditor(page).locator('.cm-selectionBackground').first()).toHaveCSS('background-color', background);
      const inks = await cmContent(page).locator('.cm-line span').evaluateAll((all) => all.map((el) => getComputedStyle(el, '::selection').color));
      expect([...new Set(inks)]).toEqual([ink]);
    } finally {
      await page.emulateMedia({ colorScheme: null });
    }
  });
}
