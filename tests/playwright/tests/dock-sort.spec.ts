// e2e: linux
import { test, expect } from '../fixtures/shared';
import { closeDockedProcesses, leaveOneShell, resetAppState, textarea, waitForSession } from '../fixtures/index';
import { addSecondProcess, contextMenuAction, dockCards, dockSidebar, emptyDock, dockOpen } from '../fixtures/dock';

/** Sorting the dock by hand: by the card, by its handle, by the keyboard, and after a reload. */
test.describe('the order of the docked cards', () => {
  test.beforeAll(async ({ localPage }) => {
    test.setTimeout(120_000);
    await leaveOneShell(localPage);
  });

  test.beforeEach(async ({ localPage }) => {
    await resetAppState(localPage);
    await emptyDock(localPage);
  });

  test.afterAll(async ({ localPage }) => {
    await closeDockedProcesses(localPage);
    // The next spec gets a console in front, whatever was docked here.
    await waitForSession(localPage, '/?auto-session');
  });

  test('docked cards sort by dragging the card or its handle, and the order survives a reload', async ({ localPage: page }) => {
    test.setTimeout(150_000);

    // Two terminals, so two cards of one height: a card passes another when its middle does.
    await addSecondProcess(page);
    await addSecondProcess(page);
    await contextMenuAction(page, 1, /Dock to right rail/);
    await contextMenuAction(page, 2, /Dock to right rail/);
    await expect(dockCards(page)).toHaveCount(2, { timeout: 5_000 });
    const ids = () => dockCards(page).evaluateAll((els) => els.map((e) => e.getAttribute('data-process-id')));
    const [first, second] = await ids();

    /** Both cards at rest: nothing lifted or sliding, and the same places twice in a row. */
    const settled = async () => {
      let last = '';
      await expect.poll(async () => {
        const now = JSON.stringify(await dockSidebar(page).locator('.sortable-item').evaluateAll((els) =>
          els.map((e) => [e.classList.contains('settling'), Math.round(e.getBoundingClientRect().top)])));
        const same = now === last && !now.includes('true');
        last = now;
        return same;
      }, { intervals: [100] }).toBe(true);
    };

    // Drag the second card by its body (not the handle) above the first: the whole card is grabbed.
    const box = async (n: number) => (await dockCards(page).nth(n).locator('.dock-name').boundingBox())!;
    await page.keyboard.press('Home'); // the keyboard was used last before the press
    let from = await box(1);
    let to = await box(0);
    await page.mouse.move(from.x + from.width / 2, from.y + from.height / 2);
    await page.mouse.down();
    // A press gives the card the keyboard; with no ring, as it was the mouse.
    await expect(dockOpen(dockCards(page).nth(1))).toBeFocused();
    expect(await dockOpen(dockCards(page).nth(1)).evaluate((el) => el.matches(':focus-visible'))).toBe(false);
    await page.mouse.move(to.x + to.width / 2, to.y - 4, { steps: 10 });
    await expect(dockSidebar(page).locator('.sortable-item.dragging')).toHaveCount(1);
    await page.mouse.up();
    await expect.poll(ids).toEqual([second, first]);
    // Released: nothing is left lifted.
    await expect(dockSidebar(page).locator('.sortable-item.dragging')).toHaveCount(0);

    // The handle on the left drags too. Once the cards have settled: the slide to their places takes a moment, and a
    // grip measured in the middle of it is not where it will be.
    await settled();
    const handles = dockSidebar(page).getByTestId('dock-drag-handle');
    await expect(handles).toHaveCount(2);
    from = (await handles.nth(1).boundingBox())!;
    to = (await handles.nth(0).boundingBox())!;
    await page.mouse.move(from.x + from.width / 2, from.y + from.height / 2);
    await page.mouse.down();
    await page.mouse.move(to.x + to.width / 2, to.y - 4, { steps: 10 });
    await page.mouse.up();
    await expect.poll(ids).toEqual([first, second]);

    // Back to second-first by the keyboard below, from first-second.
    await dockOpen(dockCards(page).last()).focus();
    await page.keyboard.press('Alt+ArrowUp');
    await expect.poll(ids).toEqual([second, first]);

    // Alt+Down on the focused card moves it back down; Alt+Up brings it up again.
    await dockOpen(dockCards(page).first()).focus();
    await page.keyboard.press('Alt+ArrowDown');
    await expect.poll(ids).toEqual([first, second]);
    await dockOpen(dockCards(page).last()).focus();
    await page.keyboard.press('Alt+ArrowUp');
    await expect.poll(ids).toEqual([second, first]);
    await expect(dockOpen(dockCards(page).first())).toBeFocused();
    // In a contrast theme the ring is the button's own outline: drawn inside, since the card clips what is outside it.
    // Reached with the plain arrows: after the mouse, the browser shows no ring for a key pressed together with Alt.
    await page.keyboard.press('ArrowDown');
    await expect(dockOpen(dockCards(page).last())).toBeFocused();
    await page.keyboard.press('ArrowUp');
    await expect(dockOpen(dockCards(page).first())).toBeFocused();
    await page.emulateMedia({ forcedColors: 'active' });
    try {
      expect(await dockOpen(dockCards(page).first()).evaluate((el) => {
        const { outlineStyle, outlineWidth, outlineOffset } = getComputedStyle(el);
        const card = el.closest<HTMLElement>('.dock-card')!;
        return { outlineStyle, outlineWidth, outlineOffset, fills: (el as HTMLElement).offsetWidth === card.clientWidth && (el as HTMLElement).offsetHeight === card.clientHeight };
      })).toEqual({ outlineStyle: 'solid', outlineWidth: '3px', outlineOffset: '-3px', fills: true });
    } finally {
      await page.emulateMedia({ forcedColors: null });
    }

    await page.reload();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 45_000 });
    await expect(dockCards(page)).toHaveCount(2, { timeout: 15_000 });
    await expect.poll(ids).toEqual([second, first]);
  });
});
