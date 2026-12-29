// e2e: windows: branches on win32
/**
 * The keyboard-focus contract (docs/features/focus.md), rule by rule, in the real app.
 *
 * Every check is two-sided: `document.activeElement` is where the rule says, AND a typed sentinel
 * appears in exactly one place — the right desktop's input or terminal — and in no other input on
 * any desktop. Focus that is "right" by activeElement but loses or misroutes keys is the bug this
 * file exists to catch (a switch whose first keys went to the previous desktop; a remote PTY that
 * dropped what was typed before it bound; an agent's `editor open` that took the next keystroke).
 */
import { execFile, execFileSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { resolve } from 'node:path';
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  addDesktop,
  checkSshFixturePort,
  sshFixtureSkipReason,
  checkWorkspaceServer,
  leaveOneShell,
  readXtermContent,
  resetAppState,
  runCommand,
  statusMenu,
  tabs,
  textarea,
  waitForSession, addShellProcess } from '../fixtures';
import { dockCards, dockSidebar, unfoldDock } from '../fixtures/dock';
import { E2E_INSTANCE } from '../fixtures/remote-layout';
import { e2eTmpdir } from '../fixtures/temp';

// Not serial: each rule reports on its own, so a before/after run shows every rule's verdict
// rather than the first failure and eleven skips.
test.describe.configure({ mode: 'default' });

const MOCK_TUI = resolve(__dirname, '../fixtures/mock-tui.js').replace(/\\/g, '/');
const CLI_DIR = path.resolve(__dirname, '../../../tools/bctl');
const CLI = path.join(CLI_DIR, 'bctl' + (process.platform === 'win32' ? '.exe' : ''));
const ctlEnv = {
  ...process.env,
  // The run's own instance (window-commands.spec has the same): BEAGLETERM_INSTANCE is the caller's terminal's.
  BEAGLETERM_INSTANCE: E2E_INSTANCE,
  UID: process.env.BEAGLE_E2E_UID ?? 'beagle-e2e',
};

/** bctl, asynchronously: the test types WHILE the agent's command lands. */
function ctlAsync(...args: string[]): Promise<string> {
  return new Promise((ok, fail) =>
    execFile(CLI, args, { encoding: 'utf8', timeout: 20_000, env: ctlEnv }, (err, out, errOut) =>
      err ? fail(new Error(`bctl ${args.join(' ')}: ${errOut || err.message}`)) : ok(out.trim())
    )
  );
}

function ensureCli(): string | undefined {
  const built = fs.existsSync(CLI) ? fs.statSync(CLI).mtimeMs : 0;
  const newest = Math.max(
    ...fs.readdirSync(CLI_DIR)
      .filter((f) => f.endsWith('.go') || f === 'go.mod' || f === 'go.sum')
      .map((f) => fs.statSync(path.join(CLI_DIR, f)).mtimeMs)
  );
  if (built >= newest) return undefined;
  try {
    execFileSync('go', ['build', '-o', CLI, '.'], { cwd: CLI_DIR, stdio: 'pipe', timeout: 180_000 });
    return undefined;
  } catch (err) {
    const e = err as NodeJS.ErrnoException & { stderr?: Buffer };
    if (e.code === 'ENOENT') return 'Go is not on PATH, so tools/bctl cannot be built';
    throw new Error(`go build failed for tools/bctl: ${e.stderr?.toString() ?? e.message}`);
  }
}

/**
 * Where the keyboard is, named by what it means: `input:<desktop>`, `xterm:<desktop>`,
 * `chat:<desktop>`, `overlay:<desktop>` (an editor / viewer layer), `body`, or `other:<tag.class>`.
 * `hidden` is appended when the element is on a desktop that is not on screen — always a bug.
 */
async function focusedWhere(page: Page): Promise<string> {
  return page.evaluate(() => {
    const a = document.activeElement as HTMLElement | null;
    if (!a || a === document.body) return 'body';
    const content = a.closest('.desktop-content') as HTMLElement | null;
    // By position among the mounted desktops, not by an attribute: the spec must also run
    // against a build that predates the focus owner (the before/after comparison).
    const desk = content ? String(Array.from(document.querySelectorAll('.desktop-content')).indexOf(content)) : '?';
    const hidden = content?.classList.contains('hidden') ? ' hidden' : '';
    if (a.closest('.command-input')) return `input:${desk}${hidden}`;
    if (a.closest('.xterm')) return `xterm:${desk}${hidden}`;
    if (a.closest('.file-editor, .viewer-overlay')) return `overlay:${desk}${hidden}`;
    if (a.closest('.ai-chat')) return `chat:${desk}${hidden}`;
    return `other:${a.tagName.toLowerCase()}.${String(a.className).split(' ')[0]}${hidden}`;
  });
}

async function activeDesktopId(page: Page): Promise<string> {
  return page.evaluate(() => {
    const all = Array.from(document.querySelectorAll('.desktop-content'));
    const i = all.findIndex((c) => !c.classList.contains('hidden'));
    return i < 0 ? '?' : String(i);
  });
}

/**
 * Each desktop's OWN command-input text, by desktop position. Every desktop's textarea renders the
 * ACTIVE desktop's buffer (desktopStore.inputBuffer), so a hidden one's DOM value mirrors what is
 * being typed elsewhere and proves nothing; a desktop's own text is what its input shows when it
 * is in front. So this visits each tab — call it only after the focus assertions are done.
 */
async function ownInputValues(page: Page): Promise<Record<string, string>> {
  const out: Record<string, string> = {};
  const n = await tabs(page).count();
  for (let i = 0; i < n; i++) {
    await tabs(page).nth(i).click();
    await expect(tabs(page).nth(i)).toHaveClass(/active/, { timeout: 5_000 });
    out[await activeDesktopId(page)] = await textarea(page).inputValue();
  }
  return out;
}

/** The sentinel is in `desktopId`'s input, which is in front; checked elsewhere by expectOnlyIn. */
async function expectSentinelOnlyIn(page: Page, desktopId: string, sentinel: string) {
  expect(await activeDesktopId(page)).toBe(desktopId);
  await expect.poll(() => textarea(page).inputValue(), { timeout: 5_000 }).toBe(sentinel);
}

/** Every sentinel is in exactly its owner's input (`null` owner: in none) — by visiting each tab. */
async function expectOnlyIn(page: Page, owners: Record<string, string | null>) {
  const values = await ownInputValues(page);
  for (const [sentinel, owner] of Object.entries(owners)) {
    for (const [id, v] of Object.entries(values)) {
      if (id === owner) expect(v, `desktop ${id} lost "${sentinel}"`).toContain(sentinel);
      else expect(v, `"${sentinel}" landed in desktop ${id}'s input`).not.toContain(sentinel);
    }
  }
}

async function expectNoSentinelInInputs(page: Page, sentinel: string) {
  await expectOnlyIn(page, { [sentinel]: null });
}

async function clearInputs(page: Page) {
  await page.evaluate(() => {
    for (const ta of document.querySelectorAll<HTMLTextAreaElement>('.command-input textarea')) {
      ta.value = '';
      ta.dispatchEvent(new Event('input', { bubbles: true }));
    }
  });
}

async function startMockTui(page: Page, typeahead?: string) {
  await textarea(page).fill(`node "${MOCK_TUI}"`);
  await textarea(page).press('Enter');
  // Typed at once, before the PTY has bound: rule h — the keys follow the command into it. No Enter:
  // an Enter in the command input before the terminal exists queues a command (by design).
  if (typeahead) await page.keyboard.type(typeahead);
  await expect.poll(() => readXtermContent(page), { timeout: 60_000 }).toContain('TTY:');
}

/**
 * Everything this page sends as terminal input (`process:input`, base64 bytes), decoded and joined.
 * What reaches the PROGRAM after that is the program's: a Windows console program that starts
 * reading after the keys arrived may drop them (node does), which no terminal can prevent. What
 * the frontend owes is that the keys were sent to that process and to nothing else.
 *
 * The terminal's own reports that it gained or lost the focus are left out: one may fall between two keys.
 */
function captureTerminalInput(page: Page): () => string {
  let sent = '';
  page.on('websocket', (ws) => {
    ws.on('framesent', ({ payload }) => {
      const text = typeof payload === 'string' ? payload : payload.toString('utf8');
      if (!text.includes('process:input')) return;
      try {
        const msg = JSON.parse(text) as { type?: string; payload?: { data?: string } };
        if (msg.type === 'process:input' && msg.payload?.data) sent += Buffer.from(msg.payload.data, 'base64').toString('utf8');
      } catch { /* not one frame of JSON */ }
    });
  });
  return () => sent.replace(/\x1b\[[IO]/g, '');
}

/** Where each key went, and whether something swallowed it (window, bubble phase: after every handler). */
async function installKeyLog(page: Page) {
  await page.evaluate(async () => {
    const w = window as unknown as { __keyLog: string[] };
    w.__keyLog = [];
    // The full `.svelte.ts` path: the bare id resolves to a second instance of the store.
    const m = (await import('/src/lib/stores/center-focus.svelte.ts' as string)) as {
      centerFocus: { current: { desktopId: string; auto?: boolean } | null };
    };
    const note = (e: KeyboardEvent, phase: string) => {
      const t = e.target as HTMLElement;
      const where = t.closest('.xterm') ? 'xterm' : t.closest('.command-input') ? 'input' : `${t.tagName}.${String(t.className).split(' ')[0]}`;
      const cur = m.centerFocus.current;
      w.__keyLog.push(`${phase}${e.key}@${where}${e.defaultPrevented ? '!' : ''}${cur ? `[req${cur.auto ? ':auto' : ''}]` : ''}`);
    };
    window.addEventListener('keydown', (e) => note(e, ''));
    const t0 = performance.now();
    const at = () => Math.round(performance.now() - t0);
    const input = () => document.querySelector('.desktop-content:not(.hidden) .command-input textarea') as HTMLTextAreaElement | null;
    window.addEventListener('focusin', (e) => {
      const t = e.target as HTMLElement;
      const where = t.closest('.xterm') ? 'xterm' : t.closest('.command-input') ? 'input' : `${t.tagName}.${String(t.className).split(' ')[0]}`;
      w.__keyLog.push(`{focus ${where} @${at()} input="${input()?.value ?? '-'}"}`);
    }, true);
    let last = input()?.value ?? '';
    const sample = () => {
      const v = input()?.value ?? '-';
      if (v !== last) w.__keyLog.push(`{value "${v}" @${at()}}`);
      last = v;
      if (w.__keyLog.length < 400) setTimeout(sample, 20);
    };
    sample();
    // Capture on document runs after window's capture handlers: a swallowed key shows here as '!'.
    document.addEventListener('keydown', (e) => note(e, '^'), true);
  });
}
async function keyLog(page: Page): Promise<string> {
  return page.evaluate(() => ((window as unknown as { __keyLog?: string[] }).__keyLog ?? []).join(' '));
}

let cliUnavailable: string | undefined;
test.beforeAll(() => {
  test.setTimeout(240_000);
  cliUnavailable = ensureCli();
});

// The processes these tests add are the next spec's too: the worker page is shared.
test.afterAll(async ({ localPage }) => {
  test.setTimeout(120_000);
  await leaveOneShell(localPage);
});

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
  await clearInputs(localPage);
});

test.describe('a. switching desktops', () => {
  test('lands at once on the input, and keys typed straight after Ctrl+N go to that desktop only', async ({ localPage: page }) => {
    const d1 = await activeDesktopId(page);
    await addDesktop(page);
    const d2 = await activeDesktopId(page);
    expect(d2).not.toBe(d1);
    // The input takes the keyboard a frame after its session is ready; keys typed before that are the next test's.
    await expect.poll(() => focusedWhere(page)).toBe(`input:${d2}`);

    // Switch and type in the same breath: nothing between the shortcut and the first key.
    await page.keyboard.press('Control+1');
    await page.keyboard.type('s1-sentinel');
    expect(await focusedWhere(page)).toBe(`input:${d1}`);
    await expectSentinelOnlyIn(page, d1, 's1-sentinel');

    await page.keyboard.press('Control+2');
    await page.keyboard.type('s2-sentinel');
    expect(await focusedWhere(page)).toBe(`input:${d2}`);
    await expectSentinelOnlyIn(page, d2, 's2-sentinel');
    await expectOnlyIn(page, { 's1-sentinel': d1, 's2-sentinel': d2 });
  });

  // One CLI per desktop (docs/features/cli.md): a new desktop is made at once with its console on this computer, and
  // a prompt asks only for its name. Nothing typed into the prompt can become a command; Esc keeps the default name
  // and hands the keyboard to the new console's entry.
  test('a new desktop asks for its name, then keys land in its own input only', async ({ localPage: page }) => {
    test.setTimeout(60_000);
    const d1 = await activeDesktopId(page);
    await page.keyboard.press('Control+Shift+N');
    const name = page.getByTestId('new-desktop-name');
    await expect(name).toBeFocused();
    await page.keyboard.type('release-prep');
    await page.keyboard.press('Enter');
    await expect(page.getByTestId('new-desktop-prompt')).toHaveCount(0);
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command|Run on/, { timeout: 30_000 });
    const d2 = await activeDesktopId(page);
    expect(d2).not.toBe(d1);
    await expect(tabs(page).filter({ hasText: 'release-prep' })).toHaveCount(1);
    await expect.poll(() => focusedWhere(page)).toBe(`input:${d2}`);
    await page.keyboard.type('early-sentinel');
    await expect.poll(() => textarea(page).inputValue()).toBe('early-sentinel');
    // Not run as a command, and not in the desktop the user came from.
    await expect(page.locator('.desktop-content:not(.hidden) .execution-block')).toHaveCount(0);
    await page.keyboard.press('Control+1');
    await expect.poll(() => focusedWhere(page)).toBe(`input:${d1}`);
    expect(await textarea(page).inputValue()).not.toContain('early-sentinel');
  });

  test('returns to the terminal it was in, not the input', async ({ localPage: page }) => {
    const d1 = await activeDesktopId(page);
    await addDesktop(page);
    const d2 = await activeDesktopId(page);
    await startMockTui(page);
    await expect.poll(() => focusedWhere(page)).toBe(`xterm:${d2}`);

    await tabs(page).nth(0).click();
    await expect.poll(() => focusedWhere(page)).toBe(`input:${d1}`);
    await tabs(page).nth(1).click();
    await expect.poll(() => focusedWhere(page)).toBe(`xterm:${d2}`);

    await page.keyboard.type('back-sentinel\n');
    await expect.poll(() => readXtermContent(page), { timeout: 10_000 }).toContain('STDIN:back-sentinel');
    await expectNoSentinelInInputs(page, 'back-sentinel');
    await page.keyboard.type('exit\n');
  });

  test('closing a tab lands on its neighbour\'s input, never the body', async ({ localPage: page }) => {
    await addDesktop(page);
    // A desktop with a process asks first (a native confirm, which Playwright would dismiss).
    page.once('dialog', (d) => void d.accept());
    await page.keyboard.press('Control+w');
    await expect(tabs(page)).toHaveCount(1, { timeout: 10_000 });
    const d1 = await activeDesktopId(page);
    await expect.poll(() => focusedWhere(page)).toBe(`input:${d1}`);
    await page.keyboard.type('after-close');
    await expectSentinelOnlyIn(page, d1, 'after-close');
    await expectOnlyIn(page, { 'after-close': d1 });
  });
});

test.describe('b. processes the user starts', () => {
  test('an interactive PTY takes the keyboard with what was typed ahead; on exit it comes back', async ({ localPage: page }) => {
    const d1 = await activeDesktopId(page);
    // The worker page's socket is already open: reload so the capture sees it from the start.
    const sent = captureTerminalInput(page);
    await page.reload();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
    await installKeyLog(page);
    await startMockTui(page, 'ahead-sentinel');
    await expect.poll(() => focusedWhere(page)).toBe(`xterm:${d1}`);
    // The keys typed between the submit and the terminal binding were sent to it...
    try {
      await expect.poll(sent, { timeout: 15_000 }).toContain('ahead-sentinel');
    } catch (e) {
      throw new Error(`keys: ${await keyLog(page)} SENT: ${JSON.stringify(sent())}\n${(e as Error).message}`);
    }
    // ...and the keyboard now reaches the program.
    await page.keyboard.type('live-sentinel\n');
    await expect.poll(() => readXtermContent(page), { timeout: 15_000 }).toContain('STDIN:');
    await expect.poll(() => readXtermContent(page), { timeout: 15_000 }).toContain('live-sentinel');

    // Back to the input for the next command, then to the program again: the line stays where it was typed.
    await page.keyboard.press('Control+Shift+Tab');
    await expect.poll(() => focusedWhere(page)).toBe(`input:${d1}`);
    await page.keyboard.type('next-command');
    await page.locator('.xterm').last().click();
    await expect.poll(() => focusedWhere(page)).toBe(`xterm:${d1}`);
    await expectSentinelOnlyIn(page, d1, 'next-command');
    expect(sent(), 'the line typed into the command input went to the program').not.toContain('next-command');
    await clearInputs(page);

    await page.keyboard.type('exit\n');
    await expect.poll(() => focusedWhere(page), { timeout: 15_000 }).toBe(`input:${d1}`);
    await page.keyboard.type('after-exit');
    await expectSentinelOnlyIn(page, d1, 'after-exit');
    await expectOnlyIn(page, { 'after-exit': d1, 'ahead-sentinel': null, 'live-sentinel': null });
  });

  test('a line typed after docking the program stays in the input when the program is put back', async ({ localPage: page }) => {
    test.setTimeout(90_000); // a reload, a program, the dock and back: over 30s on a slow machine
    const d1 = await activeDesktopId(page);
    const sent = captureTerminalInput(page);
    await page.reload();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
    await startMockTui(page);
    await expect.poll(() => focusedWhere(page)).toBe(`xterm:${d1}`);

    const block = await page.locator('.xterm').last().evaluate((el) => el.closest('[data-execution-id]')?.getAttribute('data-execution-id') ?? '');
    const docked = await page.evaluate(async (id) => {
      const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
        desktopStore: { dockTerminal(id: string): { ok: boolean; reason?: string } } };
      return desktopStore.dockTerminal(id);
    }, block);
    expect(docked, JSON.stringify(docked)).toMatchObject({ ok: true });
    await unfoldDock(page);
    await expect(dockCards(page)).toHaveCount(1, { timeout: 10_000 });
    // The reset between tests puts the rail away; its card needs it out.
    if (!(await dockSidebar(page).isVisible())) await statusMenu(page, 'dock');
    await expect(dockSidebar(page)).toBeVisible();

    // Its middle: beside an open dock the entry is narrow, and no hint may lie over it.
    await textarea(page).click();
    await page.keyboard.type('next-command');
    await dockCards(page).locator('.dock-restore').click();
    await expect.poll(() => focusedWhere(page), { timeout: 15_000 }).toBe(`xterm:${d1}`);
    await expectSentinelOnlyIn(page, d1, 'next-command');
    // The keyboard is in the program, and what is typed now is all it gets.
    await page.keyboard.type('exit\n');
    await expect.poll(sent, { timeout: 15_000 }).toContain('exit');
    expect(sent(), 'the line typed into the command input went to the program').not.toContain('next-command');
    await clearInputs(page);
  });

  test('a half-typed line stays in the input when a finished program is run again', async ({ localPage: page }) => {
    test.setTimeout(90_000); // a reload and the program twice
    const d1 = await activeDesktopId(page);
    const sent = captureTerminalInput(page);
    await page.reload();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
    await textarea(page).fill(`/x node "${MOCK_TUI}"`);
    await textarea(page).press('Enter');
    await expect.poll(() => focusedWhere(page), { timeout: 15_000 }).toBe(`xterm:${d1}`);
    await expect.poll(() => readXtermContent(page), { timeout: 30_000 }).toContain('TTY:');
    await page.keyboard.type('exit\n');
    await expect.poll(() => focusedWhere(page), { timeout: 15_000 }).toBe(`input:${d1}`);

    await page.keyboard.type('next-command');
    await page.locator('.desktop-content:not(.hidden) .execution-block').last().locator('[data-testid="execution-rerun"]').click();
    await expect.poll(() => focusedWhere(page), { timeout: 15_000 }).toBe(`xterm:${d1}`);
    await page.waitForTimeout(1_500); // the time a terminal has to take what was typed ahead
    await expect(textarea(page)).toHaveValue('next-command');
    await page.keyboard.type('exit\n');
    await expect.poll(() => sent().split('exit').length, { timeout: 15_000 }).toBe(3);
    expect(sent(), 'the half-typed line went to the program').not.toContain('next-command');
    await clearInputs(page);
  });

  test('a program that waited behind a running command leaves a line typed after a later command alone', async ({ localPage: page }) => {
    const sent = captureTerminalInput(page);
    await page.reload();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
    const before = await page.locator('.xterm').count();
    // The program waits behind the first command; the last one is submitted after it and typed text follows that one.
    for (const line of ['Start-Sleep -Seconds 4', `node "${MOCK_TUI}"`, 'Write-Output queued']) {
      await textarea(page).fill(line);
      await textarea(page).press('Enter');
    }
    await page.keyboard.type('next-command');
    await expect(page.locator('.xterm')).toHaveCount(before + 1, { timeout: 30_000 });
    await page.waitForTimeout(1_500); // the time a terminal has to take what was typed ahead
    expect(sent(), 'the line typed after a later command went to the program').not.toContain('next-command');
    await expect(textarea(page)).toHaveValue('next-command');
    await clearInputs(page);
  });

  for (const { key, line, waitsFor } of [
    { key: 'Enter', line: `/x node "${MOCK_TUI}"`, waitsFor: '"pty:resolveLaunch"' },
    { key: 'Control+Enter', line: `node "${MOCK_TUI}"`, waitsFor: '"pane-right"' },
  ]) test(`a program whose host answered late leaves a line typed after a later command alone (${key})`, async ({ localPage: page }) => {
    const sent = captureTerminalInput(page);
    const held: (() => void)[] = [];
    let holding = true;
    let started = 0;
    await page.routeWebSocket(/\/ws$/, (ws) => {
      const server = ws.connectToServer();
      server.onMessage((m) => {
        if (String(m).includes('"process:spawned"')) started++;
        ws.send(m);
      });
      ws.onMessage((m) => {
        if (holding && String(m).includes(waitsFor)) held.push(() => server.send(m));
        else server.send(m);
      });
    });
    await page.reload();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
    const before = await page.locator('.xterm').count();
    await textarea(page).fill(line);
    await textarea(page).press(key);
    await expect.poll(() => held.length, { timeout: 15_000 }).toBe(1);
    await textarea(page).fill('Write-Output queued');
    await textarea(page).press('Enter');
    await page.keyboard.type('next-command');
    holding = false;
    for (const send of held) send();
    await expect(page.locator('.xterm')).toHaveCount(before + 1, { timeout: 30_000 });
    // It runs although its pane, which the later command left in the background, is only a strip.
    await expect.poll(() => started, { message: 'the program did not start', timeout: 15_000 }).toBeGreaterThan(0);
    await page.waitForTimeout(1_500); // the time a terminal has to take what was typed ahead
    expect(sent(), 'the line typed after a later command went to the program').not.toContain('next-command');
    await expect(textarea(page)).toHaveValue('next-command');
    // Keys do reach the program once the user goes to it, so the check above had something to see.
    if (key === 'Control+Enter') await page.locator('.desktop-content:not(.hidden) [data-testid="layout-pane"]').last().click();
    await page.locator('.xterm').last().click();
    await page.keyboard.type('exit\n');
    await expect.poll(sent, { timeout: 15_000 }).toContain('exit');
    expect(sent()).not.toContain('next-command');
    await clearInputs(page);
  });

  // Ctrl+Enter is a submit of its own, at the keypress: neither an earlier program nor its own later start may read
  // a line typed after the last submit as typed ahead for it.
  for (const { name, first, then, waitsFor, staysOpen } of [
    { name: 'an earlier program leaves a line typed after Ctrl+Enter alone',
      first: { key: 'Enter', line: `/x node "${MOCK_TUI}"` }, then: { key: 'Control+Enter', line: `node "${MOCK_TUI}"` },
      waitsFor: ['"pty:resolveLaunch"', '"pane-right"'], staysOpen: true },
    { name: 'a Ctrl+Enter line whose host is slow to say what it runs leaves a line typed after a later command alone',
      first: { key: 'Control+Enter', line: 'git status' }, then: { key: 'Enter', line: 'Write-Output queued' },
      waitsFor: ['"sm:enhance-preview"', '(nothing)'], staysOpen: false }
  ]) test(name, async ({ localPage: page }) => {
    const sent = captureTerminalInput(page);
    const held: (() => void)[][] = [[], []];
    let holding = true;
    await page.routeWebSocket(/\/ws$/, (ws) => {
      const server = ws.connectToServer();
      server.onMessage((m) => ws.send(m));
      ws.onMessage((m) => {
        const which = holding ? waitsFor.findIndex((w) => String(m).includes(w)) : -1;
        if (which >= 0) held[which].push(() => server.send(m));
        else server.send(m);
      });
    });
    await page.reload();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
    const before = await page.locator('.xterm').count();
    await textarea(page).fill(first.line);
    await textarea(page).press(first.key);
    await expect.poll(() => held[0].length, { timeout: 15_000 }).toBeGreaterThan(0);
    await textarea(page).fill(then.line);
    await textarea(page).press(then.key);
    await page.keyboard.type('next-command');
    for (const send of held[0]) send();
    if (staysOpen) await expect(page.locator('.xterm')).toHaveCount(before + 1, { timeout: 30_000 });
    else await expect(page.locator('.desktop-content:not(.hidden) .execution-block', { hasText: /On branch|HEAD detached|not a git repository/ }))
      .not.toHaveCount(0, { timeout: 30_000 });
    await page.waitForTimeout(1_500); // the time a terminal has to take what was typed ahead
    expect(sent(), 'the line typed after a later submit went to the earlier program').not.toContain('next-command');
    await expect(textarea(page)).toHaveValue('next-command');
    await clearInputs(page);
    if (staysOpen) {
      await page.locator('.xterm').last().click();
      await page.keyboard.type('exit\n');
      await expect.poll(sent, { timeout: 15_000 }).toContain('exit');
    }
    // What is still held never ran; a fresh page forgets it.
    holding = false;
    await page.reload();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
  });

  test('the same beside another tab whose terminal is still running, after a reload', async ({ localPage: page }) => {
    const processes = (): Promise<string[]> => page.evaluate(async () => {
      const m = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
        desktopStore: { activeDesktop?: { processes: { id: string }[] } } };
      return (m.desktopStore.activeDesktop?.processes ?? []).map((p) => p.id);
    });
    const d1 = await activeDesktopId(page);
    const before = await processes();
    await startMockTui(page);
    await page.keyboard.press('Control+Shift+Tab');
    await addShellProcess(page);
    await expect.poll(async () => (await processes()).length, { timeout: 30_000 }).toBe(before.length + 1);
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    await page.reload();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
    // The other tab's terminal is back, mounted and hidden, before this one is started.
    await expect(page.locator('.desktop-content:not(.hidden) .exec-slot.parked .xterm')).toHaveCount(1, { timeout: 30_000 });

    await startMockTui(page, 'beside-sentinel');
    await expect.poll(() => focusedWhere(page)).toBe(`xterm:${d1}`);
    await page.keyboard.type('live-beside\n');
    await expect.poll(() => readXtermContent(page), { timeout: 15_000 }).toContain('live-beside');

    // The worker page goes on without the tab added here, or either terminal.
    await page.keyboard.type('exit\n');
    await page.evaluate(async (keep) => {
      const m = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: { activeDesktopId: string;
        activeDesktop: { processes: { id: string }[] }; killProcess(d: string, p: string): void; clear(): void } };
      for (const p of m.desktopStore.activeDesktop.processes) if (!keep.includes(p.id)) m.desktopStore.killProcess(m.desktopStore.activeDesktopId, p.id);
      m.desktopStore.clear();
    }, before);
    await expect.poll(async () => (await processes()).length, { timeout: 15_000 }).toBe(before.length);
  });

  test('a command that opens no terminal leaves the keyboard in the input', async ({ localPage: page }) => {
    const d1 = await activeDesktopId(page);
    await runCommand(page, 'Write-Output "plain"');
    expect(await focusedWhere(page)).toBe(`input:${d1}`);
    await page.keyboard.type('still-here');
    await expectSentinelOnlyIn(page, d1, 'still-here');
    await expectOnlyIn(page, { 'still-here': d1 });
  });

  test('a PTY the user started, then left for another desktop, does not pull them back', async ({ localPage: page }) => {
    const d1 = await activeDesktopId(page);
    await addDesktop(page);
    const d2 = await activeDesktopId(page);
    await page.keyboard.press('Control+1');
    await textarea(page).fill(`node "${MOCK_TUI}"`);
    await textarea(page).press('Enter');
    await page.keyboard.press('Control+2');
    await page.keyboard.type('elsewhere');
    // Long enough for the PTY on d1 to have bound.
    await page.waitForTimeout(3_000);
    expect(await focusedWhere(page)).toBe(`input:${d2}`);
    await expectSentinelOnlyIn(page, d2, 'elsewhere');
    await expectOnlyIn(page, { 'elsewhere': d2 });
    void d1;
  });
});

test.describe('b. over SSH', () => {
  test('keys typed before the remote PTY binds reach it; exit hands back the input', async ({ browser }) => {
    test.setTimeout(240_000);
    // beagle-test-ssh-ed25519 is the fixture's port 2226: asked where the app connects from, so a machine that
    // cannot reach it skips saying why instead of failing at the bind (#463).
    test.skip(!(await checkSshFixturePort(2226)), sshFixtureSkipReason());
    test.skip(!(await checkWorkspaceServer()), 'Workspace server not deployed in SSH fixture');
    const context = await browser.newContext();
    const page = await context.newPage();
    try {
      await waitForSession(page, `/?auto-session=${encodeURIComponent('workspace://testuser@beagle-test-ssh-ed25519')}`);
      const d = await activeDesktopId(page);
      await textarea(page).fill('/x bash');
      await textarea(page).press('Enter');
      // Typed before bash exists; the Enter after it lands (one in the input first would queue a
      // command — by design). bash keeps typeahead, so what was sent early runs.
      await page.keyboard.type('echo SSH$((40+2))');
      await expect.poll(() => focusedWhere(page), { timeout: 60_000 }).toBe(`xterm:${d}`);
      await page.keyboard.press('Enter');
      await expect.poll(() => readXtermContent(page), { timeout: 30_000 }).toContain('SSH42');
      await expectNoSentinelInInputs(page, 'SSH$((40+2))');
      await page.keyboard.type('exit\n');
      await expect.poll(() => focusedWhere(page), { timeout: 30_000 }).toBe(`input:${d}`);
    } finally {
      await context.close();
    }
  });
});

test.describe('c. nothing the user did not start takes the keyboard', () => {
  test('an agent opens an editor and a viewer while the user types', async ({ localPage: page }) => {
    test.skip(!!cliUnavailable, cliUnavailable);
    const d1 = await activeDesktopId(page);
    const file = path.join(e2eTmpdir(), `focus-spec-${Date.now()}.txt`);
    const original = 'one\ntwo\nthree\n';
    fs.writeFileSync(file, original);
    await textarea(page).click();
    const typed = 'typing-through-the-agent';
    // Sample where the keyboard is while the keys go in: it may be the input, or the root of the
    // layer that covered it (which takes no text) — never the body, never the editor's text.
    const seen = new Set<string>();
    let typing = true;
    const sampler = (async () => {
      while (typing) {
        seen.add(await page.evaluate(() => {
          const a = document.activeElement as HTMLElement | null;
          if (!a || a === document.body) return 'body';
          if (a.closest('.cm-editor')) return 'editor-text';
          if (a.closest('.command-input')) return 'input';
          if (a.classList.contains('overlay-layer')) return 'layer-root';
          return `other:${a.tagName.toLowerCase()}.${String(a.className).split(' ')[0]}`;
        }));
        await page.waitForTimeout(25);
      }
    })();
    await Promise.all([
      page.keyboard.type(typed, { delay: 60 }),
      (async () => {
        await ctlAsync('editor', 'open', file, '--line', '2');
        await ctlAsync('viewer', 'open', file);
      })(),
    ]);
    typing = false;
    await sampler;
    await expect(page.locator('.desktop-content:not(.hidden) .viewer-layer')).toBeVisible({ timeout: 10_000 });
    expect([...seen].filter((w) => w !== 'input' && w !== 'layer-root'), `focus went to: ${[...seen].join(', ')}`).toEqual([]);
    // Nothing typed reached the file, in the editor's buffer or on disk.
    const buffer = await page.locator('.desktop-content:not(.hidden) .file-editor .cm-content').innerText().catch(() => '');
    expect(buffer).not.toContain('typing');
    expect(fs.readFileSync(file, 'utf8')).toBe(original);
    // The layers close back to the input, which holds what was typed before they covered it.
    await page.keyboard.press('Escape');
    await expect(page.locator('.desktop-content:not(.hidden) .viewer-layer')).toHaveCount(0, { timeout: 5_000 });
    await ctlAsync('editor', 'close', file).catch(() => undefined);
    await expect(page.locator('.desktop-content:not(.hidden) .editor-layer')).toHaveCount(0, { timeout: 5_000 });
    await expect.poll(() => focusedWhere(page)).toBe(`input:${d1}`);
    const kept = await textarea(page).inputValue();
    expect(typed.startsWith(kept), `the input holds "${kept}", not a prefix of what was typed`).toBe(true);
  });

  test('an agent splits the window while the user types', async ({ localPage: page }) => {
    test.skip(!!cliUnavailable, cliUnavailable);
    const d1 = await activeDesktopId(page);
    await addShellProcess(page);
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    await textarea(page).click();
    const typed = 'typing-through-the-split';
    const ids: string[] = await page.evaluate(async () => {
      const m = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
        desktopStore: { activeDesktop?: { processes: { id: string }[] } };
      };
      return (m.desktopStore.activeDesktop?.processes ?? []).map((p) => p.id);
    });
    await Promise.all([page.keyboard.type(typed, { delay: 60 }), ctlAsync('term', 'split', ids[0])]);
    await expect(page.locator('.desktop-content:not(.hidden) [data-testid="pane-split"]')).toBeVisible({ timeout: 10_000 });
    expect(await focusedWhere(page)).toMatch(new RegExp(`^input:${d1}$`));
    await expect.poll(() => textarea(page).inputValue()).toBe(typed);
    await ctlAsync('term', 'split', '--off');
  });
});

test.describe('d. overlays the user opens', () => {
  test('a viewer takes focus on open, and Esc returns it to the input it came from', async ({ localPage: page }) => {
    const d1 = await activeDesktopId(page);
    const file = path.join(e2eTmpdir(), `focus-view-${Date.now()}.txt`).replace(/\\/g, '/');
    fs.writeFileSync(file, 'viewer body\n');
    await textarea(page).fill(`/view ${file}`);
    await textarea(page).press('Enter');
    await expect(page.locator('.desktop-content:not(.hidden) .viewer-overlay')).toBeVisible({ timeout: 15_000 });
    await expect.poll(() => focusedWhere(page)).toBe(`overlay:${d1}`);
    await page.keyboard.press('Escape');
    await expect(page.locator('.desktop-content:not(.hidden) .viewer-overlay')).toHaveCount(0, { timeout: 5_000 });
    await expect.poll(() => focusedWhere(page)).toBe(`input:${d1}`);
    await page.keyboard.type('after-viewer');
    await expectSentinelOnlyIn(page, d1, 'after-viewer');
    await expectOnlyIn(page, { 'after-viewer': d1 });
  });
});

test.describe('f/g. reload and window refocus', () => {
  test('a reload lands once on the active desktop\'s input and stays there', async ({ localPage: page }) => {
    await page.reload();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
    await page.evaluate(() => {
      (window as unknown as { __focusMoves: string[] }).__focusMoves = [];
      window.addEventListener('focusin', (e) => {
        const t = e.target as HTMLElement;
        (window as unknown as { __focusMoves: string[] }).__focusMoves.push(`${t.tagName}.${String(t.className).split(' ')[0]}`);
      }, true);
    });
    const d = await activeDesktopId(page);
    await expect.poll(() => focusedWhere(page), { timeout: 10_000 }).toBe(`input:${d}`);
    // Settled: nothing moves it in the next seconds of restore traffic.
    await page.waitForTimeout(3_000);
    const moves = await page.evaluate(() => (window as unknown as { __focusMoves: string[] }).__focusMoves);
    expect(moves.filter((m) => !m.startsWith('TEXTAREA')), `focus moved during restore: ${moves.join(', ')}`).toEqual([]);
    expect(await focusedWhere(page)).toBe(`input:${d}`);
  });

  test('regaining window focus returns to the remembered element', async ({ localPage: page }) => {
    const d = await activeDesktopId(page);
    await textarea(page).click();
    await page.evaluate(() => {
      (document.activeElement as HTMLElement | null)?.blur();
      window.dispatchEvent(new FocusEvent('blur'));
      window.dispatchEvent(new FocusEvent('focus'));
    });
    await expect.poll(() => focusedWhere(page)).toBe(`input:${d}`);
    await page.keyboard.type('refocus');
    await expectSentinelOnlyIn(page, d, 'refocus');
    await expectOnlyIn(page, { 'refocus': d });
  });
});
