// e2e: linux and windows: sets up its programs another way there
/**
 * The start page (docs/features/start-page.md): what a desktop shows while nothing has been run in it. The list comes from the
 * session server, which here reads a folder this spec writes (BEAGLE_E2E_START_FOLDER, StartE2e) and never the box: a
 * registry, an SSH config, a PATH folder, and how long each source takes.
 *
 * Pictures of the page at three widths, light and dark, go to `test-results/start-page/`.
 */
import type { Page } from '@playwright/test';
import { chmodSync, mkdirSync, rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { test, expect } from '../fixtures/shared';
import { ensureOwnedPrivateDir, startPageFolder } from '../fixtures/temp';
import { shoot } from '../fixtures/pictures';
import { buildBctl } from '../fixtures/bctl';
import { addDesktop, isWindows, resetAppState, textarea } from '../fixtures';

test.describe.configure({ mode: 'serial' });

const active = '.desktop-content:not(.hidden)';
const FOLDER = startPageFolder();
const LXSS = 'HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Lxss';

const startPage = (page: Page) => page.locator(`${active} [data-testid="start-page"]`);
const rows = (page: Page) => startPage(page).locator('.start-entry');
const rowNames = (page: Page) => startPage(page).locator('.start-entry .name').allTextContents();
const note = (page: Page, source: string) => startPage(page).locator(`[data-testid="start-note"][data-source="${source}"]`);

/**
 * The computer the session server sees: a distro and Docker's, two hosts, PowerShell and two agents. The distro has a name no
 * real machine has: the connections box of a new desktop reads the machine's own list, and that must not look like a find.
 */
function computer(answers: Record<string, number | 'fail'> = {}, registry: object | null = {
  [`${LXSS}\\{1}`]: { DistributionName: 'Found-by-the-test', State: '1' },
  [`${LXSS}\\{2}`]: { DistributionName: 'docker-desktop', State: '1' },
  [LXSS]: { DefaultDistribution: '{1}' },
}): void {
  rmSync(FOLDER, { recursive: true, force: true });
  const bin = join(ensureOwnedPrivateDir(FOLDER), 'path');
  mkdirSync(bin);
  for (const name of ['pwsh', 'claude', 'codex']) {
    const file = join(bin, isWindows ? `${name}.exe` : name);
    writeFileSync(file, 'never run');
    if (!isWindows) chmodSync(file, 0o755);
  }
  writeFileSync(join(bin, 'pwsh.dll'), '7.5.4');
  writeFileSync(join(FOLDER, 'ssh_config'), 'Host web\n  HostName 192.0.2.10\nHost build\n  HostName 192.0.2.20\n');
  if (registry) writeFileSync(join(FOLDER, 'registry.json'), JSON.stringify(registry));
  answering(answers);
}

function answering(answers: Record<string, number | 'fail'>): void {
  writeFileSync(join(FOLDER, 'answers.json'), JSON.stringify(answers));
}

type Recorded = { __beagleBackendSocket?: WebSocket; __startFrames?: string[]; __startStop?: () => void };

/** Everything the window and the app say to each other from here on, until the frames are taken. */
async function recordFrames(page: Page): Promise<() => Promise<{ type: string; text: string }[]>> {
  await page.evaluate(() => {
    const w = window as unknown as Recorded;
    const socket = w.__beagleBackendSocket;
    if (!socket) throw new Error('backend socket seam missing');
    const frames: string[] = (w.__startFrames = []);
    const send = socket.send;
    socket.send = (data) => { frames.push(String(data)); send.call(socket, data); };
    const heard = (e: MessageEvent) => frames.push(String(e.data));
    socket.addEventListener('message', heard);
    w.__startStop = () => { socket.send = send; socket.removeEventListener('message', heard); };
  });
  return async () => (await page.evaluate(() => {
    const w = window as unknown as Recorded;
    w.__startStop?.();
    return w.__startFrames ?? [];
  })).map((text) => ({ type: (JSON.parse(text) as { type: string }).type, text }));
}

/** Presses Tab, as a person would, until every control in `scope` that Tab can stop at had the focus; says which never did. */
async function neverReachedByTab(page: Page, scope: string): Promise<string[]> {
  const names = await page.evaluate((scope) => {
    const controls = [...document.querySelectorAll<HTMLElement>(scope)]
      .flatMap((root) => [...root.querySelectorAll<HTMLElement>('button, input, textarea, a[href], [tabindex]')])
      .filter((e) => e.tabIndex >= 0 && !(e as HTMLButtonElement).disabled && e.checkVisibility({ visibilityProperty: true }));
    controls.forEach((e, i) => e.setAttribute('data-tab-walk', String(i)));
    return controls.map((e) => e.getAttribute('aria-label') ?? (e.textContent?.trim() || e.className));
  }, scope);
  expect(names.length).toBeGreaterThan(1);
  const reached = new Set<number>();
  for (let i = 0; i < 200 && reached.size < names.length; i++) {
    await page.keyboard.press('Tab');
    const at = await page.evaluate(() => document.activeElement?.getAttribute('data-tab-walk') ?? null);
    if (at !== null) reached.add(Number(at));
  }
  await page.evaluate(() => document.querySelectorAll('[data-tab-walk]').forEach((e) => e.removeAttribute('data-tab-walk')));
  return names.filter((_, i) => !reached.has(i));
}

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test.afterAll(() => rmSync(FOLDER, { recursive: true, force: true }));

test('lists what was found, in order, and connects to none of it', async ({ localPage: page }) => {
  computer();
  const frames = await recordFrames(page);
  await addDesktop(page);
  await expect(startPage(page).getByRole('heading', { name: 'Your terminal is ready', exact: true })).toBeVisible();
  await expect(startPage(page)).toContainText('Type a command, or start with something found on this computer.');
  await expect.poll(() => rowNames(page)).toEqual(['PowerShell', 'Found-by-the-test', 'web', 'build', 'Claude Code', 'Codex']);
  await expect(rows(page).nth(0)).toContainText('7.5.4');
  await expect(rows(page).nth(2)).toContainText('SSH · 192.0.2.10');
  await expect(startPage(page).getByTestId('start-note')).toHaveCount(0);

  // The page sits on the command bar, and nothing was started or run.
  const page1 = (await startPage(page).boundingBox())!;
  const bar = (await textarea(page).boundingBox())!;
  expect(page1.y).toBeLessThan(bar.y);
  await expect(textarea(page)).toBeFocused();
  await expect(page.locator(`${active} .execution-block`)).toHaveCount(0);
  await expect(page.locator(`${active} [data-testid="process-tab"]`)).toHaveCount(0);

  // Nor asked for: over the whole look no message but its own names a computer that was found, and none starts a program.
  const said = await frames();
  expect(said.map((f) => f.type)).toContain('start:found:result');
  const about = /(workspace|ssh):\/\/(web|build)|wsl:\/\/Found-by-the-test|192\.0\.2\.[12]0/;
  expect(said.filter((f) => f.type !== 'start:found:result' && about.test(f.text)).map((f) => f.type)).toEqual([]);
  expect(said.filter((f) => /^(process:spawn|pty:create|acp:create|copilot:create)/.test(f.type)).map((f) => f.type)).toEqual([]);
});

test('a slow source holds nothing up: the others are listed, and it joins at the end', async ({ localPage: page }) => {
  computer({ wsl: 3000 });
  await addDesktop(page);
  await expect(note(page, 'wsl')).toHaveText('Checking WSL...');
  await expect.poll(() => rowNames(page)).toEqual(['PowerShell', 'web', 'build', 'Claude Code', 'Codex']);
  await expect.poll(() => rowNames(page), { timeout: 10_000 }).toEqual(['PowerShell', 'web', 'build', 'Claude Code', 'Codex', 'Found-by-the-test']);
  await expect(note(page, 'wsl')).toHaveCount(0);
});

test('a source that never answers says so and can be tried again; a failing one is not "nothing found"', async ({ localPage: page }) => {
  computer({ wsl: 9000, ssh: 'fail' });
  await addDesktop(page);
  await expect(note(page, 'ssh')).toContainText('Could not check SSH hosts.');
  await expect(note(page, 'wsl')).toContainText('Checking WSL took too long.', { timeout: 10_000 });
  await expect.poll(() => rowNames(page)).toEqual(['PowerShell', 'Claude Code', 'Codex']);
  await shoot(page, 'sources-not-read');

  answering({});
  await note(page, 'ssh').getByRole('button', { name: 'Retry' }).click();
  await expect.poll(() => rowNames(page)).toEqual(['PowerShell', 'Claude Code', 'Codex', 'web', 'build']);
  await expect(textarea(page)).toBeFocused();
  await note(page, 'wsl').getByRole('button', { name: 'Retry' }).click();
  await expect.poll(() => rowNames(page), { timeout: 15_000 }).toEqual(['PowerShell', 'Claude Code', 'Codex', 'web', 'build', 'Found-by-the-test']);
});

test('says when there is no WSL distro and when there are no agents', async ({ localPage: page }) => {
  computer({}, null);
  for (const name of ['claude', 'codex']) rmSync(join(FOLDER, 'path', isWindows ? `${name}.exe` : name));
  await addDesktop(page);
  await expect(note(page, 'wsl')).toHaveText('No WSL distro is installed. You can use Windows folders now, and distros appear here once you install them.');
  await expect(note(page, 'agents')).toHaveText('No coding agents found. BeagleTerm works with claude, codex, gemini, and others once you install them. It does not install any itself.');
});

test('works from the keyboard alone, and starts the row it is on', async ({ localPage: page }) => {
  computer();
  await addDesktop(page);
  await expect(rows(page)).toHaveCount(6);
  await expect(textarea(page)).toBeFocused();
  await page.keyboard.press('Tab');
  await expect(rows(page).nth(0)).toBeFocused();
  await shoot(page, 'tab-start-page');
  await page.keyboard.press('ArrowDown');
  await expect(rows(page).nth(1)).toBeFocused();
  await page.keyboard.press('Escape');
  await expect(textarea(page)).toBeFocused();
  await page.keyboard.press('Tab');
  await page.keyboard.press('5');
  await expect(rows(page).nth(4)).toBeFocused();
  await page.keyboard.press('Enter');
  // The line a person would type, run as one: the agent (the fixtures' stand-in) is up.
  await expect(page.locator(`${active} .execution-block`).first()).toContainText('Mock Claude', { timeout: 15_000 });
  await expect(startPage(page)).toHaveCount(0);
});

test('Tab alone reaches every control of the page and of the bar, with the page and without it', async ({ localPage: page }, testInfo) => {
  computer({ wsl: 'fail' });
  await addDesktop(page);
  await expect(note(page, 'wsl').getByRole('button', { name: 'Retry' })).toBeVisible();
  await expect(rows(page)).toHaveCount(5);
  await expect(textarea(page)).toBeFocused();
  expect(await neverReachedByTab(page, `${active} [data-testid="start-page"], ${active} .command-input`)).toEqual([]);

  // The ordinary bar, once something has been run and the page is gone.
  await textarea(page).click();
  await page.keyboard.type('Write-Output walked');
  await page.keyboard.press('Enter');
  await expect(page.locator(`${active} .execution-block`).first()).toContainText('walked', { timeout: 15_000 });
  await expect(startPage(page)).toHaveCount(0);
  await expect(textarea(page)).toBeFocused();
  // One Tab from the empty bar goes to the next control, and Shift+Tab back.
  await page.keyboard.press('Tab');
  await expect(textarea(page)).not.toBeFocused();
  const next = await page.evaluate(() => {
    const e = document.activeElement as HTMLElement;
    return `${e.tagName.toLowerCase()} "${e.getAttribute('aria-label') ?? e.textContent?.trim()}" (${e.className}; ${e.dataset.testid ?? 'no test id'})`;
  });
  testInfo.annotations.push({ type: 'tab from an empty bar', description: next });
  console.log(`##== tab from an empty bar goes to: ${next}`);
  await shoot(page, 'tab-ordinary-desktop');
  await page.keyboard.press('Shift+Tab');
  await expect(textarea(page)).toBeFocused();
  expect(await neverReachedByTab(page, `${active} .command-input`)).toEqual([]);
});

test('a command typed at once runs, while the list is still being read', async ({ localPage: page }) => {
  computer({ wsl: 4000, ssh: 4000, agents: 4000, powershell: 4000 });
  await addDesktop(page);
  await page.keyboard.type('Write-Output typed-at-once');
  await expect(textarea(page)).toHaveValue('Write-Output typed-at-once');
  await expect(note(page, 'wsl')).toHaveText('Checking WSL...');
  await page.keyboard.press('Enter');
  await expect(page.locator(`${active} .execution-block`).first()).toContainText('typed-at-once', { timeout: 15_000 });
  await expect(startPage(page)).toHaveCount(0);
});

test('a desktop whose last terminal ended has the page over a bar that opens the connections', async ({ localPage: page }) => {
  computer();
  await addDesktop(page);
  await expect(rows(page)).toHaveCount(6);
  await page.evaluate(async () => {
    const { desktopStore: s } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
      desktopStore: { desktops: { id: string; processes: { id: string }[] }[]; killProcess(d: string, p: string): void };
    };
    // Every desktop's: the page may not need a session somewhere else to look at this computer.
    for (const d of [...s.desktops]) for (const p of [...d.processes]) s.killProcess(d.id, p.id);
  });
  const bar = page.locator(`${active} .autocomplete-input`);
  await expect(bar).toBeVisible({ timeout: 10_000 });
  await expect(bar).toBeFocused();
  await expect(startPage(page).getByRole('heading', { name: 'Start a terminal', exact: true })).toBeVisible();
  await expect(rows(page)).toHaveCount(6);
  await expect(page.locator(`${active} .autocomplete-item`)).toHaveCount(0);
  await bar.press('ArrowDown');
  await expect(page.locator(`${active} .autocomplete-item`).first()).toBeVisible({ timeout: 10_000 });
  await bar.press('Escape');
  await expect(page.locator(`${active} .autocomplete-item`)).toHaveCount(0);
  await shoot(page, 'no-terminal');
  await expect(bar).toBeFocused();
  expect(await neverReachedByTab(page, `${active} .empty-desktop`)).toEqual([]);
  await bar.fill('Write-Output from-the-bar');
  await bar.press('Enter');
  await expect(page.locator(`${active} .execution-block`).first()).toContainText('from-the-bar', { timeout: 30_000 });
});

test('fits 390, 820 and 1440 pixels, light and dark', async ({ localPage: page }) => {
  computer();
  const size = page.viewportSize();
  try {
    await addDesktop(page);
    await expect(rows(page)).toHaveCount(6);
    for (const width of [390, 820, 1440]) {
      await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
      for (const colorScheme of ['light', 'dark'] as const) {
        await page.emulateMedia({ colorScheme });
        // The side column slides to its new width.
        let last = -1;
        await expect.poll(async () => {
          const before = last;
          last = (await startPage(page).boundingBox())!.width;
          return last === before;
        }, { intervals: [250] }).toBe(true);
        await shoot(page, `${width}-${colorScheme}`);
        const over = await startPage(page).evaluate((el) => el.scrollWidth - el.clientWidth);
        expect(over, `the page is wider than its place at ${width}px`).toBeLessThanOrEqual(0);
        await expect(textarea(page)).toBeInViewport();
      }
    }
  } finally {
    await page.emulateMedia({ colorScheme: null });
    if (size) await page.setViewportSize(size);
  }
});

/**
 * "Start an agent" (docs/features/ui-actions.md, Bundled actions) from the palette: `bctl agent-here start` asks the same
 * session server what is installed. The bundled entry needs a bctl beside the daemon, which only a Windows Debug build puts
 * there, so a terminal registers the same command as an action of its own.
 */
test('"Start an agent" lists the agents that are installed and asks again for a folder that is not there', async ({ localPage: page }) => {
  test.setTimeout(180_000);
  computer();
  const bctl = buildBctl();
  const size = page.viewportSize();
  await addDesktop(page);
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  const script = Buffer.from(`& '${bctl}' action register start-here --title 'Start one from here' --target palette -- '${bctl}' agent-here start; "registered=$LASTEXITCODE"`, 'utf16le').toString('base64');
  await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${script}`);
  await textarea(page).press('Enter');
  await expect(page.locator(`${active} .inline-pty .xterm`).last()).toContainText('registered=0', { timeout: 60_000 });

  // Inside a terminal the keys are its program's: Go to is opened from a bar.
  await addDesktop(page);
  await textarea(page).focus();
  await page.keyboard.press('Control+Alt+G');
  const goto = page.getByRole('dialog', { name: 'Go to terminal' });
  await goto.getByRole('textbox', { name: 'Search terminals' }).fill('Start one from here');
  await goto.locator('.row.hit', { hasText: 'Start one from here' }).click();

  const panel = page.getByTestId('notice-column');
  const form = panel.getByRole('region', { name: 'Start an agent' });
  const folder = form.getByRole('textbox', { name: 'Folder' });
  await expect(folder).toHaveValue(/./, { timeout: 30_000 });
  const listed = form.getByRole('listitem');
  await expect(listed).toHaveCount(2);
  await expect(listed.nth(0)).toContainText('Claude Code');
  await expect(listed.nth(1)).toContainText('Codex');
  await expect(form.getByRole('combobox', { name: 'Agent' }).locator('option')).toHaveText(['claude', 'codex']);
  try {
    for (const width of [390, 1440]) {
      await page.setViewportSize({ width, height: 900 });
      await shoot(page, `start-an-agent-${width}`);
    }
  } finally { if (size) await page.setViewportSize(size); }

  await folder.fill('/not/a/folder');
  await form.getByRole('textbox', { name: /First prompt/ }).fill('tidy up');
  await panel.getByRole('button', { name: 'Start', exact: true }).click();
  await expect(form).toContainText('/not/a/folder is not a folder on this computer.', { timeout: 15_000 });
  await expect(form.getByRole('textbox', { name: /First prompt/ })).toHaveValue('tidy up');
  await shoot(page, 'start-an-agent-again');
  await panel.getByRole('button', { name: 'Cancel', exact: true }).click();
  await expect(form).toHaveCount(0);
  // Its answered notice stays until somebody dismisses it, and would take half the window from the next spec.
  await panel.getByRole('button', { name: 'Dismiss', exact: true }).click();
  await expect(panel).toHaveCount(0);
});
