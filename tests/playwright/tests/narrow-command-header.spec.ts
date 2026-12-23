// e2e: linux
/**
 * A command's header in a narrow pane (a phone-sized window, a pane split several times): its buttons used to keep their
 * width and leave the command a few pixels, or none. They now take a line of their own there, the command stays readable,
 * and in a wide pane the header is one line as before.
 */
import path from 'node:path';
import { test, expect, type Locator, type Page } from '@playwright/test';
import { runCommand, waitForSession } from '../fixtures';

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

  for (const width of [390, 320]) {
    await page.setViewportSize({ width, height: 820 });
    await expect.poll(async () => (await measure(header)).below, { message: `at ${width} px the buttons are below the command` }).toBe(wide.buttons);
    const m = await measure(header);
    expect(m.text, `at ${width} px the command is readable: ${JSON.stringify(m)}`).toBeGreaterThan(180);
    expect(m.outside, `at ${width} px every button is inside the header`).toEqual([]);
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

  await page.setViewportSize({ width: 1400, height: 820 });
  await expect.poll(async () => (await measure(header)).height).toBe(wide.height);
});
