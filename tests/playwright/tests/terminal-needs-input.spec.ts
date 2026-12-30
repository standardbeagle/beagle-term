// e2e: windows: local shell or ConPTY terminal
/**
 * "Is this terminal waiting on me?" — the orange desktop card — has ONE owner: the session daemon's
 * ActivityClassifier, published as `process.activity`. These specs drive it end to end with a real
 * terminal on a background desktop:
 *
 *  - output that merely SAYS "y/n", redrawn in place over and over while the user switches desktops,
 *    must never turn the card orange (the reported bug: a working desktop lit as "needs input");
 *  - a program really waiting at a `[Y/n]` prompt must turn it orange, and answering must end it.
 *
 * The local half runs the program under pwsh (present wherever the suite runs). The SSH half runs it
 * in `bash` on the `beagle-test-ssh` Docker fixture, the shape of the desktop the bug was reported on;
 * it skips visibly when the fixture is not up.
 */
import { test, expect } from '../fixtures/shared';
import { addDesktop, checkSshFixture, resetAppState, tabs, textarea } from '../fixtures';
import type { Locator, Page } from '@playwright/test';

const ACTIVE = '.desktop-content:not(.hidden)';
const SSH_URI = 'workspace://testuser@beagle-test-ssh';

function encodedPwsh(script: string): string {
  return Buffer.from(script, 'utf16le').toString('base64');
}

/** Start an inline terminal on the active desktop and wait until it is running. */
async function startTerminal(page: Page, command: string, label: string): Promise<Locator> {
  await textarea(page).fill(command);
  await textarea(page).press('Enter');
  // By its command line, which its header says only until the daemon names the place it runs in.
  const block = page.locator(`${ACTIVE} .exec-slot:not(.parked) .execution-block[data-command^="${label}"]`).last();
  await expect(block.locator('[data-testid="execution-stop"]')).toBeVisible({ timeout: 60_000 });
  return block;
}

/** Type into THIS block's terminal (not whichever xterm helper textarea comes first in the DOM). */
async function typeInto(page: Page, block: Locator, text: string) {
  await block.locator('.xterm').click({ position: { x: 20, y: 6 } });
  await block.locator('.xterm-helper-textarea').focus();
  await page.keyboard.type(text, { delay: 5 });
}

/**
 * Samples a desktop card for `ms`, switching desktops on the way, and returns how many samples
 * showed it as needing input. A single orange frame is the bug, so this counts rather than waits.
 */
async function orangeSamplesWhileSwitching(page: Page, card: Locator, away: Locator, ms: number): Promise<number> {
  let orange = 0;
  const end = Date.now() + ms;
  let round = 0;
  while (Date.now() < end) {
    // Away (on `away`) most of the time — that is when a light shows — with a look back now and then.
    if (round % 6 === 5) {
      await card.click();
      await page.waitForTimeout(400);
      await away.click();
    }
    if (/\bneeds-input\b/.test((await card.getAttribute('class')) ?? '')) orange++;
    await page.waitForTimeout(250);
    round++;
  }
  return orange;
}

for (const where of ['local', 'ssh'] as const) {
  test.describe(`terminal needs-input on a ${where} desktop`, () => {
    let sshUp = true;

    test.beforeAll(async () => {
      if (where === 'ssh') sshUp = await checkSshFixture();
    });

    test.beforeEach(async ({ localPage }) => {
      test.skip(!sshUp, 'beagle-test-ssh Docker fixture is not running (tman fixtures)');
      await resetAppState(localPage);
      if (where === 'ssh') await addDesktop(localPage, SSH_URI, 180_000);
    });

    test.afterEach(async ({ localPage }) => {
      await resetAppState(localPage);
    });

    const desktopIndex = where === 'ssh' ? 1 : 0;

    test('a redraw loop that prints "y/n" never lights the card while the user switches desktops', async ({ localPage: page }) => {
      test.setTimeout(240_000);

      let block: Locator;
      if (where === 'local') {
        // Lines that end in a question, then a progress line rewritten in place every 300ms: the
        // cursor's row never ends in a prompt for long enough to be one, and nothing ever reads stdin.
        const script = [
          "1..3 | ForEach-Object { Write-Output \"transcript line $_ : Continue? [Y/n]\" }",
          '$i = 0',
          'while ($true) {',
          '  [Console]::Write("`rscanning y/n answers in transcript: $i%   ")',
          '  if ($i % 5 -eq 0) { [Console]::Write("`r`e[KOverwrite? [y/N]"); Start-Sleep -Milliseconds 150 }',
          '  Start-Sleep -Milliseconds 300; $i++',
          '}',
        ].join("\n");
        block = await startTerminal(page, `/x pwsh -NoProfile -NoLogo -EncodedCommand ${encodedPwsh(script)}`, '/x pwsh');
      } else {
        block = await startTerminal(page, '/x bash', '/x bash');
        await typeInto(page, block,
          "for n in 1 2 3; do echo \"transcript line $n : Continue? [Y/n]\"; done; i=0; " +
          "while :; do printf '\\rscanning y/n answers in transcript: %d%%   ' $i; " +
          "[ $((i % 5)) -eq 0 ] && { printf '\\r\\033[KOverwrite? [y/N]'; sleep 0.15; }; i=$((i+1)); sleep 0.3; done\n");
      }
      await expect(block).toContainText('scanning y/n answers', { timeout: 30_000 });

      // The terminal's desktop goes to the background — where an orange card would show.
      await addDesktop(page, 'local');
      const card = tabs(page).nth(desktopIndex);

      // Well past the classifier's quiet thresholds (1.2s prompt, 4s idle) and many 1s publish ticks.
      expect(await orangeSamplesWhileSwitching(page, card, tabs(page).nth(desktopIndex + 1), 20_000)).toBe(0);
    });

    test('a program waiting at [Y/n] lights the card until it is answered', async ({ localPage: page }) => {
      test.setTimeout(240_000);

      let block: Locator;
      if (where === 'local') {
        const script = "$a = Read-Host 'Do you want to continue? [Y/n]'; Write-Output \"answered:$a\"; Start-Sleep -Seconds 300";
        block = await startTerminal(page, `/x pwsh -NoProfile -NoLogo -EncodedCommand ${encodedPwsh(script)}`, '/x pwsh');
      } else {
        block = await startTerminal(page, '/x bash', '/x bash');
        await typeInto(page, block, "read -p 'Do you want to continue? [Y/n] ' a; echo \"answered:$a\"; sleep 300\n");
      }
      await expect(block).toContainText('Do you want to continue? [Y/n]', { timeout: 30_000 });

      await addDesktop(page, 'local');
      const card = tabs(page).nth(desktopIndex);
      await expect(card).toHaveClass(/\bneeds-input\b/, { timeout: 20_000 });

      // Looking at it takes the light down; answering is what ends the wait.
      await card.click();
      await expect(card).toHaveClass(/\bactive\b/, { timeout: 5_000 });
      const live = page.locator(`${ACTIVE} .exec-slot:not(.parked) .execution-block`).filter({ hasText: 'Do you want to continue?' }).last();
      await typeInto(page, live, 'y\n');
      await expect(live).toContainText('answered:y', { timeout: 15_000 });

      // Away again: the prompt is gone, so the durable light must not come back.
      await tabs(page).nth(desktopIndex + 1).click();
      expect(await orangeSamplesWhileSwitching(page, card, tabs(page).nth(desktopIndex + 1), 8_000)).toBe(0);
    });
  });
}
