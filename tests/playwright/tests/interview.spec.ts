// e2e: linux and windows: runs bctl.exe there
/**
 * `bctl interview` through the real window (docs/features/surfaces.md, Apps): a program in a
 * desktop tile asks a round of questions, the tile gets a marker, "Asks you something" (never the questions
 * themselves, inline), the marker or the Inbox's Answer opens them in the panel beside the tiles, the
 * user answers there, and the answers come back to the waiting command. Closing the column is "not
 * now": the round keeps waiting with what was typed.
 *
 * The Go tests pin the protocol against a fake daemon (tools/bctl/interview_test.go), and a
 * headless harness drove the page alone. Only this proves the parts in between: that a surface owned
 * by a tile's DAEMON process id is drawn on that tile (its layout id differs — the strip looked up
 * the wrong one and drew nothing, c41d88db), that the window draws it natively (surface-apps.ts; the
 * embedded page is what other clients get) and its press reaches the daemon as the page's frame action,
 * that a later round re-renders in place, and that a waiting round lights the asking
 * desktop's tab (the daemon reads a program waiting on its own surface as needs-input).
 *
 * bctl is built from source (as in events.spec.ts) and run INSIDE a `/tile pwsh`, so it has the
 * tile's own BEAGLE_PROCESS_ID and token — the identity a real agent has. A second desktop exists
 * throughout and must show nothing (`.claude/rules/test-multi-desktop.md`).
 */

import { test, expect, type Page, type Locator } from '@playwright/test';
import { execFileSync, spawnSync } from 'node:child_process';
import { mkdtempSync, writeFileSync, readFileSync, existsSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, tabs, addDesktop, isWindows, claudeChat, chatHeader, desktopSidebar } from '../fixtures';
import { E2E_INSTANCE } from '../fixtures/remote-layout';
import { goneFromPanel, openFromMarker, pressesCount, putAllAway } from '../fixtures/questions';
import { e2eTmpdir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden)';
const processTabs = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');
const terminals = (page: Page) => page.locator(`${active} .inline-pty .xterm`);
const cliDir = resolve(__dirname, '../../../tools/bctl');

/** What a tile shows of the questions its program asks. */
const markerOf = (scope: Page | Locator) => scope.getByTestId('post-marker');
/** The window's panel, where a question is read and answered. */
const columnOf = (page: Page) => page.locator(`[data-testid="notice-column"]`);

/** Opens the question with `text` from `button`, on what asked it, and returns the column and the interview in it. */
async function openFrom(page: Page, button: Locator, text: string): Promise<{ column: Locator; iv: Locator }> {
  await expect(button, 'the interview has no button where it was asked').toBeAttached({ timeout: 45_000 });
  const column = await openFromMarker(page, button, text);
  return { column, iv: column.getByTestId('interview') };
}

async function lens(page: Page, id: 'inbox' | 'sessions'): Promise<void> {
  const tab = desktopSidebar(page).locator(`[data-testid="rail-lenses"] [data-lens="${id}"]`);
  await expect(tab).toBeVisible({ timeout: 15_000 });
  if ((await tab.getAttribute('aria-selected')) !== 'true') await tab.click();
  await expect(tab).toHaveAttribute('aria-selected', 'true');
}

async function typeIn(page: Page, term: Locator, line: string): Promise<void> {
  await term.click({ position: { x: 20, y: 6 } });
  await term.locator('.xterm-helper-textarea').focus();
  await page.keyboard.type(line);
  await page.keyboard.press('Enter');
}

/** The active desktop's terminals as text (xterm draws to a canvas, so the DOM holds none). */
const screens = (page: Page) => page.evaluate((selector) => [...document.querySelectorAll(selector)].map((el) => {
  const term = (el as HTMLElement & { __beagleXterm?: { buffer: { active: { length: number;
    getLine(i: number): { translateToString(trim?: boolean): string } | undefined } } } }).__beagleXterm;
  if (!term) return '';
  const b = term.buffer.active;
  return Array.from({ length: b.length }, (_, i) => b.getLine(i)?.translateToString(true) ?? '').join('\n');
}).join('\n'), `${active} .inline-pty .xterm`);

const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;

function readJson(path: string): Record<string, unknown> | null {
  if (!existsSync(path)) return null;
  const text = readFileSync(path, 'utf8').replace(/^﻿/, '').trim();
  try { return text ? JSON.parse(text) : null; } catch { return null; }
}

function buildCli(token: string): { dir: string; bc: string } {
  const dir = mkdtempSync(join(e2eTmpdir(), `beagle-interview-e2e-${token}-`));
  const bc = join(dir, isWindows ? 'bctl.exe' : 'bctl');
  execFileSync('go', ['build', '-o', bc, '.'], { cwd: cliDir, timeout: 180_000, stdio: 'pipe' });
  return { dir, bc };
}

/**
 * Starts bctl in a fresh `/tile pwsh`, asking one round from `questions`, and returns the
 * native interview it draws and the file the waiting command writes its result to.
 */
async function askInTile(page: Page, token: string, questions: unknown[]): Promise<{ iv: Locator; out: string; card: Locator }> {
  const { dir, bc } = buildCli(token);
  const file = join(dir, 'round.json');
  writeFileSync(file, JSON.stringify(questions));
  const out = join(dir, 'answers.json');
  await closeAllSessions();
  await page.goto('/?auto-session');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  const initial = await processTabs(page).count();
  const script = Buffer.from(`$bc = ${psQuote(bc)}; Write-Output 'asker-${token}'`, 'utf16le').toString('base64');
  await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${script}`);
  await textarea(page).press('Enter');
  await expect.poll(() => processTabs(page).count(), { timeout: 30_000 }).toBeGreaterThan(Math.max(initial, 1));
  const asker = terminals(page).last();
  await expect.poll(() => screens(page), { timeout: 30_000 }).toContain(`asker-${token}`);
  await typeIn(page, asker, `Get-Content ${psQuote(file)} -Raw | & $bc interview ask iv-${token} `
    + `--title 'Kinds ${token}' --questions - --wait 180 | Set-Content ${psQuote(out)}`);
  const { column, iv } = await openFrom(page, markerOf(page.locator(active)), token);
  await expect(iv.getByText(token).first()).toBeVisible({ timeout: 45_000 });
  await expect(column.locator('iframe')).toHaveCount(0);
  await pressesCount(page);
  return { iv, out, card: column };
}

async function answered(out: string): Promise<{ answers: Record<string, unknown>[] }> {
  await expect.poll(() => readJson(out)?.status, { timeout: 60_000, message: 'the answers never reached bctl' }).toBe('answered');
  return readJson(out)! as { answers: Record<string, unknown>[] };
}

/** Leaves nothing for the next spec's window. A test that failed keeps its own error: what could not be put away is only logged. */
async function cleanUp(page: Page): Promise<void> {
  await putAllAway(page).catch((e) => console.log(`[interview] not put away: ${e}`));
  await closeAllSessions().catch(() => {});
}

test.describe('interview', () => {
  test.setTimeout(300_000);

  test('a tile asks, its marker and the Inbox open the questions, and the answers reach the waiting command', async ({ browser }) => {
    const token = randomUUID().slice(0, 8);
    const { dir, bc } = buildCli(token);

    const questions = join(dir, 'round1.json');
    writeFileSync(questions, JSON.stringify([
      { id: 'store', title: `Keep the log in SQLite ${token}?`, confidence: 'high',
        options: [{ id: 'sqlite', label: 'SQLite', recommended: true }, { id: 'jsonl', label: 'JSONL file' }] },
      { id: 'never', title: 'Anything it must never hold?', kind: 'text' },
    ]));
    const out1 = join(dir, 'answers.json');
    const out2 = join(dir, 'summary.json');
    const summary = join(dir, 'summary-in.json');
    writeFileSync(summary, JSON.stringify({ items: [{ text: 'Events go to SQLite', provenance: 'answer' }] }));

    const context = await browser.newContext();
    const page = await context.newPage();
    const frames: string[] = [];
    page.on('websocket', (ws) => {
      const keep = (dir: string) => (f: { payload: string | Buffer }) => {
        const t = String(f.payload);
        if (/"type":"(surface:|sm:connected)/.test(t) && frames.length < 40) frames.push(`${dir} ${t.slice(0, 400)}`);
      };
      ws.on('framereceived', keep('<-'));
      ws.on('framesent', keep('->'));
    });
    try {
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

      const askTab = (await tabs(page).count()) - 1;
      await addDesktop(page);
      const otherTab = (await tabs(page).count()) - 1;
      await tabs(page).nth(askTab).click();
      await expect(tabs(page).nth(askTab)).toHaveClass(/active/, { timeout: 10_000 });
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

      // ---- the asking program: a pwsh tile, bctl run with the tile's own identity ----------
      const initial = await processTabs(page).count();
      const script = Buffer.from(`$bc = ${psQuote(bc)}; Write-Output 'asker-${token}'`, 'utf16le').toString('base64');
      await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${script}`);
      await textarea(page).press('Enter');
      await expect.poll(() => processTabs(page).count(), { timeout: 30_000, message: 'the tile did not open' })
        .toBeGreaterThan(Math.max(initial, 1));
      const asker = terminals(page).last();
      await expect(asker).toBeVisible({ timeout: 30_000 });
      await expect.poll(() => screens(page), { timeout: 30_000, message: 'the tile never ran its script' })
        .toContain(`asker-${token}`);

      // Asked only once the user looks at the OTHER desktop: a desktop the user is looking at is never
      // lit (attention.svelte.ts), so only a desktop left behind can ring. The tile waits for a file
      // this test writes after switching, rather than a fixed pause: a 4s sleep was shorter than
      // typing this line and switching took on the CI runner, the round went up on the desktop in
      // view, and the tab rightly never rang.
      const go = join(dir, 'go');
      await typeIn(page, asker, `while (-not (Test-Path ${psQuote(go)})) { Start-Sleep -Milliseconds 200 }; `
        + `Get-Content ${psQuote(questions)} -Raw | & $bc interview ask iv-${token} `
        + `--title 'E2E ${token}' --questions - --wait 120 | Set-Content ${psQuote(out1)}`);
      await tabs(page).nth(otherTab).click();
      await expect(tabs(page).nth(otherTab)).toHaveClass(/active/, { timeout: 10_000 });
      writeFileSync(go, '');

      // ---- a waiting round rings its desktop's tab: the daemon reads the wait as needs-input -----
      await expect(tabs(page).nth(askTab), 'the asking desktop never asked for attention').toHaveClass(/needs-input/, { timeout: 30_000 });
      await expect(tabs(page).nth(otherTab)).not.toHaveClass(/needs-input/);
      await tabs(page).nth(askTab).click();
      await expect(tabs(page).nth(askTab)).toHaveClass(/active/, { timeout: 10_000 });

      // ---- a marker on THIS tile, never the questions inline, and only on this desktop ---------
      const marker = markerOf(page.locator(active));
      await expect(marker, 'the tile that asked has no marker').toBeAttached({ timeout: 45_000 });
      await expect(marker).toHaveAttribute('data-count', '1');
      await expect(marker).toHaveAttribute('data-waits', 'new');
      await expect(marker).toHaveAccessibleName(/^Asks you something: /);
      await expect(page.locator(`${active} [data-testid="surface-iv-${token}"]`)).toHaveCount(0);
      await expect(page.locator(`${active} [data-testid="interview"]`)).toHaveCount(0);
      const column = columnOf(page);
      // It opened by itself, and left the keyboard where it was.
      await expect(column, 'the question did not open the panel').toBeVisible({ timeout: 10_000 });
      expect(await column.evaluate((el) => el.contains(document.activeElement)), 'the panel took the keyboard').toBe(false);
      await column.getByTestId('notice-column-close').click();
      await expect(column).toHaveCount(0);

      // ---- the Inbox lists it; the tile's marker opens the column; Esc closes it, and nothing is sent --
      await lens(page, 'inbox');
      const inboxRow = desktopSidebar(page).locator(`[data-testid="inbox-needs"] [data-inbox-key$=":iv-${token}"]`);
      await expect(inboxRow, 'the waiting interview never reached the Inbox').toBeVisible({ timeout: 30_000 });
      await lens(page, 'sessions');
      await marker.click();
      await expect(column).toBeVisible({ timeout: 10_000 });
      // The window draws it natively (surface-apps.ts): no page frame, the app's own controls.
      const frame = column.getByTestId('interview');
      await expect(frame.getByText(`Keep the log in SQLite ${token}?`)).toBeVisible({ timeout: 15_000 });
      await expect(column.locator('iframe')).toHaveCount(0);
      await expect(frame.getByText('recommended').first()).toBeVisible();
      await frame.locator('.q').nth(1).locator('textarea').first().fill(`never-${token}`);
      await page.keyboard.press('Escape');
      await expect(column).toHaveCount(0);
      expect(readJson(out1), 'closing the column answered the round').toBeNull();
      // Opened and not answered: its tile is still marked, with nothing moving (question-waits.kdl), and the Inbox has it.
      await expect(marker, 'a question left unanswered no longer marks its tile').toHaveAttribute('data-waits', 'seen');
      await expect(marker).toHaveAttribute('data-count', '1');
      await lens(page, 'inbox');
      await expect(inboxRow, 'closing the column took the unanswered interview off the Inbox').toBeVisible();

      // ---- reopened from the Inbox: what was typed is still there ------------------------------
      await inboxRow.getByRole('button', { name: 'Answer', exact: true }).click();
      await expect(column).toBeVisible({ timeout: 10_000 });
      await expect(frame.locator('.q').nth(1).locator('textarea').first()).toHaveValue(`never-${token}`);

      // ---- answer: take the recommendation, send -----------------------------------------------
      await columnOf(page).getByRole('button', { name: 'Accept all recommendations' }).click();
      await columnOf(page).getByRole('button', { name: 'Send answers' }).click();

      await expect.poll(() => readJson(out1)?.status, { timeout: 60_000, message: 'the answers never reached bctl' })
        .toBe('answered');
      const answered = readJson(out1)! as { answers: Record<string, unknown>[] };
      expect(answered.answers[0]).toMatchObject({ id: 'store', choice: 'sqlite', label: 'SQLite', acceptedRecommendation: true });
      expect(answered.answers[1]).toMatchObject({ id: 'never', text: `never-${token}` });
      // ---- the answered round leaves the column by itself: no second click -----
      await goneFromPanel(page, token, 'the column stayed on the answered round');
      // Nothing is asked any more: the Inbox offers no Answer for it, and the tile has no marker.
      await expect(inboxRow.getByRole('button', { name: 'Answer', exact: true }), 'the Inbox still asks an answered round')
        .toHaveCount(0, { timeout: 15_000 });
      await lens(page, 'sessions');
      await expect(marker).toHaveCount(0, { timeout: 15_000 });

      // ---- the next round brings the marker back and opens the column by itself; the summary, confirmed ----
      await typeIn(page, asker, `Get-Content ${psQuote(summary)} -Raw | & $bc interview summary iv-${token} `
        + `--summary - --wait 120 | Set-Content ${psQuote(out2)}`);
      await expect(marker).toBeAttached({ timeout: 30_000 });
      await expect(column, 'the next round did not open the panel').toBeVisible({ timeout: 10_000 });
      const looksRight = columnOf(page).getByRole('button', { name: 'Looks right' });
      await expect(looksRight).toBeVisible({ timeout: 30_000 });
      await looksRight.click();
      await expect.poll(() => readJson(out2)?.status, { timeout: 60_000, message: 'the confirmation never came back' })
        .toBe('confirmed');

      // ---- confirmed: it leaves the column by itself again; the agent finishes ---------------------------
      await goneFromPanel(page, token, 'the column stayed on the confirmed summary');
      await typeIn(page, asker, `& $bc interview done --id iv-${token} 'done-${token}'`);
      await expect.poll(() => screens(page), { timeout: 30_000, message: 'interview done never came back' })
        .toContain('"status": "done"');
      await expect(marker, 'a finished interview still asks').toHaveCount(0);

      // ---- the other desktop shows none of it -------------------------------------------------
      await tabs(page).nth(otherTab).click();
      await expect(tabs(page).nth(otherTab)).toHaveClass(/active/, { timeout: 10_000 });
      await expect(markerOf(page.locator(active))).toHaveCount(0);
      // Back on the asking desktop BEFORE typing, as every other switch here waits. Typed during
      // the switch, the line went to no terminal: the asker's screen ends at `interview done`'s
      // answer and a bare prompt, and the page waited 30s for a close that was never run.
      await tabs(page).nth(askTab).click();
      await expect(tabs(page).nth(askTab)).toHaveClass(/active/, { timeout: 10_000 });
      await expect(asker).toBeVisible({ timeout: 10_000 });
      await typeIn(page, asker, `& $bc interview close iv-${token}`);
      // Whitespace dropped: the tile is narrow, and the echoed line may wrap anywhere.
      await expect.poll(async () => (await screens(page)).replace(/\s+/g, ''),
        { timeout: 15_000, message: 'the close command never reached the asking tile' })
        .toContain(`interviewcloseiv-${token}`);
      await expect(marker).toHaveCount(0);
    } catch (error) {
      const seen = await screens(page).catch(() => '');
      const strips = await page.evaluate(() => [...document.querySelectorAll('[data-testid^="surface"]')]
        .map((el) => `${el.getAttribute('data-testid')} hidden=${!!el.closest('.hidden')}`)).catch(() => []);
      console.log(`[interview] terminals on the active desktop:\n${seen.trimEnd().slice(-3000)}\n`
        + `[interview] surface elements: ${JSON.stringify(strips)}\n[interview] answers file: ${existsSync(out1) ? readFileSync(out1, 'utf8') : '(none)'}`);
      const { BEAGLE_PROCESS_TOKEN: _t, BEAGLE_PROCESS_ID: _p, BEAGLE_DAEMON_SOCKET: _s, ...env } = process.env;
      const listed = spawnSync(bc, ['surface', 'list'], { encoding: 'utf8', timeout: 20_000,
        env: { ...env, BEAGLETERM_INSTANCE: E2E_INSTANCE } });
      console.log(`[interview] daemon surface list (exit ${listed.status}): ${(listed.stdout || listed.stderr || '').slice(0, 1500)}`);
      console.log(`[interview] surface frames:\n${frames.map((f) => f.slice(0, 300)).join('\n')}`);
      const state = await page.evaluate(async () => {
        const sf = (await import('/src/lib/stores/surfaces.svelte.ts' as string)) as {
          surfaces: { all: { id: string; ownerProcessId: string; placement: string; sessionManagerId: string }[] } };
        const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: {
          activeDesktop?: { foregroundProcessId?: string; processes: { id: string; type: string; daemonProcessId?: string }[];
            executions?: { id: string; processId?: string }[] };
          getLiveInlinePtySession(id: string): string | null } };
        const d = ds.desktopStore.activeDesktop;
        return {
          surfaces: sf.surfaces.all.map((x) => `${x.id} owner=${x.ownerProcessId} ${x.placement} sm=${x.sessionManagerId}`),
          foreground: d?.foregroundProcessId,
          processes: d?.processes.map((p) => `${p.id} ${p.type} daemon=${p.daemonProcessId ?? '-'}`),
          live: (d?.executions ?? []).map((e) => `${e.id} proc=${e.processId ?? '-'} live=${ds.desktopStore.getLiveInlinePtySession(e.id) ?? '-'}`),
        };
      }).catch((e) => ({ error: String(e) }));
      console.log(`[interview] page state: ${JSON.stringify(state, null, 1)}`);
      throw error;
    } finally {
      await cleanUp(page);
      await context.close();
    }
  });
  test('a /claude chat asks: a button on the chat opens the questions', async ({ page }) => {
    const token = randomUUID().slice(0, 8);
    const { bc } = buildCli(token);
    const questions = JSON.stringify([{ id: 'pick', title: `Pick one ${token}`,
      options: [{ id: 'a', label: 'Alpha', recommended: true }, { id: 'b', label: 'Beta' }] },
      { id: 'order', title: 'Order these', kind: 'rank', options: ['Speed', 'Safety'] }]);

    await closeAllSessions();
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    await textarea(page).fill('/claude');
    await textarea(page).press('Enter');
    await expect(claudeChat(page)).toBeVisible({ timeout: 8_000 });
    await expect(chatHeader(page), 'no init from the CLI (is BEAGLE_CLAUDE_PATH the mock?)')
      .not.toContainText('Starting...', { timeout: 20_000 });
    const chat = page.locator(`${active} .claude-layer`);
    const input = chat.locator('.input-area textarea');
    await expect(input).toBeEnabled({ timeout: 10_000 });

    // The chat's own process asks (mock-claude's /run is the real CLI's Bash tool): the surface is
    // owned by the chat's BEAGLE_PROCESS_ID, which no tile or terminal on the desktop has.
    try {
      await input.fill(`/run ${JSON.stringify({ cmd: [bc, 'interview', 'ask', `iv-${token}`, '--title', `Chat ${token}`,
        '--questions', '-', '--wait', '120'], stdin: questions })}`);
      await input.press('Enter');

      // The button is attached to the chat that asked; the questions open beside it.
      const { iv: frame } = await openFrom(page, markerOf(chat), token);
      await expect(chat.locator('[data-testid="interview"]')).toHaveCount(0);
      await expect(frame.getByText(`Pick one ${token}`)).toBeVisible({ timeout: 15_000 });
      await pressesCount(page);
      await columnOf(page).getByRole('button', { name: 'Accept all recommendations' }).click();

      // A rank is the shared SortableList: dragged by its handle (pointer events: a finger works too), and it
      // takes an item the agent did not list.
      const rank = frame.locator('section[data-kind="rank"]');
      const rows = rank.locator('[data-rank-id] .grow');
      await rank.scrollIntoViewIfNeeded();
      const grip = async (n: number) => (await rank.getByTestId('drag-handle').nth(n).boundingBox())!;
      const from = await grip(1);
      const to = await grip(0);
      await page.mouse.move(from.x + from.width / 2, from.y + from.height / 2);
      await page.mouse.down();
      await page.mouse.move(to.x + to.width / 2, to.y + 2, { steps: 8 });
      await page.mouse.up();
      await expect(rows).toHaveText(['Safety', 'Speed']);
      await frame.getByRole('textbox', { name: 'Add an item to rank' }).fill('Cost');
      await frame.getByRole('textbox', { name: 'Add an item to rank' }).press('Enter');
      await expect(rows).toHaveText(['Safety', 'Speed', 'Cost (added)']);
      await columnOf(page).getByRole('button', { name: 'Send answers' }).click();

      // The answer reaches the agent: the program it ran printed it, and the chat shows that.
      await expect(chat.locator('.messages')).toContainText('"status": "answered"', { timeout: 60_000 });
      await expect(chat.locator('.messages')).toContainText('"choice": "a"');
      await expect(chat.locator('.messages')).toContainText('Safety > Speed > Cost');
    } catch (error) {
      const msgs = await chat.locator('.messages').innerText().catch(() => '');
      console.log(`[interview chat] messages:\n${msgs.slice(-2000)}`);
      throw error;
    } finally {
      await cleanUp(page);
    }
  });

  test('buckets and pickorder are sorted by hand, and "Send what I\'ve answered" skips the rest', async ({ page }) => {
    const token = randomUUID().slice(0, 8);
    const { dir, bc } = buildCli(token);
    const questions = join(dir, 'round.json');
    writeFileSync(questions, JSON.stringify([
      { id: 'scope', title: `Scope ${token}`, kind: 'buckets', buckets: ['Must', "Won't"],
        options: [{ id: 'auth', label: 'Login' }, { id: 'export', label: 'Export' }] },
      { id: 'top', title: 'Top two', kind: 'pickorder', min: 2, max: 2,
        options: [{ id: 'fast', label: 'Fast' }, { id: 'safe', label: 'Safe' }, { id: 'cheap', label: 'Cheap' }] },
      { id: 'later', title: 'What comes later?', kind: 'text' },
    ]));
    const out = join(dir, 'answers.json');

    try {
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
      const initial = await processTabs(page).count();
      const script = Buffer.from(`$bc = ${psQuote(bc)}; Write-Output 'asker-${token}'`, 'utf16le').toString('base64');
      await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${script}`);
      await textarea(page).press('Enter');
      await expect.poll(() => processTabs(page).count(), { timeout: 30_000 }).toBeGreaterThan(Math.max(initial, 1));
      const asker = terminals(page).last();
      await expect.poll(() => screens(page), { timeout: 30_000 }).toContain(`asker-${token}`);
      await typeIn(page, asker, `Get-Content ${psQuote(questions)} -Raw | & $bc interview ask iv-${token} `
        + `--title 'Sizing ${token}' --questions - --wait 120 | Set-Content ${psQuote(out)}`);

      const { column: card, iv } = await openFrom(page, markerOf(page.locator(active)), token);
      await expect(iv.getByText(`Scope ${token}`)).toBeVisible({ timeout: 45_000 });
      await expect(card.locator('iframe')).toHaveCount(0);
      await pressesCount(page);

      // ---- buckets: drag Login into Must; tap Export, then "Move here" on Won't ---------------
      const scope = iv.locator('section[data-question="scope"]');
      const column = (label: string) => scope.getByRole('group', { name: label });
      await scope.scrollIntoViewIfNeeded();
      const item = (await scope.locator('[data-item="auth"]').boundingBox())!;
      // Where it says so: above the terminals the panel is short, and its footer covers the column's lower end.
      const must = (await column('Must').getByText('Drop items here').boundingBox())!;
      await page.mouse.move(item.x + item.width / 2, item.y + item.height / 2);
      await page.mouse.down();
      await page.mouse.move(must.x + must.width / 2, must.y + must.height / 2, { steps: 10 });
      await page.mouse.up();
      await expect(column('Must').locator('[data-item="auth"]')).toBeVisible();
      await scope.locator('[data-item="export"]').click();
      await column("Won't").getByRole('button', { name: 'Move here' }).click();
      await expect(column("Won't").locator('[data-item="export"]')).toBeVisible();

      // ---- pickorder: choose two, then only those two are ordered ------------------------------
      const top = iv.locator('section[data-question="top"]');
      await top.locator('button[data-option="safe"]').click();
      await top.locator('button[data-option="fast"]').click();
      await expect(top.locator('[data-rank-id] .grow')).toHaveText(['Safe', 'Fast']);
      await expect(top.locator('button[data-option="cheap"]')).toBeDisabled();

      // ---- the text question is left: send what is answered ------------------------------------
      await expect(columnOf(page).getByRole('button', { name: 'Send answers' })).toBeDisabled();
      await columnOf(page).getByRole('button', { name: "Send what I've answered" }).click();
      await expect.poll(() => readJson(out)?.status, { timeout: 60_000, message: 'the answers never reached bctl' })
        .toBe('answered');
      const result = readJson(out)! as { answers: Record<string, unknown>[]; skipped?: string[]; nextRoundHint?: number };
      expect(result.answers[0]).toMatchObject({ id: 'scope', buckets: { b1: ['auth'], b2: ['export'] } });
      expect(result.answers[1]).toMatchObject({ id: 'top', order: ['safe', 'fast'] });
      expect(result.answers[2]).toMatchObject({ id: 'later', skipped: true });
      expect(result.skipped).toEqual(['later']);
      expect(result.nextRoundHint).toBeGreaterThanOrEqual(2);
      expect(typeof result.answers[0].seconds).toBe('number');
    } finally {
      await cleanUp(page);
    }
  });

  test('statechart: a state is renamed in the drawing and the correction comes back', async ({ page }) => {
    const token = randomUUID().slice(0, 8);
    try {
      const { iv, out } = await askInTile(page, token, [{ id: 'life', title: `Lifecycle ${token}`, kind: 'statechart',
        states: [{ id: 'q', label: 'Queued', initial: true }, { id: 'r', label: 'Running' }, { id: 'd', label: 'Done', final: true }],
        arrows: [{ from: 'q', to: 'r', label: 'picked' }, { from: 'r', to: 'd', breaks: 'the lock' }] }]);
      const q = iv.locator('section[data-question="life"]');
      await q.locator('g[data-state="r"]').click();
      await q.getByLabel('New name').fill('Working');
      await q.getByRole('button', { name: 'Rename' }).click();
      await expect(q.locator('g[data-state="r"] text')).toHaveText('Working');
      await q.getByLabel('Arrow from').selectOption('d');
      await q.getByLabel('Arrow to').selectOption('q');
      await q.getByRole('button', { name: 'Add arrow' }).click();
      await columnOf(page).getByRole('button', { name: 'Send answers' }).click();
      const result = await answered(out);
      expect(result.answers[0]).toMatchObject({ id: 'life', confirmed: false,
        corrections: [{ op: 'rename', target: 'state', id: 'r', to: 'Working' }, { op: 'add', from: 'd', to: 'q' }] });
    } finally {
      await cleanUp(page);
    }
  });

  test('tree: each answer reveals the next node, and the path comes back with its outcome', async ({ page }) => {
    const token = randomUUID().slice(0, 8);
    try {
      const { iv, out } = await askInTile(page, token, [{ id: 'store', title: `Store ${token}`, kind: 'tree',
        tree: { title: 'Query old events?', recommended: 'yes', branches: [
          { id: 'yes', label: 'Yes', next: { title: 'By what?', branches: [{ id: 'time', label: 'Time', outcome: 'SQLite' }, { id: 'text', label: 'Text', outcome: 'FTS' }] } },
          { id: 'no', label: 'No', outcome: 'JSONL' }] } }]);
      const q = iv.locator('section[data-question="store"]');
      await expect(q.locator('button[data-option="time"]')).toHaveCount(0);
      await expect(q.locator('button[data-option="yes"]')).toContainText('recommended');
      await q.locator('button[data-option="yes"]').click();
      await q.locator('button[data-option="text"]').click();
      await expect(q.getByTestId('tree-outcome')).toContainText('FTS');
      await columnOf(page).getByRole('button', { name: 'Send answers' }).click();
      const result = await answered(out);
      expect(result.answers[0]).toMatchObject({ id: 'store', path: ['yes', 'text'], complete: true, outcome: 'FTS' });
    } finally {
      await cleanUp(page);
    }
  });

  test('chart: a point is annotated and the verdict comes back naming its series', async ({ page }) => {
    const token = randomUUID().slice(0, 8);
    try {
      const { iv, out } = await askInTile(page, token, [{ id: 'load', title: `Load ${token}`, kind: 'chart',
        chart: { type: 'bar', categories: ['Mon', 'Tue', 'Wed'], series: [{ id: 'cpu', label: 'CPU', values: [10, 90, 20] }] } }]);
      const q = iv.locator('section[data-question="load"]');
      await q.locator('[data-point="cpu:1"]').click();
      await q.getByRole('button', { name: 'This is wrong' }).click();
      await q.getByLabel('Annotation note').fill('the backup ran');
      await q.getByRole('button', { name: 'Add', exact: true }).click();
      await q.locator('button[data-option="off"]').click();
      await columnOf(page).getByRole('button', { name: 'Send answers' }).click();
      const result = await answered(out);
      expect(result.answers[0]).toMatchObject({ id: 'load', verdict: 'off',
        annotations: [{ series: 'cpu', seriesLabel: 'CPU', from: 1, at: 'Tue', tag: 'wrong', note: 'the backup ran' }] });
    } finally {
      await cleanUp(page);
    }
  });

  test('sketch: the drawing is uploaded in parts and saved as a PNG on the asking host', async ({ page }) => {
    const token = randomUUID().slice(0, 8);
    try {
      // voice: false — a headless browser has no microphone; the recording path is pinned by the
      // Go test (a fake transcriber) and the mounted test (the upload order).
      const { iv, out } = await askInTile(page, token, [{ id: 'draw', title: `Sketch ${token}`, kind: 'sketch', voice: false }]);
      const q = iv.locator('section[data-question="draw"]');
      const canvas = q.getByTestId('sketch-canvas');
      // The canvas is higher than the panel's room in a small window: its upper part is brought into view and drawn on.
      await expect(async () => {
        await canvas.evaluate((el) => el.scrollIntoView({ block: 'start' }));
        const box = (await canvas.boundingBox())!;
        expect(await canvas.evaluate((el, [x, y]) => document.elementFromPoint(x, y) === el, [box.x + 20, box.y + 20]), 'something covers the canvas').toBe(true);
        await page.mouse.move(box.x + 20, box.y + 20);
        await page.mouse.down();
        await page.mouse.move(box.x + box.width / 2, box.y + 120, { steps: 12 });
        await page.mouse.up();
        await expect(q.getByRole('button', { name: 'Undo' })).toBeEnabled({ timeout: 1_000 });
      }).toPass({ timeout: 15_000 });
      await q.getByLabel('What you would say about the sketch').fill('the header should stick');
      await columnOf(page).getByRole('button', { name: 'Send answers' }).click();
      const result = await answered(out);
      const a = result.answers[0] as { sketch?: string; sketchBytes?: number; text?: string };
      expect(a).toMatchObject({ id: 'draw', text: 'the header should stick' });
      expect(a.sketch).toMatch(/r\d+-draw-sketch\.png$/);
      expect(existsSync(a.sketch!)).toBe(true);
      expect(readFileSync(a.sketch!).subarray(0, 4)).toEqual(Buffer.from([0x89, 0x50, 0x4e, 0x47]));
    } finally {
      await cleanUp(page);
    }
  });
});
