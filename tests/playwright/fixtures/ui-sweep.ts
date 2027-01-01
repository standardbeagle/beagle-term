/**
 * The sweep of the window and the phone that ui-configs.spec.ts, ui-configs-more.spec.ts and ui-configs-states.spec.ts share:
 * the configurations, the screens, the work on screen and how each screen is measured. What it looks for and how to run it is
 * told in ui-configs.spec.ts.
 */
import { test, expect, type Browser, type BrowserContext, type BrowserContextOptions, type Page } from '@playwright/test';
import { AxeBuilder } from '@axe-core/playwright';
import { execFileSync } from 'node:child_process';
import { chmodSync, existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { addDesktop, closeAllSessions, isWindows, openConnectionPicker, statusMenu, tabs, textarea, waitForSession } from './index';
import { installBackendSocketSeam, waitForLayoutPersisted, waitForRestoreSettled } from './layout-signals';
import { runLeader } from './leader';
import { testTempDir, type TestTempDir } from './temp';
import { auditUi, type UiFault } from './ui-audit';

const OUT = process.env.BEAGLE_E2E_UI_SWEEP_OUT;
const cliDir = resolve(__dirname, '../../../tools/bctl');
/** How many screens one test opens at most: about half a minute of work, so that it stays near a minute on a busy machine. */
const PER_TEST = 20;

/**
 * Faults that are accepted or wait for another change, each no wider than what was seen: a new control, a new screen
 * or a worse measurement is a fault again. `configs` is tested against the ids, `detail` against the measurement.
 */
interface KnownFault { rule: UiFault['rule'] | 'contrast'; what: RegExp; detail?: RegExp; configs?: RegExp; why: string }
const KNOWN: readonly KnownFault[] = [
  { rule: 'unreachable', configs: /^tablet-/, what: /^button\[pty-links-button\]$/, detail: /^"Links on this screen" [1-8]px cut by /,
    why: 'the links button in a terminal of one or two lines: 7 px of its foot is cut' },
];

// ---- configurations -------------------------------------------------------------------------------------------------

interface Prefs { input?: 'top'; uiSize?: number; rail?: 'folded'; dock?: 'hidden' | 'preview' | 'compact' }
export interface Config { id: string; context: BrowserContextOptions; prefs?: Prefs; touch?: boolean; screens: 'all' | 'main' | 'tight' }

const size = (width: number, height: number) => ({ width, height });
const ONLY = process.env.BEAGLE_E2E_UI_SWEEP_ONLY;
const ALL_CONFIGS: readonly Config[] = [
  { id: 'tablet-1280x800-touch-dark', context: { viewport: size(1280, 800), colorScheme: 'dark', hasTouch: true }, touch: true, prefs: { dock: 'preview' }, screens: 'all' },
  { id: 'scaled150-1280x720-light', context: { viewport: size(1280, 720), colorScheme: 'light' }, screens: 'all' },
  { id: 'scaled200-960x540-dark', context: { viewport: size(960, 540), colorScheme: 'dark' }, screens: 'all' },
  { id: 'half-683x728-light', context: { viewport: size(683, 728), colorScheme: 'light' }, screens: 'all' },
  { id: 'contrast-1280x720', context: { viewport: size(1280, 720), colorScheme: 'dark', forcedColors: 'active' }, prefs: { dock: 'compact' }, screens: 'tight' },
  { id: 'text20-1366x768-dark', context: { viewport: size(1366, 768), colorScheme: 'dark' }, prefs: { uiSize: 20, dock: 'preview' }, screens: 'all' },
  { id: 'tablet-1920x1200-touch-light', context: { viewport: size(1920, 1200), colorScheme: 'light', hasTouch: true }, touch: true, prefs: { dock: 'compact' }, screens: 'main' },
  { id: 'inputtop-folded-1366x768-light', context: { viewport: size(1366, 768), colorScheme: 'light', reducedMotion: 'reduce' }, prefs: { input: 'top', rail: 'folded', dock: 'compact' }, screens: 'tight' },
  { id: 'half-960x1040-dark', context: { viewport: size(960, 1040), colorScheme: 'dark' }, prefs: { dock: 'preview' }, screens: 'tight' },
  { id: 'ultrawide-3440x1440-dark', context: { viewport: size(3440, 1440), colorScheme: 'dark' }, prefs: { dock: 'preview' }, screens: 'main' },
];

export const CONFIGS = ALL_CONFIGS.filter((c) => !ONLY || c.id === ONLY);

export interface Phone { id: string; context: BrowserContextOptions }
const ALL_PHONES: readonly Phone[] = [
  { id: 'phone-390x844-dark', context: { viewport: size(390, 844), colorScheme: 'dark', hasTouch: true, isMobile: true, deviceScaleFactor: 2 } },
  { id: 'phone-360x640-light', context: { viewport: size(360, 640), colorScheme: 'light', hasTouch: true, isMobile: true, deviceScaleFactor: 2 } },
  { id: 'phone-844x390-dark', context: { viewport: size(844, 390), colorScheme: 'dark', hasTouch: true, isMobile: true, deviceScaleFactor: 2 } },
];

export const PHONES = ALL_PHONES.filter((p) => !ONLY || p.id === ONLY);
if (CONFIGS.length + PHONES.length === 0) {
  throw new Error(`BEAGLE_E2E_UI_SWEEP_ONLY=${ONLY} is no configuration; there are: ${[...ALL_CONFIGS, ...ALL_PHONES].map((c) => c.id).join(', ')}`);
}

// ---- reaching the app's own stores ----------------------------------------------------------------------------------

/** Runs `fn` with the page's own instance of a store module (the dev server's module graph is the app's). */
async function withStore<A>(page: Page, path: string, fn: (m: any, arg: A) => unknown, arg?: A): Promise<void> {
  await page.evaluate(async ([p, src, a]) => {
    const m = await import(p as string);
    await (new Function('return ' + src)() as (m: unknown, a: unknown) => unknown)(m, a);
  }, [path, fn.toString(), arg ?? null] as const);
}
/** Delivers a backend message to the page, as if the backend had sent it: a question no fixture host asks here. */
const deliver = (page: Page, type: string, payload: Record<string, unknown>) =>
  page.evaluate((data) => {
    (window as unknown as { __beagleBackendSocket: WebSocket }).__beagleBackendSocket.dispatchEvent(new MessageEvent('message', { data }));
  }, JSON.stringify({ type, payload }));

const LONG_HOST = 'deploy@build-farm-eu-central-1b-runner-07.internal.example.invalid';
const DESKTOP = '/src/lib/stores/desktop.svelte.ts';
const place = (over: Record<string, unknown>) => ({
  hostKey: 'local', host: 'this computer', dir: '/work/a', folder: '~/.claude', replaces: 'first.last+reconciliation@mail.example.invalid', sessions: 3,
  required: true, stopped: [], newSessionsReady: false, status: 'offered', detail: null, ...over,
});
const ACCOUNTS = {
  settings: { accounts: [{ email: 'a-much-longer-account-name.second@payments.example.invalid', browser: 'chrome', profile: 'Default', threshold: 99, early: null }], openAt: null },
  usageAvailable: true, browsers: [{ id: 'chrome', label: 'Chrome', profiles: [{ dir: 'Default', name: 'Second' }] }], errors: {}, canOpenByItself: true,
  accounts: [{ email: 'third@example.invalid', usedPct: 41, resetsAt: null }],
  card: {
    email: 'first.last+reconciliation@mail.example.invalid', level: 'out', usedPct: 100, window: 'week', resetsAt: null,
    targets: [place({}), place({ hostKey: `${LONG_HOST}:22`, host: LONG_HOST, dir: '/work/b' }), place({ hostKey: 'pi@garage.example.invalid:22', host: 'garage', dir: '/work/c', required: false, sessions: 0 })],
    next: { email: 'a-much-longer-account-name.second@payments.example.invalid', usedPct: 12, roomPct: 30, resetsAt: null, suggested: true },
  },
};
const DOCK = '/src/lib/stores/dock.svelte.ts';

// ---- screens --------------------------------------------------------------------------------------------------------

interface Screen {
  id: string;
  in: ('main' | 'tight' | 'all')[];
  /** What only this screen draws: seen before it is measured, and gone again after `close`. */
  shows: string;
  open: (page: Page) => Promise<unknown>;
  /** Escape, unless named. */
  close?: (page: Page) => Promise<unknown>;
  /** Stays on the page by design (a view of the rail, a toast, a banner). */
  stays?: true;
}
const FRONT = '.desktop-content:not(.hidden)';

/** A window this narrow draws the rail folded, and an opened one over the work (rail-width.ts railCrowdsWork). */
const narrowWindow = (p: Page) => (p.viewportSize()?.width ?? 0) < 664;
async function setRail(page: Page, open: boolean): Promise<void> {
  const toggle = page.getByTestId('rail-collapse');
  if ((await toggle.getAttribute('aria-label')) !== (open ? 'Collapse sidebar' : 'Expand sidebar')) await toggle.click();
}
const showSessions = (p: Page) => withStore(p, '/src/lib/stores/rail.svelte.ts', (m) => m.railStore.showLens('sessions'));
const lens = (id: string): Screen => ({
  id: `rail-${id}`, in: id === 'sessions' || id === 'inbox' ? ['main', 'tight', 'all'] : ['tight', 'all'],
  shows: id === 'sessions' ? '#rail-panel-sessions .tab' : `[data-testid="${id}-lens"]`, stays: true,
  open: (p) => withStore(p, '/src/lib/stores/rail.svelte.ts', (m, l) => m.railStore.showLens(l), id),
  close: async (p) => { if (narrowWindow(p)) await setRail(p, false); },
});
/** `heading` is the category's own: an id the dialog does not know draws an empty one over an empty body. */
const settings = (category: string, heading: string, tight = false): Screen => ({
  id: `settings-${category}`, in: tight ? ['tight', 'all'] : ['all'],
  shows: `.settings-card:has(.content-header h2:text-is("${heading}")):has(.content-body :text-matches("\\\\S")):not(:has(.content-body :text-matches("^(Reading|Loading)")))`,
  open: (p) => withStore(p, '/src/lib/stores/settings-dialog.svelte.ts', (m, c) => m.settingsDialog.open({ category: c }), category),
  close: (p) => withStore(p, '/src/lib/stores/settings-dialog.svelte.ts', (m) => m.settingsDialog.close()),
});
/** A panel that shows its content: while it waits for the answer, or has none, there is nothing to measure. */
const loaded = (panel: string, without = '.empty') => `${panel}:not(:has(.loading, .error, ${without}))`;
const toggled = (id: string, group: string, action: string, shows: string, tight = false): Screen => ({
  id, in: tight ? ['tight', 'all'] : ['all'], shows,
  open: (p) => runLeader(p, group, action),
  close: (p) => runLeader(p, group, action),
});
const dialog = (id: string, group: string, action: string, shows: string, tight = false): Screen => ({
  id, in: tight ? ['tight', 'all'] : ['all'], shows, open: (p) => runLeader(p, group, action),
});
const replaceQuestion = (n: number) => ({
  requestId: `ui-sweep-replace-${n}`, connectionKey: n ? `ops-${n}@staging-database-replica-0${n}.example.invalid:22` : `${LONG_HOST}:22`,
  localVersion: 'a'.repeat(16), remoteVersion: 'b'.repeat(16), prompt: 'Replace the session server?', timeoutMs: 600_000,
  question: 'UpgradeImpact', recommend: 'later',
  impact: ['3 /claude chats would restart with --resume', '1 build (dotnet test BeagleTerm.sln --filter Category!=Integration) would stop', '2 shells would lose their variables'],
});

export const SCREENS: readonly Screen[] = [
  lens('sessions'), lens('inbox'), lens('projects'),
  { id: 'more-menu', in: ['main', 'tight', 'all'], shows: '[data-testid="status-more-menu"]', open: (p) => p.getByTestId('status-more').click(), close: (p) => p.getByTestId('status-more').click({ force: true }) },
  { id: 'app-menu', in: ['tight', 'all'], shows: '[data-testid="app-menu-list"]', open: (p) => p.getByTestId('app-menu').click() },
  { id: 'run-on', in: ['tight', 'all'], shows: '[data-testid="console-target-dialog"]', open: (p) => p.locator('.desktop-content:not(.hidden) [data-testid="console-target"]').click() },
  { id: 'desktop-menu', in: ['tight', 'all'], shows: '.context-menu', open: async (p) => { await showSessions(p); await tabs(p).first().click({ button: 'right' }); } },
  settings('general', 'General', true), settings('appearance', 'Appearance', true), settings('privacy', 'Privacy'),
  settings('secrets', 'Secrets'), settings('claude', 'Claude accounts'), settings('remote', 'Remote access'), settings('shell', 'Shell'),
  settings('objects', 'Object styles'), settings('addons', 'Add-ons'), settings('commands', 'Commands & widgets', true),
  dialog('goto', 'view', 'goto:open', '[aria-label="Go to terminal"]', true),
  dialog('overview', 'desktop', 'desktop:overview', '.overview-panel', true),
  dialog('shortcuts', 'system', 'help:toggle', '[aria-label="Keyboard help"]', true),
  dialog('report-problem', 'system', 'app:report', '[aria-label="Report a problem"]'),
  dialog('feedback', 'system', 'app:feedback', '[data-testid="feedback-dialog"]'),
  { // Its own Close: Escape in the panel may be the open question's.
    id: 'questions', in: ['tight', 'all'], shows: '[data-testid="notice-column"]', open: (p) => runLeader(p, 'agents', 'questions:open'),
    close: (p) => p.getByTestId('notice-column-close').click(),
  },
  dialog('shutdown-desktop', 'desktop', 'desktop:shutdown', '[data-testid="shutdown-desktop-dialog"]', true),
  { id: 'new-session', in: ['tight', 'all'], shows: '[aria-label="Connection picker"]', open: (p) => statusMenu(p, 'new') },
  { id: 'connections', in: ['tight', 'all'], shows: '[role="dialog"][aria-label="Manage Connections"]', open: async (p) => { await openConnectionPicker(p); await p.getByRole('button', { name: 'Manage Connections' }).click(); } },
  toggled('file-tree', 'files', 'files:tree', `${FRONT} .filetree .node`, true),
  toggled('ports', 'files', 'files:ports', '[data-testid="ports-panel"]'),
  toggled('environment', 'files', 'files:env', loaded('.env-panel'), true),
  {
    ...toggled('modules', 'files', 'files:modules', loaded('.modules-panel')),
    // With a row under the mouse: its background is another one, and its small text has to be read on that too.
    open: async (p) => { await runLeader(p, 'files', 'files:modules'); await visible(p, '.module-main').first().hover(); },
  },
  {
    id: 'password', in: ['tight', 'all'], shows: '[aria-label="Authentication required"]',
    open: (p) => deliver(p, 'auth:required', { requestId: 'ui-sweep-pw', prompt: `Password for ${LONG_HOST}`, connectionKey: `${LONG_HOST}:22`, hostLabel: LONG_HOST, offerRemember: true }),
    close: (p) => deliver(p, 'auth:expired', { requestId: 'ui-sweep-pw' }),
  },
  {
    id: 'replace-servers', in: ['tight', 'all'], shows: '.confirm-card',
    open: async (p) => { for (let i = 0; i < 3; i++) await deliver(p, 'auth:confirm-required', replaceQuestion(i)); },
    close: (p) => withStore(p, '/src/lib/stores/server-replace-prompt.svelte.ts', (m) => m.serverReplacePromptStore.reset()),
  },
  {
    id: 'toasts', in: ['tight', 'all'], shows: '.toast-container .toast', stays: true,
    open: (p) => withStore(p, '/src/lib/stores/notifications.svelte.ts', (m, h) => {
      m.notificationStore.showToast('Connection failed', `${h}: kex_exchange_identification: Connection closed by remote host (banner exchange timed out after 30 s)`, 'error');
      m.notificationStore.showToast('Could not shut down “payments-service quarterly reconciliation rewrite v2 (do not merge)”', 'Its host does not answer.', 'warning');
      m.notificationStore.showToast('Copied', '/srv/checkouts/payments-service/services/reconciliation/src/ledger/quarterly/close-books.integration.test.ts', 'success');
    }, LONG_HOST),
  },
  {
    // A terminal the daemon started and asks the window to show ("A tile beside me", bctl desktop place). The process is
    // no real one: where the tile goes is what is looked at. It is taken away again.
    id: 'beside', in: ['tight', 'all'], shows: `${FRONT} .execution-block[data-command^="claude"]`,
    open: (p) => p.evaluate(async (d) => {
      const { desktopStore } = await import(d);
      const shell = desktopStore.activeDesktop.processes.find((x: { type: string }) => x.type === 'powershell');
      desktopStore.adoptTerminal(desktopStore.activeDesktopId,
        { processId: 'ui-sweep-beside', sessionManagerId: shell.sessionManagerId, title: 'claude · repo-20261221-2331', command: 'claude', args: [] });
    }, DESKTOP),
    close: (p) => p.evaluate(async (d) => {
      const { desktopStore } = await import(d);
      const tile = desktopStore.activeDesktop.processes.find((x: { daemonProcessId?: string }) => x.daemonProcessId === 'ui-sweep-beside');
      if (tile) desktopStore.killProcess(desktopStore.activeDesktopId, tile.id);
    }, DESKTOP),
  },
  {
    // Two places in use on an account that is used up, another with nothing running, and a long address for the next one.
    id: 'account-card', in: ['main', 'tight', 'all'], shows: '[data-testid="claude-account-card"]',
    open: (p) => deliver(p, 'claude-accounts:changed', { state: ACCOUNTS }),
    // Not its Close button: the backend announces its own state now and then, and the card may be gone with it.
    close: (p) => deliver(p, 'claude-accounts:changed', { state: { ...ACCOUNTS, card: null } }),
  },
  { // Last: the offer stays for the rest of the page's life.
    id: 'older-servers', in: ['main', 'tight', 'all'], shows: '[data-testid="replace-servers-bar"]', stays: true,
    open: async (p) => {
      for (const key of [`${LONG_HOST}:22`, 'ops@staging-database-replica-01.example.invalid:22', 'pi@garage.example.invalid:22']) {
        await deliver(p, 'connection:olderServerAttached', { connectionKey: key, localVersion: 'a'.repeat(16), remoteVersion: 'b'.repeat(16), reason: 'unanswered' });
      }
    },
  },
];

/** Where the time of the test that runs went, by what it was doing: settle() prints it, so a slow sweep says why. */
const spent = new Map<string, number>();
async function timed<T>(what: string, run: () => Promise<T>): Promise<T> {
  const from = performance.now();
  try { return await run(); } finally { spent.set(what, (spent.get(what) ?? 0) + performance.now() - from); }
}

// ---- measuring ------------------------------------------------------------------------------------------------------

interface Found extends Omit<UiFault, 'rule'> { rule: string; config: string; screen: string }
/** What one test has seen so far: faults, the screens it could not measure and why, and those it did. */
interface Sweep { found: Found[]; notes: string[]; seen: string[] }

/** The values of this machine's own environment: in no picture and no report. */
const SECRET = '.env-panel .var-value, .env-panel input';
const picture = (page: Page, name: string) => page.screenshot({ path: join(OUT!, `${name}.png`), timeout: 20_000, mask: [page.locator(SECRET)] });

const visible = (page: Page, shows: string) => page.locator(shows).locator('visible=true').first();

/**
 * What the page has asked the backend. `open`: requests that get an answer (lib/stores/rpc.ts gives those one id in two
 * fields; the file tree's listings have one). `told`: messages with an id that may only ever hear of a failure. `failed`:
 * refusals not reported yet. `screen` is the one being looked at, and each request keeps the one it was sent from.
 */
interface Sent { type: string; screen: string }
interface Asked { screen: string; links: Set<object>; open: Map<string, Sent>; told: Map<string, Sent>; failed: string[] }
const asked = new WeakMap<Page, Asked>();
/** Reads the page's link to the backend from its start, so it has to be called before the page loads. */
function watchRequests(page: Page): void {
  const state: Asked = { screen: 'start', links: new Set(), open: new Map(), told: new Map(), failed: [] };
  asked.set(page, state);
  const refused = ({ type, screen }: Sent, why: string) => {
    const what = `${type} (${why.slice(0, 120)})`;
    if (!RIGHTLY_REFUSED[screen]?.includes(what)) state.failed.push(`${what}, asked by ${screen}`);
  };
  const read = (frame: { payload: string | Buffer }, bySelf: boolean) => {
    let m: { type?: string; payload?: Record<string, unknown> | null };
    try { m = JSON.parse(String(frame.payload)); } catch { return; }
    const id = m.payload?.correlationId ?? m.payload?.requestId;
    if (!m.type || typeof id !== 'string') return;
    if (bySelf) {
      if (m.type === 'rpc:cancel') state.open.delete(id);
      else (m.payload!.correlationId === m.payload!.requestId || /^filetree:(list|stat)$/.test(m.type) ? state.open : state.told).set(id, { type: m.type, screen: state.screen });
      return;
    }
    const sent = state.open.get(id) ?? state.told.get(id);
    if (!sent || m.type === 'rpc:progress') return;
    state.open.delete(id);
    const { error, ok, success } = m.payload!;
    if (/(^|:)error$/.test(m.type) || error || ok === false || success === false) refused(sent, String(m.payload!.message ?? m.payload!.reason ?? error ?? m.type));
  };
  page.on('websocket', (ws) => {
    if (new URL(ws.url()).pathname !== '/ws') return; // Vite's
    // Playwright tells of a socket before it is open, while the page still holds its requests back. The page sends what it
    // held and a line of its own as soon as it is open, so the first frame is the sign that the link is up.
    ws.on('framesent', (f) => { state.links.add(ws); read(f, true); });
    ws.on('framereceived', (f) => { state.links.add(ws); read(f, false); });
    ws.on('close', () => { state.links.delete(ws); state.open.forEach((s) => refused(s, 'link lost')); state.open.clear(); });
  });
}

/** The refusals that are right on this set-up, by screen; any other one, or one of these elsewhere, fails its screen. */
const RIGHTLY_REFUSED: Record<string, readonly string[]> = {
  // The sweep's shell isn't in a repository, so there are no worktrees to go to.
  goto: ["git:worktree:list ('cwd' must be inside an existing Git worktree)"],
  // The tile's process is the sweep's invention: where the tile goes is what is looked at.
  beside: ["process:attach (Process 'ui-sweep-beside' not found)", 'process:typing (process.typing failed)'],
  // Only the web host watches remote hosts; the development backend these pages come from doesn't (mobile-inbox.svelte.ts).
  'phone-inbox': ['hosts:list (Unknown message type: hosts:list)'],
};

/**
 * Notes what the page is still waiting for. The function it returns waits until everything asked since then is answered, and
 * fails on every refusal since the last screen's. While the link is down the page holds its requests back, so then nothing
 * counts as answered.
 */
type Answered = () => Promise<void>;
function fromHere(page: Page, id: string): Answered {
  const state = asked.get(page)!;
  const before = new Set(state.open.keys());
  state.screen = id;
  return async () => {
    // An answer can lead to the next question, so nothing may be open for three looks in a row.
    let quiet = 0;
    await expect.poll(() => {
      const waiting = state.links.size === 1 ? [...state.open].filter(([x]) => !before.has(x)).map(([, s]) => s.type) : [`${state.links.size} links to the backend`];
      quiet = waiting.length ? 0 : quiet + 1;
      return waiting.length ? waiting.join(', ') : quiet >= 3 ? 'all answered' : 'settling';
    }, { message: `${id}: what it asked for is answered`, intervals: [100], timeout: 20_000 }).toBe('all answered');
    const refused = state.failed.splice(0);
    if (refused.length) throw new Error(`${id}: the backend refused ${[...new Set(refused)].join(', ')}`);
  };
}

/** Opens `screen`, twice if need be (a busy machine may miss one key of a chord), sees it on the page and all it asked for answered. */
async function openScreen(page: Page, screen: Screen): Promise<Answered> {
  const answered = fromHere(page, screen.id);
  const it = visible(page, screen.shows);
  for (let attempt = 1; ; attempt++) {
    try {
      // Still coming from the first try: a second press would close it again.
      if (attempt === 1 || !(await it.isVisible())) await screen.open(page);
      await expect(it, `${screen.id} is on the page`).toBeVisible({ timeout: 20_000 });
      break;
    } catch (e) {
      if (attempt === 2) throw e;
    }
  }
  await answered();
  await expect(it, `${screen.id} is still on the page`).toBeVisible({ timeout: 20_000 }); // an answer can turn it into an error
  return answered;
}

/** Closes `screen` and sees it gone, so the next one is measured alone. */
async function closeScreen(page: Page, screen: Screen): Promise<void> {
  if (screen.close) await screen.close(page);
  else if (!screen.stays) await page.keyboard.press('Escape');
  if (screen.stays) return;
  const it = visible(page, screen.shows);
  for (let i = 0; i < 3 && !(await expect(it).toBeHidden({ timeout: 1_500 }).then(() => true, () => false)); i++) await page.keyboard.press('Escape');
  await expect(it, `${screen.id} is closed`).toBeHidden({ timeout: 3_000 });
}

/**
 * Entrances have ended and no box has moved for four frames: a header that measures itself lands a frame or two after it is
 * drawn. An animation that repeats (a working ring, a pulse) is no entrance, and turning one moves no box of the layout.
 */
async function still(page: Page, screen: string): Promise<void> {
  const moving = await page.evaluate(async () => {
    const until = performance.now() + 10_000;
    const entering = () => document.getAnimations().filter((a) => a.playState === 'running' && a.effect?.getComputedTiming().iterations === 1);
    const boxes = () => {
      let sum = 0;
      for (const e of document.querySelectorAll<HTMLElement>('body *:not(.xterm *)')) {
        sum = (Math.imul(sum, 31) + (e.offsetLeft ?? 0) + 7 * (e.offsetTop ?? 0) + 13 * (e.offsetWidth ?? 0) + 17 * (e.offsetHeight ?? 0)) | 0;
      }
      return sum;
    };
    for (let same = 0, was = NaN; same < 4;) {
      if (performance.now() > until) return entering().map((a) => (a as CSSAnimation).animationName ?? 'a transition').join(', ') || 'the layout';
      await new Promise((done) => requestAnimationFrame(done));
      const now = entering().length ? NaN : boxes();
      same = now === was ? same + 1 : 0;
      was = now;
    }
    return null;
  });
  if (moving) throw new Error(`${screen}: still moving after 10 s: ${moving}`);
}

/** What the page shows now: measured, and pictured in a review run. What it asks for meanwhile (the phone asks every few seconds) has to be answered too. */
async function look(page: Page, config: string, screen: string, touch: boolean, { found, seen }: Sweep, answered: Answered, forced = false): Promise<void> {
  // The last press decides between finger and mouse (input-mode.svelte.ts), and Playwright's clicks are a mouse's.
  const finger = touch && !page.url().includes('/m/');
  if (finger) await withStore(page, '/src/lib/stores/input-mode.svelte.ts', (m) => m.inputMode.note('touch'));
  if (finger) await expect(page.locator('html')).toHaveAttribute('data-input-mode', 'touch');
  await timed('still', () => still(page, screen));
  for (const f of await timed('audit', () => auditUi(page, { touch, secret: SECRET }))) found.push({ config, screen, ...f });
  if (!forced) await timed('axe', () => contrast(page, config, screen, found)); // forced colours are the system's own; axe reads the page's
  if (OUT) await timed('picture', () => picture(page, `${screen}--${config}`));
  await timed('answers', answered);
  seen.push(screen);
}

async function contrast(page: Page, config: string, screen: string, found: Found[]): Promise<void> {
  const layer = page.locator('[aria-modal="true"], [role="menu"]').last();
  const axe = new AxeBuilder({ page }).withRules(['color-contrast']).exclude('.xterm').exclude('.cm-editor').exclude('.host-list.host-down');
  if (await layer.isVisible().catch(() => false)) axe.include('[aria-modal="true"], [role="menu"]');
  // axe names an element by its attributes when nothing else tells it apart: here they can hold a variable's value.
  const secret = await page.locator('.env-panel').isVisible();
  for (const v of (await axe.analyze()).violations) {
    for (const n of v.nodes) {
      const what = String(n.target.at(-1)).replace(/\.s(velte)?-[\w-]+/g, '');
      found.push({ config, screen, rule: 'contrast', what: secret ? what.replace(/="(\\.|[^"\\])*"/g, '="(not shown)"') : what, detail: (n.any[0]?.message ?? '').replace(/\s+/g, ' ').slice(0, 160) });
    }
  }
}

const known = (f: Found) => KNOWN.some((k) => k.rule === f.rule && k.what.test(f.what) && (k.detail?.test(f.detail) ?? true)
  && (k.configs?.test(f.config) ?? true));

/** Runs one test's `sweep` and judges what it found. `name` is its own: a review run keeps a faults file per test. */
async function judged(name: string, sweep: (so: Sweep) => Promise<void>): Promise<void> {
  const so: Sweep = { found: [], notes: [], seen: [] };
  const { found, notes, seen } = so;
  spent.clear();
  const from = performance.now();
  await sweep(so);
  const seconds = (ms: number) => (ms / 1000).toFixed(1);
  console.log(`[ui-configs] ${name}: ${seen.length} screens checked in ${seconds(performance.now() - from)} s (${[...spent].map(([what, ms]) => `${what} ${seconds(ms)}`).join(', ')})`);
  const lines = [...new Set(found.filter((f) => !known(f)).map((f) => `${f.rule} | ${f.screen} | ${f.config} | ${f.what} | ${f.detail}`))].sort();
  if (OUT) {
    mkdirSync(OUT, { recursive: true });
    writeFileSync(join(OUT, `faults-${name}.json`), JSON.stringify({ found, notes }, null, 1));
    console.log(`[ui-configs] ${name}: ${lines.length} faults, ${notes.length} notes`);
  }
  expect(notes, 'screens that could not be measured').toEqual([]);
  if (!OUT) expect(lines, 'layout faults (rule | screen | configuration | element)').toEqual([]);
}

async function applyPrefs(page: Page, prefs: Prefs): Promise<void> {
  await withStore(page, '/src/lib/stores/settings.svelte.ts', (m, p) => {
    m.settingsStore.setInputPosition(p.input ?? 'bottom');
    m.settingsStore.setTypography({ uiSize: p.uiSize ?? 14 });
  }, prefs);
  await withStore(page, DOCK, (m, p) => { if (!p.dock || p.dock === 'hidden') m.dockStore.hide(); else m.dockStore.open(); }, prefs);
  if (prefs.dock && prefs.dock !== 'hidden') {
    await page.evaluate(async ([d, k, type]) => {
      const { desktopStore } = await import(d);
      const { dockStore } = await import(k);
      const id = desktopStore.activeDesktopId;
      for (const c of dockStore.columnsFor(id)) dockStore.setColumnType(id, c.id, type);
    }, [DESKTOP, DOCK, prefs.dock] as const);
  }
  await setRail(page, prefs.rail !== 'folded' && !narrowWindow(page));
}

/** One browser context for mouse windows and one for touch: the dev server's modules load cold once, not per test. */
const contexts = new Map<string, BrowserContext>();
async function contextFor(browser: Browser, baseURL: string | undefined, touch: boolean): Promise<BrowserContext> {
  const key = touch ? 'touch' : 'mouse';
  const held = contexts.get(key);
  if (held) return held;
  const made = await browser.newContext({ baseURL, hasTouch: touch });
  await installBackendSocketSeam(made);
  contexts.set(key, made);
  return made;
}
async function closeContexts(): Promise<void> {
  for (const c of contexts.values()) await c.close().catch(() => undefined);
  contexts.clear();
}

const firstLine = (e: unknown) => String(e).replace(/\u001b\[[\d;]*m/g, '').split('\n').filter((l) => l.trim()).slice(0, 2).join(' ');

/** A page shaped and themed as `look` says, before it loads anything. */
async function newWindow(browser: Browser, baseURL: string | undefined, look: BrowserContextOptions): Promise<Page> {
  const page = await (await contextFor(browser, baseURL, look.hasTouch === true)).newPage();
  watchRequests(page);
  page.setDefaultTimeout(20_000);
  page.setDefaultNavigationTimeout(180_000);
  await page.setViewportSize(look.viewport!);
  await page.emulateMedia({
    colorScheme: look.colorScheme ?? 'dark', forcedColors: look.forcedColors ?? 'none', reducedMotion: look.reducedMotion ?? 'no-preference',
  });
  return page;
}

/** Puts the defaults back (the backend keeps the preferences, and the next spec of this stack starts from them) and closes the window. */
async function done(page: Page | undefined, id: string, notes: string[]): Promise<void> {
  if (!page) return;
  await applyPrefs(page, {}).catch((e) => { notes.push(`${id}, putting the preferences back: ${firstLine(e)}`); });
  await page.close();
}

async function openWindow(browser: Browser, baseURL: string | undefined, look: BrowserContextOptions, url = '/'): Promise<Page> {
  const page = await newWindow(browser, baseURL, look);
  try {
    if (url.includes('auto-session')) await waitForSession(page, url);
    else {
      // The restored consoles are busy (that is the point of the content), so none of them says "Enter command".
      await page.goto(url);
      await expect(page.locator('nav.sidebar')).toBeVisible({ timeout: 90_000 });
      await showSessions(page); // the window remembers the view it was left on
      await expect(tabs(page).first()).toBeVisible({ timeout: 90_000 });
      if (narrowWindow(page)) await setRail(page, false);
      await waitForRestoreSettled(page, 90_000);
    }
    return page;
  } catch (e) {
    await page.close(); // the caller never gets it, and a window left open holds the terminals of the next one
    throw e;
  }
}

// ---- the work on screen ---------------------------------------------------------------------------------------------

const NAMES = [
  'payments-service quarterly reconciliation rewrite v2 (do not merge)',
  'web',
  'infrastructure/terraform/modules/eu-central-1/kubernetes-node-groups',
];
/** What the last of the four posts says. */
const LAST_POST = 'All 4,012 tests passed';
const RAW = '--config=/srv/checkouts/payments-service/config/production.eu-central-1.yaml --dangerously-skip-permissions --resume 5f2c9d1e-7a44-4b0e-9d55-0c1b7e3a9f10';

/** The agents a spec's terminals play, and what each of them says it does: [window title, state, its script], with what bctl answered in `<script>.log`. */
type Agents = ReturnType<typeof scripts>;
function scripts(work: string, bc: string) {
  const says: [title: string, state: string, path: string][] = [];
  const script = (name: string, title: string, body: string, state?: string) => {
    const path = join(work, `${name}.sh`);
    writeFileSync(path, `#!/bin/sh\nprintf '\\033]0;%s\\007' '${title}'\n${body}\nexec sleep 3600\n`);
    chmodSync(path, 0o755);
    if (state) says.push([title, state, path]);
    return path;
  };
  // Each prints before it reports: what it prints more than a second after a report takes the report back (ManagedProcess.PrintedPastLocked).
  return {
    says,
    working: (i: number) => script(`claude-work-${i}`, `Rewriting the quarterly reconciliation job so it survives a restart (${i})`,
      `printf '\\033[36m●\\033[0m Edit src/ledger/quarterly/close-books.integration.test.ts +41 -7\\n'\n"${bc}" activity report --state working --status "Editing src/ledger/quarterly/close-books.integration.test.ts" >"$0.log" 2>&1`, 'working'),
    asking: (i: number) => script(`claude-ask-${i}`, `Refund guard and its tests (${i})`,
      `printf '\\033[1;33m?\\033[0m Allow Bash: pnpm prisma migrate reset --force --schema=services/reconciliation/prisma/schema.prisma?\\n'\n"${bc}" activity report --state needs-input --evidence "Allow Bash: pnpm prisma migrate reset --force --schema=services/reconciliation/prisma/schema.prisma?" >"$0.log" 2>&1`, 'needs-input'),
    quiet: (i: number) => script(`claude-quiet-${i}`, `orders-migration-${i}`, `printf 'Done. 14 files changed.\\n'\n"${bc}" activity report --state idle >"$0.log" 2>&1`, 'idle'),
    notices: () => script('claude-notices', 'Release checklist', `
"${bc}" notice post --key ui-q1 --title "Which database should the quarterly reconciliation job read from while the primary is being migrated?" --summary "The replica lags by 40 s; the primary is locked for writes." --body "The job reads **2.1 M rows**. close-books.ts opens one connection." --option "replica=The read replica in eu-central-1b:Lags by up to 40 seconds" --option "primary=The primary, after the migration window closes at 2 am" --option "none=Skip this quarter" --recommend replica
"${bc}" notice post --key ui-q2 --title "Merge #1482?" --option yes=Merge --option no="Leave it open" --recommend yes
"${bc}" notice post --key ui-err --severity error --title "Deploy failed: connection to build-farm-eu-central-1b-runner-07 lost" --body "ssh: handshake timeout"
"${bc}" notice post --key ui-ok --title "${LAST_POST}" --summary "1m 12s on 3 machines"`),
  };
}

/** What a spec's windows are restored with: `docked` of its `terminals` are in docks, the others in the consoles, and desktop `front` is in front. */
interface Work { desktops: number; front: number; terminals: number; docked: number; posts: boolean; says: Agents['says'] }

const blocksOf = (page: Page, script: string) => page.locator(`.execution-block.running-terminal[data-command*="${script}"]`);
/** What the page has heard of its terminals, by the title each one sets. */
const heard = (page: Page) => page.evaluate(async (m) =>
  Object.fromEntries((await import(m)).processActivity.all().map(([, a]: [string, Heard & { title?: string }]) => [a.title, { state: a.state, status: a.status, evidence: a.evidence, lastOutputAt: a.lastOutputAt }])) as Record<string, Heard>,
'/src/lib/stores/process-activity.svelte.ts');
interface Heard { state: string; status?: string; evidence?: string; lastOutputAt?: string }

/** The restored window holds the work it is measured with, every terminal running, and the page knows what each one is about. */
async function expectWork(page: Page, { desktops, terminals, docked, posts, says }: Work): Promise<void> {
  await expect(tabs(page), 'the desktops restored').toHaveCount(desktops, { timeout: 60_000 });
  const blocks = blocksOf(page, '/claude-');
  await expect(blocks).toHaveCount(terminals, { timeout: 60_000 })
    .catch(async () => { throw new Error(`${await blocks.count()} of ${terminals} terminals restored and running: ${(await blocks.evaluateAll((all) => all.map((x) => /claude-\w+-?\d*/.exec(x.getAttribute('data-command')!)?.[0]))).sort().join(' ')}`); });
  await expect.poll(() => page.evaluate(async ([d, k]) => {
    const [{ desktopStore }, { dockStore }] = await Promise.all([import(d), import(k)]);
    return desktopStore.desktops.reduce((n: number, x: { id: string }) => n + dockStore.dockedFor(x.id).length, 0);
  }, [DESKTOP, DOCK] as const), { message: 'the terminals in docks', timeout: 60_000 }).toBe(docked);
  await expect.poll(async () => { const all = await heard(page); return says.map(([title]) => title).filter((t) => !(t in all)); },
    { message: 'the terminals the page has heard nothing of', timeout: 60_000 }).toEqual([]);
  if (posts) await posted(page);
}

/** The last of the posts is on the page, so the ones before it are too. */
const posted = (page: Page) => expect.poll(() => page.evaluate(async (m) => (await import(m)).posts.all.map((p: { title: string | null }) => p.title), '/src/lib/stores/posts.svelte.ts'),
  { message: 'the posts on the page', timeout: 60_000 }).toContain(LAST_POST);

/** Names the desktop in front, starts `commands` in its console, and docks `docked` as terminals of its own. */
async function fill(page: Page, desktopName: string, commands: string[], docked: { command: string; name: string }[] = []): Promise<void> {
  await withStore(page, DESKTOP, (m, n) => m.desktopStore.renameDesktop(m.desktopStore.activeDesktopId, n), desktopName);
  for (const c of commands) {
    const script = /claude-[\w-]+\.sh/.exec(c)?.[0];
    // A command entered while the console is still busy starting the one before may not start: entered again.
    for (let attempt = 1; ; attempt++) {
      await textarea(page).fill(c);
      await textarea(page).press('Enter');
      const ran = script ? blocksOf(page, script) : page.locator(`${FRONT} .execution-block[data-command="${c}"]:not(:has([data-testid="execution-stop"]))`);
      if (await expect(ran.first()).toBeVisible({ timeout: 20_000 }).then(() => true, () => false)) break;
      if (attempt === 3) throw new Error(`did not ${script ? 'start' : 'end'}: ${c}`);
    }
    // A new terminal takes the keyboard when it is drawn. Typed before that, the next command's Enter goes to its program, and
    // is taken for the answer to what that one reported.
    if (script) await expect(blocksOf(page, script).first().locator('.xterm-helper-textarea'), `${script} has the keyboard`).toBeFocused({ timeout: 20_000 });
  }
  // On the dock from the start, so the console stays in front, as a user has it.
  await page.evaluate(async ([d, list]) => {
    const { desktopStore } = await import(d as string);
    for (const t of list as { command: string; name: string }[]) {
      desktopStore.createPtyProcess(desktopStore.activeDesktopId, t.command, [], undefined, { name: t.name, docked: true });
    }
  }, [DESKTOP, docked] as const);
}

/** Fills a new window with `fill`, and waits until every terminal has said what it does and the layout is stored. */
async function seed(browser: Browser, baseURL: string | undefined, agents: Agents, work: Omit<Work, 'says'>, fill: (page: Page) => Promise<void>): Promise<Work> {
  const page = await openWindow(browser, baseURL, { viewport: size(1600, 1000) }, '/?auto-session');
  await fill(page);
  await expect.poll(async () => {
    const all = await heard(page);
    return agents.says.filter(([title, state]) => all[title]?.state !== state)
      .map(([title, state, path]) => `${title}: not ${state}, ${JSON.stringify(all[title])}; bctl: ${existsSync(`${path}.log`) ? readFileSync(`${path}.log`, 'utf8').slice(0, 300) : 'not run'}`);
  }, { message: 'the terminals that have not said what they do', timeout: 30_000 }).toEqual([]);
  if (work.posts) await posted(page);
  await tabs(page).nth(work.front).click();
  // The docked ones are the layout's; those in the consoles are their daemon's, which has them as soon as they run.
  await waitForLayoutPersisted(page, (all) => all.length === work.desktops
    && all.flatMap((d) => d.processes).filter((p) => p.daemonProcessId && p.command?.includes('/claude-')).length === work.docked);
  await page.close();
  return { ...work, says: agents.says };
}

/** Three desktops with a dozen agents under long names, three of them docked, and four posts. */
export const aDozenAgents = (browser: Browser, baseURL: string | undefined, s: Agents) =>
  seed(browser, baseURL, s, { desktops: NAMES.length, front: 0, terminals: 12, docked: 3, posts: true }, async (page) => {
    await fill(page, NAMES[0], [
      'Get-ChildItem / | Select-Object -First 12', 'Get-Item /no/such/path/services/reconciliation/src/ledger/quarterly/close-books.ts',
      `/x ${s.working(1)} ${RAW}`, `/x ${s.asking(1)} ${RAW}`, `/x ${s.notices()}`,
    ], [
      { command: s.working(2), name: NAMES[2] }, { command: s.asking(2), name: 'claude' }, { command: s.quiet(1), name: 'codex: a very long name for a docked terminal' },
    ]);
    await addDesktop(page);
    await fill(page, NAMES[1], [`/x ${s.quiet(2)}`, `/x ${s.working(3)}`, `/x ${s.asking(3)} ${RAW}`]);
    await addDesktop(page);
    await fill(page, NAMES[2], [`/x ${s.working(4)} ${RAW}`, `/x ${s.quiet(3)}`, `/x ${s.quiet(4)}`]);
  });

/** Ten desktops of four terminals. */
export const fortyTerminals = (browser: Browser, baseURL: string | undefined, s: Agents) =>
  seed(browser, baseURL, s, { desktops: 10, front: 9, terminals: 40, docked: 0, posts: false }, async (page) => {
    for (let d = 0; d < 10; d++) {
      if (d > 0) await addDesktop(page);
      const kinds = [s.working(d), s.quiet(d), d % 3 === 0 ? s.asking(d) : s.quiet(d + 10), s.working(d + 10)];
      await fill(page, `${NAMES[d % 3]} ${d + 1}`, kinds.map((k) => `/x ${k} ${RAW}`));
    }
  });

// ---- the tests ------------------------------------------------------------------------------------------------------

/**
 * For a spec's describe: its work is made once before the first test, and again when a failure has restarted the worker,
 * and everything of it is gone at the end, its posts too. No test may need another one to have run.
 */
export function withWork(make?: (browser: Browser, baseURL: string | undefined, agents: Agents) => Promise<Work>): () => Work {
  let temp: TestTempDir | undefined;
  let work: Work | undefined;
  test.skip(isWindows, 'the terminal scripts are POSIX shell');
  test.describe.configure({ timeout: 300_000 });
  test.beforeAll(async ({ browser, baseURL }) => {
    test.setTimeout(600_000);
    const from = performance.now();
    await closeAllSessions();
    if (!make) return;
    temp = testTempDir('ui-configs');
    const bc = join(temp.path, 'bctl');
    execFileSync('go', ['build', '-o', bc, '.'], { cwd: cliDir, timeout: 300_000, stdio: 'pipe' });
    const built = performance.now();
    work = await make(browser, baseURL, scripts(temp.path, bc));
    console.log(`[ui-configs] ${work.terminals} terminals ready in ${((performance.now() - built) / 1000).toFixed(1)} s, bctl built in ${((built - from) / 1000).toFixed(1)} s`);
  });
  test.afterAll(async () => {
    await closeContexts();
    await closeAllSessions();
    temp?.dispose();
  });
  return () => work!;
}

/** `config`'s screens, in as many tests as keep each of them short. */
export function partsOf(config: Config): { id: string; screens: Screen[] }[] {
  // Showing a view opens the rail, which is what a folded configuration has folded.
  const screens = SCREENS.filter((x) => x.in.includes(config.screens)
    && !(config.prefs?.rail === 'folded' && (x.id.startsWith('rail-') || x.id === 'desktop-menu')));
  const parts = Math.ceil(screens.length / PER_TEST);
  const each = Math.ceil(screens.length / parts);
  return Array.from({ length: parts }, (_, i) => ({
    id: parts === 1 ? config.id : `${config.id}-${i + 1}of${parts}`, screens: screens.slice(i * each, (i + 1) * each),
  }));
}

/** Opens `screens` one by one in a window shaped as `config` says and restored with `work`. `as` names them among the results. */
export function sweepWindow(browser: Browser, baseURL: string | undefined, name: string, config: Config, work: Work, screens: readonly Screen[], as = ''): Promise<void> {
  const forced = config.context.forcedColors === 'active';
  return judged(name, async (so) => {
    const { notes } = so;
    let page: Page | undefined;
    try {
      const p = page = await timed('window', () => openWindow(browser, baseURL, config.context));
      await timed('work', () => expectWork(p, work));
      await tabs(p).nth(work.front).click();
      await timed('prefs', () => applyPrefs(p, config.prefs ?? {}));
      for (const screen of screens) {
        const id = as + screen.id;
        await test.step(`${config.id}: ${id}`, async () => {
          try {
            const answered = await timed('open', () => openScreen(p, screen));
            await look(p, config.id, id, config.touch === true, so, answered, forced);
          } catch (e) {
            notes.push(`${config.id} ${id}: ${firstLine(e)}`);
            if (OUT) await picture(p, `FAILED-${id}--${config.id}`).catch(() => undefined);
          }
          await timed('close', () => closeScreen(p, screen)).catch((e) => { notes.push(`${config.id} ${id}, closing: ${firstLine(e)}`); });
        });
      }
    } catch (e) {
      notes.push(`${config.id}: ${firstLine(e)}`);
    } finally {
      await timed('done', () => done(page, config.id, notes));
    }
  });
}

/** The phone's views of the work. */
export function sweepPhone(browser: Browser, baseURL: string | undefined, phone: Phone): Promise<void> {
  return judged(phone.id, async (so) => {
    const context = await browser.newContext({ ...phone.context, baseURL });
    const page = await context.newPage();
    watchRequests(page);
    page.setDefaultTimeout(20_000);
    page.setDefaultNavigationTimeout(180_000);
    const step = async (id: string, open: () => Promise<unknown>) => {
      const answered = fromHere(page, id);
      try { await open(); await answered(); await look(page, phone.id, id, true, so, answered); } catch (e) {
        so.notes.push(`${phone.id} ${id}: ${firstLine(e)}`);
        if (OUT) await picture(page, `FAILED-${id}--${phone.id}`).catch(() => undefined);
      }
    };
    await step('phone-inbox', async () => {
      await page.goto('/m/');
      await expect(page.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
      await expect(page.getByTestId('mobile-section-needs').getByTestId('mobile-row').first()).toBeVisible();
    });
    await step('phone-terminals', async () => {
      await page.getByTestId('mobile-tab-terminals').click();
      await expect(page.getByTestId('mobile-terminal-card').first()).toBeVisible();
    });
    await step('phone-chats', async () => {
      await page.getByTestId('mobile-tab-chats').click();
      await expect(page.getByTestId('mobile-chats')).toBeVisible();
    });
    await step('phone-settings', async () => {
      await page.getByTestId('mobile-menu').click();
      await expect(page.getByTestId('mobile-drawer')).toBeVisible();
    });
    await step('phone-terminal', async () => {
      await page.getByTestId('mobile-drawer-close').click();
      await page.getByTestId('mobile-tab-terminals').click();
      await page.getByTestId('mobile-terminal-card').first().click();
      // The view alone is there while it waits, and after a refusal: then it says which.
      const view = page.getByTestId('terminal-view');
      await expect(view.getByTestId('watch-screen')).toBeVisible({ timeout: 20_000 }).catch(async () => {
        throw new Error(`no screen after 20 s; the view says: ${(await view.innerText()).replace(/\s+/g, ' ').slice(0, 200)}`);
      });
    });
    await context.close();
  });
}

/** A window of somebody who has set nothing up. */
export function sweepFirstRun(browser: Browser, baseURL: string | undefined, c: Config): Promise<void> {
  return judged(`first-run-${c.id}`, async (so) => {
    const { notes } = so;
    const page = await newWindow(browser, baseURL, c.context);
    const answered = fromHere(page, 'first-run');
    try {
      await page.goto('/');
      await expect(page.locator('nav.sidebar')).toBeVisible({ timeout: 90_000 });
      await waitForRestoreSettled(page, 90_000);
      expect(await page.evaluate(async (d) => (await import(d)).desktopStore.desktops.length, DESKTOP), 'one desktop, none from before').toBe(1);
      await expect(page.locator('.execution-block'), 'no work from before').toHaveCount(0);
      await applyPrefs(page, c.prefs ?? {});
      await answered(); // whether the page asks about sharing usage data depends on one
      await look(page, c.id, 'first-run', c.touch === true, so, answered, c.context.forcedColors === 'active');
    } catch (e) { notes.push(`${c.id} first-run: ${firstLine(e)}`); }
    await done(page, c.id, notes);
  });
}
