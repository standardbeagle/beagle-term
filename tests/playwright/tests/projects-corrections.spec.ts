// e2e: linux
/**
 * What belongs to a piece of work, corrected by hand in its detail: on a desktop and a tablet, light and dark, by keyboard,
 * and what a paired phone may only read. The hosts' answers are the invented worlds of correct-fixtures.ts. Pictures go into
 * BEAGLE_E2E_UI_SWEEP_OUT.
 */
import { test, expect, type Locator } from '@playwright/test';
import { withCorrection } from '../../../src/BeagleTerm.Frontend/src/lib/components/plan/correct-fixtures';
import { scenes } from '../../../src/BeagleTerm.Frontend/src/lib/components/plan/plan-fixtures';
import { faults, open, overflowing, picture, SIZES, tooSmall, type World } from '../fixtures/plan-world';

test.describe.configure({ timeout: 180_000 });
const PIECE = 'Rate limits per customer';

const checkOf = (w: World) => async (name: string) => {
  expect(await overflowing(w.frame()), `${name}: cut off or scrolls sideways`).toEqual([]);
  if (w.size.touch) expect(await tooSmall(w.frame()), `${name}: too small to touch`).toEqual([]);
  expect(await faults(w.page), name).toEqual([]);
};

/** Each label is level with the first line beside it, also where that is a link that wraps or is as tall as a finger. */
async function labelsLevel(detail: Locator) {
  for (const label of ['Agent', 'Branch', 'Pull request', 'Issue']) {
    const off = await detail.locator('dt', { hasText: label }).first().evaluate((dt) => {
      const firstLine = (el: Element) => {
        const texts = document.createTreeWalker(el, NodeFilter.SHOW_TEXT, (n) => (n.textContent?.trim() ? NodeFilter.FILTER_ACCEPT : NodeFilter.FILTER_SKIP));
        const range = document.createRange();
        range.selectNodeContents(texts.nextNode()!);
        return range.getClientRects()[0].bottom;
      };
      return Math.abs(firstLine(dt) - firstLine(dt.nextElementSibling!));
    });
    expect(off, label).toBeLessThan(5);
  }
}

for (const size of SIZES) {
  test(`a part is moved, taken out and put back: ${size.name}`, async ({ browser, baseURL }) => {
    await open(browser, baseURL, size, scenes.normal(), async (w) => {
      const detail = w.page.getByTestId('plan-detail');
      const part = (name: string) => detail.getByTestId('piece-part').filter({ hasText: name });
      const openPiece = async () => {
        await w.press(w.frame().getByTestId('plan-piece').filter({ hasText: PIECE }).first());
        await w.press(detail.getByTestId('piece-correct-open'));
      };
      await w.openPage();
      await openPiece();
      await w.press(part('Pull request #41').getByRole('button', { name: /^Put elsewhere/ }));
      await detail.getByTestId('piece-move-to').selectOption({ label: 'A branch that is not listed' });
      for (const scheme of ['dark', 'light'] as const) {
        await w.page.emulateMedia({ colorScheme: scheme });
        await detail.getByTestId('piece-move').scrollIntoViewIfNeeded();
        await checkOf(w)(`choosing, ${scheme}`);
        await picture(w.page, `correct-choose-${size.name}-${scheme}`);
      }
      await detail.getByTestId('piece-move').getByRole('button', { name: 'Cancel' }).focus();
      await w.page.keyboard.press('Escape');
      await expect(detail.getByTestId('piece-move')).toHaveCount(0);
      await expect(detail).toBeVisible();

      await w.press(part('Agent limits').getByRole('button', { name: /does not belong here/ }));
      await expect(detail.getByTestId('piece-said')).toContainText('you said it does not belong here');
      await expect(part('Agent limits')).toHaveCount(0);
      await detail.getByTestId('piece-said').scrollIntoViewIfNeeded();
      await labelsLevel(detail);
      await checkOf(w)('taken out');
      await picture(w.page, `correct-said-${size.name}`);
      // Where the detail lies over the page, the way back is under it.
      if (size.name === 'phone') await w.press(w.page.getByRole('button', { name: 'Close the detail' }));
      const undo = w.frame().getByTestId('correct-undo');
      await expect(undo).toBeInViewport();
      await picture(w.page, `correct-undo-${size.name}`);
      await w.press(undo);
      await expect(undo).toHaveCount(0);
      if (size.name === 'phone') await openPiece();
      await expect(part('Agent limits')).toHaveCount(1);
      await expect(detail.getByTestId('piece-said')).toHaveCount(0);
    });
  });
}

test('a paired phone reads what was corrected, and changes none of it', async ({ browser, baseURL }) => {
  await open(browser, baseURL, SIZES[2], withCorrection(), async (w) => {
    await expect(w.page.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 60_000 });
    await w.page.getByTestId('mobile-tab-projects').tap();
    await w.frame().getByTestId('plan-piece').filter({ hasText: PIECE }).first().tap();
    await labelsLevel(w.page.getByTestId('plan-detail'));
    const said = w.page.getByTestId('piece-said');
    await expect(said).toContainText('you said it does not belong here');
    await expect(w.page.getByTestId('piece-correct').getByRole('button')).toHaveCount(0);
    await said.scrollIntoViewIfNeeded();
    await checkOf(w)('phone');
    await picture(w.page, 'phone-correct');
  }, {}, '/m/?scopes=agents');
});
