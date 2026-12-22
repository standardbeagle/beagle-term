import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { test, expect } from '../fixtures/shared';
import { cmContent, editorCloseBtn, fileEditor, resetAppState, textarea } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

/**
 * The colours the browser really gives selected text in the editor. The contrast of each pair is a unit test
 * (rail-contrast.test.ts); here it is which rule wins: CodeMirror has its own for a focused editor.
 */
let root: string;
test.beforeAll(() => { root = mkdtempSync(join(e2eTmpdir(), 'beagle-editor-selection-')); });
test.afterAll(() => { rmSync(root, { recursive: true, force: true }); });
test.beforeEach(async ({ localPage }) => { await resetAppState(localPage); });
// An open editor is part of the desktop: the next spec's page would restore it, over the command bar.
test.afterEach(async ({ localPage }) => {
  if (await fileEditor(localPage).count()) await editorCloseBtn(localPage).click();
  await expect(fileEditor(localPage)).toHaveCount(0);
});

for (const [scheme, background, ink] of [
  ['dark', 'rgb(62, 68, 81)', 'rgb(212, 212, 212)'],
  ['light', 'rgb(173, 214, 255)', 'rgb(30, 30, 30)']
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
      // Typed, not filled: the panel takes the text on a key.
      await field.pressSequentially('needle');
      // The found word in front is selected while the search field has the keyboard: it is painted as the selection,
      // over the fill of a found word.
      await field.press('Enter');
      await expect(field).toBeFocused();
      const found = cmContent(page).locator('.cm-searchMatch-selected');
      await expect(found).toHaveText('needle');
      const painted = found.locator('.cm-selectedInk');
      await expect(painted).toHaveText('needle');
      await expect(painted).toHaveCSS('background-color', background);
      await expect(painted).toHaveCSS('color', ink);
      expect(await painted.evaluate((el) => el.childElementCount)).toBe(0);

      const selection = (el: Element) => { const s = getComputedStyle(el, '::selection'); return [s.color, s.backgroundColor]; };
      expect(await field.evaluate(selection)).toEqual(await page.locator('body').evaluate(selection));

      await cmContent(page).click();
      await page.keyboard.press('Control+A');
      await expect(fileEditor(page).locator('.cm-editor.cm-focused')).toHaveCount(1);
      await expect(fileEditor(page).locator('.cm-selectionBackground').first()).toHaveCSS('background-color', background);
      const everywhere = await cmContent(page).locator('.cm-selectedInk').evaluateAll((els) => els.map((el) => {
        const own = getComputedStyle(el);
        return [own.color, own.backgroundColor, getComputedStyle(el, '::selection').color, el.childElementCount].join(' | ');
      }));
      expect([...new Set(everywhere)]).toEqual([`${ink} | ${background} | ${ink} | 0`]);
    } finally {
      await page.emulateMedia({ colorScheme: null });
    }
  });
}
