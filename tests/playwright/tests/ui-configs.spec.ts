// e2e: linux
/**
 * The window and the phone in the configurations people really have: tablets, laptops at 150 and 200 % display scaling, a
 * half-width window, an ultrawide, light / dark / forced colours, larger text, touch, reduced motion, the command bar
 * on top, a folded rail, the dock hidden / as previews / as icons, a first run with nothing set up, and 40 terminals
 * on 10 desktops. The content is as long and as ugly as real content: 60-character names, raw command lines, hosts
 * on an older server.
 *
 * Every screen is opened in every configuration that can break it and measured by `auditUi` (fixtures/ui-audit.ts:
 * nothing out of reach, covered, overlapping, cut with no way to read it, too small for a finger, or mouse-only) and
 * by axe for contrast. A fault fails the test, unless KNOWN below names it; KNOWN only shrinks.
 *
 * A display scaling is a smaller window in CSS pixels, so 1920x1080 at 150 % is measured as 1280x720.
 *
 *   BEAGLE_E2E_UI_SWEEP_OUT=<dir>   also write a screenshot per screen and configuration, and faults-<test>.json, and do not
 *                                   fail on a fault: the review run (tests/playwright/scripts/ui-configs.sh)
 *   BEAGLE_E2E_UI_SWEEP_ONLY=<id>   one configuration or phone by its id: a first look before a whole run
 *
 * A screen that did not open fails both runs: it was not measured.
 */
import { test, expect, type Browser, type BrowserContext, type BrowserContextOptions, type Page } from '@playwright/test';
import { AxeBuilder } from '@axe-core/playwright';
import { execFileSync } from 'node:child_process';
import { chmodSync, mkdirSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { addDesktop, closeAllSessions, isWindows, openConnectionPicker, statusMenu, tabs, textarea, waitForSession } from '../fixtures';
import { installBackendSocketSeam, waitForRestoreSettled } from '../fixtures/layout-signals';
import { runLeader } from '../fixtures/leader';
import { testTempDir, type TestTempDir } from '../fixtures/temp';
import { auditUi, type UiFault } from '../fixtures/ui-audit';

const OUT = process.env.BEAGLE_E2E_UI_SWEEP_OUT;
const cliDir = resolve(__dirname, '../../../tools/bctl');

/**
 * Faults that are accepted or wait for another change, each no wider than what was seen: a new control, a new screen
 * or a worse measurement is a fault again. `configs` and `screens` are tested against the ids, `detail` against the
 * measurement, and a control smaller than `least` is a fault again.
 */
type Size = readonly [width: number, height: number];
interface KnownFault { rule: UiFault['rule'] | 'contrast'; what: RegExp; detail?: RegExp; least?: Size; screens?: RegExp; configs?: RegExp; why: string }
const INBOX = /^(rail-inbox|forty-rail-inbox|forty-overview|older-servers)$/;
const TABLETS = /^tablet-/;
/** The least a button showing one 12 px character measures, whatever the font: smaller, its text or its padding was cut. */
const CHARACTER: Size = [10, 12];
/**
 * Each control under 24 px on a tablet, with its size as measured (a wide one: 24). They need one rule for touch, not one fix each.
 * A button that is only a character is as large as the machine's font draws it, and three runners drew three sizes: `CHARACTER`.
 */
const SMALL_ON_A_TABLET: Readonly<Record<string, Size>> = {
  'button[questions-queue-open]': [15, 20], 'button[questions-pill]': [24, 20], 'button[pane-title-split-right]': [20, 20],
  'button[pane-title-split-down]': [20, 20], 'button[pane-title-zoom]': [20, 20], 'button[pane-close]': [22, 18],
  'button[focus-hint]': [24, 15], 'button[dock-tile-menu]': CHARACTER, 'button[dock-hide]': [22, 22], 'button[dock-collapse]': [22, 22],
  'button[dock-view-menu]': [22, 22], 'button[dock-shutdown]': CHARACTER, 'button[console-more]': CHARACTER, 'button[execution-form]': [24, 19],
  'button[execution-clear]': [24, 19], 'button[filetree-row]': [24, 18], 'button[build-chip]': [24, 17], 'button[status-more]': [24, 17],
  'button[working-count]': [24, 17], 'dock-card > button.dock-restore': CHARACTER,
};
const exactly = (what: string) => new RegExp(`^${what.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}$`);
const KNOWN: readonly KnownFault[] = [
  { rule: 'contrast', screens: INBOX, detail: /contrast of (3\.[1-9]|4\.)/,
    what: /(inbox-card-context|^span\[title="[^"]+ · claude-(ask|work|notices)[\w-]*"\]$)/,
    why: "an Inbox card's context line, drawn at 85 % opacity: several open changes are in InboxLens.svelte" },
  { rule: 'contrast', screens: INBOX, detail: /contrast of 4\.4/, what: /\.needs\.sg$/,
    why: 'the needs-you mark on a light Inbox card, 4.45:1: with the line above' },
  ...Object.entries(SMALL_ON_A_TABLET).map(([what, least]): KnownFault => (
    { rule: 'small-target', configs: TABLETS, what: exactly(what), least, why: 'see SMALL_ON_A_TABLET' })),
  { rule: 'small-target', configs: TABLETS, screens: /^modules$/, what: exactly('button.close-btn'), least: [20, 20], why: 'see SMALL_ON_A_TABLET' },
  { rule: 'small-target', configs: TABLETS, screens: /^ports$/, what: exactly('ports-panel > button.x'), least: [10, 11], why: 'see SMALL_ON_A_TABLET' },
  { rule: 'unreachable', what: /^button\[pty-links-button\]$/, detail: /^"Links on this screen" [1-8]px cut by /,
    why: 'the links button in a terminal of one or two lines: 7 px of its foot is cut' },
  { rule: 'covered', what: /textarea\.input$/, detail: /^"Enter command\.\.\." under (focus-hint > kbd|button\[focus-hint\])$/,
    why: 'accepted: over the middle of a short entry stands the way out of a terminal, and pressing it puts the cursor in the entry' },
  { rule: 'no-full-text', screens: /^settings-addons$/, what: /^addon-row > p\.about$/,
    why: "what an add-on does, cut after two lines: that page is being changed" },
];

// ---- configurations -------------------------------------------------------------------------------------------------

interface Prefs { input?: 'top'; uiSize?: number; rail?: 'folded'; dock?: 'hidden' | 'preview' | 'compact' }
interface Config { id: string; context: BrowserContextOptions; prefs?: Prefs; touch?: boolean; screens: 'all' | 'main' | 'tight' }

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

const CONFIGS = ALL_CONFIGS.filter((c) => !ONLY || c.id === ONLY);

const ALL_PHONES: readonly { id: string; context: BrowserContextOptions }[] = [
  { id: 'phone-390x844-dark', context: { viewport: size(390, 844), colorScheme: 'dark', hasTouch: true, isMobile: true, deviceScaleFactor: 2 } },
  { id: 'phone-360x640-light', context: { viewport: size(360, 640), colorScheme: 'light', hasTouch: true, isMobile: true, deviceScaleFactor: 2 } },
  { id: 'phone-844x390-dark', context: { viewport: size(844, 390), colorScheme: 'dark', hasTouch: true, isMobile: true, deviceScaleFactor: 2 } },
];

const PHONES = ALL_PHONES.filter((p) => !ONLY || p.id === ONLY);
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

const SCREENS: readonly Screen[] = [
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
  dialog('process-picker', 'terminal', 'process:picker', '[aria-label="Switch process"]'),
  dialog('shortcuts', 'system', 'help:toggle', '[aria-label="Keyboard help"]', true),
  dialog('report-problem', 'system', 'app:report', '[aria-label="Report a problem"]'),
  dialog('feedback', 'system', 'app:feedback', '[data-testid="feedback-dialog"]'),
  dialog('questions', 'agents', 'questions:open', '.qq', true),
  dialog('shutdown-desktop', 'desktop', 'desktop:shutdown', '[data-testid="shutdown-desktop-dialog"]', true),
  { id: 'new-session', in: ['tight', 'all'], shows: '[aria-label="Connection picker"]', open: (p) => statusMenu(p, 'new') },
  { id: 'connections', in: ['tight', 'all'], shows: '[role="dialog"][aria-label="Manage Connections"]', open: async (p) => { await openConnectionPicker(p); await p.getByRole('button', { name: 'Manage Connections' }).click(); } },
  toggled('file-tree', 'files', 'files:tree', `${FRONT} .filetree .node`, true),
  toggled('ports', 'files', 'files:ports', '[data-testid="ports-panel"]'),
  toggled('environment', 'files', 'files:env', loaded('.env-panel'), true),
  toggled('modules', 'files', 'files:modules', loaded('.modules-panel')),
  toggled('plugins', 'system', 'plugins:open', loaded('.plugins-panel', '[data-testid="plugins-load-error"]')),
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
    close: (p) => p.getByTestId('claude-account-card').getByRole('button', { name: 'Close' }).click(),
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

// ---- measuring ------------------------------------------------------------------------------------------------------

interface Found extends Omit<UiFault, 'rule'> { rule: string; config: string; screen: string }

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
  beside: ["process:attach (Process 'ui-sweep-beside' not found)"],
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

/** What the page shows now: measured, and pictured in a review run. What it asks for meanwhile (the phone asks every few seconds) has to be answered too. */
async function look(page: Page, config: string, screen: string, touch: boolean, found: Found[], answered: Answered, forced = false): Promise<void> {
  // The last press decides between finger and mouse (input-mode.svelte.ts), and Playwright's clicks are a mouse's.
  const finger = touch && !page.url().includes('/m/');
  if (finger) await withStore(page, '/src/lib/stores/input-mode.svelte.ts', (m) => m.inputMode.note('touch'));
  // Entrances and the lens header's re-measure land within a couple of frames; nothing here waits on the network.
  await page.waitForTimeout(350);
  if (finger) await expect(page.locator('html')).toHaveAttribute('data-input-mode', 'touch');
  for (const f of await auditUi(page, { touch, secret: SECRET })) found.push({ config, screen, ...f });
  if (!forced) await contrast(page, config, screen, found); // forced colours are the system's own; axe reads the page's
  if (OUT) await picture(page, `${screen}--${config}`);
  await answered();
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

/** The measured `WIDTHxHEIGHTpx` of a small target's `detail`. */
const noSmaller = (detail: string, [width, height]: Size) => {
  const m = /" (\d+)x(\d+)px, next to /.exec(detail);
  return m !== null && Number(m[1]) >= width && Number(m[2]) >= height;
};
const known = (f: Found) => KNOWN.some((k) => k.rule === f.rule && k.what.test(f.what) && (k.detail?.test(f.detail) ?? true) && (!k.least || noSmaller(f.detail, k.least))
  && (k.screens?.test(f.screen) ?? true) && (k.configs?.test(f.config) ?? true));

function settle(name: string, found: Found[], notes: string[]): void {
  const lines = [...new Set(found.filter((f) => !known(f)).map((f) => `${f.rule} | ${f.screen} | ${f.config} | ${f.what} | ${f.detail}`))].sort();
  if (OUT) {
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

/** One browser context for mouse windows and one for touch: the dev server's modules load cold once, not per configuration. */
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

/** The restored window holds the work it is measured with: `desktops` desktops and every terminal started on them, running, `docked` of them in docks. */
async function expectWork(page: Page, desktops: number, terminals: number, docked = 0): Promise<void> {
  await expect(tabs(page), 'the desktops restored').toHaveCount(desktops, { timeout: 60_000 });
  const blocks = page.locator('.execution-block.running-terminal[data-command*="/claude-"]');
  await expect(blocks).toHaveCount(terminals, { timeout: 60_000 })
    .catch(async () => { throw new Error(`${await blocks.count()} of ${terminals} terminals restored and running: ${(await blocks.evaluateAll((all) => all.map((x) => /claude-\w+-?\d*/.exec(x.getAttribute('data-command')!)?.[0]))).sort().join(' ')}`); });
  await expect.poll(() => page.evaluate(async ([d, k]) => {
    const [{ desktopStore }, { dockStore }] = await Promise.all([import(d), import(k)]);
    return desktopStore.desktops.reduce((n: number, x: { id: string }) => n + dockStore.dockedFor(x.id).length, 0);
  }, [DESKTOP, DOCK] as const), { message: 'the terminals in docks', timeout: 60_000 }).toBe(docked);
}

// ---- the work on screen ---------------------------------------------------------------------------------------------

const NAMES = [
  'payments-service quarterly reconciliation rewrite v2 (do not merge)',
  'web',
  'infrastructure/terraform/modules/eu-central-1/kubernetes-node-groups',
];
const RAW = '--config=/srv/checkouts/payments-service/config/production.eu-central-1.yaml --dangerously-skip-permissions --resume 5f2c9d1e-7a44-4b0e-9d55-0c1b7e3a9f10';

function scripts(work: string, bc: string) {
  const script = (name: string, title: string, body: string) => {
    const path = join(work, `${name}.sh`);
    writeFileSync(path, `#!/bin/sh\nprintf '\\033]0;%s\\007' '${title}'\n${body}\nexec sleep 3600\n`);
    chmodSync(path, 0o755);
    return path;
  };
  return {
    working: (i: number) => script(`claude-work-${i}`, `Rewriting the quarterly reconciliation job so it survives a restart (${i})`,
      `"${bc}" activity report --state working --status "Editing src/ledger/quarterly/close-books.integration.test.ts" >/dev/null 2>&1\nprintf '\\033[36m●\\033[0m Edit src/ledger/quarterly/close-books.integration.test.ts +41 -7\\n'`),
    asking: (i: number) => script(`claude-ask-${i}`, `Refund guard and its tests (${i})`,
      `printf '\\033[1;33m?\\033[0m Allow Bash: pnpm prisma migrate reset --force --schema=services/reconciliation/prisma/schema.prisma?\\n'\n"${bc}" activity report --state needs-input --evidence "Allow Bash: pnpm prisma migrate reset --force --schema=services/reconciliation/prisma/schema.prisma?" >/dev/null 2>&1`),
    quiet: (i: number) => script(`claude-quiet-${i}`, `orders-migration-${i}`, `"${bc}" activity report --state idle >/dev/null 2>&1\nprintf 'Done. 14 files changed.\\n'`),
    notices: () => script('claude-notices', 'Release checklist', `
"${bc}" notice post --key ui-q1 --title "Which database should the quarterly reconciliation job read from while the primary is being migrated?" --summary "The replica lags by 40 s; the primary is locked for writes." --body "The job reads **2.1 M rows**. close-books.ts opens one connection." --option "replica=The read replica in eu-central-1b:Lags by up to 40 seconds" --option "primary=The primary, after the migration window closes at 2 am" --option "none=Skip this quarter" --recommend replica
"${bc}" notice post --key ui-q2 --title "Merge #1482?" --option yes=Merge --option no="Leave it open" --recommend yes
"${bc}" notice post --key ui-err --severity error --title "Deploy failed: connection to build-farm-eu-central-1b-runner-07 lost" --body "ssh: handshake timeout"
"${bc}" notice post --key ui-ok --title "All 4,012 tests passed" --summary "1m 12s on 3 machines"`),
  };
}

test.describe('ui configurations', () => {
  test.skip(isWindows, 'the terminal scripts are POSIX shell');
  test.setTimeout(3_000_000);
  test.use({ actionTimeout: 10_000 });

  let temp: TestTempDir | undefined;
  let work: string;
  let bc: string;
  test.beforeAll(() => {
    test.setTimeout(360_000);
    if (OUT) mkdirSync(OUT, { recursive: true });
    temp = testTempDir('ui-configs');
    work = temp.path;
    bc = join(work, 'bctl');
    execFileSync('go', ['build', '-o', bc, '.'], { cwd: cliDir, timeout: 300_000, stdio: 'pipe' });
  });
  test.afterEach(closeContexts);
  test.afterAll(async () => {
    await closeAllSessions();
    temp?.dispose();
  });

  /** Names the desktop in front, starts `commands` in its console, and docks `docked` as terminals of its own. */
  async function fill(page: Page, desktopName: string, commands: string[], docked: { command: string; name: string }[] = []): Promise<void> {
    await withStore(page, DESKTOP, (m, n) => m.desktopStore.renameDesktop(m.desktopStore.activeDesktopId, n), desktopName);
    // A short command has a Stop button too while it runs, so the terminals are counted from none, not from what shows.
    const stops = page.locator('.desktop-content:not(.hidden) [data-testid="execution-stop"]');
    let running = 0;
    for (const c of commands) {
      if (c.startsWith('/x ')) running++;
      // A command entered while the console is still busy starting the one before may not start: entered again.
      for (let attempt = 1; ; attempt++) {
        await textarea(page).fill(c);
        await textarea(page).press('Enter');
        if (!c.startsWith('/x ')) break;
        const started = await expect.poll(() => stops.count(), { timeout: 20_000 }).toBeGreaterThanOrEqual(running).then(() => true, () => false);
        if (started) break;
        if (attempt === 3) throw new Error(`did not start: ${c}`);
      }
      await page.waitForTimeout(500);
    }
    // On the dock from the start, so the console stays in front, as a user has it.
    await page.evaluate(async ([d, list]) => {
      const { desktopStore } = await import(d as string);
      for (const t of list as { command: string; name: string }[]) {
        desktopStore.createPtyProcess(desktopStore.activeDesktopId, t.command, [], undefined, { name: t.name, docked: true });
      }
    }, [DESKTOP, docked] as const);
  }

  test('every screen, a dozen agents, long names', async ({ browser, baseURL }) => {
    const found: Found[] = [];
    const notes: string[] = [];
    await closeAllSessions();
    const s = scripts(work, bc);
    const seed = await openWindow(browser, baseURL, { viewport: size(1600, 1000) }, '/?auto-session');
    await fill(seed, NAMES[0], [
      'Get-ChildItem / | Select-Object -First 12', 'Get-Item /no/such/path/services/reconciliation/src/ledger/quarterly/close-books.ts',
      `/x ${s.working(1)} ${RAW}`, `/x ${s.asking(1)} ${RAW}`, `/x ${s.notices()}`,
    ], [
      { command: s.working(2), name: NAMES[2] }, { command: s.asking(2), name: 'claude' }, { command: s.quiet(1), name: 'codex: a very long name for a docked terminal' },
    ]);
    await addDesktop(seed);
    await fill(seed, NAMES[1], [`/x ${s.quiet(2)}`, `/x ${s.working(3)}`, `/x ${s.asking(3)} ${RAW}`]);
    await addDesktop(seed);
    await fill(seed, NAMES[2], [`/x ${s.working(4)} ${RAW}`, `/x ${s.quiet(3)}`, `/x ${s.quiet(4)}`]);
    await tabs(seed).first().click();
    await seed.waitForTimeout(3_000);
    await seed.close();

    for (const config of CONFIGS) {
      const forced = config.context.forcedColors === 'active';
      const touch = config.touch === true;
      let page: Page | undefined;
      try {
        page = await openWindow(browser, baseURL, config.context);
        const p = page;
        await expectWork(p, NAMES.length, 12, 3); // the other nine in the consoles
        await tabs(p).first().click();
        await applyPrefs(p, config.prefs ?? {});
        for (const screen of SCREENS.filter((x) => x.in.includes(config.screens)
          // Showing a view opens the rail, which is what this configuration has folded.
          && !(config.prefs?.rail === 'folded' && (x.id.startsWith('rail-') || x.id === 'desktop-menu')))) {
          await test.step(`${config.id}: ${screen.id}`, async () => {
            try {
              const answered = await openScreen(p, screen);
              await look(p, config.id, screen.id, touch, found, answered, forced);
            } catch (e) {
              notes.push(`${config.id} ${screen.id}: ${firstLine(e)}`);
              if (OUT) await picture(p, `FAILED-${screen.id}--${config.id}`).catch(() => undefined);
            }
            await closeScreen(p, screen).catch((e) => { notes.push(`${config.id} ${screen.id}, closing: ${firstLine(e)}`); });
          });
        }
      } catch (e) {
        notes.push(`${config.id}: ${firstLine(e)}`);
      } finally {
        await done(page, config.id, notes);
      }
    }

    for (const phone of PHONES) {
      const context = await browser.newContext({ ...phone.context, baseURL });
      const page = await context.newPage();
      watchRequests(page);
      page.setDefaultTimeout(20_000);
      page.setDefaultNavigationTimeout(180_000);
      const step = async (id: string, open: () => Promise<unknown>) => {
        const answered = fromHere(page, id);
        try { await open(); await answered(); await look(page, phone.id, id, true, found, answered); } catch (e) {
          notes.push(`${phone.id} ${id}: ${firstLine(e)}`);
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
    }
    settle('work', found, notes);
  });

  test('a first run: nothing set up, nothing connected', async ({ browser, baseURL }) => {
    const found: Found[] = [];
    const notes: string[] = [];
    await closeAllSessions();
    for (const c of CONFIGS.filter((x) => x.screens !== 'main')) {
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
        await look(page, c.id, 'first-run', c.touch === true, found, answered, c.context.forcedColors === 'active');
      } catch (e) { notes.push(`${c.id} first-run: ${firstLine(e)}`); }
      await done(page, c.id, notes);
    }
    settle('first-run', found, notes);
  });

  test('forty terminals on ten desktops', async ({ browser, baseURL }) => {
    const found: Found[] = [];
    const notes: string[] = [];
    await closeAllSessions();
    const s = scripts(work, bc);
    const seed = await openWindow(browser, baseURL, { viewport: size(1600, 1000) }, '/?auto-session');
    for (let d = 0; d < 10; d++) {
      if (d > 0) await addDesktop(seed);
      const kinds = [s.working(d), s.quiet(d), d % 3 === 0 ? s.asking(d) : s.quiet(d + 10), s.working(d + 10)];
      await fill(seed, `${NAMES[d % 3]} ${d + 1}`, kinds.map((k) => `/x ${k} ${RAW}`));
    }
    await seed.waitForTimeout(2_000);
    await seed.close();
    for (const c of CONFIGS.filter((x) => ['tablet-1280x800-touch-dark', 'scaled200-960x540-dark', 'half-683x728-light', 'ultrawide-3440x1440-dark'].includes(x.id))) {
      let page: Page | undefined;
      try {
        page = await openWindow(browser, baseURL, c.context);
        await expectWork(page, 10, 40);
        for (const screen of SCREENS.filter((x) => ['rail-sessions', 'rail-inbox', 'overview', 'goto'].includes(x.id))) {
          try {
            const answered = await openScreen(page, screen);
            await look(page, c.id, `forty-${screen.id}`, c.touch === true, found, answered);
          } catch (e) { notes.push(`${c.id} forty-${screen.id}: ${firstLine(e)}`); }
          await closeScreen(page, screen).catch((e) => { notes.push(`${c.id} forty-${screen.id}, closing: ${firstLine(e)}`); });
        }
      } catch (e) {
        notes.push(`${c.id} forty: ${firstLine(e)}`);
      } finally {
        await page?.close();
      }
    }
    settle('forty', found, notes);
  });
});
