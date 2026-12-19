/**
 * In a real PTY: a program's OSC 52 sets the clipboard, a read asks the user first (Ghostty's
 * policy), and OSC 133 prompt marks give exit-status bars and Ctrl+Shift+Up/Down prompt jumps.
 */
import { test, expect } from '../fixtures/shared';
import {
  resetAppState, textarea, focusXterm, xtermContainer, addDesktop, checkWslFixture, getDefaultWslDistro,
  unfoldActiveDesktop, localBashUnavailable,
} from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

/** `/x bash` in the active desktop; `onLocal` (the default) skips, with the reason, where this host's bash cannot run a shell. */
async function openBash(page: import('@playwright/test').Page, onLocal = true) {
  if (onLocal) {
    const noBash = await localBashUnavailable();
    test.skip(!!noBash, noBash ?? '');
  }
  await textarea(page).fill('/x bash');
  await textarea(page).press('Enter');
  await expect(xtermContainer(page)).toContainText('$', { timeout: 45_000 });
  await focusXterm(page);
}

const viewportY = (page: import('@playwright/test').Page) =>
  page.evaluate(() => {
    const el = document.querySelector('.desktop-content:not(.hidden) .xterm') as
      | (HTMLElement & { __beagleXterm?: { buffer: { active: { viewportY: number } } } })
      | null;
    return el?.__beagleXterm?.buffer.active.viewportY ?? -1;
  });

test('OSC 52 from a program sets the clipboard', async ({ localPage: page }) => {
  await page.context().grantPermissions(['clipboard-read', 'clipboard-write']);
  await page.evaluate(() => navigator.clipboard.writeText('before'));
  await openBash(page);

  await page.keyboard.type(`printf '\\033]52;c;%s\\007' "$(printf osc52-e2e | base64)"`);
  await page.keyboard.press('Enter');
  await expect.poll(() => page.evaluate(() => navigator.clipboard.readText()), { timeout: 10_000 }).toBe('osc52-e2e');
});

test('an OSC 52 read asks first: Deny answers empty, Allow once answers with the clipboard', async ({ localPage: page }) => {
  // A Linux PTY: Windows ConPTY never forwards an OSC 52 *query* to the terminal, so under a local
  // Windows shell a program asking for the clipboard simply gets nothing (it does forward a set).
  let wslDistro: string | null = null;
  if (process.platform === 'win32') {
    wslDistro = (await checkWslFixture()) ? await getDefaultWslDistro() : null;
    test.skip(!wslDistro, 'needs a Linux PTY: ConPTY swallows OSC 52 queries and WSL is unavailable');
    test.setTimeout(240_000);
  }
  await page.context().grantPermissions(['clipboard-read', 'clipboard-write']);
  await page.evaluate(() => navigator.clipboard.writeText('secret-xyz'));
  if (wslDistro) await addDesktop(page, `wsl://${wslDistro}`, 180_000);
  await openBash(page, !wslDistro);

  // The program asks, then reads the reply in raw mode up to the ST's backslash and prints it.
  const ask = (tag: string) =>
    `stty raw -echo; printf '\\033]52;c;?\\007'; IFS= read -r -d '\\' -t 20 r; stty sane; printf '${tag}[%s]\\n' "\${r//$'\\e'/ESC}"`;
  // The terminal asking is the one on screen: the question is asked IN PLACE (question-placement.ts)
  // — a card on that terminal, its pane's ring lit, no dialog over the window, and the keyboard left
  // where the user was typing.
  const prompt = page.getByTestId('clipboard-question');
  const typingInTerminal = () => page.evaluate(() => !!document.activeElement?.closest('.xterm'));

  await page.keyboard.type(ask('DENIED'));
  await page.keyboard.press('Enter');
  await expect(prompt).toBeVisible({ timeout: 10_000 });
  await expect(prompt).toHaveAttribute('data-placement', 'in-place');
  await expect(prompt).toContainText('read your clipboard');
  await expect(page.getByRole('alertdialog'), 'an on-screen terminal\'s question opened a dialog').toHaveCount(0);
  await expect(prompt.getByRole('button', { name: 'Deny' })).not.toBeFocused();
  expect(await typingInTerminal(), 'the question took the keyboard from the terminal').toBe(true);
  await prompt.getByRole('button', { name: 'Deny' }).click();
  await expect(prompt).toHaveCount(0);
  await expect(xtermContainer(page)).toContainText('DENIED[ESC]52;c;ESC]', { timeout: 15_000 });

  await focusXterm(page);
  await page.keyboard.type(ask('ALLOWED'));
  await page.keyboard.press('Enter');
  await expect(prompt).toBeVisible({ timeout: 10_000 });
  expect(await typingInTerminal()).toBe(true);
  await prompt.getByRole('button', { name: 'Allow once' }).click();
  // base64('secret-xyz')
  await expect(xtermContainer(page)).toContainText('ALLOWED[ESC]52;c;c2VjcmV0LXh5eg==ESC]', { timeout: 15_000 });
});

test('Ctrl+Shift+Up/Down jump between OSC 133 prompt marks', async ({ localPage: page }) => {
  await openBash(page);
  // Three marked prompts far enough apart that the viewport has to move between them.
  await page.keyboard.type(
    `for n in 1 2 3; do printf '\\033]133;A\\007PROMPT-%s\\n' $n; seq 1 60 | sed 's/^/pad /'; done; echo DONE-MARK`
  );
  await page.keyboard.press('Enter');
  await expect(xtermContainer(page)).toContainText('DONE-MARK', { timeout: 20_000 });
  await page.waitForTimeout(300);

  const bottom = await viewportY(page);
  await page.keyboard.press('Control+Shift+ArrowUp');
  const up1 = await viewportY(page);
  expect(up1).toBeLessThan(bottom);
  await page.keyboard.press('Control+Shift+ArrowUp');
  const up2 = await viewportY(page);
  expect(up2).toBeLessThan(up1);
  await page.keyboard.press('Control+Shift+ArrowDown');
  expect(await viewportY(page)).toBe(up1);
});

test('OSC 133;D marks a finished command green or red on its prompt line', async ({ localPage: page }) => {
  await openBash(page);
  await page.keyboard.type(`printf '\\033]133;A\\007ok-line\\n\\033]133;D;0\\007\\033]133;A\\007bad-line\\n\\033]133;D;3\\007'; echo DONE-STATUS`);
  await page.keyboard.press('Enter');
  await expect(xtermContainer(page)).toContainText('DONE-STATUS', { timeout: 20_000 });
  await expect(page.locator('.desktop-content:not(.hidden) .cmd-status.cmd-ok')).toHaveCount(1);
  const fail = page.locator('.desktop-content:not(.hidden) .cmd-status.cmd-fail');
  await expect(fail).toHaveCount(1);
  await expect(fail).toHaveAttribute('title', 'Exit status 3');
});

test('a finished block keeps its exit-status bars when its process is switched away and back', async ({ localPage: page }) => {
  // Desktops are only hidden, but switching the FOREGROUND PROCESS unmounts the block, and a
  // completed block comes back from its saved screen — which the SerializeAddon writes without any
  // OSC. The marks are saved beside it, or the bars vanish on the first switch.
  await openBash(page);
  await page.keyboard.type(`printf '\\033]133;A\\007ok-line\\n\\033]133;D;0\\007\\033]133;A\\007bad-line\\n\\033]133;D;3\\007'; echo DONE-SWITCH; exit`);
  await page.keyboard.press('Enter');
  await expect(xtermContainer(page)).toContainText('DONE-SWITCH', { timeout: 20_000 });
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 20_000 });
  const ok = page.locator('.desktop-content:not(.hidden) .cmd-status.cmd-ok');
  const fail = page.locator('.desktop-content:not(.hidden) .cmd-status.cmd-fail');
  await expect(ok).toHaveCount(1);

  // A second process on this desktop becomes the foreground; the first one's blocks unmount.
  await unfoldActiveDesktop(page); // the rail starts folded after a reload
  const processTabs = page.locator('.children[data-active] [data-testid="process-row"]');
  const before = Math.max(1, await processTabs.count());
  // The process that ran bash: the row in front now, when there are rows (a reset can leave more
  // than one terminal, so it is not always the first); with a single terminal there are none, and
  // it is then the one row the new process is not.
  const ranBash = (await processTabs.count())
    ? await page.locator('.children[data-active] [data-testid="process-row"].foreground').getAttribute('data-process-id')
    : null;
  await textarea(page).focus(); // the exited terminal would swallow the chord
  await page.keyboard.press('Shift+Alt+N');
  const auto = page.locator('.autocomplete-input');
  await expect(auto).toBeVisible({ timeout: 5_000 });
  await auto.fill('local');
  await auto.press('Enter');
  await expect(processTabs).toHaveCount(before + 1, { timeout: 30_000 });
  await expect(ok).toHaveCount(0);
  await expect(xtermContainer(page)).toHaveCount(0);

  await (ranBash
    ? page.locator(`.children[data-active] [data-testid="process-row"][data-process-id="${ranBash}"]`)
    : page.locator('.children[data-active] [data-testid="process-row"]:not(.foreground)')).click();

  await expect(xtermContainer(page)).toContainText('DONE-SWITCH', { timeout: 10_000 });
  await expect(ok).toHaveCount(1, { timeout: 10_000 });
  await expect(fail).toHaveCount(1);
  await expect(fail).toHaveAttribute('title', 'Exit status 3');
});
