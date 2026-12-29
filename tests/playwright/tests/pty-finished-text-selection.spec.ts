// e2e: windows: local shell or ConPTY terminal
import { test, expect } from '../fixtures/shared';
import { resetAppState, runCommand } from '../fixtures/index';

/**
 * A finished inline terminal is shown as text (InlinePtyTerminal's `.pty-text`), not as its canvas, so a drag
 * across blocks highlights and copies character by character, like any other text: a selection that starts in
 * the middle of one finished block's output takes just that part of it, then the next block.
 */

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('a selection from inside one finished terminal into the next copies just what it covers', async ({
  localPage: page,
}) => {
  test.setTimeout(120_000);

  await runCommand(page, 'git --version');
  await runCommand(page, 'git --version');
  const blocks = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block');
  await expect(blocks).toHaveCount(2, { timeout: 30_000 });
  // The list folds a finished block once a newer command starts, and folded text is in no selection.
  await blocks.nth(0).getByRole('button', { name: 'Expand the output' }).click();
  for (const block of [blocks.nth(0), blocks.nth(1)]) {
    await expect(block.locator('.inline-pty.exited .pty-text')).toContainText('git version', { timeout: 30_000 });
    // The canvas is kept at its size behind the text, so the swap moves nothing.
    await expect(block.locator('.pty-container.behind-text')).toHaveCSS('visibility', 'hidden');
  }

  const copied = await page.evaluate(() => {
    const pres = [...document.querySelectorAll<HTMLElement>(
      '.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block .pty-text',
    )];
    const walker = document.createTreeWalker(pres[0], NodeFilter.SHOW_TEXT);
    let first = walker.nextNode();
    while (first && !first.textContent?.includes('version')) first = walker.nextNode();
    const range = document.createRange();
    range.setStart(first!, first!.textContent!.indexOf('version'));
    range.setEndAfter(pres[1]);
    const selection = document.getSelection()!;
    selection.removeAllRanges();
    selection.addRange(range);
    const event = new ClipboardEvent('copy', { clipboardData: new DataTransfer(), bubbles: true, cancelable: true });
    pres[0].dispatchEvent(event);
    return { selected: selection.toString(), copied: event.clipboardData!.getData('text/plain') };
  });

  // The browser highlights it as text: the selection is real text, not a tinted canvas.
  expect(copied.selected).toMatch(/^version /);
  // The first block from "version" on, then the second whole, with its command.
  expect(copied.copied).toMatch(/^version [^\n]+\n\$ git --version\ngit version /);
  expect(copied.copied).not.toContain('Fullscreen');
});

test('a finished terminal is in the page once: its text, and the terminal behind it only as tall as it was', async ({
  localPage: page,
}) => {
  test.setTimeout(120_000);

  await runCommand(page, 'git --no-pager help -a'); // ~200 lines, no pager
  const block = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').last();
  const text = block.locator('.inline-pty.exited .pty-text');
  await expect(text).toContainText('git', { timeout: 30_000 });

  const read = () => block.evaluate((el) => {
    const pre = el.querySelector<HTMLElement>('.pty-text');
    const range = document.createRange();
    if (pre) range.selectNodeContents(pre);
    return {
      lines: pre?.textContent?.split('\n').length ?? 0,
      drawnRows: el.querySelectorAll('.xterm-rows > div').length,
      textBottom: pre ? range.getBoundingClientRect().bottom : 0,
      blockBottom: el.querySelector('.inline-pty')!.getBoundingClientRect().bottom,
    };
  });
  const ended = await read();
  expect(ended.lines).toBeGreaterThan(100);
  expect(ended.drawnRows).toBeLessThan(100);
  // The block is still as tall as all of its text: the last line is not cut off.
  expect(ended.textBottom).toBeLessThanOrEqual(ended.blockBottom + 1);

  // Full screen shows the terminal itself, and then every row is there to scroll through.
  await block.hover();
  await block.locator('[data-action="fullscreen"]').click();
  await expect.poll(async () => (await read()).drawnRows).toBeGreaterThanOrEqual(ended.lines);

  // And back: the text again, whole.
  await block.locator('[data-action="fullscreen"]').click();
  await expect.poll(async () => (await read()).lines).toBe(ended.lines);
  const again = await read();
  expect(again.textBottom).toBeLessThanOrEqual(again.blockBottom + 1);
});
