// e2e: windows: drives WSL
import { test, expect, type Browser, type BrowserContext, type Locator, type Page } from '@playwright/test';
import {
  answerShutdown,
  addDesktop,
  closeAllSessions,
  resetAppState,
  showTasks,
  desktopSidebar,
  getDefaultWslDistro,
  checkWslSessionServer,
  checkWslFixture,
  runCommand,
  tabs,
  textarea,
  unfoldActiveDesktop, statusMenu, hostLabelPattern } from '../fixtures';
import { seedGitRepository } from '../fixtures/git-capability';
import { installBackendSocketSeam, persistedLayout, waitForLayoutPersisted, type PersistedDesktop } from '../fixtures/layout-signals';

/**
 * A task reads ITS OWN host (tasks.svelte.ts, "Which host a restored task reads").
 *
 * One desktop's console holds this computer and a WSL machine, each with a `/task` whose worker commits a
 * different number of files (local 1, WSL 3). Restore used to bind every task on a desktop to the
 * desktop's first process to connect, so after a reload in which the hosts connected in the
 * "wrong" order, the WSL task's Diff ran `git diff` against the LOCAL daemon — and a path that does
 * not exist there. The assertions are through TaskPanel's own Diff (`git:changesSinceBase`, run in the
 * task worktree on the task's host) and its Open worker link (found by the worker's daemon process,
 * since the block id is re-minted per page).
 *
 *  1. reload with the WSL process connecting FIRST (the local `sm:connect` frames are held in the
 *     page until WSL has answered): each Diff reports its own count, each Open worker reaches its
 *     own worker;
 *  2. detach the desktop and reattach it: the same;
 *  3. reload with the WSL connect never sent: the WSL task says which host to connect and sends no
 *     git request for its worktree, while the local one still works;
 *  4. end the WSL machine's shell, add the machine again, reload: the task is adopted by it.
 */
test.describe.configure({ mode: 'serial' });

const active = '.desktop-content:not(.hidden) ';
const cards = (page: Page) => page.locator('aside.dock-sidebar [data-testid="task-card"]');
// The taskbar is the active desktop's, rendered outside `.desktop-content`.
const processTabs = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');

type HoldMode = 'off' | 'reverse' | 'drop-wsl';

/**
 * Sits under the app's WebSocket on every document: records each `git:*` frame the page sends,
 * and per `sessionStorage['e2e-task-hold']` either holds the local process's `sm:connect` until
 * the WSL process's reply has arrived (`reverse`), or never sends the WSL one (`drop-wsl`). The
 * process ids come from `sessionStorage['e2e-task-pids']`. The order the two replies arrived in is
 * written to `window.__e2eConnectOrder`.
 */
async function installConnectGate(context: BrowserContext): Promise<void> {
  await context.addInitScript(() => {
    const w = window as unknown as { __e2eConnectOrder: string[]; __e2eGitFrames: string[] };
    w.__e2eConnectOrder = [];
    w.__e2eGitFrames = [];
    const mode = sessionStorage.getItem('e2e-task-hold') ?? 'off';
    const pids = JSON.parse(sessionStorage.getItem('e2e-task-pids') ?? '{}') as { local?: string; wsl?: string };
    const correlations = new Map<string, 'local' | 'wsl'>();
    let wslAnswered = false;
    const held: Array<() => void> = [];
    const release = () => { wslAnswered = true; held.splice(0).forEach((f) => f()); };
    // Never a deadlock: a WSL connect that cannot land must not hide the local one forever.
    if (mode === 'reverse') setTimeout(release, 150_000);

    const nativeSend = WebSocket.prototype.send;
    WebSocket.prototype.send = function (this: WebSocket, data: Parameters<WebSocket['send']>[0]) {
      if (typeof data === 'string' && data.startsWith('{')) {
        try {
          const msg = JSON.parse(data) as { type?: string; payload?: { sessionKey?: string; correlationId?: string } };
          if (msg.type?.startsWith('git:')) w.__e2eGitFrames.push(data);
          if (msg.type === 'sm:connect' && msg.payload) {
            const who = msg.payload.sessionKey === pids.wsl ? 'wsl' : msg.payload.sessionKey === pids.local ? 'local' : null;
            if (who && msg.payload.correlationId) correlations.set(msg.payload.correlationId, who);
            if (who === 'wsl' && mode === 'drop-wsl') return;
            if (who === 'local' && mode === 'reverse' && !wslAnswered) {
              held.push(() => nativeSend.call(this, data));
              return;
            }
          }
        } catch { /* not a Beagle frame */ }
      }
      return nativeSend.call(this, data);
    };

    const NativeWebSocket = window.WebSocket;
    class Recording extends NativeWebSocket {
      constructor(url: string | URL, protocols?: string | string[]) {
        super(url, protocols);
        this.addEventListener('message', (event) => {
          try {
            const msg = JSON.parse(String(event.data)) as { type?: string; payload?: { correlationId?: string } };
            if (msg.type !== 'sm:connected' || !msg.payload?.correlationId) return;
            const who = correlations.get(msg.payload.correlationId);
            if (!who) return;
            w.__e2eConnectOrder.push(who);
            if (who === 'wsl') release();
          } catch { /* Vite traffic */ }
        });
      }
    }
    window.WebSocket = Recording;
  });
}

async function setHold(page: Page, mode: HoldMode, pids: { local: string; wsl: string }): Promise<void> {
  await page.evaluate(({ mode, pids }) => {
    sessionStorage.setItem('e2e-task-hold', mode);
    sessionStorage.setItem('e2e-task-pids', JSON.stringify(pids));
  }, { mode, pids });
}

/** The desktop under test, as the backend holds it. */
async function ourDesktop(page: Page, desktopId: string): Promise<PersistedDesktop> {
  const d = (await persistedLayout(page)).find((x) => x.id === desktopId);
  if (!d) throw new Error(`desktop ${desktopId} is not in the persisted layout`);
  return d;
}

type WireProcess = PersistedDesktop['processes'][number] & { sourceKind?: string | null; sourceUri?: string | null };

function processIds(d: PersistedDesktop): { local: string; wsl: string } {
  const ps = d.processes as WireProcess[];
  const wsl = ps.filter((p) => p.sourceKind === 'wsl');
  const local = ps.filter((p) => p.type === 'powershell' && p.sourceKind !== 'wsl');
  if (local.length !== 1 || wsl.length !== 1) throw new Error(`expected one local and one WSL process: ${JSON.stringify(ps)}`);
  return { local: local[0].id, wsl: wsl[0].id };
}

function tasksOf(d: PersistedDesktop) {
  return (d.attachments ?? []).filter((a) => a.kind === 'task');
}

/** Adds the machine at `uri` to the active desktop's console (the status bar's New session popup) and targets it. */
async function addMachine(page: Page, uri: string, hostLabel: string): Promise<void> {
  await statusMenu(page, 'new');
  const input = page.locator('.autocomplete-input');
  await expect(input).toBeVisible({ timeout: 5_000 });
  await input.fill(hostLabel);
  // Click the listed connection: Enter before `connections:list` has answered runs the filter text
  // as a shell command instead of opening anything.
  const entry = page.locator('.autocomplete-item').filter({ hasText: uri }).first();
  await expect(entry, `${uri} is not among the listed connections`).toBeVisible({ timeout: 30_000 });
  await entry.click();
  await expect(page.locator(active).getByTestId('console-target')).toContainText(hostLabelPattern(hostLabel), { timeout: 150_000 });
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 150_000 });
}

/** A worker that commits `files` new files in its worktree, prints a marker, and stays alive. */
function taskLine(title: string, files: number, marker: string): string {
  const writes = Array.from({ length: files }, (_, i) => `Set-Content w${i}.txt x`).join('; ');
  // The marker is assembled at run time so the block's own command line cannot satisfy the wait.
  const [a, b] = [marker.slice(0, 4), marker.slice(4)];
  return `/task ${title} -- pwsh -NoProfile -Command "${writes}; git add -A; git commit -q -m work; Write-Output ('${a}' + '${b}'); Start-Sleep 1800"`;
}

/** The worker block for `marker` on the active desktop, foregrounded or parked. */
function workerBlock(page: Page, marker: string): Locator {
  return page.locator(`${active}[data-execution-id]`).filter({ has: page.locator('.xterm', { hasText: marker }) });
}

function card(page: Page, host: string): Locator {
  return cards(page).and(page.locator(`[data-task-host="${host}"]`));
}

async function expectDiff(page: Page, host: string, files: number): Promise<void> {
  // A task does not bring a put-away dock back (dock.svelte.ts); open it as a user would.
  await showTasks(page);
  const c = card(page, host);
  const diff = c.getByRole('button', { name: 'Diff' });
  await expect(diff, `the ${host} task never bound to its host`).toBeEnabled({ timeout: 150_000 });
  await diff.click();
  await expect(c.getByTestId('task-note')).toHaveText(new RegExp(`^${files} file\\(s\\) differ from `), { timeout: 30_000 });
}

/** Open worker lands on the block whose terminal shows `marker`, and only that one. */
async function expectOpenWorker(page: Page, host: string, marker: string): Promise<void> {
  const open = card(page, host).getByRole('button', { name: 'Open worker' });
  await expect(open, `the ${host} worker was not found again by its daemon process`).toBeVisible({ timeout: 60_000 });
  await open.click();
  await expect.poll(
    () => page.evaluate(() => (document.activeElement?.closest('[data-execution-id]') as HTMLElement | null)?.innerText ?? ''),
    { timeout: 15_000, message: `Open worker for ${host} did not focus its worker` }
  ).toContain(marker);
}

test.describe('task binding across hosts', () => {
  let context: BrowserContext;
  let page: Page;
  let distro = '';
  let wslDown = false;
  let desktopId = '';
  let pids = { local: '', wsl: '' };
  const LOCAL_MARK = `TASKMARK-local-${Date.now()}`;
  const WSL_MARK = `TASKMARK-wsl-${Date.now()}`;

  test.beforeAll(async ({ browser }: { browser: Browser }) => {
    distro = (await getDefaultWslDistro()) ?? '';
    // A registered distro that does not answer (the WSL service timing out, as it does for a session with
    // no desktop) is an absent fixture: skip, saying so, rather than fail on a connect that cannot land.
    if (distro && !(await checkWslFixture())) {
      wslDown = true;
      return;
    }
    if (!distro || !(await checkWslSessionServer())) return;
    test.setTimeout(420_000);

    context = await browser.newContext();
    page = await context.newPage();
    page.on('dialog', (d) => d.accept().catch(() => {}));
    await installBackendSocketSeam(page);
    await installConnectGate(context);

    await closeAllSessions();
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    // Desktops other specs left behind are shut down, so the one made here has a name of its own.
    await resetAppState(page);
    await addDesktop(page);
    desktopId = (await persistedLayout(page)).find((d) => d.isActive)?.id ?? '';
    expect(desktopId).not.toBe('');

    // Local first: it is first on the desktop, which is what the old fallback bound everything to.
    await seedGitRepository(page, 'local');
    await textarea(page).fill(taskLine('Local work', 1, LOCAL_MARK));
    await textarea(page).press('Enter');
    await expect(workerBlock(page, LOCAL_MARK)).toHaveCount(1, { timeout: 60_000 });

    await addMachine(page, `wsl://${distro}`, distro);
    await seedGitRepository(page, 'wsl');
    await textarea(page).fill(taskLine('WSL work', 3, WSL_MARK));
    await textarea(page).press('Enter');
    await expect(workerBlock(page, WSL_MARK)).toHaveCount(1, { timeout: 90_000 });

    // Both tasks persisted with their owner, host and worker key before anything reloads.
    const d = await waitForLayoutPersisted(page, (ds) => {
      const ours = ds.find((x) => x.id === desktopId);
      const ts = ours ? tasksOf(ours) : [];
      return ts.length === 2 && ts.every((t) => t.ownerProcessId && t.payload?.hostKey && t.payload?.workerKey);
    }, 60_000).then((ds) => ds.find((x) => x.id === desktopId)!);
    pids = processIds(d);
    const byHost = Object.fromEntries(tasksOf(d).map((t) => [String(t.payload!.hostKey), t]));
    expect(byHost['local']?.ownerProcessId).toBe(pids.local);
    expect(byHost[distro]?.ownerProcessId).toBe(pids.wsl);
  });

  test.beforeEach(() => {
    test.skip(!distro, 'WSL is not available on this machine');
    test.skip(wslDown, `WSL distro ${distro} does not answer (wsl -d ${distro} which pwsh failed)`);
    test.skip(!pids.wsl, `no WSL session server payload to deploy to ${distro}`);
    test.setTimeout(360_000);
  });

  test.afterAll(async () => {
    if (!page) return;
    try {
      await setHold(page, 'off', pids);
      await page.goto('/');
      await activate(page, desktopId);
      // Finish both tasks (removes their worktrees), then shut the desktop down.
      for (const host of ['local', distro]) {
        const c = card(page, host);
        if (!(await c.count())) continue;
        await expect(c.getByRole('button', { name: 'Finish' })).toBeEnabled({ timeout: 150_000 }).catch(() => {});
        await c.getByRole('button', { name: 'Finish' }).click({ timeout: 5_000 }).catch(() => {});
        await c.getByRole('button', { name: 'Discard and finish' }).click({ timeout: 10_000 }).catch(() => {});
      }
      await desktopStoreShutdown(page, desktopId);
    } catch { /* cleanup is best effort; resetAppState shuts detached desktops down */ }
    await context?.close().catch(() => {});
  });

  test('hosts connected in reverse order: each task reads its own host and finds its own worker', async () => {
    await setHold(page, 'reverse', pids);
    await page.goto('/');
    await tabs(page).nth(0).waitFor({ timeout: 30_000 });
    await activate(page, desktopId);

    await expect.poll(() => page.evaluate(() => (window as unknown as { __e2eConnectOrder: string[] }).__e2eConnectOrder),
      { timeout: 180_000, message: 'both processes should connect, WSL first' }).toEqual(['wsl', 'local']);

    await expectDiff(page, distro, 3);
    await expectDiff(page, 'local', 1);
    await expectOpenWorker(page, distro, WSL_MARK);
    await expectOpenWorker(page, 'local', LOCAL_MARK);
  });

  test('detach and reattach: the binding comes back with the desktop', async () => {
    await setHold(page, 'off', pids);
    const name = await desktopName(page, desktopId);
    const ourTab = tabs(page).filter({ hasText: name }).first();
    await ourTab.hover();
    await ourTab.locator('.tab-close').click({ force: true });
    const detached = desktopSidebar(page).locator('.detached-list .detached-item').filter({ hasText: name }).first();
    await expect(detached).toBeVisible({ timeout: 10_000 });
    await detached.getByRole('button', { name: /^Reattach / }).click();
    const back = tabs(page).filter({ hasText: name }).first();
    await expect(back).toBeVisible({ timeout: 15_000 });
    await back.click();

    await expectDiff(page, distro, 3);
    await expectDiff(page, 'local', 1);
  });

  test('a host that never connects: its task says so and reads nothing', async () => {
    await setHold(page, 'drop-wsl', pids);
    await page.goto('/');
    await tabs(page).nth(0).waitFor({ timeout: 30_000 });
    await activate(page, desktopId);

    const wslWorktree = String(tasksOf(await ourDesktop(page, desktopId)).find((t) => t.payload?.hostKey === distro)?.payload?.worktreePath);
    await expectDiff(page, 'local', 1);
    const wslCard = card(page, distro);
    await expect(wslCard.getByTestId('task-connect')).toHaveText(/^Connect .+ to review$/);
    await expect(wslCard.getByTestId('task-connect')).toHaveText(hostLabelPattern(distro));
    await expect(wslCard.getByRole('button', { name: 'Diff' })).toBeDisabled();
    await expect(wslCard.getByRole('button', { name: 'Dismiss task' })).toBeVisible();
    const frames = await page.evaluate(() => (window as unknown as { __e2eGitFrames: string[] }).__e2eGitFrames);
    expect(frames.length, 'the local task should have read its host').toBeGreaterThan(0);
    expect(frames.filter((f) => f.includes(wslWorktree)), 'an unbound task must not reach git anywhere').toEqual([]);
  });

  test('owner gone: another process on the same host adopts the task', async () => {
    await setHold(page, 'off', pids);
    await page.goto('/');
    await tabs(page).nth(0).waitFor({ timeout: 30_000 });
    await activate(page, desktopId);
    await expectDiff(page, distro, 3);

    // End the console's shell on WSL, then add the machine again: another shell on the same host.
    const refused = await page.evaluate(async (id) => {
      const { desktopStore } = await import('/src/lib/stores/desktop.svelte.ts' as string);
      const { consoleStore } = await import('/src/lib/stores/console.svelte.ts' as string);
      const cli = desktopStore.activeDesktop.processes.find((p: { cliRole?: string }) => p.cliRole === 'cli');
      const machine = consoleStore.machinesOf(cli).find((m: { processId?: string }) => m.processId === id);
      return consoleStore.closeMachine(cli, machine.hostKey) as Promise<unknown>;
    }, pids.wsl);
    expect(refused).toBeNull();
    await waitForLayoutPersisted(page, (ds) => !ds.find((x) => x.id === desktopId)?.processes.some((p) => p.id === pids.wsl), 30_000);
    await addMachine(page, `wsl://${distro}`, distro);
    const adopter = processIds(await ourDesktop(page, desktopId)).wsl;
    expect(adopter).not.toBe(pids.wsl);
    pids = { ...pids, wsl: adopter };

    await page.goto('/');
    await tabs(page).nth(0).waitFor({ timeout: 30_000 });
    await activate(page, desktopId);
    await expectDiff(page, distro, 3);
    await expectDiff(page, 'local', 1);
    const after = await waitForLayoutPersisted(page, (ds) =>
      tasksOf(ds.find((x) => x.id === desktopId)!).some((t) => t.payload?.hostKey === distro && t.ownerProcessId === adopter), 30_000);
    expect(tasksOf(after.find((x) => x.id === desktopId)!).find((t) => t.payload?.hostKey === distro)?.ownerProcessId).toBe(adopter);
  });
});

async function desktopName(page: Page, desktopId: string): Promise<string> {
  return (await ourDesktop(page, desktopId)).name;
}

/** Brings the desktop under test to the front by its name. */
async function activate(page: Page, desktopId: string): Promise<void> {
  const name = await desktopName(page, desktopId);
  const tab = tabs(page).filter({ hasText: name }).first();
  await tab.click();
  await expect(tab).toHaveClass(/active/, { timeout: 5_000 });
}

/** Detach the desktop under test, then shut it down from the Detached list. */
async function desktopStoreShutdown(page: Page, desktopId: string): Promise<void> {
  const name = await desktopName(page, desktopId);
  const tab = tabs(page).filter({ hasText: name }).first();
  await tab.hover();
  await tab.locator('.tab-close').click({ force: true, timeout: 5_000 });
  const item = desktopSidebar(page).locator('.detached-list .detached-item').filter({ hasText: name }).first();
  await item.locator('.detached-action.shutdown').click({ timeout: 10_000 });
  await answerShutdown(page);
  await expect(item).toHaveCount(0, { timeout: 15_000 });
}
