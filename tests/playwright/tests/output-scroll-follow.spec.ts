// e2e: linux
/**
 * The history follows new output only while it is scrolled to the bottom.
 *
 * Terminal.svelte pinned the history to its bottom every time the desktop's execution list was
 * re-derived — which live terminals do constantly — so with three xterms running the user could
 * not scroll up to the first one: the page dropped back to the bottom on the next update.
 */
import { test, expect } from '../fixtures/shared';
import { addDesktop, resetAppState, runCommand, tabs, textarea } from '../fixtures';
import { leaderKeys, typeLeader } from '../fixtures/leader';
import type { Page } from '@playwright/test';

const HISTORY = '.desktop-content:not(.hidden) .output-container';

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

function scrollState(page: Page) {
  return page.locator(HISTORY).evaluate((el) => ({
    top: el.scrollTop,
    fromBottom: el.scrollHeight - el.scrollTop - el.clientHeight,
  }));
}

test('a history scrolled up stays put while output streams, and follows again at the bottom', async ({ localPage: page }) => {
  test.setTimeout(90_000);

  // Taller than the viewport, so there is somewhere to scroll to.
  await runCommand(page, '1..300');
  await expect.poll(async () => (await scrollState(page)).top, { timeout: 10_000 }).toBeGreaterThan(200);

  // A command that keeps producing output for a while. Submitting it follows (a new command).
  const ta = textarea(page);
  await ta.fill('1..60 | ForEach-Object { "tick-$_"; Start-Sleep -Milliseconds 200 }');
  await ta.press('Enter');
  const history = page.locator(HISTORY);
  await expect(history).toContainText('tick-2', { timeout: 30_000 });

  // The user scrolls up to the top while it streams...
  await history.evaluate((el) => { el.scrollTop = 0; });
  await expect(history).toContainText('tick-12', { timeout: 30_000 });
  // ...and the output that arrived since did not pull the view back down.
  expect((await scrollState(page)).top).toBeLessThan(50);

  // Back at the bottom, following resumes.
  await history.evaluate((el) => { el.scrollTop = el.scrollHeight; });
  await expect(history).toContainText('tick-25', { timeout: 30_000 });
  await expect.poll(async () => (await scrollState(page)).fromBottom, { timeout: 5_000 }).toBeLessThan(30);

  await expect(ta).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
});

/**
 * A terminal on another desktop has no box, and xterm puts off its renderer's part of a resize until it is drawn again.
 * Shown with fewer rows than it had, it scrolled itself up by the difference, took that for the user's scrolling, and
 * stayed on those lines while its program went on.
 */
test.describe('a terminal shown again with fewer rows', () => {
  /** What a terminal nobody has seen yet starts with (UNMEASURED_SPAWN, pty-attach.ts). */
  const UNSEEN_ROWS = 32;

  interface View { rows: number; top: number; base: number; bottomLine: string; scrolledUp: string[] }

  /** The terminal whose program prints `token`, wherever it is. `scrolledUp`: each scroll up since it was first read. */
  const view = (page: Page, token: string) => page.evaluate((wanted) => {
    interface Line { translateToString(trim: boolean): string }
    interface Exposed {
      rows: number;
      buffer: { active: { viewportY: number; baseY: number; cursorY: number; getLine(y: number): Line | undefined } };
      _core: {
        _bufferService: { scrollLines(lines: number, quiet?: boolean): void };
        _renderService: { dimensions: { css: { canvas: { height: number }; cell: { height: number } } } };
      };
      __scrolledUp?: string[];
    }
    for (const el of document.querySelectorAll('.inline-pty:not(.exited) .xterm')) {
      const terminal = (el as HTMLElement & { __beagleXterm?: Exposed }).__beagleXterm;
      if (!terminal) continue;
      const { viewportY, baseY, cursorY } = terminal.buffer.active;
      const text = (y: number) => terminal.buffer.active.getLine(y)?.translateToString(true) ?? '';
      if (!text(baseY + cursorY - 1).startsWith(wanted)) continue;
      if (!terminal.__scrolledUp) {
        const log: string[] = (terminal.__scrolledUp = []);
        const service = terminal._core._bufferService;
        const scroll = service.scrollLines.bind(service);
        service.scrollLines = (lines, quiet) => {
          const { canvas, cell } = terminal._core._renderService.dimensions.css;
          if (lines < 0) log.push(`${lines} at ${terminal.rows} rows, drawn for ${Math.round(canvas.height / cell.height)}`);
          scroll(lines, quiet);
        };
      }
      return { rows: terminal.rows, top: viewportY, base: baseY, bottomLine: text(viewportY + terminal.rows - 1), scrolledUp: terminal.__scrolledUp };
    }
    return null;
  }, token) as Promise<View | null>;

  const grownTo = (page: Page, token: string, base: number) => expect
    .poll(async () => (await view(page, token))?.base ?? 0, { timeout: 30_000, message: 'the program goes on printing' })
    .toBeGreaterThan(base);

  /** Ten more lines came, and the terminal shows the last of them. */
  async function expectFollows(page: Page, token: string): Promise<void> {
    await grownTo(page, token, (await view(page, token))!.base + 10);
    const now = (await view(page, token))!;
    expect(now.top, `it shows its latest output; ${JSON.stringify(now)}`).toBe(now.base);
  }

  async function startPrinting(page: Page, token: string): Promise<void> {
    const script = `$i = 0; while ($i -lt 1200) { '${token} ' + (++$i); Start-Sleep -Milliseconds 100 }`;
    await textarea(page).fill(`/x pwsh -NoProfile -EncodedCommand ${Buffer.from(script, 'utf16le').toString('base64')}`);
    await textarea(page).press('Enter');
  }

  const WINDOW = { width: 1280, height: 720 };

  // The program runs on the second desktop, so the first is where the user is meanwhile and "Next desktop" leads back.
  test.beforeEach(async ({ localPage: page }) => {
    test.setTimeout(120_000);
    await page.setViewportSize(WINDOW);
    await addDesktop(page);
  });
  test.afterEach(async ({ localPage: page }) => {
    await page.setViewportSize(WINDOW);
    await resetAppState(page);
  });

  const waysBack: Record<string, (page: Page) => Promise<void>> = {
    'the leader key': async (page) => typeLeader(page, await leaderKeys(page, 'desktop', 'desktop:next')),
    'Ctrl+2': (page) => page.keyboard.press('Control+2'),
    'a click in the sidebar': (page) => tabs(page).nth(1).click(),
  };
  for (const [way, goBack] of Object.entries(waysBack)) {
    test(`started while the user left its desktop, it follows its output after ${way}`, async ({ localPage: page }) => {
      const token = `unseen${Date.now()}`;
      // Gone before the terminal's first frame, as a quick Ctrl+1 after Enter is.
      await page.evaluate(async () => {
        const { desktopStore } = await import('/src/lib/stores/desktop.svelte.ts' as string);
        const before = new Set(document.querySelectorAll('.inline-pty'));
        new MutationObserver((_changes, observer) => {
          if (![...document.querySelectorAll('.inline-pty')].some((el) => !before.has(el))) return;
          observer.disconnect();
          desktopStore.setActiveDesktop(desktopStore.desktops[0].id);
        }).observe(document.body, { childList: true, subtree: true });
      });
      await startPrinting(page, token);
      await expect(tabs(page).nth(0)).toHaveClass(/active/, { timeout: 15_000 });
      await grownTo(page, token, UNSEEN_ROWS);
      expect((await view(page, token))!.rows, 'it started without a box').toBe(UNSEEN_ROWS);

      await textarea(page).focus();
      await goBack(page);
      await expect(tabs(page).nth(1)).toHaveClass(/active/);
      await expect.poll(async () => (await view(page, token))!.rows, { timeout: 10_000 }).toBeLessThan(UNSEEN_ROWS);
      await expectFollows(page, token);
    });
  }

  for (const scrolled of [false, true]) {
    test(`full screen in a window made lower meanwhile, it ${scrolled ? 'stays where the user scrolled it' : 'follows its output'}`, async ({ localPage: page }) => {
      const token = `lower${Date.now()}`;
      await startPrinting(page, token);
      const terminal = page.locator('.desktop-content:not(.hidden) .inline-pty:not(.exited)', { hasText: token });
      await expect(terminal).toBeVisible({ timeout: 30_000 });
      // Full screen, its rows follow the window's height; inline it keeps the height it started with.
      const size = page.locator('.desktop-content:not(.hidden) .execution-block', { has: page.locator('.inline-pty', { hasText: token }) })
        .locator('[data-action="fullscreen"]').first();
      await size.click();
      await expect(size).toHaveText(/Standard/, { timeout: 5_000 });
      await grownTo(page, token, 60);
      if (scrolled) {
        await terminal.hover();
        await page.mouse.wheel(0, -300);
        await expect.poll(async () => { const v = (await view(page, token))!; return v.base - v.top; }, { timeout: 5_000 }).toBeGreaterThan(5);
      }
      const before = (await view(page, token))!;
      await tabs(page).nth(0).click();
      await expect(tabs(page).nth(0)).toHaveClass(/active/);
      await page.setViewportSize({ ...WINDOW, height: 560 });
      await grownTo(page, token, before.base + 10);

      await tabs(page).nth(1).click();
      await expect.poll(async () => (await view(page, token))!.rows, { timeout: 10_000 }).toBeLessThan(before.rows);
      if (!scrolled) return expectFollows(page, token);
      await grownTo(page, token, (await view(page, token))!.base + 10);
      const after = (await view(page, token))!;
      expect(after.bottomLine, JSON.stringify({ before, after })).toBe(before.bottomLine);
    });
  }
});
