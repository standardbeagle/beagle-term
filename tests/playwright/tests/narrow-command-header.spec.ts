// e2e: linux
/**
 * A command's header in a narrow pane (a phone-sized window, a pane split several times): its buttons used to keep their
 * width and leave the command a few pixels, or none. They now take a line of their own there, the command stays readable,
 * and in a wide pane the header is one line as before.
 */
import path from 'node:path';
import { test, expect, type Locator, type Page } from '@playwright/test';
import { closeAllSessions, runCommand, waitForSession } from '../fixtures';

const shots = process.env.BEAGLE_NARROW_HEADER_SHOTS;
const COMMAND = 'Write-Output "the quick brown fox jumps over the lazy dog and runs home"';

async function shoot(page: Page, name: string) {
  if (shots) await page.screenshot({ path: path.join(shots, `${name}.png`) });
}

/** Sizes in px: the command's visible text, its line and the header, and which buttons run out of the header. */
const measure = (header: Locator) =>
  header.evaluate((el) => {
    const box = el.getBoundingClientRect();
    const text = el.querySelector('.command-text')!.getBoundingClientRect();
    const buttons = [...el.querySelectorAll<HTMLElement>('.controls button')].filter((b) => b.offsetParent);
    return {
      text: text.width,
      line: text.height,
      height: box.height,
      rows: new Set(buttons.map((b) => Math.round(b.getBoundingClientRect().top))).size,
      buttons: buttons.length,
      below: buttons.filter((b) => b.getBoundingClientRect().top >= text.bottom).length,
      outside: buttons
        .filter((b) => {
          const r = b.getBoundingClientRect();
          return r.left < box.left - 1 || r.right > box.right + 1 || r.width < 8;
        })
        .map((b) => b.textContent?.trim()),
    };
  });

// The list folds all but its last 12 commands, so what an earlier test ran must not be counted.
test.beforeEach(async () => {
  await closeAllSessions();
});

test('in a narrow window the command stays readable and its buttons go below it', async ({ page }) => {
  await page.setViewportSize({ width: 1400, height: 820 });
  await waitForSession(page, '/?auto-session');
  await runCommand(page, COMMAND);
  const header = page.locator('.execution-block .command-header:visible').last();
  await expect(header.locator('.command-text')).toHaveText(COMMAND);
  await expect(header.getByTestId('execution-rerun')).toBeVisible({ timeout: 30_000 });

  const wide = await measure(header);
  expect(wide.buttons, 'this command has buttons to make room for').toBeGreaterThanOrEqual(2);
  expect(wide.below, 'in a wide window the header is one line').toBe(0);
  expect(wide.outside).toEqual([]);
  await shoot(page, 'wide');

  // Some 23 and 19 letters: the whole line but the marks beside the command.
  for (const [width, readable] of [[390, 180], [320, 150]]) {
    await page.setViewportSize({ width, height: 820 });
    await expect.poll(async () => (await measure(header)).below, { message: `at ${width} px the buttons are below the command` }).toBe(wide.buttons);
    // The panes beside it close over a moment, and the header grows while they do.
    await expect.poll(async () => (await measure(header)).text, { message: `at ${width} px the command is readable` }).toBeGreaterThan(readable);
    const m = await measure(header);
    expect(m.outside, `at ${width} px every button is inside the header`).toEqual([]);
    expect(m.height, `at ${width} px the header is taller by its button lines only: ${JSON.stringify(m)}`)
      .toBeLessThan(wide.height + m.rows * (wide.height + 4));
    await shoot(page, `window-${width}`);
  }

  // Collapsed, the last line of the output stands beside the command: a long command leaves room for it.
  await page.setViewportSize({ width: 390, height: 820 });
  await header.locator('.collapse-toggle').click();
  const lastLine = header.locator('.last-line');
  await expect(lastLine).toBeVisible();
  expect((await lastLine.boundingBox())!.width, 'the last line of the output shows').toBeGreaterThan(40);
  expect((await measure(header)).text, 'and so does the command').toBeGreaterThan(120);
  await shoot(page, 'collapsed-390');
  await header.locator('.collapse-toggle').click();

  // A command without output says so beside itself, on the command's line; a short one keeps its buttons beside it longer.
  await runCommand(page, "$exampleVariable = 'a value that is long enough to be cut in a narrow pane'");
  const silent = page.locator('.execution-block .command-header:visible').last();
  await expect(silent.locator('.no-output')).toBeVisible({ timeout: 30_000 });
  const tops = await silent.evaluate((el) => ['.command-text', '.no-output'].map((q) => {
    const r = el.querySelector(q)!.getBoundingClientRect();
    return Math.round((r.top + r.bottom) / 2);
  }));
  expect(Math.abs(tops[0] - tops[1]), 'the label is on the line of the command').toBeLessThan(6);
  expect((await measure(silent)).text, 'a silent command is readable').toBeGreaterThan(90);
  await shoot(page, 'silent-390');

  // A last line far longer than the command takes only what the command leaves.
  await runCommand(page, "'x' * 500");
  const flood = page.locator('.execution-block .command-header:visible').last();
  await expect(flood.getByTestId('execution-rerun')).toBeVisible({ timeout: 30_000 });
  await flood.locator('.collapse-toggle').click();
  await expect(flood.locator('.last-line')).toBeVisible();
  const cut = await flood.locator('.command-text').evaluate((el) => el.scrollWidth - el.clientWidth);
  expect(cut, 'a short command is whole beside a long last line').toBeLessThanOrEqual(1);
  await shoot(page, 'flood-390');

  await page.setViewportSize({ width: 1400, height: 820 });
  await expect.poll(async () => (await measure(header)).height).toBe(wide.height);
});

/** The window widths at which something that says what ran, or how it went, lies over one of the header's buttons. */
async function widthsWithOverlap(page: Page, header: Locator): Promise<string[]> {
  const found: string[] = [];
  for (let width = 1000; width >= 320; width -= 10) {
    await page.setViewportSize({ width, height: 820 });
    const hit = await header.evaluate(async (el) => {
      await new Promise((done) => requestAnimationFrame(() => requestAnimationFrame(done)));
      const buttons = [...el.querySelectorAll<HTMLElement>('.controls button')].map((b) => b.getBoundingClientRect()).filter((r) => r.width > 0);
      return [...el.querySelectorAll<HTMLElement>('.what > *')]
        .filter((e) => {
          const r = e.getBoundingClientRect();
          return buttons.some((b) => b.left < r.right - 1 && b.right > r.left + 1 && b.top < r.bottom - 1 && b.bottom > r.top + 1);
        })
        .map((e) => e.textContent?.trim()).join(', ');
    });
    if (hit) found.push(`${width}: ${hit}`);
  }
  await page.setViewportSize({ width: 1400, height: 820 });
  return found;
}

test('at no width does a label lie over the buttons', async ({ page }) => {
  await page.setViewportSize({ width: 1400, height: 820 });
  await waitForSession(page, '/?auto-session');
  await runCommand(page, 'echo hello; false');
  const failed = page.locator('.execution-block:visible').last();
  await expect(failed.getByTestId('execution-exit')).toHaveText(/1$/, { timeout: 30_000 });
  expect(await widthsWithOverlap(page, failed.locator('.command-header')), 'the exit code').toEqual([]);

  const input = page.locator('.command-input textarea:visible').first();
  await input.fill("Start-Sleep -Seconds 30; 'the quick brown fox jumps over the lazy dog'");
  await input.press('Enter');
  const block = page.locator('.execution-block:visible').last();
  await expect(block.getByTestId('execution-stop')).toHaveAttribute('data-state', 'stop', { timeout: 30_000 });
  await block.getByTestId('execution-stop').click();
  const label = block.locator('.badge.cancelled');
  await expect(label).toBeVisible({ timeout: 10_000 });
  await expect(block.getByTestId('execution-rerun')).toBeVisible();
  expect(await widthsWithOverlap(page, block.locator('.command-header')), '(cancelled)').toEqual([]);
  // The long command is cut, not the few letters that say how it ended.
  for (const width of [700, 390]) {
    await page.setViewportSize({ width, height: 820 });
    await expect.poll(() => label.evaluate((el) => el.scrollWidth - el.clientWidth), { message: `at ${width} px the label is whole` }).toBeLessThanOrEqual(1);
  }
  await page.setViewportSize({ width: 1400, height: 820 });
  // This one needs a server that lost the command; its words in the same place are cut the same way.
  await label.evaluate((el) => { el.textContent = 'Ended \u2014 the server no longer has this command'; });
  expect(await widthsWithOverlap(page, block.locator('.command-header')), 'a long label').toEqual([]);
});

test('the help card opens below the buttons in a narrow pane, and the pointer reaches it', async ({ page }) => {
  await page.setViewportSize({ width: 1400, height: 820 });
  await waitForSession(page, '/?auto-session');
  await runCommand(page, 'Get-Date');
  const block = page.locator('.execution-block:visible').last();
  await expect(block.getByTestId('execution-rerun')).toBeVisible({ timeout: 30_000 });
  await page.setViewportSize({ width: 390, height: 820 });
  await block.locator('.command-text').hover();
  const card = block.getByTestId('help-card');
  await expect(card).toBeVisible({ timeout: 10_000 });
  const [top, bottom] = await block.locator('.command-header').evaluate((el) => [
    el.querySelector('[data-testid="help-card"]')!.getBoundingClientRect().top,
    Math.max(...[...el.querySelectorAll('.controls button')].map((b) => b.getBoundingClientRect().bottom)),
  ]);
  expect(top, 'the card is under the buttons').toBeGreaterThanOrEqual(bottom);
  await block.getByTestId('execution-rerun').hover();
  await page.waitForTimeout(600); // a slow pointer rests on a button on its way
  await expect(card).toBeVisible();
  // ... or in the empty space beside the buttons.
  const row = (await block.getByTestId('execution-rerun').boundingBox())!;
  const head = (await block.locator('.command-header').boundingBox())!;
  await page.mouse.move(head.x + 6, row.y + row.height / 2);
  await page.waitForTimeout(600);
  await expect(card).toBeVisible();
  await card.hover();
  await page.waitForTimeout(600); // longer than the card stays once the pointer has left it
  await expect(card).toBeVisible();
});

test('the header of a running terminal still sticks to the top of its pane', async ({ page }) => {
  await waitForSession(page, '/?auto-session');
  const input = page.locator('.command-input textarea:visible').first();
  await input.fill('/x bash --noprofile --norc');
  await input.press('Enter');
  const header = page.locator('.running-terminal:visible > .command-header').last();
  await expect(header).toBeVisible({ timeout: 30_000 });
  await expect(header).toHaveCSS('position', 'sticky');
  await page.keyboard.type('exit\n');
});
