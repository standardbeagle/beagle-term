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

test('at no width does a label lie over the buttons', async ({ page }) => {
  await page.setViewportSize({ width: 1400, height: 820 });
  await waitForSession(page, '/?auto-session');
  const input = page.locator('.command-input textarea:visible').first();
  await input.fill('Start-Sleep -Seconds 30');
  await input.press('Enter');
  const block = page.locator('.execution-block:visible').last();
  await expect(block.getByTestId('execution-stop')).toHaveAttribute('data-state', 'stop', { timeout: 30_000 });
  await block.getByTestId('execution-stop').click();
  const label = block.locator('.badge.cancelled');
  await expect(label).toBeVisible({ timeout: 10_000 });
  await expect(block.getByTestId('execution-rerun')).toBeVisible();

  for (const text of ['(cancelled)', 'Ended \u2014 the server no longer has this command']) {
    // The second label needs a server that lost the command; its words in this block's place are cut the same way.
    await label.evaluate((el, t) => { el.textContent = t; }, text);
    const covered: string[] = [];
    for (let width = 1000; width >= 320; width -= 20) {
      await page.setViewportSize({ width, height: 820 });
      const hit = await block.locator('.command-header').evaluate(async (el) => {
        await new Promise((done) => requestAnimationFrame(() => requestAnimationFrame(done)));
        const l = el.querySelector('.badge.cancelled')!.getBoundingClientRect();
        const c = el.querySelector('.command-text')!.getBoundingClientRect();
        const under = [...el.querySelectorAll<HTMLElement>('.controls button')].filter((b) => {
          const r = b.getBoundingClientRect();
          return r.width > 0 && r.left < l.right - 1 && r.right > l.left + 1 && r.top < l.bottom - 1 && r.bottom > l.top + 1;
        });
        return under.length || c.right > l.left + 1 || l.width < 20
          ? `${under.length} buttons, command ends ${Math.round(c.right)}, label ${Math.round(l.left)} to ${Math.round(l.right)}` : '';
      });
      if (hit) covered.push(`${width}: ${hit}`);
    }
    expect(covered, `"${text}"`).toEqual([]);
  }
});
