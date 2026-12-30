// e2e: linux
/**
 * The CLI frame (docs/features/cli.md): the entry's target button and dialog, the shell choice saved on the console,
 * the `@machine` one-shot asking before an unknown machine, the one-CLI rules on the console's own controls, and the
 * list's machine-free single-machine rows. Local only: every case runs against this computer's daemon.
 */
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, runCommand } from '../fixtures';
import { crowdCommandBar } from '../fixtures/command-bar';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('the entry shows one target button, and its dialog sets the shell for the next command', async ({ localPage: page }) => {
  const button = page.getByTestId('console-target');
  await expect(button).toBeVisible({ timeout: 15_000 });
  await expect(button).toContainText('·');

  await page.keyboard.press('Control+Alt+h');
  const dialog = page.getByTestId('console-target-dialog');
  await expect(dialog).toBeVisible();
  await expect(dialog.getByRole('radiogroup')).toBeVisible();
  await expect(dialog.getByTestId('console-machine-row')).toHaveCount(1);

  await dialog.getByTestId('console-shell-pwsh').click();
  await dialog.getByTestId('console-target-apply').click();
  await expect(dialog).toHaveCount(0);
  await expect(button).toContainText('pwsh');
  await expect(page.getByTestId('console-announce')).toContainText('pwsh');

  // pwsh runs the line as typed.
  await runCommand(page, 'Write-Output "cli-pwsh-ok"');
  await expect(page.locator('.execution-block').last()).toContainText('cli-pwsh-ok', { timeout: 15_000 });
});

test('at every pane width the command bar keeps its parts inside, and its height while a line is typed', async ({ localPage: page }) => {
  test.setTimeout(120_000);
  await expect(page.getByTestId('console-target')).toBeVisible({ timeout: 15_000 });
  const place = await crowdCommandBar(page);
  try {
    const bar = page.locator('.desktop-content:not(.hidden) .command-input');
    // A cut name is whole in the tooltip.
    await expect(bar.getByTestId('console-target')).toHaveAttribute('title', new RegExp(`Runs on ${place.machine}, `));
    await expect(bar.locator('.prompt-cwd')).toHaveAttribute('title', new RegExp(`${place.folder}$`));
    await expect(bar.locator('.prompt-git')).toHaveAttribute('title', `git branch ${place.branch}`);

    const single = await place.firstSingleLineWidth();
    // Wide, both sides of the width where the bar goes to two lines, and down to the narrowest pane between the rail
    // and an open dock (about 150 px).
    for (const [width, above] of [[single + 200, 0], [single, 0], [single - 4, 1], [400, 1], [300, 2], [150, 2]]) {
      await place.setPaneWidth(width);
      expect(await place.linesAboveEntry(), `lines above the entry in a pane of ${width} px`).toBe(above);
      const hint = bar.getByTestId('entry-placeholder');
      await textarea(page).fill('');
      await expect(hint).toHaveText('Enter command...');
      expect(await hint.evaluate((el) => {
        const own = (el.parentElement!.querySelector('textarea')!).getBoundingClientRect();
        const box = el.getBoundingClientRect();
        // Words that don't fit end in an ellipsis, inside the entry.
        return box.width <= own.width + 1 && (el.scrollWidth <= el.clientWidth || getComputedStyle(el).textOverflow === 'ellipsis');
      }), `the entry's hint in a pane of ${width} px`).toBe(true);
      // The hint that names the way back lies over the entry: a click on it is the entry's.
      await textarea(page).blur();
      const wayBack = (await bar.getByTestId('focus-hint').boundingBox())!;
      await page.mouse.click(wayBack.x + wayBack.width / 2, wayBack.y + wayBack.height / 2);
      await expect(textarea(page), `a click on the focus hint in a pane of ${width} px`).toBeFocused();
      const heights: Record<string, number> = {};
      const whole: Record<string, number> = {};
      for (const line of ['', 'l', 'ls', `@${place.other.slice(0, 5)}`, `@${place.other}`, `@${place.other} ls`]) {
        await textarea(page).fill(line);
        // The machine button follows the line (`· once`, another name, another folder).
        if (line.endsWith(' ls')) await expect(bar.getByTestId('console-target')).toContainText('once');
        const seen = await bar.evaluate((el) => {
          const box = el.getBoundingClientRect();
          const button = el.querySelector<HTMLElement>('[data-testid="console-target"]')!;
          const caret = button.querySelector('.caret')!.getBoundingClientRect();
          const entry = el.querySelector('textarea')!.getBoundingClientRect();
          const prompt = el.querySelector('.prompt')!.getBoundingClientRect();
          const parts = [...el.querySelectorAll('.bar-context, .bar-context *, .bar-entry, .bar-entry > *, .focus-hint')];
          return {
            pastTheEdge: parts.filter((c) => {
              const r = c.getBoundingClientRect();
              return r.width > 0 && (r.right > box.right + 0.5 || r.left < box.left - 0.5);
            }).map((c) => c.className),
            caretInButton: caret.right <= button.getBoundingClientRect().right,
            caretTakesTheClick: button.contains(document.elementFromPoint((caret.left + caret.right) / 2, (caret.top + caret.bottom) / 2)),
            promptBesideEntry: Math.abs(prompt.top - entry.top) < 6 && prompt.right <= entry.left,
            entryWidth: entry.width,
            // A line longer than the entry grows it, as a second line does; nothing else may move the bar.
            rest: Math.round(box.height - entry.height),
            height: Math.round(box.height)
          };
        });
        const at = `"${line}" in a pane of ${width} px`;
        expect(seen, at).toMatchObject({ pastTheEdge: [], caretInButton: true, caretTakesTheClick: true, promptBesideEntry: true });
        expect(seen.entryWidth, `no room to type: ${at}`).toBeGreaterThan(80);
        // Two names are never given up: the machine's is as whole as in a wide bar, and the folder's own can be read.
        const names = await bar.evaluate((el) => {
          const [machine, folder] = [el.querySelector('.machine')!, el.querySelector('.cwd-name')];
          const chars = (part: Element) => part.clientWidth / (parseFloat(getComputedStyle(part).fontSize) * 0.6);
          return { machineCut: machine.scrollWidth - machine.clientWidth, folderChars: folder ? chars(folder) : null };
        });
        expect(names.machineCut, `the machine's name is cut: ${at}`).toBeLessThanOrEqual(1);
        // The folder of a machine still connecting is not known.
        if (names.folderChars !== null) expect(names.folderChars, `the folder's name: ${at}`).toBeGreaterThan(8);
        heights[line] = seen.rest;
        // These fit: the whole bar holds still, from the empty line on.
        if (line.length < 7) whole[line] = seen.height;
      }
      expect(new Set(Object.values(heights)).size, `the bar moved while typing in a pane of ${width} px: ${JSON.stringify(heights)}`).toBe(1);
      expect(new Set(Object.values(whole)).size, `the bar changed height at a short line in a pane of ${width} px: ${JSON.stringify(whole)}`).toBe(1);
    }

    // At each layout's narrowest: a history search and the match it found are both readable, and a name nobody has is
    // whole in the tooltip and leaves the folder its room.
    const entry = textarea(page);
    for (const width of [single, 400, 150]) {
      await place.setPaneWidth(width);
      await entry.fill('');
      await entry.press('Control+r');
      await entry.pressSequentially('Set-Loc');
      const query = bar.getByTestId('reverse-search-query');
      await expect(query).toHaveText('Set-Loc');
      const label = bar.getByTestId('reverse-search');
      const at = `a history search in a pane of ${width} px`;
      expect(await label.evaluate((el) => el.scrollWidth <= el.clientWidth), `${at}: the search is cut`).toBe(true);
      // The match comes from the daemon, and a long one makes the entry taller: both are measured once it is there.
      await expect(entry).toHaveValue(/Set-Loc/);
      const [search, match] = await bar.evaluate((el) => {
        const box = (part: Element) => { const r = part.getBoundingClientRect(); return { y: r.y, width: r.width, height: r.height }; };
        return [box(el.querySelector('[data-testid="reverse-search"]')!), box(el.querySelector('textarea')!)];
      });
      expect(match.width, at).toBeGreaterThan(80);
      if (width === 150) expect(match.y, at).toBeGreaterThanOrEqual(search.y + search.height - 1);
      await entry.press('Escape');
      await entry.fill('@nobody-has-a-machine-of-this-name-anywhere-in-this-network ls');
      await expect(bar.getByTestId('console-target')).toHaveAttribute('title', /^@nobody-has-a-machine-of-this-name-anywhere-in-this-network is not the name of a machine here\. /);
      if (width !== 150) expect((await bar.locator('.prompt-cwd').boundingBox())!.width, `the folder in a pane of ${width} px`).toBeGreaterThan(20);
    }
  } finally {
    await place.leave();
  }
});

test('Esc closes the dialog without changing anything', async ({ localPage: page }) => {
  const button = page.getByTestId('console-target');
  await expect(button).toBeVisible({ timeout: 15_000 });
  const before = await button.textContent();
  await button.click();
  await page.getByTestId('console-shell-pwsh').click();
  await page.keyboard.press('Escape');
  await expect(page.getByTestId('console-target-dialog')).toHaveCount(0);
  expect(await button.textContent()).toBe(before);
});

test('an @word that names no machine asks before anything is sent; @( is PowerShell', async ({ localPage: page }) => {
  await expect(page.getByTestId('console-target')).toBeVisible({ timeout: 15_000 });
  const ta = textarea(page);
  await ta.fill('@build9 ls');
  await expect(page.getByTestId('console-target')).toContainText('@build9 ?');
  await ta.press('Enter');
  const question = page.getByTestId('console-entry-question');
  await expect(question).toContainText('No machine named build9');
  await expect(page.locator('.execution-block')).toHaveCount(0);
  await question.getByRole('button', { name: 'Cancel' }).click();
  await expect(ta).toHaveValue('@build9 ls');

  // A line typed since then is not written over by the one that did not run.
  await ta.press('Enter');
  await expect(question).toContainText('No machine named build9');
  await ta.fill('echo next');
  await question.getByRole('button', { name: 'Cancel' }).click();
  await expect(question).toHaveCount(0);
  await expect(ta).toHaveValue('echo next');

  await ta.fill('');
  await runCommand(page, '@(1,2).Count');
  await expect(page.locator('.execution-block').last()).toContainText('2', { timeout: 15_000 });
});

test("the console has no close, dock or move of its own: its menu closes or shuts down the desktop", async ({ localPage: page }) => {
  await expect(page.getByTestId('console-target')).toBeVisible({ timeout: 15_000 });
  const header = page.locator('.desktop-content:not(.hidden)');
  await expect(header.getByTestId('pane-dock')).toHaveCount(0);
  await expect(header.getByTestId('pane-drag-handle')).toHaveCount(0);
});

test('with two live terminals the focused card is the larger one, the other a glance, and neither program is resized', async ({ localPage: page }) => {
  test.setTimeout(120_000);
  const cards = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .inline-pty:not(.exited)');
  /** A terminal's row count, as xterm draws it: one row element per PTY row. */
  const rowsOf = (i: number) => cards.nth(i).locator('.xterm-rows > div').count();

  for (let i = 0; i < 2; i++) {
    await textarea(page).fill('/x pwsh -NoLogo -NoProfile');
    await textarea(page).press('Enter');
    await expect(cards).toHaveCount(i + 1, { timeout: 20_000 });
    await expect(cards.nth(i).locator('.xterm-rows')).toContainText('PS ', { timeout: 30_000 });
    if (i === 0) {
      // More than a glance holds: a window shows no more than the terminal has drawn.
      await cards.nth(0).click();
      await page.keyboard.type('1..20 | % { "row $_" }');
      await page.keyboard.press('Enter');
      await expect(cards.nth(0).locator('.xterm-rows')).toContainText('row 20', { timeout: 10_000 });
    }
  }

  // The newest is in front (60 % of the list's view), the older one a 3-line glance. Focus is moved to the entry
  // first: the newest card is the focused size because it is the newest, not because it was clicked.
  await textarea(page).focus();
  await expect(cards.nth(1)).toHaveAttribute('data-card-size', 'focus', { timeout: 5_000 });
  await expect(cards.nth(0)).toHaveAttribute('data-card-size', 'glance');
  const rows0 = await rowsOf(0);
  const rows1 = await rowsOf(1);
  const glanceH = (await cards.nth(0).boundingBox())!.height;
  // The glance shows the prompt: the last drawn rows sit at its bottom.
  await expect(cards.nth(0).locator('.xterm-rows')).toContainText('PS ');

  // A click on the glance swaps which card is in front.
  await cards.nth(0).click();
  await expect(cards.nth(0)).toHaveAttribute('data-card-size', 'focus', { timeout: 5_000 });
  await expect(cards.nth(1)).toHaveAttribute('data-card-size', 'glance');
  expect((await cards.nth(0).boundingBox())!.height).toBeGreaterThan(glanceH);
  // A window onto each terminal, never a resize: the programs keep their rows.
  expect(await rowsOf(0)).toBe(rows0);
  expect(await rowsOf(1)).toBe(rows1);
  // Typed into the card in front, it reaches its program.
  await page.keyboard.type('Write-Output card-$((6*7))');
  await page.keyboard.press('Enter');
  await expect(cards.nth(0).locator('.xterm-rows')).toContainText('card-42', { timeout: 10_000 });

  // Leave nothing running for the next spec: one at a time, each focused before it is told to exit.
  for (let left = 2; left > 0; left--) {
    await cards.first().click();
    await expect(cards.first()).toHaveClass(/\bfocused\b/, { timeout: 5_000 });
    await page.keyboard.type('exit');
    await page.keyboard.press('Enter');
    await expect(cards).toHaveCount(left - 1, { timeout: 30_000 });
  }
});

test('a terminal carried by its grip offers the drop bar; Pane below splits the console under it, and dropped on the list it comes back', async ({ localPage: page }) => {
  test.setTimeout(120_000);
  const active = '.desktop-content:not(.hidden)';
  const centre = async (l: ReturnType<typeof page.locator>) => {
    const b = (await l.boundingBox())!;
    return { x: b.x + b.width / 2, y: b.y + b.height / 2 };
  };
  await textarea(page).fill('/x pwsh -NoLogo -NoProfile');
  await textarea(page).press('Enter');
  const card = page.locator(`${active} .exec-slot:not(.parked) .inline-pty:not(.exited)`);
  await expect(card).toHaveCount(1, { timeout: 20_000 });
  await expect(card.locator('.xterm-rows')).toContainText('PS ', { timeout: 30_000 });

  // Picked up by its grip: the bar's four targets appear, labelled, and the slot says how to leave it.
  const grip = page.locator(`${active} .exec-slot:not(.parked)`).getByTestId('pane-drag-handle').first();
  const from = await centre(grip);
  await page.mouse.move(from.x, from.y);
  await page.mouse.down();
  await page.mouse.move(from.x + 15, from.y + 15, { steps: 4 });
  const bar = page.getByTestId('console-drop-bar');
  await expect(bar).toBeVisible({ timeout: 5_000 });
  await expect(bar.locator('[data-target]')).toHaveText(['Pane right', 'Pane below', 'Dock', 'New desktop']);
  await expect(page.getByTestId('lift-label')).toHaveText('Release here or press Esc to leave it');
  const below = page.getByTestId('drop-pane-below');
  const at = await centre(below);
  await page.mouse.move(at.x, at.y, { steps: 8 });
  await expect(below).toHaveClass(/\blit\b/);
  await page.mouse.up();
  await expect(bar).toHaveCount(0);

  // A real split of the console's pane, the tile UNDER it, and the trail left in the console.
  const panes = page.locator(`${active} [data-testid="layout-pane"]`);
  await expect(panes).toHaveCount(2, { timeout: 10_000 });
  const tilePane = panes.filter({ has: page.locator('.inline-pty:not(.exited)') });
  const consolePane = panes.filter({ hasNot: page.locator('.inline-pty:not(.exited)') });
  const tileBox = (await tilePane.boundingBox())!;
  const consoleBox = (await consolePane.boundingBox())!;
  expect(tileBox.y).toBeGreaterThan(consoleBox.y + consoleBox.height / 2);
  expect(Math.abs(tileBox.x - consoleBox.x)).toBeLessThan(4);

  // Carried onto the console's list (its middle), the tile it started goes back in.
  // The split is still settling for a moment (the new tile takes the focus, the strip and the dock lay out): its
  // header is measured once it has stopped moving, as split-panes.spec.ts does.
  let prevBox = '';
  await expect.poll(async () => {
    const now = JSON.stringify(await tilePane.getByTestId('pane-title').boundingBox());
    const settled = now === prevBox;
    prevBox = now;
    return settled;
  }, { timeout: 5_000, intervals: [100] }).toBe(true);
  // A tile's header is its handle, grabbed anywhere but its controls: a point of it that is on none of them.
  const tFrom = await tilePane.getByTestId('pane-title').evaluate((el) => {
    const r = el.getBoundingClientRect();
    const y = r.top + r.height / 2;
    for (let x = r.left + 4; x < r.right - 4; x += 4) {
      const hit = document.elementFromPoint(x, y);
      if (hit && el.contains(hit) && !hit.closest('button, a, input, [role="button"], [role="group"]')) return { x, y };
    }
    return { x: r.left + r.width / 2, y };
  });
  await page.mouse.move(tFrom.x, tFrom.y);
  await page.mouse.down();
  await page.mouse.move(tFrom.x + 40, tFrom.y + 10, { steps: 5 });
  await expect(page.getByTestId('process-drag-ghost')).toBeVisible();
  const middle = await centre(consolePane);
  await page.mouse.move(middle.x, middle.y, { steps: 8 });
  await expect(page.getByTestId('process-drag-ghost')).toContainText('back into this console');
  await page.mouse.up();
  await expect(panes).toHaveCount(0, { timeout: 10_000 });
  await expect(card).toHaveCount(1);
  await expect(page.locator(`${active} [data-testid="move-stub"]`)).toHaveCount(0);

  await card.click();
  await page.keyboard.type('exit');
  await page.keyboard.press('Enter');
  await expect(card).toHaveCount(0, { timeout: 30_000 });
});

test('/help lists one command per line', async ({ localPage: page }) => {
  await textarea(page).fill('/help');
  await textarea(page).press('Enter');
  const said = page.locator('.desktop-content:not(.hidden) .execution-block .info-message').last();
  await expect(said).toContainText('Show this help', { timeout: 10_000 });
  // innerText is the text as drawn: line breaks the page collapses are gone from it.
  const lines = (await said.innerText()).split('\n').map((l) => l.trim());
  expect(lines[0]).toBe('Commands:');
  expect(lines.filter((l) => /^\/(help|view|edit)\b/.test(l))).toHaveLength(3);
});

test('a command is seen to run when a terminal ends just before Enter and its row folds an older one away', async ({ localPage: page }) => {
  test.setTimeout(120_000);
  const blocks = page.locator('.desktop-content:not(.hidden) .execution-block');
  // The list keeps 12 finished rows, and folds the oldest away for each one after that.
  for (let i = 1; i <= 13; i++) await runCommand(page, `Write-Output "fold-row-${i}"`);
  await expect(page.getByTestId('earlier-fold')).toBeVisible();
  await textarea(page).fill('/x sleep 600');
  await textarea(page).press('Enter');
  const terminal = page.locator('.desktop-content:not(.hidden) .execution-block.running-terminal');
  await expect(terminal).toHaveCount(1, { timeout: 30_000 });
  await expect(terminal).not.toHaveAttribute('data-execution-id', /^pending-/);
  const shown = await blocks.count();

  // The next Enter is held until the terminal has ended, so the order is always the one that went wrong by chance.
  await page.evaluate(async (id) => {
    const { desktopStore } = await import('/src/lib/stores/desktop.svelte.ts' as string);
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== 'Enter' || !(e.target instanceof HTMLTextAreaElement)) return;
      e.preventDefault();
      e.stopImmediatePropagation();
      window.removeEventListener('keydown', onKey, true);
      const entry = e.target;
      desktopStore.stopExecution(id);
      const wait = setInterval(() => {
        if (document.querySelector('.desktop-content:not(.hidden) .execution-block.running-terminal')) return;
        clearInterval(wait);
        entry.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
      }, 20);
    };
    window.addEventListener('keydown', onKey, true);
  }, await terminal.getAttribute('data-execution-id'));

  await runCommand(page, 'Write-Output "after-the-fold"');
  await expect(blocks.last()).toContainText('after-the-fold');
  expect(await blocks.count(), 'the terminal ended and an older row was folded away').toBeLessThan(shown + 1);
});

test('a desktop has one command window, and its one selector chooses the machine and the shell', async ({ localPage: page }, testInfo) => {
  const desktop = page.locator('.desktop-content:not(.hidden)');
  await expect(desktop.locator('.command-input')).toHaveCount(1, { timeout: 15_000 });
  await expect(desktop.getByTestId('console-target')).toHaveCount(1);

  // Machine and shell, both shells offered, in the one dialog.
  await desktop.getByTestId('console-target').click();
  const dialog = page.getByTestId('console-target-dialog');
  await expect(dialog.getByTestId('console-shell-pwsh')).toBeVisible();
  await expect(dialog.getByTestId('console-shell-ps-bash')).toBeVisible();
  await expect(dialog.getByTestId('console-machine-row')).toHaveCount(1);
  await page.screenshot({ path: testInfo.outputPath('one-command-window.png') });
  await page.keyboard.press('Escape');
  await expect(desktop.locator('.command-input')).toHaveCount(1);
});
