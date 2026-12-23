// e2e: linux
/**
 * What is typed into a program that ends without reading it, when it cannot go straight into the command box
 * (`second-shell-keys.spec.ts` has the empty box): one line in the ended program's own block, never between the output
 * and the command box, and never the text of a hidden prompt.
 *
 * On Linux only: elsewhere nothing says what a program left unread (UnreadTyping.cs).
 */
import { test, expect, type Page } from '@playwright/test';
import { closeAllSessions, textarea, waitForSession } from '../fixtures';

const active = '.desktop-content:not(.hidden)';
const SHOTS = process.env.BEAGLE_UNREAD_SHOTS;

test.describe('typing a program never read', () => {
  test.skip(process.platform === 'win32', 'Windows does not say what a program left unread; keys refused after its end are covered by UnreadTypingDaemonTests');
  test.setTimeout(150_000);

  let ended = 0;
  test.beforeEach(async ({ page }) => {
    await closeAllSessions();
    ended = 0;
    page.on('websocket', (ws) => ws.on('framereceived', ({ payload }) => {
      if (payload.toString().includes('"process:exited"')) ended++;
    }));
    await page.setViewportSize({ width: 1400, height: 820 });
    await waitForSession(page, '/?auto-session');
  });
  test.afterEach(async () => { await closeAllSessions().catch(() => {}); });

  const strip = (page: Page) => page.locator(`${active} .execution-block`).last().getByTestId('unread-typing');

  /** Starts `program`, waits for `ready` on its screen, types `keys` into it and lets it end. */
  async function typeInto(page: Page, program: string, keys: string[], meanwhile?: () => Promise<void>) {
    const before = ended;
    await textarea(page).fill(`/x ${program}`);
    await textarea(page).press('Enter');
    await expect(page.locator(`${active} .xterm-rows`).last()).toContainText('ready', { timeout: 30_000 });
    for (const [i, line] of keys.entries()) {
      if (i > 0) await page.keyboard.press('Enter');
      await page.keyboard.type(line);
    }
    await meanwhile?.();
    await expect.poll(() => ended, { message: `${program} did not end`, timeout: 30_000 }).toBeGreaterThan(before);
  }

  const visible = "sh -c 'echo ready; sleep 4'";
  const hidden = "sh -c 'stty -echo; echo ready; sleep 4'";

  test('a command box in use is left alone: the block offers the text, to put in, copy or close', async ({ page }) => {
    await page.context().grantPermissions(['clipboard-read', 'clipboard-write']);
    const draft = () => textarea(page).fill('draft');

    await typeInto(page, visible, ['echo one', 'echo two'], draft);
    await expect(strip(page).getByTestId('unread-typing-text')).toHaveText('echo one ⏎ echo two');
    await expect(textarea(page)).toHaveValue('draft');
    const blocks = await page.locator(`${active} .execution-block`).count();

    await strip(page).getByTestId('unread-typing-copy').click();
    await expect.poll(() => page.evaluate(() => navigator.clipboard.readText())).toBe('echo one\necho two');

    await strip(page).getByTestId('unread-typing-put').click();
    await expect(textarea(page)).toHaveValue(/^draft\s+echo one\necho two$/);
    await expect(textarea(page)).toBeFocused();
    await expect(strip(page)).toHaveCount(0);
    expect(await page.locator(`${active} .execution-block`).count(), 'a line was run').toBe(blocks);

    await typeInto(page, visible, ['echo three'], draft);
    await strip(page).getByTestId('unread-typing-close').click();
    await expect(strip(page)).toHaveCount(0);
    await expect(textarea(page)).toHaveValue('draft');
  });

  test('typing at a hidden prompt is told of and never shown', async ({ page }) => {
    await typeInto(page, hidden, ['not-to-be-seen']);
    await expect(strip(page)).toHaveText(/^\s*Some typing was not read\s*×\s*$/);
    await expect(textarea(page)).toHaveValue('');
    expect(await page.content(), 'hidden typing is in the page').not.toContain('not-to-be-seen');
  });

  test('the line stays inside its block at any width', async ({ page }) => {
    const looks = [
      { name: 'text', program: visible, keys: ['git commit -m "tidy up the list"'], draft: 'draft' },
      { name: 'withheld', program: hidden, keys: ['not-to-be-seen'], draft: 'draft' }
    ];
    for (const { name, program, keys, draft } of looks) {
      await page.setViewportSize({ width: 1400, height: 820 });
      await typeInto(page, program, keys, () => textarea(page).fill(draft));
      await expect(strip(page)).toBeVisible();
      for (const [size, width] of [['normal', 1400], ['narrow', 420]] as const) {
        await page.setViewportSize({ width, height: 820 });
        await expect(strip(page).getByTestId('unread-typing-close')).toBeInViewport();
        const inside = await strip(page).evaluate((line) => {
          const at = line.getBoundingClientRect();
          const block = line.closest('.execution-block')!.getBoundingClientRect();
          const buttons = [...line.querySelectorAll('button')].map((b) => b.getBoundingClientRect());
          return at.left >= block.left && at.right <= block.right && at.top >= block.top && at.bottom <= block.bottom
            && buttons.every((b) => b.left >= at.left && b.right <= at.right + 0.5);
        });
        expect(inside, `${name} at ${width} px leaves its block`).toBe(true);
        for (const colorScheme of SHOTS ? (['dark', 'light'] as const) : []) {
          await page.emulateMedia({ colorScheme });
          await page.waitForTimeout(300);
          await page.screenshot({ path: `${SHOTS}/${name}-${size}-${colorScheme}.png` });
        }
      }
    }
  });
});
