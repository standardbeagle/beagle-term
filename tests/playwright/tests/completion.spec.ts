// e2e: windows: local shell or ConPTY terminal
import { test, expect } from '../fixtures/shared';
import type { Page } from '@playwright/test';
import { resetAppState, textarea, phantomText, completionDropdown } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  // Also empties the input: 'Escape … preserves textarea content' leaves 'Get-ChildItem -' in it
  // on purpose, and the tests that TYPE (pressSequentially) would otherwise append to it.
  await resetAppState(localPage);
});

/**
 * Puts `text` in the input with nothing pending, so the next Tab has exactly one meaning.
 *
 * Filling the input starts the as-you-type completion (a 150ms debounce, then a round trip), and
 * its reply opens the list. A Tab that lands BEFORE that reply asks for completions and opens the
 * list; a Tab that lands AFTER it accepts the first item ('Get-ChildItem -Path') and closes the
 * list, which is what Tab is for. The tests below meant the first and raced into the second about
 * one run in ten on a loaded box (the blur test's extra round trip widens the gap). So: let the
 * typed reply answer, dismiss it (Escape clears the completions), and only then press Tab.
 */
async function fillSettled(page: Page, text: string): Promise<void> {
  await textarea(page).fill(text);
  await expect(completionDropdown(page)).toBeVisible({ timeout: 10_000 });
  await textarea(page).press('Escape');
  await expect(completionDropdown(page)).toHaveCount(0);
}

test('phantom text or dropdown appears after Tab on partial command', async ({ localPage: page }) => {
  // Write-Output is commonly unambiguous but we accept either outcome. In bash mode (the default) a single
  // match goes straight in, as readline's Tab does, so the completed line is the third outcome.
  await textarea(page).fill('Write-Out');
  await textarea(page).press('Tab');

  await expect.poll(async () =>
    (await textarea(page).inputValue()).startsWith('Write-Output')
    || await phantomText(page).or(completionDropdown(page)).first().isVisible(),
  { timeout: 10_000 }).toBe(true);
});

test('dropdown appears for Get-ChildItem - with multiple parameter completions', async ({ localPage: page }) => {
  await fillSettled(page, 'Get-ChildItem -');
  await textarea(page).press('Tab');

  // Parameter completions are cached metadata — dropdown must appear quickly
  await expect(completionDropdown(page)).toBeVisible({ timeout: 10_000 });
});

test('a blur just before Tab does not close the dropdown Tab opened', async ({ localPage: page }) => {
  // Blur starts a 150ms grace timer that hides the dropdown. It used to outlive a refocus, so a
  // blur-refocus-Tab inside that window opened the dropdown and then closed it: phantom text
  // with no list. resetAppState blurs the input on its way out, which made the test above fail
  // about one run in six.
  const ta = textarea(page);
  await fillSettled(page, 'Get-ChildItem -');
  await ta.evaluate((el: HTMLTextAreaElement) => { el.blur(); el.focus(); });
  await ta.press('Tab');

  await expect(completionDropdown(page)).toBeVisible({ timeout: 10_000 });
  // Past the grace period, it is still open.
  await page.waitForTimeout(400);
  await expect(completionDropdown(page)).toBeVisible();
});

test('Escape dismisses dropdown and preserves textarea content', async ({ localPage: page }) => {
  await fillSettled(page, 'Get-ChildItem -');
  await textarea(page).press('Tab');

  // Wait for dropdown to appear before pressing Escape
  await expect(completionDropdown(page)).toBeVisible({ timeout: 10_000 });

  await textarea(page).press('Escape');

  await expect(completionDropdown(page)).not.toBeVisible({ timeout: 2_000 });
  // The typed text must still be in the textarea
  await expect(textarea(page)).toHaveValue('Get-ChildItem -');
});

test('the phantom suffix starts exactly where the typed text ends', async ({ localPage: page }) => {
  // The ghost is a mirror of the input followed by the suffix, laid under the textarea. It drifted
  // from the caret in two ways: the suffix was cut from a REWRITTEN completion at the caret's index
  // (phantom-text.ts), and the mirror reserved a wider scrollbar gutter than the textarea and so
  // wrapped earlier. Measure it: the suffix's first box must begin where the real text ends.
  const ta = textarea(page);
  await ta.click();
  await ta.pressSequentially('Get-ChildIt', { delay: 20 });
  await expect(phantomText(page)).toBeVisible({ timeout: 10_000 });
  await expect(phantomText(page)).toHaveText(/^em/);

  const geometry = await page.evaluate(() => {
    const area = document.querySelector('.desktop-content:not(.hidden) textarea.input') as HTMLTextAreaElement
      ?? document.querySelector('textarea.input') as HTMLTextAreaElement;
    const ghost = area.parentElement!.querySelector('.phantom-text') as HTMLElement;
    const style = getComputedStyle(area);
    const ctx = document.createElement('canvas').getContext('2d')!;
    ctx.font = `${style.fontWeight} ${style.fontSize} ${style.fontFamily}`;
    const box = area.getBoundingClientRect();
    const first = ghost.getClientRects()[0];
    return {
      expectedLeft: box.left + parseFloat(style.paddingLeft) + ctx.measureText(area.value).width,
      ghostLeft: first.left,
      ghostTop: first.top,
      textTop: box.top + parseFloat(style.paddingTop),
      lineHeight: parseFloat(style.lineHeight),
    };
  });
  expect(Math.abs(geometry.ghostLeft - geometry.expectedLeft), JSON.stringify(geometry)).toBeLessThan(2);
  // Same line as the caret, not wrapped onto the next one.
  expect(Math.abs(geometry.ghostTop - geometry.textTop), JSON.stringify(geometry)).toBeLessThan(geometry.lineHeight / 2);
});

test('a ghost disappears when the caret leaves the end of the input', async ({ localPage: page }) => {
  const ta = textarea(page);
  await ta.click();
  await ta.pressSequentially('Get-ChildIt', { delay: 20 });
  await expect(phantomText(page)).toBeVisible({ timeout: 10_000 });
  // A click mid-line moves the caret without a key, so nothing used to take the ghost away.
  const box = (await ta.boundingBox())!;
  await page.mouse.click(box.x + 8, box.y + box.height / 2);
  await expect(phantomText(page)).toHaveCount(0);
  // The arrow keys clear the completion outright.
  await ta.press('End');
  await ta.pressSequentially('e', { delay: 20 });
  await expect(phantomText(page)).toBeVisible({ timeout: 10_000 });
  await ta.press('ArrowLeft');
  await expect(phantomText(page)).toHaveCount(0);
});

test('the help popup describes the command and the parameter being typed', async ({ localPage: page }) => {
  // Read from the session's own runspace (sm:command-help): a function defined in the session is
  // described as it is defined there, comment-based help included.
  const ta = textarea(page);
  await ta.fill('function Invoke-E2eHelp {\n<#\n.SYNOPSIS\nSpins the e2e widget.\n.PARAMETER Speed\nHow fast.\n#> param([Parameter(Mandatory)][ValidateSet("Slow","Fast")][string]$Speed, [switch]$Reverse) }');
  await ta.press('Enter');
  await expect(ta).toHaveValue('', { timeout: 10_000 });

  await ta.click();
  // While the name is typed it says which command this is...
  await ta.pressSequentially('Invoke-E2eHelp', { delay: 20 });
  const popup = page.locator('.desktop-content:not(.hidden) [data-testid="command-help"]');
  await expect(popup).toBeVisible({ timeout: 10_000 });
  await expect(popup).toHaveAttribute('data-mode', 'command');
  await expect(popup).toHaveAttribute('data-command', 'Invoke-E2eHelp');
  await expect(popup).toContainText('Spins the e2e widget.');

  // ...and once it is entered, it is about the parameter being typed.
  await ta.pressSequentially(' -Spe', { delay: 20 });
  await expect(popup).toHaveAttribute('data-mode', 'parameter', { timeout: 10_000 });
  await expect(popup).toHaveAttribute('data-parameter', 'Speed');
  await expect(popup).not.toContainText('Spins the e2e widget.');
  await expect(popup.getByTestId('command-help-parameter')).toContainText('How fast.');
  await expect(popup.getByTestId('command-help-parameter')).toContainText('required');
  await expect(popup.locator('.valid-values')).toContainText('Slow');

  // Escape hides it for this command; F1 brings it back.
  await ta.press('Escape');
  await expect(popup).toHaveCount(0);
  await ta.pressSequentially('e', { delay: 20 });
  await page.waitForTimeout(600);
  await expect(popup).toHaveCount(0);
  await ta.press('F1');
  await expect(popup).toBeVisible({ timeout: 10_000 });
});

for (const position of ['bottom', 'top'] as const) {
  test(`the help popup opens on the roomy side of a command bar at the ${position}`, async ({ localPage: page }) => {
    // Settings → Command input position moves the bar; the popup has to measure, not assume
    // "above" — above a bar at the top of the window is off-screen.
    const setPosition = (value: 'top' | 'bottom') => page.evaluate(async (v) => {
      const m = (await import('/src/lib/stores/settings.svelte.ts' as string)) as {
        settingsStore: { setInputPosition(v: 'top' | 'bottom'): void };
      };
      m.settingsStore.setInputPosition(v);
    }, value);

    await setPosition(position);
    try {
      const ta = textarea(page);
      await ta.click();
      // A line no spec runs: one found in the history would be a second suggestion, and an open list hides the help.
      await ta.pressSequentially('Get-Culture -NoUserO', { delay: 20 });
      const popup = page.locator('.desktop-content:not(.hidden) [data-testid="command-help"]');
      await expect(popup).toBeVisible({ timeout: 15_000 });

      const p = (await popup.boundingBox())!;
      const t = (await ta.boundingBox())!;
      const viewport = page.viewportSize()!;
      // Measured within the terminal, which clips: a bar at its top has no room above at all.
      const placement = await popup.getAttribute('data-placement');
      expect(placement).toBe(position === 'top' ? 'below' : 'above');
      // Never over the line being typed, on whichever side it took.
      if (placement === 'below') expect(p.y).toBeGreaterThanOrEqual(t.y + t.height - 1);
      else expect(p.y + p.height).toBeLessThanOrEqual(t.y + 1);
      // Wholly on screen, whichever side it took.
      expect(p.y).toBeGreaterThanOrEqual(0);
      expect(p.y + p.height).toBeLessThanOrEqual(viewport.height);
      // And not hidden under the output it overlaps.
      const hit = await page.evaluate(({ x, y }) => {
        const el = document.elementFromPoint(x, y);
        return !!el?.closest('[data-testid="command-help"]');
      }, { x: p.x + Math.min(20, p.width / 2), y: p.y + p.height / 2 });
      expect(hit).toBe(true);
    } finally {
      await setPosition('bottom');
    }
  });
}
