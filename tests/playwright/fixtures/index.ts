import type { Page, Locator, Browser, BrowserContext } from "@playwright/test";
import { test, expect } from "@playwright/test";
import { resolve } from "node:path";
import { getPlaywrightBuildLayout } from "./build-layout";
import { E2E_INSTANCE, FIXTURE_SERVER_DIR } from "./remote-layout";
import { backendWsOptions, unauthorized } from './dev-token';

/**
 * Platform detection for test skip logic (WSL/Docker fixtures, etc.).
 * NOTE: This detects the *test runner* OS, not the backend OS.
 * When running tests from WSL against a Windows backend, this is "linux"
 * even though PowerShell commands execute on Windows.
 */
export const isWindows = process.platform === "win32";

/**
 * Cross-platform PowerShell path expressions.
 * These use .NET APIs that work on both Windows and Linux PowerShell,
 * avoiding the mismatch when the test runner OS differs from the backend OS
 * (e.g., Playwright running in WSL against a Windows PowerShell backend).
 */
export const PS_TEMP_DIR = "([IO.Path]::GetTempPath().TrimEnd([IO.Path]::DirectorySeparatorChar))";
export const PS_HOME_DIR = "$HOME";
export const PS_ROOT_DIR = "([IO.Path]::GetPathRoot((Get-Location)))";

/**
 * Locators for common UI elements.
 */

// Scope selectors to the active desktop (.desktop-content:not(.hidden)) so that
// hidden desktops' duplicate elements don't cause strict-mode violations.
const active = '.desktop-content:not(.hidden) ';

export const textarea = (page: Page): Locator =>
  page.locator(`${active}.command-input textarea`);

export const outputBlock = (page: Page): Locator =>
  page.locator(`${active}.output-block`);


/**
 * A PTY that is CURRENTLY RUNNING.
 *
 * `xtermContainer` matches any terminal, including one whose process has exited — an inline
 * PTY stays on screen after exit as a completed execution, it does not disappear the way the
 * old full-screen overlay did. So "no PTY is active" cannot be expressed as "no xterm is
 * visible": that is never true again once a PTY has run. `InlinePtyTerminal` marks a finished
 * one with `.exited`, which is what makes the distinction available here.
 */
export const activePty = (page: Page): Locator =>
  page.locator(`${active}.inline-pty:not(.exited) .xterm, ${active}.pty-terminal:not(.exited) .xterm`);

/** The terminals on screen. One of a process that is not in front stays mounted in a parked slot: not that one. */
export const xtermContainer = (page: Page): Locator =>
  page.locator(`${active}.pty-terminal .xterm:not(.exec-slot.parked *), ${active}.inline-pty .xterm:not(.exec-slot.parked *)`);

export const statusBar = (page: Page): Locator => page.locator(".status-bar");

/**
 * The DOCK — the right rail that holds docked processes and, among them, the work running in the
 * background: commands, PowerShell jobs, terminals no desktop shows ({@link workItems}); tasks have
 * a column of their own. Not the desktop switcher `<nav class="sidebar">` ({@link desktopSidebar}).
 * `resetAppState` puts it away, and put away it stays away (dock.svelte.ts) until the user asks:
 * the status bar's ⋯ ({@link showDock}), Ctrl+Shift+F, or docking something from the UI. A job, a
 * task or a background command arriving does not bring it back.
 */
export const sidebar = (page: Page): Locator => page.locator("aside.dock-sidebar");

/** Background work as the dock draws it: a miniature or an icon each. A clean finish is not drawn; the dock's ⋯ menu lists it. */
export const workItems = (page: Page): Locator => sidebar(page).getByTestId("dock-work-item");

/** Brings the dock out the way a user does — the status bar's ⋯ > Show the dock — unless it is already showing. */
export async function showDock(page: Page): Promise<void> {
  const rail = sidebar(page);
  if (await rail.isVisible().catch(() => false)) return;
  await statusMenu(page, "dock");
  await expect(rail).toBeVisible({ timeout: 5_000 });
}

/** The dock with its Tasks column in full, which starts as a strip. The desktop must have a task. */
export async function showTasks(page: Page): Promise<void> {
  await showDock(page);
  const tasks = sidebar(page).getByTestId("dock-tasks");
  await expect(tasks).toBeVisible({ timeout: 10_000 });
  const strip = tasks.getByTestId("dock-tasks-expand");
  if (await strip.isVisible().catch(() => false)) await strip.click();
  await expect(tasks).toHaveAttribute("data-mode", "shown", { timeout: 5_000 });
}

/** Opens the ⋯ menu of one item of background work and presses one of its lines (`stop`, `remove`, `show`, `open`, `view`). */
export async function workMenu(page: Page, item: Locator, line: "open" | "show" | "view" | "stop" | "remove"): Promise<void> {
  await item.getByTestId("dock-tile-menu").click();
  await page.getByTestId(`dock-work-${line}`).click();
}

/** Ends the background work earlier tests left running, and drops what finished (the page is the worker's). The dock must be showing. */
export async function clearBackgroundWork(page: Page): Promise<void> {
  const accept = (d: import("@playwright/test").Dialog) => void d.accept();
  page.on("dialog", accept);
  try {
    for (let n = await workItems(page).count(); n > 0; n = await workItems(page).count()) {
      const id = await workItems(page).first().getAttribute("data-process-id");
      const item = workItems(page).and(page.locator(`[data-process-id="${id}"]`));
      await workMenu(page, item, (await item.getAttribute("data-state")) === "running" ? "stop" : "remove");
      await expect(item).toHaveCount(0, { timeout: 15_000 });
    }
  } finally {
    page.off("dialog", accept);
  }
  await sidebar(page).getByTestId("dock-view-menu").click();
  const finished = page.getByTestId("dock-menu-clear-finished");
  if (await finished.isVisible().catch(() => false)) await finished.click();
  else await page.keyboard.press("Escape");
  await expect(page.getByTestId("dock-menu-clear-finished")).toHaveCount(0);
}

/** The desktop switcher — `<nav class="sidebar">`, the thing the prefix key then b (Ctrl+B b) collapses. */
export const desktopSidebar = (page: Page): Locator => page.locator("nav.sidebar");

/**
 * The rail's lens tab for Desktops (`role=tablist aria-label="Sidebar view"`). Absent on a
 * collapsed rail, which shows the Desktops list alone.
 */
export const sessionsLens = (page: Page): Locator =>
  desktopSidebar(page).locator('[data-testid="rail-lenses"] [data-lens="sessions"]');

/**
 * The desktops list — the Desktops lens's panel. Every desktop-row query goes through here, so
 * when other lenses exist (Inbox, Projects) a row is never matched in a panel that is not showing.
 */
export const sessionsList = (page: Page): Locator =>
  desktopSidebar(page).locator("#rail-panel-sessions .tab-bar");

/** Shows the Desktops lens if the rail is expanded on another one. A no-op today: it is the only lens. */
export async function selectSessionsLens(page: Page): Promise<void> {
  const lens = sessionsLens(page);
  if ((await lens.count()) === 0) return;
  if ((await lens.getAttribute("aria-selected")) !== "true") await lens.click();
}

export const envPanel = (page: Page): Locator => page.locator(".env-panel");

export const modulesPanel = (page: Page): Locator =>
  page.locator(".modules-panel");

export const pluginsPanel = (page: Page): Locator =>
  page.locator(".plugins-panel");

/**
 * Tab-related locators.
 */

export const tabs = (page: Page): Locator => sessionsList(page).locator(".tab");

export const activeTab = (page: Page): Locator =>
  sessionsList(page).locator(".tab.active");

/**
 * Unfolds the active desktop in the rail, so its process rows
 * (`.children[data-active] [data-testid="process-row"]`) exist to count and click. The rail starts
 * folded after a reload (rail spec §5.3) and unfolds by itself only on the crossing from one
 * process to two, so a desktop that already holds several shows no rows. Retried: right after a
 * reload the desktop may not have its processes yet, and a desktop with no children ignores
 * ArrowRight.
 */
export async function unfoldActiveDesktop(page: Page): Promise<void> {
  const selected = '[role="treeitem"][aria-selected="true"]';
  await expect(async () => {
    const folded = page.locator(`${selected}[aria-expanded="false"]`);
    if (await folded.count()) {
      await folded.first().focus();
      await page.keyboard.press("ArrowRight");
    }
    await expect(page.locator(`${selected}[aria-expanded="true"]`)).toHaveCount(1, { timeout: 1_000 });
  }).toPass({ timeout: 30_000 });
}

/**
 * The active desktop with ONE shell on it, in front: resetAppState, then every other process ended.
 * resetAppState removes the desktops a spec added but keeps the processes it added to the first one, and the
 * worker page is shared, so a spec that counts processes or picks "the next one" found another spec's shells
 * there. For the worker page only: on a page whose front is remote this would end the worker page's own shell.
 */
export async function leaveOneShell(page: Page): Promise<void> {
  await resetAppState(page);
  await expect(async () => {
    const left = await page.evaluate(async () => {
      const { desktopStore: s } = (await import("/src/lib/stores/desktop.svelte.ts" as string)) as {
        desktopStore: {
          activeDesktop?: { id: string; foregroundProcessId: string | null; processes: { id: string; type: string }[] };
          foregroundProcess(desktopId: string, processId: string): void;
          killProcess(desktopId: string, processId: string): void;
        };
      };
      const d = s.activeDesktop;
      const shells = d?.processes.filter((p) => p.type === "powershell") ?? [];
      const keep = shells.find((p) => p.id === d!.foregroundProcessId) ?? shells[0];
      if (!d || !keep) return "no shell on the active desktop";
      s.foregroundProcess(d.id, keep.id);
      for (const p of d.processes) if (p.id !== keep.id) s.killProcess(d.id, p.id);
      return s.activeDesktop?.processes.length;
    });
    expect(left).toBe(1);
  }).toPass({ timeout: 60_000 });
  await expect(textarea(page)).toHaveAttribute("placeholder", /Enter command/, { timeout: 30_000 });
}

export const newTabButton = (page: Page): Locator =>
  page.locator(".tab-new");

/**
 * Clicks "+ New" and, when saved profiles turn that into the connection picker, chooses
 * "Local Terminal" — the one desktop-creating click that behaves the same with or without
 * profiles in the E2E database. Use this, not `newTabButton(page).click()`, unless the test is
 * about the picker itself.
 */
export async function clickNewDesktop(page: Page): Promise<void> {
  // One console per desktop (docs/features/cli.md): "+" makes the desktop at once and asks only for its name; Esc
  // keeps the default name.
  await newTabButton(page).click();
  const prompt = page.getByTestId("new-desktop-prompt");
  if (await prompt.isVisible({ timeout: 3_000 }).catch(() => false)) {
    await page.keyboard.press("Escape");
    await expect(prompt).toHaveCount(0, { timeout: 5_000 });
  }
}

/**
 * The connection picker (Host box, saved profiles, Manage Connections…). The rail's "+" makes a desktop now; the
 * picker is reached from the console's target dialog, "Connect to another machine…".
 */
export async function openConnectionPicker(page: Page): Promise<void> {
  await page.locator('.desktop-content:not(.hidden) [data-testid="console-target"]').click();
  await page.getByTestId("console-target-dialog").getByRole("gridcell", { name: "Connect to another machine…" }).click();
  await expect(page.locator(".picker-popover")).toBeVisible({ timeout: 5_000 });
}


/**
 * Closes every machine a test added to a console (the Connection picker adds a picked host to the current console,
 * docs/features/cli.md) and puts each console's target back on its home machine. Cleanup only: what a spec asserts
 * about adding, cancelling or closing a machine it drives through the target dialog. Desktop 1 outlives every spec,
 * so a machine left in its console would change what the next spec's target button and dialog show.
 */
export async function removeConsoleMachines(page: Page): Promise<void> {
  await page.evaluate(async () => {
    const d = (await import("/src/lib/stores/desktop.svelte.ts" as string)) as { desktopStore: { desktops: { processes: unknown[] }[] } };
    const c = (await import("/src/lib/stores/console.svelte.ts" as string)) as {
      cliOf(desktop: unknown): unknown;
      consoleStore: {
        machinesOf(cli: unknown): { hostKey: string; home: boolean }[];
        closeMachine(cli: unknown, hostKey: string): Promise<unknown>;
        setTarget(cli: unknown, hostKey: string | null, shell: null): Promise<unknown>;
      };
    };
    for (const desktop of d.desktopStore.desktops) {
      const cli = c.cliOf(desktop);
      if (!cli) continue;
      const machines = c.consoleStore.machinesOf(cli);
      for (const m of machines) if (!m.home) await c.consoleStore.closeMachine(cli, m.hostKey);
      const home = machines.find((m) => m.home);
      if (home && machines.length > 1) await c.consoleStore.setTarget(cli, home.hostKey, null);
    }
  }).catch(() => {});
}

/**
 * Opens a new desktop and connects it, for a local session (no uri) or a connection uri.
 *
 * The "+" button has two behaviours: with no profiles it creates a desktop outright; with any
 * profile present it opens the connection picker popover instead, and a click on the newest tab
 * then lands on the popover's backdrop and hangs. Every spec used to carry its own copy of the
 * first behaviour, written when the E2E database had no profiles; the profile specs (and an
 * SSH-config import) leave profiles behind, so the copies hung on whichever run came after them.
 * This handles both: the popover's "Local Terminal" item creates the desktop, and a uri is then
 * typed into the new desktop's connection autocomplete exactly as before.
 */
export async function addDesktop(page: Page, connectionUri?: string, readyTimeoutMs = 60_000): Promise<void> {
  const remoteUri = connectionUri ? remoteUriIn(connectionUri) : null;
  if (remoteUri) widenForRemoteConnect(readyTimeoutMs);
  const before = await tabs(page).count();
  if (remoteUri) {
    // A desktop owned by that host, made the programmatic way ("New desktop on …"): the rail's "+" makes a desktop
    // on this computer now, and a machine typed in its picker joins the current console instead.
    await page.evaluate(async (uri) => {
      const m = (await import("/src/lib/stores/host-desktops.svelte.ts" as string)) as { hostDesktopsStore: { createOn(uri: string): string } };
      m.hostDesktopsStore.createOn(uri);
    }, remoteUri);
  } else {
    await clickNewDesktop(page);
  }

  await expect(tabs(page)).toHaveCount(before + 1, { timeout: 10_000 });
  await tabs(page).nth(before).click();
  await expect(tabs(page).nth(before)).toHaveClass(/active/, { timeout: 5_000 });

  const autocomplete = page.locator(".autocomplete-input");
  if (await autocomplete.isVisible({ timeout: 3_000 }).catch(() => false)) {
    await autocomplete.fill(connectionUri || "local");
    await autocomplete.press("Enter");
  }

  if (remoteUri) await expectActiveTabOn(page, remoteUri, readyTimeoutMs);
  await expect(textarea(page)).toHaveAttribute("placeholder", /Enter command/, {
    timeout: readyTimeoutMs,
  });
}

/** The remote connection URI named in a page URL or a bare URI, or null for a local session. */
function remoteUriIn(urlOrUri: string): string | null {
  const m = /(wsl|workspace|ssh|psremote):\/\/[^&\s]+/i.exec(decodeURIComponent(urlOrUri));
  return m ? m[0] : null;
}

/**
 * A remote session's FIRST connect after a rebuild deploys the payload and cold-starts the
 * daemon and its PowerShell host: measured 25-60s on WSL, more on a cold distro. Every spec
 * that opened one used to pay that against the 30s default test/hook timeout, so the first
 * WSL/SSH spec of a run failed its beforeAll and the whole describe was skipped — a harness
 * failure that reads as a product one. Widen the running test or hook; a local session keeps
 * the default, because a slow local connect IS a defect.
 */
function widenForRemoteConnect(connectBudgetMs: number): void {
  try {
    const info = test.info();
    if (info.timeout > 0 && info.timeout < connectBudgetMs + 30_000) test.setTimeout(connectBudgetMs + 30_000);
  } catch { /* outside a test or hook — nothing to widen */ }
}

/**
 * Waits until the ACTIVE tab's connection badge names the host of `remoteUri` — i.e. the
 * desktop's foreground process is bound to that remote session manager, not to the local
 * session it may have started on. `DesktopSidebar.getDesktopConnectionInfo` renders the badge
 * as `<KIND> <uri without scheme>`.
 */
async function expectActiveTabOn(page: Page, remoteUri: string, timeoutMs: number): Promise<void> {
  try {
    await expectActiveTabOnInner(page, remoteUri, timeoutMs);
  } catch (err) {
    // The page snapshot shows only the foreground. Say where the auto-session tab went: whether it
    // exists, on which desktop, whether it has a session, and what is in front.
    const state = await describeDesktops(page);
    throw new Error(`${err instanceof Error ? err.message : String(err)}\n[desktops] ${state}`);
  }
}

/** The desktop store as one line per desktop: processes with kind, source, session and status, and the foreground. */
export async function describeDesktops(page: Page): Promise<string> {
  return page.evaluate(async () => {
    const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
      desktopStore: {
        activeDesktopId: string | null;
        desktops: Array<{
          id: string; name: string; foregroundProcessId: string | null;
          processes: Array<{ id: string; type: string; state: string; sessionManagerId?: string; sessionId?: string;
            connectionStatus?: string; source?: { kind: string; uri?: string } }>;
        }>;
      };
    };
    const store = ds.desktopStore;
    return JSON.stringify({
      active: store.activeDesktopId,
      desktops: store.desktops.map((d) => ({
        id: d.id, name: d.name, fg: d.foregroundProcessId,
        processes: d.processes.map((p) => ({
          id: p.id, type: p.type, state: p.state, sm: p.sessionManagerId ?? null, session: p.sessionId ?? null,
          status: p.connectionStatus ?? null, source: p.source?.uri ?? p.source?.kind ?? null,
        })),
      })),
    });
  }).catch((e: unknown) => `unavailable: ${e instanceof Error ? e.message : String(e)}`);
}

async function expectActiveTabOnInner(page: Page, remoteUri: string, timeoutMs: number): Promise<void> {
  // The badge is absent for a local session and `<KIND> <host>` otherwise. Its presence is
  // the proof; neither half is matched, because the kind label is the session manager's
  // (`workspace://` connects as `ssh`) and an SSH alias may render resolved.
  await expect(
    activeTab(page).locator(".connection-badge"),
    `active tab never bound to ${remoteUri}`
  ).toHaveText(/\S/, { timeout: timeoutMs });

  // The desktop badge is the DESKTOP's: it names the first remote process on it, whichever that
  // is. A restored Desktop 1 that already holds a tab on another host (the E2E instance keeps its
  // layout between specs) shows a badge at once, and the fixture then typed into whatever the
  // foreground was — a restored WSL tab — while the auto-session was still connecting. The status
  // bar names the FOREGROUND process's own host, so that is where the proof has to come from.
  const name = hostNameIn(remoteUri);
  if (name) {
    await expect(
      foregroundHostLabel(page),
      `foreground process never bound to ${remoteUri}`
    ).toHaveText(hostLabelPattern(name), { timeout: timeoutMs });
  }
}

/**
 * The name a remote URI reaches its host by: the SSH alias or host without user and port
 * (`workspace://testuser@beagle-test-ssh:2232` -> `beagle-test-ssh`), the WSL distro
 * (`wsl://beagle-e2e` -> `beagle-e2e`). Empty for the default distro (`wsl://`).
 */
export function hostNameIn(remoteUri: string): string {
  return remoteUri
    .replace(/^[a-z]+:\/\//i, "")
    .replace(/[?/].*$/, "")
    .replace(/^[^@]*@/, "")
    .replace(/:\d+$/, "");
}

/**
 * What the status bar shows for a host reached by `name`. The page names a COMPUTER, never the
 * URI it was reached at (`hostLabelOf`, AGENTS.md "What a computer is called"): `beagle-test-ssh`
 * for `testuser@beagle-test-ssh`, `<this computer> (WSL beagle-e2e)` for a distro, and the user or
 * port only when two keys reach a computer of the same name (`testuser@beagle-test-ssh`,
 * `beagle-test-ssh (:2232)`). So the name must appear as a whole token: `beagle-test-ssh` must
 * not match `beagle-test-ssh-nodotnet`, and this computer's own name (a local foreground) never
 * contains it.
 */
export function hostLabelPattern(name: string): RegExp {
  const escaped = name.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
  return new RegExp(`(^|[\\s@(])${escaped}($|[\\s:)])`, "i");
}

/**
 * The status bar's ⋯ menu (App.svelte): the dock, the file tree, plugins, modules, environment and
 * New session live there since the bar was pared down. Opens the menu and picks the item.
 */
export type StatusMenuItem = "new" | "filetree" | "dock" | "plugins" | "modules" | "env" | "background" | "ports" | "switch-process";

/**
 * The machine the FOREGROUND process runs on, as its pane header names it (core-state UI: every tile and pane header
 * names its machine; the status bar no longer describes the foreground). The lone pane's header when one pane shows,
 * else the focused pane's.
 */
export function foregroundHostLabel(page: Page): Locator {
  const active = ".desktop-content:not(.hidden) ";
  return page
    .locator(`${active}[data-testid="lone-pane-title"] [data-testid="pty-host"], ${active}.tile-row.focused [data-testid="pty-host"]`)
    .first();
}

export async function statusMenu(page: Page, item: StatusMenuItem): Promise<void> {
  const menu = page.getByTestId("status-more-menu");
  if (!(await menu.isVisible().catch(() => false))) await page.getByTestId("status-more").click();
  await expect(menu).toBeVisible({ timeout: 3_000 });
  // Bounded: with something over the entry, or the menu gone, a click waits for as long as the test may take, and
  // the failure then names whatever ran last instead of what was in the way.
  await menu.getByTestId(`status-menu-${item}`).click({ timeout: 10_000 });
  await expect(menu).toBeHidden({ timeout: 3_000 });
}

/**
 * Answers the shutdown question (ShutdownDesktopDialog). Every shutdown of a desktop that holds
 * something asks it; an empty one goes unasked, so a spec must know which it has.
 */
export async function answerShutdown(page: Page, answer: "confirm" | "keep" = "confirm"): Promise<void> {
  const dialog = page.getByTestId("shutdown-desktop-dialog");
  await expect(dialog).toBeVisible({ timeout: 15_000 });
  await dialog.getByTestId(`shutdown-desktop-${answer}`).click();
  await expect(dialog).toHaveCount(0, { timeout: 5_000 });
}

/**
 * The app menu (≡, top left of the rail; AppMenu.svelte): Settings, shortcuts, help, the active
 * desktop's Close and Shut down, the update row, Report a problem, Send feedback, and Reload / Exit /
 * Close all. Opens it and picks the item by its test id (`app-menu-settings`, `app-reload`, ...).
 */
export type AppMenuItem =
  | "settings" | "shortcuts" | "help" | "desktop-close" | "desktop-shutdown" | "build" | "update" | "report" | "feedback"
  | "reload" | "exit" | "close-all";

export async function appMenu(page: Page, item: AppMenuItem): Promise<void> {
  const menu = page.getByTestId("app-menu-list");
  if (!(await menu.isVisible().catch(() => false))) await page.getByTestId("app-menu").click();
  await expect(menu).toBeVisible({ timeout: 3_000 });
  const testId = ["reload", "exit", "close-all"].includes(item) ? `app-${item}` : `app-menu-${item}`;
  await menu.getByTestId(testId).click();
}

/** Opens Settings the way a user does, from the app menu, and waits for the dialog. */
export async function openSettings(page: Page): Promise<void> {
  await appMenu(page, "settings");
  // The first open loads the settings code, over 50 files from the dev server: 7s measured on a busy machine.
  await expect(page.getByRole("dialog", { name: /Settings/i })).toBeVisible({ timeout: 30_000 });
}

/** A ⋯ menu item as a button: `click()` opens the menu and picks it. */
const statusMenuButton = (page: Page, item: StatusMenuItem) => ({ click: () => statusMenu(page, item) });

export const sidebarToggleBtn = (page: Page) => statusMenuButton(page, "dock");

export const envBtn = (page: Page) => statusMenuButton(page, "env");

export const modBtn = (page: Page) => statusMenuButton(page, "modules");

export const plgBtn = (page: Page) => statusMenuButton(page, "plugins");

/**
 * Completion-related locators.
 */

export const phantomText = (page: Page): Locator =>
  page.locator(`${active}.phantom-text`);

export const completionDropdown = (page: Page): Locator =>
  page.locator(`${active}.completion-dropdown`);

export const ptyHeader = (page: Page): Locator =>
  page.locator(`${active}.pty-header, ${active}.execution-block:has(.inline-pty) .command-header`);

/**
 * File editor overlay locators.
 */
export const fileEditor = (page: Page): Locator => page.locator(`${active}.file-editor`);

export const editorHeader = (page: Page): Locator =>
  page.locator(`${active}.editor-header`);

export const editorCloseBtn = (page: Page): Locator =>
  page.locator(`${active}.editor-btn.close-btn`);

export const editorSaveBtn = (page: Page): Locator =>
  page.locator(`${active}.editor-btn.save-btn`);

export const editorContainer = (page: Page): Locator =>
  page.locator(`${active}.editor-container`);

/**
 * Claude chat overlay locators.
 *
 * Scoped to `.claude-layer` (OverlayStack) because the panel body is the shared
 * `.ai-chat` component, which ACP (and a legacy read-only Copilot transcript) also render. There is no `.claude-chat`
 * element — that class died with the AiChat extraction, and because every /claude spec
 * turned a failed assertion into test.skip(), the dead selector read as "Claude is not
 * configured" instead of as a broken locator. It hid the whole feature for months.
 */
export const claudeChat = (page: Page): Locator =>
  page.locator(`${active}.claude-layer .ai-chat`);

export const chatHeader = (page: Page): Locator => page.locator(`${active}.chat-header`);

export const chatMessages = (page: Page): Locator => page.locator(`${active}.messages`);

export const chatInputArea = (page: Page): Locator =>
  page.locator(`${active}.input-area`);

export const chatCloseBtn = (page: Page): Locator =>
  page.locator(`${active}.claude-layer .ai-chat .close-btn`);

/**
 * ACP chat overlay locators.
 *
 * Scoped to their own overlay layer. An unscoped `.ai-chat` matches whichever chat is open —
 * Claude or ACP — so an ACP assertion could pass against a Claude panel, and a
 * strict-mode violation was one open panel away.
 */
export const acpChat = (page: Page): Locator =>
  page.locator(`${active}.acp-layer .ai-chat`);

export const acpChatCloseBtn = (page: Page): Locator =>
  page.locator(`${active}.acp-layer .ai-chat .close-btn`);

export const acpChatHeader = (page: Page): Locator =>
  page.locator(`${active}.acp-layer .chat-header`);

export const acpChatMessages = (page: Page): Locator =>
  page.locator(`${active}.acp-layer .messages`);

export const acpChatInput = (page: Page): Locator =>
  page.locator(`${active}.acp-layer .input-area textarea`);

/**
 * Connection picker locators (empty desktop state).
 */
export const autocompleteInput = (page: Page): Locator =>
  page.locator(".autocomplete-input");

/**
 * The placeholders of a command input that is disabled because what is in front of the desktop is not
 * a session (`getPlaceholder` in src/lib/utils/placeholder.ts): a chat, a terminal tile, a web page,
 * or nothing. None of them goes away by itself — only picking a session tab ends it.
 */
const FRONT_IS_NOT_A_SESSION = / is in front — pick a session tab|No session in front/;

/**
 * Waits for the active desktop's command input to take a command, and fails at once, saying why,
 * when it cannot because something other than a session is in front. `fill` on a disabled input
 * waits for the whole test timeout and reports only "element is not visible" (583 retries over
 * 300s in mobile-held-consent, behind a chat an earlier spec left on the shared page). A session
 * still connecting ("Connecting...", a remote stage) is waited for, as `fill` would have.
 */
async function expectInputTakesCommands(page: Page, command: string, timeoutMs = 30_000): Promise<void> {
  const ta = textarea(page);
  const deadline = Date.now() + timeoutMs;
  for (;;) {
    if (await ta.isEnabled({ timeout: 1_000 }).catch(() => false)) return;
    const placeholder = (await ta.getAttribute("placeholder", { timeout: 1_000 }).catch(() => null)) ?? "";
    if (FRONT_IS_NOT_A_SESSION.test(placeholder)) {
      throw new Error(
        `runCommand("${command}"): the command input is disabled — "${placeholder}". ` +
        "Something an earlier test left is in front of the desktop; start the spec from resetAppState(page) " +
        "(or select a session tab) before typing.");
    }
    if (Date.now() > deadline) {
      throw new Error(`runCommand("${command}"): the command input stayed disabled for ${timeoutMs / 1000}s ("${placeholder}").`);
    }
    await page.waitForTimeout(250);
  }
}

/**
 * Helper to run a command and wait for completion.
 * Fills the textarea, presses Enter, waits for a new execution to appear, waits for the daemon
 * to have STARTED it, then waits for the session to read idle again (command finished).
 */
export async function runCommand(page: Page, command: string): Promise<void> {
  const ta = textarea(page);
  const pending = page.locator(`${active}.execution-block[data-execution-id^="pending-"]`);
  const shownIds = () => page.locator(`${active}.execution-block`)
    .evaluateAll((blocks) => blocks.map((b) => b.getAttribute("data-execution-id") ?? ""));
  const before = await shownIds();
  const pendingBefore = await pending.count();
  await expectInputTakesCommands(page, command);
  await ta.fill(command);
  await ta.press("Enter");
  // Wait for the new execution to appear (command submitted). By id, not by how many blocks are shown: past twelve
  // finished rows the list folds the oldest away (console-list.ts), so when a terminal ends just before Enter the
  // count never reaches one more than before. An older `pending-…` block that gets its real id is not a new one.
  // At least one: a command can add more, as a `/workspace` that fails adds the entry saying why.
  await expect
    .poll(async () => {
      const now = await shownIds();
      const renamed = before.filter((id) => id.startsWith("pending-") && !now.includes(id)).length;
      return now.filter((id) => !before.includes(id)).length - renamed;
    }, { timeout: 15_000, message: `"${command}" added no block` })
    .toBeGreaterThan(0);
  // ...and for the daemon to have started it. A submitted command is a `pending-…` block until
  // `sm:exec:started`, and the placeholder below still reads "Enter command" in that window — so
  // on a cold session this helper returned before the command ran: `Set-Location` then `/acp`
  // started the agent in $HOME, `Set-Content` then `/edit` opened an empty file. Counted against
  // `pendingBefore` so a block an earlier test left pending cannot hang this one.
  await expect
    .poll(() => pending.count(), { timeout: 30_000, message: `"${command}" was never started by the daemon` })
    .toBeLessThanOrEqual(pendingBefore);
  // Wait for command to complete — the textarea stays enabled during execution
  // (allowing command queueing), so we check the placeholder instead.
  // "Enter command" means the session is idle; "Running" means still executing.
  await expect(ta).toHaveAttribute("placeholder", /Enter command/, {
    timeout: 30_000,
  });
}

/**
 * Locator for any output content within executions (text, objects, errors, info).
 */
export const executionOutput = (page: Page): Locator =>
  page.locator(`${active}:is(.output-block, .object-table-wrapper, .fallback-row, .error-message, .info-message, .no-output)`);

/**
 * Which pages hold a session that a later `closeAllSessions()` has ended underneath them.
 *
 * `closeAllSessions` is a backend-wide reset: it `sm.disconnect`s every session manager and
 * unregisters every session context the GUI backend holds — including the one behind the
 * worker-scoped `localPage` (fixtures/shared.ts), which stays open across spec files. The page
 * is never told: its WebSocket stays up, so the frontend never re-sends `createSession`, and it
 * goes on addressing a session manager id the backend no longer knows. Requests that route
 * through the context manager then refuse it — `/acp` answers "The session this agent was asked
 * to run in is not connected" — and every serial test after the first fails or never runs.
 * That is how `acp.spec.ts` failed in the full suite and passed alone: `acp-agents.spec.ts`
 * created the worker page, `acp-ssh.spec.ts`'s beforeAll reset the backend, and `acp.spec.ts`
 * reused the page. No product path does this (a real backend restart drops the socket, and the
 * page re-registers on reconnect), so the repair belongs to the fixture that caused it.
 *
 * Kept on globalThis so every spec file in the worker sees one counter regardless of how the
 * test loader instantiates this module.
 */
type SessionEstablishment = { url: string; generation: number };
const e2eSessionState: { closeAllGeneration: number; pages: WeakMap<Page, SessionEstablishment> } =
  ((globalThis as any).__beagleE2eSessionState ??= {
    closeAllGeneration: 0,
    pages: new WeakMap<Page, SessionEstablishment>(),
  });

/**
 * Re-establishes `page`'s session if a `closeAllSessions()` ran after it was established, by the
 * same navigation that established it. Returns whether it had to. A page that never went through
 * `waitForSession` is not tracked and is left alone.
 */
export async function reestablishSessionIfClosed(page: Page): Promise<boolean> {
  const established = e2eSessionState.pages.get(page);
  if (!established || established.generation >= e2eSessionState.closeAllGeneration) return false;
  console.log(`[fixtures] closeAllSessions ended this page's session since it connected; re-establishing ${established.url}`);
  const generation = e2eSessionState.closeAllGeneration;
  await establishSession(page, established.url, true);
  e2eSessionState.pages.set(page, { url: established.url, generation });
  return true;
}

/**
 * Close all backend sessions to prevent resource accumulation across tests.
 * Sends closeAllSessions message via a temporary WebSocket connection.
 *
 * Every page still open with a session is invalidated by this; `resetAppState` re-establishes
 * one it is given (see `reestablishSessionIfClosed`).
 */
export async function closeAllSessions(): Promise<void> {
  const wsModule = await import("ws");
  const WS = wsModule.WebSocket || wsModule.default;
  return new Promise<void>((resolve, reject) => {
    // Use 127.0.0.1 explicitly — Node.js resolves "localhost" to ::1 (IPv6) on
    // this machine, but the .NET backend only binds to 127.0.0.1 (IPv4).
    const backendPort = process.env.BACKEND_PORT || "5280";
    const ws = new WS(`ws://127.0.0.1:${backendPort}`, backendWsOptions(backendPort));
    // Above the backend's own bound on the daemon-side stops (TerminalExecutionHandler
    // CloseAllDisconnectBudget, 10s): the layout is cleared only after them, so resolving
    // earlier let the next page restore the previous test's desktop — and the clear then land
    // underneath it.
    const timer = setTimeout(() => {
      ws.close();
      resolve();
    }, 15_000);
    ws.on("open", () => {
      // Counted when sent, not when answered: a reset that times out may still have ended the
      // sessions behind every open page.
      e2eSessionState.closeAllGeneration++;
      ws.send(JSON.stringify({ type: "closeAllSessions", payload: {} }));
    });
    ws.on("message", (data: Buffer) => {
      const msg = JSON.parse(data.toString());
      if (msg.type === "sessions:allClosed") {
        clearTimeout(timer);
        ws.close();
        resolve();
      }
    });
    ws.on("error", (err: Error) => {
      clearTimeout(timer);
      const refused = unauthorized(err, backendPort);
      if (refused) reject(refused);
      else resolve();
    });
  });
}

/**
 * Whether the GUI backend answers `/health` right now.
 *
 * node:http rather than global fetch: the tsconfig pulls in `@types/node` alone, so `fetch`
 * is not typed here even where the runtime has it.
 */
export async function backendHealthy(timeoutMs = 3_000): Promise<boolean> {
  const http = await import("node:http");
  const port = process.env.BACKEND_PORT || "5280";
  return new Promise<boolean>((resolveHealth) => {
    const req = http.get(
      { host: "127.0.0.1", port: Number(port), path: "/health", timeout: timeoutMs },
      (res) => {
        res.resume();
        resolveHealth(res.statusCode === 200);
      }
    );
    req.on("timeout", () => {
      req.destroy();
      resolveHealth(false);
    });
    req.on("error", () => resolveHealth(false));
  });
}

/**
 * The E2E instance's local session daemons, read from their discovery files.
 *
 * The runtime dir is `$XDG_RUNTIME_DIR/beagle-term-<instance>` where that is set (most Linux hosts), else
 * `beagle-term-<user>-<instance>` in the temp directory; this worker's E2E backend runs as
 * instance E2E_INSTANCE (`e2e`, or a lane's `e2e-wN`), so its dirs end in `-<instance>`. The file is three lines: socket path, pid, start ticks
 * (see LocalServerDiscovery.Endpoint).
 */
export function e2eSessionDaemons(): { infoPath: string; pid: number }[] {
  const fs = require("node:fs") as typeof import("node:fs");
  const path = require("node:path") as typeof import("node:path");
  // Only the directory the app itself uses: a file left in another one can name a pid that is someone else's by now.
  const root = isWindows
    ? process.env.TEMP ?? process.env.TMP ?? "/tmp"
    : process.env.XDG_RUNTIME_DIR || process.env.TMPDIR || "/tmp";
  const out: { infoPath: string; pid: number }[] = [];
  for (const dir of fs.readdirSync(root)) {
    // This worker's instance only: `e2e`, or a lane's `e2e-wN` (fixtures/lanes.ts). `-e2e` is not
    // a suffix of `-e2e-w1`, so lane 0 never kills a sibling lane's daemon, nor the reverse.
    if (!dir.startsWith("beagle-term-") || !dir.endsWith(`-${E2E_INSTANCE}`)) continue;
    const infoPath = path.join(root, dir, "local-server.info");
    try {
      const lines = fs.readFileSync(infoPath, "utf8").split(/\r?\n/);
      const pid = Number(lines[1]);
      if (Number.isInteger(pid) && pid > 0) out.push({ infoPath, pid });
    } catch {
      /* no daemon recorded in this dir */
    }
  }
  return out;
}

/** This worker's PTY host(s), by the pipe on their command line (PtyHostProtocol.PipeName). Empty where there is none. */
export function e2ePtyHosts(): number[] {
  const { execFileSync } = require("node:child_process") as typeof import("node:child_process");
  const suffix = `-${E2E_INSTANCE}-v`;
  try {
    const listed = isWindows
      ? execFileSync("powershell", ["-NoLogo", "-NoProfile", "-Command",
          "Get-CimInstance Win32_Process -Filter \"CommandLine LIKE '%beagle-ptyhost-%'\" | ForEach-Object { \"$($_.ProcessId) $($_.CommandLine)\" }"],
          { encoding: "utf8", timeout: 30_000, windowsHide: true })
      : execFileSync("pgrep", ["-af", "beagle-ptyhost-"], { encoding: "utf8", timeout: 10_000 });
    return listed.split(/\r?\n/)
      .filter((line) => /PtyHost(\.dll|\.exe)/i.test(line) && new RegExp(`--pipe\\s+"?beagle-ptyhost-\\S*${suffix}\\d`).test(line))
      .map((line) => Number(line.trim().split(/\s+/)[0])).filter((pid) => pid > 0);
  } catch {
    return []; // pgrep exits 1 when nothing matches
  }
}

/**
 * Kills the E2E instance's local session daemon(s) and waits for the GUI backend to bring a NEW
 * one up (LocalSessionBridgeManager's bounded reconnect re-spawns it, and the discovery file's
 * pid changes). Returns the old pids, or an empty list when none was recorded.
 *
 * This is the restart the restore path exists to survive: the GUI keeps its rows, the daemon
 * that owned the sessions is gone, and `daemonInstanceId` is what lets restore say so instead
 * of silently forgetting. It is NOT done through tman: tman reaps orphans on every invocation
 * and a Playwright run started by `tman e2e1` is one of the things it reaps. It is still
 * destructive to every sibling spec's sessions, so callers gate it behind an opt-in env var.
 *
 * Where terminals live in the PTY host (Windows), a killed daemon leaves them running and the next
 * one takes them over (live-upgrade.md §10.7). `endTerminals` kills the PTY host too: what a
 * restart of the computer, or a sign-out, does to both.
 */
export async function restartSessionDaemon(
  timeoutMs = 90_000,
  opts: { endTerminals?: boolean } = {}
): Promise<number[]> {
  const before = e2eSessionDaemons();
  // Found before anything is killed: the next daemon takes the terminals over about a second later.
  const alsoEnd = opts.endTerminals ? e2ePtyHosts() : [];
  for (const pid of [...before.map((d) => d.pid), ...alsoEnd]) {
    try {
      process.kill(pid, "SIGKILL");
    } catch {
      /* already gone */
    }
  }
  const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));
  const oldPids = new Set(before.map((d) => d.pid));
  const upBy = Date.now() + timeoutMs;
  while (Date.now() < upBy) {
    const now = e2eSessionDaemons();
    if (now.length > 0 && now.every((d) => !oldPids.has(d.pid))) break;
    await sleep(1_000);
  }
  return before.map((d) => d.pid);
}

/**
 * Navigate to the app, auto-start a local session, and wait for it to be ready.
 * Uses ?auto-session to skip the connection picker.
 *
 * Handles two race conditions:
 * 1. The auto-session $effect may not fire (reactive timing) -- detected by the
 *    start page of an empty desktop still being visible after load.
 *    Recovery: reload the page to re-trigger the effect.
 * 2. Backend session creation may be slow under load -- detected by "Connecting..."
 *    placeholder persisting. Recovery: wait with a generous timeout.
 */
export async function gotoApp(page: Page): Promise<void> {
  await closeAllSessions();
  await waitForSession(page, "/?auto-session");
}

/**
 * Core session-wait logic shared by gotoApp and gotoAppWithConnection.
 * Navigates to the given URL, then waits for the textarea to become enabled
 * with the "Enter command..." placeholder. Retries navigation once if the
 * auto-session effect failed to fire (empty desktop / connection picker visible).
 */
export async function waitForSession(page: Page, url: string): Promise<void> {
  // Snapshot BEFORE navigating: a reset that lands while this page connects invalidates it.
  const generation = e2eSessionState.closeAllGeneration;
  await establishSession(page, url, page.url() === 'about:blank');
  e2eSessionState.pages.set(page, { url, generation });
}

/**
 * A page restores the layout, and an earlier spec can have left a remote host's desktop in front. A page opened
 * for a local session then shows a desktop whose console is on this computer, a new one when there is none.
 */
async function showLocalDesktop(page: Page): Promise<void> {
  await expect(tabs(page).first()).toBeVisible({ timeout: 30_000 });
  await page.evaluate(async () => {
    const { desktopStore } = await import('/src/lib/stores/desktop.svelte.ts' as string);
    type Row = { cliRole?: string; source?: { kind?: string } };
    const cliOf = (d: { processes: Row[] }) => d.processes.find((p) => p.cliRole === 'cli');
    const remote = (d: { processes: Row[] }) => { const k = cliOf(d)?.source?.kind; return !!k && k !== 'local'; };
    if (!desktopStore.activeDesktop || !remote(desktopStore.activeDesktop)) return;
    const local = desktopStore.desktops.find((d: { processes: Row[] }) => cliOf(d) && !remote(d));
    if (local) desktopStore.setActiveDesktop(local.id);
    else desktopStore.createPowerShellProcess(desktopStore.createDesktop());
  });
}

async function establishSession(page: Page, url: string, showLocal: boolean): Promise<void> {
  // A remote session's FIRST connect after a rebuild deploys the payload and cold-starts the
  // daemon and its PowerShell host: measured 25-60s on WSL, more on a cold distro. Every spec
  // that opens one in beforeAll used to pay that against the 30s default hook timeout, so the
  // first WSL/SSH spec of a run failed its beforeAll and the whole describe was skipped — a
  // harness failure that reads as a product one. Widen the running hook/test for remote URIs;
  // local sessions keep the default (a slow local connect IS a defect).
  const remoteUri = remoteUriIn(url);
  const connectBudget = remoteUri ? 150_000 : 30_000;
  if (remoteUri) widenForRemoteConnect(connectBudget);

  await page.goto(url);
  if (showLocal && !remoteUri && url.includes('auto-session')) await showLocalDesktop(page);

  // A remote auto-session is not "ready" when the textarea first says "Enter command": the
  // restored Desktop 1 comes up on its LOCAL session first and the remote connect rebinds the
  // process when it lands (measured: local ready at +0.5s, WSL bound at +13s). A command typed
  // in that window runs on the local shell and its completion is then dropped by the rebind,
  // leaving the desktop stuck at "Running...". The tab's connection badge only renders once the
  // process is on a non-local session manager, so it is the proof the fixture needs.
  if (remoteUri) {
    // While it waits, say where the auto-session tab is (stdout of the test's report): a hook
    // timeout can end the wait before its own failure would, and then nothing says why.
    const started = Date.now();
    const pageLog: string[] = [];
    const onConsole = (m: { type(): string; text(): string }) => {
      if (pageLog.length < 400) pageLog.push(`+${((Date.now() - started) / 1000).toFixed(1)}s ${m.type()}: ${m.text().slice(0, 300)}`);
    };
    page.on("console", onConsole);
    const probes = [45_000, 90_000, 135_000].map((ms) =>
      setTimeout(() => {
        void describeDesktops(page).then((state) => {
          console.log(`[establishSession ${remoteUri} +${ms / 1000}s] ${state}`);
          if (ms === 135_000) console.log(`[establishSession ${remoteUri}] page console so far:\n${pageLog.join("\n")}`);
        });
      }, ms));
    try {
      await expectActiveTabOn(page, remoteUri, connectBudget);
    } catch (err) {
      console.log(`[establishSession ${remoteUri}] page console:\n${pageLog.join("\n")}`);
      throw err;
    } finally {
      probes.forEach(clearTimeout);
      page.off("console", onConsole);
    }
  }

  const ta = textarea(page);

  // Fast path: session initializes within the first 10 seconds.
  const ready = await ta
    .and(page.locator('[placeholder*="Enter command"]'))
    .waitFor({ state: "visible", timeout: 10_000 })
    .then(() => true)
    .catch(() => false);

  if (ready) return;

  // Diagnose the stuck state.
  const placeholderVal = await ta
    .getAttribute("placeholder")
    .catch(() => null);

  if (placeholderVal && !placeholderVal.includes("Enter command")) {
    // Session creation is in progress but the backend is slow (e.g. WSL bootstrap
    // with progress like "Starting session daemon...", "Opening session bridge...",
    // "Verifying connection..."). Give it the full remaining budget.
    await expect(ta).toHaveAttribute("placeholder", /Enter command/, {
      timeout: connectBudget,
    });
    await expect(ta).toBeEnabled({ timeout: 5_000 });
    return;
  }

  // The textarea either doesn't exist yet (connection picker shown) or has an
  // unexpected placeholder. The auto-session $effect likely didn't fire.
  // Reload once to re-trigger it.
  await page.goto(url);
  await expect(ta).toBeEnabled({ timeout: 30_000 });
  await expect(ta).toHaveAttribute("placeholder", /Enter command/, {
    timeout: 10_000,
  });
}

/**
 * Check if SSH fixture is available for remote session tests.
 *
 * This checks for the Docker-based SSH test fixture at localhost:2232.
 * The fixture provides:
 * - User: testuser / Password: testpass
 * - PowerShell Core installed
 *
 * The run creates it (global-setup, or run-e2e.ps1 for a full run) and removes it when it ends;
 * run specs through tman (`tman e2e1 <spec>`) so a killed run's fixtures are reaped too.
 */
export async function checkSshFixture(): Promise<boolean> {
  // A fixture that answered stays up for the run (nothing stops the containers mid-run), so a
  // worker asks once; a "no" is asked again, since setup may still be bringing it up.
  if (sshFixtureUp) return true;
  sshFixtureUp = await checkSshFixturePort(2232);
  return sshFixtureUp;
}
let sshFixtureUp = false;

/**
 * Why the SSH fixture is not usable, in words a skip can carry — or the generic reason when no probe has said
 * more. A spec that skips on `checkSshFixture()` / `checkSshFixturePort()` names this, so "the fixture is not
 * running" and "the fixture runs but this machine cannot reach it" read differently in the report.
 */
export function sshFixtureSkipReason(): string {
  return sshFixtureWhy ?? "SSH fixture not running (tman fixtures)";
}
let sshFixtureWhy: string | null = null;

const sshPortVerdicts = new Map<number, boolean>();

/**
 * Whether the fixture SSH server on `port` answers where the APP connects from: an SSH banner read at
 * 127.0.0.1:<port> by this process. On Windows that is the Windows side — the backend dials 127.0.0.1 there —
 * while the containers run in WSL. The old probe asked WSL (`wsl bash -c 'echo > /dev/tcp/localhost/…'`),
 * which answers yes whenever the container is up, so a machine whose Windows side cannot reach WSL's ports
 * (WSL localhost forwarding / mirrored networking not carrying Docker's published ports) ran the specs and
 * each failed opaquely after its 60-180 s connect budget (#463) instead of skipping with the reason.
 * A yes is kept for the worker; a no is asked again (setup may still be bringing the container up).
 */
export async function checkSshFixturePort(port: number): Promise<boolean> {
  if (sshPortVerdicts.get(port)) return true;
  const here = await sshBannerAt(port);
  if (here) {
    sshPortVerdicts.set(port, true);
    return true;
  }
  let why = `SSH fixture 127.0.0.1:${port} gave no SSH banner within ${SSH_BANNER_TIMEOUT_MS / 1000}s (tman fixtures)`;
  if (process.platform === "win32" && (await wslPortAnswers(port))) {
    why = `SSH fixture port ${port} answers inside WSL but not from Windows at 127.0.0.1:${port}, where the app connects: ` +
      "this machine's WSL does not forward Docker's published ports to the Windows side (localhost forwarding / mirrored networking)";
  }
  if (why !== sshFixtureWhy) console.warn(`[fixtures] ${why}`);
  sshFixtureWhy = why;
  return false;
}

const SSH_BANNER_TIMEOUT_MS = 5_000;

/** Connects to 127.0.0.1:<port> from this process and waits for the server's `SSH-` identification line. */
async function sshBannerAt(port: number): Promise<boolean> {
  const net = await import("node:net");
  return new Promise<boolean>((done) => {
    let settled = false;
    let got = "";
    const socket = net.connect({ host: "127.0.0.1", port });
    const finish = (ok: boolean) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      socket.destroy();
      done(ok);
    };
    const timer = setTimeout(() => finish(false), SSH_BANNER_TIMEOUT_MS);
    socket.on("data", (chunk) => {
      got += chunk.toString("latin1");
      if (got.startsWith("SSH-")) finish(true);
      else if (got.length >= 4) finish(false);
    });
    socket.on("error", () => finish(false));
    socket.on("close", () => finish(false));
  });
}

/** Whether `localhost:<port>` takes a connection inside the default WSL distro, where Docker runs. */
async function wslPortAnswers(port: number): Promise<boolean> {
  try {
    const { execSync } = await import("child_process");
    execSync(`wsl bash -c "timeout 2 bash -c 'echo > /dev/tcp/localhost/${port}' 2>/dev/null"`, { stdio: "ignore", timeout: 15_000 });
    return true;
  } catch {
    return false;
  }
}

/**
 * Check if the no-dotnet SSH fixture is available for SC binary deployment tests.
 *
 * This checks for the Docker-based SSH test fixture at localhost:2229.
 * The fixture has no .NET runtime installed and requires a self-contained binary.
 *
 * Created and removed per run like the 2232 fixture above (`tman e2e1 <spec>`).
 */
export async function checkNoDotnetFixture(): Promise<boolean> {
  try {
    const { execSync } = await import("child_process");

    if (process.platform === "win32") {
      // On Windows, Docker containers run inside WSL — check via wsl
      execSync(
        "wsl bash -c \"timeout 2 bash -c 'echo > /dev/tcp/localhost/2229' 2>/dev/null\"",
        { stdio: "ignore" }
      );
      return true;
    }

    // Linux/macOS: check if port is listening
    execSync("timeout 2 bash -c 'echo > /dev/tcp/localhost/2229'", {
      stdio: "ignore",
    });
    return true;
  } catch {
    return false;
  }
}

/**
 * The dedicated E2E distro, when the run names one (`BEAGLE_E2E_WSL_DISTRO`, set by
 * scripts/run-e2e.ps1 whenever scripts/setup-e2e-wsl-distro.ps1 has created it).
 *
 * Without it the WSL specs drive the machine's default distro — the developer's working one.
 * Every probe and every connect must agree on which distro that is: a bare `wsl <cmd>` runs in
 * the default distro regardless, so a check written that way would gate the specs on one distro
 * and then connect them to another.
 */
export function e2eWslDistro(): string | null {
  return process.env.BEAGLE_E2E_WSL_DISTRO?.trim() || null;
}

/**
 * Whether this run may drive the machine's own `agent` CLI, signed in as its owner. Only by name:
 * `BEAGLE_E2E_REAL_AGENTS=opencode tman e2e1 …`, which the backend reads too (AgentStandIns).
 */
export function realAgentAllowed(agent: string): boolean {
  return (process.env.BEAGLE_E2E_REAL_AGENTS ?? "").split(",").some((a) => a.trim().toLowerCase() === agent);
}

/**
 * The same for a CLI inside WSL, whose daemon the guard does not reach: the dedicated E2E distro holds
 * stand-ins (scripts/setup-e2e-wsl-distro.ps1), any other distro is somebody's own.
 */
function wslAgentAllowed(agent: string): boolean {
  return e2eWslDistro() !== null || realAgentAllowed(agent);
}

/** `wsl` plus the `-d <distro>` that targets the distro under test. For probes run via execSync. */
export function wslCommand(): string {
  const distro = e2eWslDistro();
  return distro ? `wsl -d ${distro}` : "wsl";
}

/**
 * Whether tests that kill every session daemon in the WSL distro may run.
 *
 * They reset the host with `pkill`, which is how a cold bootstrap is tested and also how a
 * developer loses every terminal they had open in that distro. In a dedicated distro there is
 * nothing of theirs to lose, so that is the condition; `BEAGLE_E2E_DESTRUCTIVE=1` is the
 * deliberate override for running them against the default distro anyway.
 */
export function destructiveWslAllowed(): boolean {
  return e2eWslDistro() != null || process.env.BEAGLE_E2E_DESTRUCTIVE === "1";
}

export const DESTRUCTIVE_WSL_SKIP_REASON =
  "kills every session daemon in the WSL distro: run scripts/setup-e2e-wsl-distro.ps1 for a " +
  "dedicated one, or set BEAGLE_E2E_DESTRUCTIVE=1 to run it against the default distro";

/**
 * Returns the WSL distro the specs run against: the dedicated E2E distro when one is named,
 * otherwise the machine's default. Null if WSL is unavailable.
 */
export async function getDefaultWslDistro(): Promise<string | null> {
  if (process.platform !== "win32") return null;
  const dedicated = e2eWslDistro();
  if (dedicated) return dedicated;
  try {
    return (await listWslDistros())[0] ?? null;
  } catch {
    return null;
  }
}

/**
 * Registered WSL distro names, default first. Throws when WSL is not installed.
 *
 * `wsl -l -q` prints UTF-16LE unless WSL_UTF8=1 is in its environment, and which of the two a
 * caller gets used to depend on whatever launched the test run — decoding the wrong one yields
 * names that match nothing, which reads as "no WSL fixture" and skips the whole tier. Asking
 * for UTF-8 explicitly makes the answer the same from every launcher.
 */
export async function listWslDistros(): Promise<string[]> {
  // Registration does not change during a run, and each `wsl -l` is a wsl.exe start: once per
  // worker. A failure (WSL absent) is not cached, so the caller's throw is the same every time.
  if (wslDistros) return [...wslDistros];
  wslDistros = await readWslDistros();
  return [...wslDistros];
}
let wslDistros: string[] | null = null;

async function readWslDistros(): Promise<string[]> {
  const { execSync } = await import("child_process");
  const out = execSync("wsl -l -q", {
    encoding: "utf8",
    stdio: "pipe",
    env: { ...process.env, WSL_UTF8: "1" },
  });
  return out
    .replace(/\0/g, "")
    .split(/\r?\n/)
    .map((d) => d.trim())
    .filter(Boolean);
}

/**
 * Navigate to the app with a specific connection URI and wait for it to be ready.
 * Uses ?auto-session=<uri> so the frontend opens the connection via its own WebSocket.
 * This avoids the broken pattern of sending workspace:openTab via a separate WebSocket
 * (which only routes responses to that helper socket, never to the page's frontend).
 */
export async function gotoAppWithConnection(page: Page, hostUri: string): Promise<void> {
  await closeAllSessions();
  await waitForSession(page, `/?auto-session=${encodeURIComponent(hostUri)}`);
}

/**
 * Opens a WSL workspace session. Returns true on success, false if unavailable.
 */
export async function openWslSession(
  page: import("@playwright/test").Page,
  distro: string
): Promise<boolean> {
  try {
    await gotoAppWithConnection(page, `wsl://${distro}`);
    return true;
  } catch {
    return false;
  }
}

/**
 * Navigate to the app with a workspace (SSH + SessionServer) session.
 */
export async function gotoWorkspaceApp(
  page: Page,
  uri = "workspace://testuser@beagle-test-ssh"
): Promise<void> {
  await gotoAppWithConnection(page, uri);
}

/**
 * Navigate to the app with a Docker PTY session.
 * Note: Docker sessions are PTY-based — interact with xterm, not textarea.
 */
export async function gotoDockerApp(page: Page, container: string): Promise<void> {
  await gotoAppWithConnection(page, `docker://${container}`);
}

/**
 * Check if the Docker fixture container is running.
 * Created and removed per run (global-setup / run-e2e.ps1); run specs through `tman e2e1 <spec>`.
 */
export async function checkDockerFixture(
  containerName = "beagleterm-docker-fixture"
): Promise<boolean> {
  try {
    const { execSync } = await import("child_process");
    // On Windows, Docker containers run inside WSL — inspect via wsl docker
    const cmd =
      process.platform === "win32"
        ? `wsl docker inspect ${containerName} --format '{{.State.Running}}'`
        : `docker inspect ${containerName} --format '{{.State.Running}}'`;
    const result = execSync(cmd, { encoding: "utf8", stdio: "pipe" }).trim();
    return result === "true";
  } catch {
    return false;
  }
}

/**
 * Check if the WSL session server binary has been deployed to the dev output directory.
 * Returns true if found in either Debug or Release output, false otherwise.
 * Run scripts/deploy-dev-session-server.sh to deploy it.
 */
export async function checkWslSessionServer(): Promise<boolean> {
  if (process.platform !== "win32") return false;
  const { existsSync } = await import("fs");

  // The isolated build root is only populated when global-setup builds the session
  // server. With BEAGLE_SKIP_SESSION_SERVER_BUILD=true (the normal way to run against
  // an already-running dev backend) that root stays empty, and every WSL test used to
  // report "skipped" even though the repo had the binaries — a silent loss of the whole
  // WSL tier that reads exactly like a clean run. Fall back to the repo output, which
  // is what the running backend actually deploys from.
  const candidates = [
    resolve(getPlaywrightBuildLayout().selfContainedOutput, "BeagleTerm.SessionServer"),
    resolve(
      __dirname,
      "../../../src/BeagleTerm/bin/Debug/net10.0/session-server/linux-x64/BeagleTerm.SessionServer"
    ),
  ];
  return candidates.some((p) => existsSync(p));
}

/**
 * Reset app UI state between tests without reloading the page or recreating sessions.
 * Cancels running commands, closes overlays/panels/sidebar, closes extra tabs, clears
 * execution output. Call this in beforeEach when sharing a page across tests.
 */
/**
 * Shuts down every desktop in the sidebar's Detached list. Bounded: at most 50 clicks, each with a
 * short timeout, so a sidebar that cannot be driven degrades to "nothing cleaned" rather than to a
 * reset that blows its own hook budget.
 */
async function shutdownDetachedDesktops(page: Page): Promise<void> {
  const items = page.locator("nav.sidebar .detached-list .detached-item");
  const header = page.locator("nav.sidebar .detached-header");
  if (!(await header.isVisible({ timeout: 500 }).catch(() => false))) return;
  if ((await header.getAttribute("aria-expanded")) === "false") {
    await header.click({ timeout: 2_000 }).catch(() => {});
  }
  for (let i = 0; i < 50; i++) {
    const count = await items.count();
    if (count === 0) return;
    const clicked = await items
      .first()
      .locator(".detached-action.shutdown")
      .click({ timeout: 3_000 })
      .then(() => true)
      .catch(() => false);
    if (!clicked) return;
    // It asks unless the desktop is empty, and asks again about a host that cannot be reached.
    const confirm = page.getByTestId("shutdown-desktop-confirm");
    const deadline = Date.now() + 15_000;
    while ((await items.count()) >= count) {
      if (Date.now() > deadline) {
        console.log(`[resetAppState] a detached desktop would not shut down in 15 s: ${(await items.first().textContent().catch(() => ""))?.trim()}`
          + ` | dialogs: ${JSON.stringify(await page.locator('[role="dialog"]:visible').allTextContents())}`
          + ` | toasts: ${JSON.stringify(await page.locator('[role="alert"]:visible').allTextContents())}`);
        return;
      }
      if (await confirm.isVisible().catch(() => false)) await confirm.click({ timeout: 2_000 }).catch(() => {});
      else await page.waitForTimeout(100);
    }
  }
}

/**
 * End every process docked on the active desktop: bring each one back (↗, which also puts it in
 * front) and close its tab. A docked process is a desktop process that resetAppState leaves
 * running on purpose, and the worker page is shared — so a spec that docks a terminal and stops
 * there hands the next spec an extra card (dock-app-surface's `sleep 300` pwsh did exactly that).
 */
export async function closeDockedProcesses(page: Page): Promise<void> {
  const rail = page.locator("aside.dock-sidebar");
  // Not the background's items: those are docked nowhere, and have a menu instead of a × to click.
  const cards = rail.locator(".dock-card:not(.dock-work)");
  for (let i = 0; i < 10; i++) {
    const count = await cards.count();
    if (count === 0) return;
    // Cards on a put-away rail are still docked, just not visible.
    if (!(await rail.isVisible().catch(() => false))) {
      await statusMenu(page, "dock");
      await expect(rail).toBeVisible({ timeout: 5_000 });
    }
    // A collapsed strip's cards have no × to click: expand it first.
    if (await rail.evaluate((el) => el.classList.contains("collapsed")).catch(() => false)) {
      await rail.locator(".dock-collapse").click();
      await expect.poll(() => rail.evaluate((el) => el.classList.contains("collapsed")), { timeout: 5_000 }).toBe(false);
    }
    // Ended from its own card (Shut down, or Clear for one that has exited). It used to be restored
    // and then the tab in front closed — but a docked terminal is restored INTO its shell's
    // transcript now (inline-pty-dock mergeTile), so the tab in front was the shell itself.
    const accept = (d: { accept: () => Promise<void> }) => { void d.accept().catch(() => {}); };
    page.on("dialog", accept);
    try {
      await cards.first().locator(".dock-clear").click();
      await expect(cards).toHaveCount(count - 1, { timeout: 10_000 });
    } finally {
      page.off("dialog", accept);
    }
  }
}

export async function resetAppState(page: Page): Promise<void> {
  // ── Step -1: a session an earlier spec's closeAllSessions() ended ───────────
  // The worker-scoped localPage outlives spec files, and a spec that resets the backend in its
  // own beforeAll (acp-ssh, alias-pty-routing, ...) ends the session behind it without the page
  // knowing. Nothing below can repair that from the UI — the page looks connected — so the
  // page is re-established the way it was first established. See reestablishSessionIfClosed.
  await reestablishSessionIfClosed(page);

  // ── Step 0: dismiss a credential prompt an earlier spec left pending ─────────
  // The auth overlay intercepts every click beneath it, so a prompt leaked by an SSH
  // password/passphrase spec fails the NEXT spec's reset with "<div role=dialog
  // aria-label='Authentication required'> intercepts pointer events" — and that spec is
  // usually a local one with nothing to do with SSH. Cancelling answers the request, so the
  // backend side settles too; nothing here is a product assertion.
  const authOverlay = page.locator('.overlay[aria-label="Authentication required"]');
  for (let i = 0; i < 3 && (await authOverlay.isVisible().catch(() => false)); i++) {
    await authOverlay.locator(".cancel-btn").first().click({ timeout: 2_000 }).catch(() => {});
    await page.waitForTimeout(150);
  }

  // ── Step 0b: close a dialog an earlier spec left open ───────────────────────
  // It covers the window, so the click on the desktop tab below waited out this hook's whole 30s and the
  // NEXT spec failed: `history` whenever `fleet-queue`, which ends with its fleet panel open, ran before it.
  const openDialog = page.locator('[role="dialog"][aria-modal="true"]:visible');
  for (let i = 0; i < 3 && (await openDialog.count()) > 0; i++) {
    const before = await openDialog.count();
    await page.keyboard.press("Escape");
    await expect.poll(() => openDialog.count(), { timeout: 2_000 }).toBeLessThan(before).catch(() => {});
  }
  if ((await openDialog.count()) > 0)
    console.log(`[resetAppState] still open after Escape: ${await openDialog.first().getAttribute("data-testid")}`);

  // ── Step 1: Close extra tabs and switch to Desktop 1 FIRST ──────────────────
  // Do this before any other UI cleanup so we always operate on the correct
  // (first) desktop. If Desktop 2+ is active and we try to click buttons on
  // Desktop 1's UI (e.g. sidebar toggle), those buttons may be covered and
  // hang for the full 30s action timeout.
  await selectSessionsLens(page).catch(() => {});
  // On a page opened for a remote session (`?auto-session=<uri>`), the desktop in front is the one that
  // session's tab is on, and it is KEPT wherever it sits. The auto-session tab goes on the ACTIVE desktop, and
  // the E2E instance keeps its layout between specs, so that can be the second of two. Closing "every tab but
  // the first" closed it, and Step 1b then shut it down: the daemon ended the tab's session manager (correctly,
  // so the backend retired it), and the test typed into the first desktop's local console — `cd /tmp;
  // Get-Location` printed C:\tmp in ssh-configs, whenever the restored layout had more than one desktop.
  // Every other page keeps its first desktop on this computer: a spec that left a REMOTE desktop on the shared
  // local page, in front or first in the list, must not hand it to the next spec as "a usable local desktop".
  const remotePage = remoteUriIn(page.url()) !== null;
  if (!remotePage) await showLocalDesktop(page);
  const firstHere = remotePage ? null : await page.evaluate(async () => {
    const { desktopStore } = await import('/src/lib/stores/desktop.svelte.ts' as string);
    type Row = { cliRole?: string; source?: { kind?: string } };
    const kind = (d: { processes: Row[] }) => d.processes.find((p) => p.cliRole === 'cli')?.source?.kind;
    return (desktopStore.desktops.find((d: { processes: Row[] }) => (kind(d) ?? 'local') === 'local')?.id ?? null) as string | null;
  });
  let keepIndex = await tabs(page).evaluateAll((els, id) => els.findIndex((el) =>
    id ? (el as HTMLElement).dataset.rowKey === `desktop:${id}` : el.classList.contains("active")), firstHere).catch(() => -1);
  let tabCount = await tabs(page).count();
  while (tabCount > 1) {
    // The last tab, unless it is the one being kept (then the one before it).
    const closeIndex = keepIndex === tabCount - 1 ? tabCount - 2 : tabCount - 1;
    // The press goes to the button itself, not to where it was a moment ago: a spec can end while the sidebar
    // still slides open, and a forced click there landed on "More" beside it. Its menu then covered the window
    // and the click below waited out this hook's 30s.
    const lastTab = tabs(page).nth(closeIndex);
    // Bounded, not the 30s default action timeout. `.tab-close` only renders while
    // `canClose` is true and it sits inside the card's name/rename branch, so a desktop
    // left mid-rename (or a card still initializing) can leave it unresolvable. At the
    // default timeout that stalls this beforeEach past its own 30s budget, which fails
    // EVERY remaining test in the file with "Target page has been closed" — the reset
    // becomes the thing that breaks the suite. Give up on this tab instead.
    const closed = await lastTab
      .locator(".tab-close")
      .dispatchEvent("mousedown", {}, { timeout: 5_000 })
      .then(() => true)
      .catch(() => false);
    if (!closed) break;
    tabCount--;
    // A tab closed before the kept one moves it one place left: follow it, or a third pass closes it.
    if (closeIndex < keepIndex) keepIndex--;
    // Down to the last one too: the click below goes by place, and with the closed tab still there it opened that one
    // again (interactive.spec: `htop` ran on this computer instead of the distro).
    await expect(tabs(page)).toHaveCount(tabCount, { timeout: 3_000 });
  }
  // Always click the tab being kept (the first when none is) to ensure it's the active desktop. After a
  // close that gave up above, more than one tab is left, and the first may not be the kept one.
  await tabs(page).nth(keepIndex >= 0 && keepIndex < tabCount ? keepIndex : 0).click();

  // ── Step 1b: shut down desktops earlier tests DETACHED ──────────────────────
  // Closing a tab above is a detach, not a shutdown: the desktop keeps its processes and moves
  // to the sidebar's Detached list, and that list is persisted in the E2E instance's own
  // sessions.db. Left alone it grows by one per run of every spec that closes a tab, so a test
  // that asserts on the Detached list sees ten strangers with the same name. Shutdown is the
  // deliberate act (it asks, and is answered here) — the fixture is the one
  // place that legitimately ends work another test left running.
  await shutdownDetachedDesktops(page);

  // The surviving desktop may be one that was never connected — a test can create a desktop
  // and reorder it to position 0 (see "context menu move to top"), leaving a card that still
  // shows the connection picker. Every probe below targets `.command-input textarea`, which
  // such a desktop does not have, so they each block for the full 30s action timeout and blow
  // this hook's own 30s budget. Reset's contract is "a usable local desktop", so connect it.
  const picker = page.locator(`${active}.autocomplete-input`);
  if (await picker.isVisible({ timeout: 1_000 }).catch(() => false)) {
    await picker.fill("local");
    await picker.press("Enter");
    await expect(textarea(page)).toHaveAttribute("placeholder", /Enter command/, {
      timeout: 30_000,
    });
  }

  // A test can end with a terminal in front, where the command line is disabled: the console comes back to the front.
  await page.evaluate(async () => {
    const { desktopStore } = await import('/src/lib/stores/desktop.svelte.ts' as string);
    const d = desktopStore.activeDesktop;
    const cli = d?.processes.find((p: { cliRole?: string }) => p.cliRole === 'cli');
    if (cli && d.foregroundProcessId !== cli.id) desktopStore.foregroundProcess(d.id, cli.id);
  });

  // ── Step 2: UI cleanup — all on the now-active first desktop ────────────────
  const ta = textarea(page);

  // Cancel any running command — detect via "Running" placeholder since
  // the textarea stays enabled during execution (allows command queueing).
  const placeholder = await ta
    .getAttribute("placeholder", { timeout: 5_000 })
    .catch(() => "");
  if (placeholder && /Running/.test(placeholder)) {
    await ta.press("Control+c");
    await expect(ta).toHaveAttribute("placeholder", /Enter command/, {
      timeout: 8_000,
    });
  }

  // NOTE: there is no PTY-closing step here, deliberately.
  //
  // One used to exist, gated on `.pty-layer` — a selector that matches nothing — so
  // isVisible() was always false and the whole branch never ran. Reviving it against a real
  // selector was tried and REVERTED: with the branch live, exited terminals linger into the
  // next test and `.inline-pty .xterm` starts resolving to two elements, which turns every
  // toContainText on a terminal into a strict-mode failure (see pty-xterm-edge-cases' Ctrl+C
  // test). Executions — PTY blocks included — are cleared by the Ctrl+L step below, which is
  // what has actually been doing this job all along.
  //
  // Reinstating a real teardown means deciding what should happen to a still-running PTY
  // process, not just to its element. That is worth doing, but it is its own change.

  // Close file editor
  const editorClose = page.locator(`${active}.editor-btn.close-btn`);
  if (await editorClose.isVisible().catch(() => false)) {
    await editorClose.click();
    await expect(page.locator(`${active}.file-editor`)).toBeHidden({ timeout: 5_000 });
  }

  // Close any AI chat overlay (Claude, ACP, and a legacy read-only Copilot transcript restored
  // from an old desktop record — all render the shared `.ai-chat`).
  // These used the same dead `.claude-chat` selector as the locators above, so reset never
  // actually dismissed the panel: it stayed open over the terminal and the NEXT test failed
  // on an invisible command input, far from the cause.
  for (const layer of ['claude-layer', 'copilot-layer', 'acp-layer']) {
    const closeBtn = page.locator(`${active}.${layer} .ai-chat .close-btn`);
    if (await closeBtn.isVisible().catch(() => false)) {
      await closeBtn.click();
      await expect(page.locator(`${active}.${layer} .ai-chat`)).toBeHidden({ timeout: 5_000 });
    }
  }

  // A chat is a desktop process now: a docked one is off screen but still a tab, and would ride
  // into the next spec on this shared page. Middle-click is a row's Close: on a running chat it docks
  // it (the view closes, the agent keeps running), on a docked one it ends it after one question.
  // The rows exist only while the desktop is unfolded, and a reload folds it: `claude-queue` ends with one, so
  // its chat stayed, and `slash-commands` then found two.
  if ((await page.locator(`${active}.ai-chat`).count()) > 0) await unfoldActiveDesktop(page);
  const agentTabs = page.locator('.children[data-active] [data-testid="process-row"][data-process-type="agent"]');
  const acceptEnd = (d: { accept: () => Promise<void> }) => { void d.accept().catch(() => {}); };
  page.on("dialog", acceptEnd);
  try {
    for (let n = await agentTabs.count(); n > 0; n--) {
      await expect(async () => {
        await agentTabs.first().click({ button: "middle" });
        await expect(agentTabs).toHaveCount(n - 1, { timeout: 2_000 });
      }).toPass({ timeout: 15_000 });
    }
  } finally {
    page.off("dialog", acceptEnd);
  }

  // Ended transfers say how they ended until they are dismissed, over the command line's right half in a narrow window.
  const endedTransfers = page.getByTestId('transfers-tray-dismiss');
  for (let n = await endedTransfers.count(); n > 0; n--) await endedTransfers.first().click({ timeout: 2_000 }).catch(() => {});

  // Close status panels
  if (await page.locator(".env-panel").isVisible().catch(() => false))
    await statusMenu(page, "env");
  if (await page.locator(".modules-panel").isVisible().catch(() => false))
    await statusMenu(page, "modules");
  if (await page.locator(".plugins-panel").isVisible().catch(() => false))
    await statusMenu(page, "plugins");

  // Put the dock away (aside.dock-sidebar, not the desktop switcher nav.sidebar). It stays away —
  // persisted — until a spec asks for it (showDock) or docks something from the UI. A collapsed
  // strip a spec left is counted as away too: it is the user's collapse, not a showing rail.
  const dockRail = page.locator("aside.dock-sidebar");
  if (await dockRail.isVisible().catch(() => false)
      && !(await dockRail.evaluate((el) => el.classList.contains("collapsed")).catch(() => false))) {
    await statusMenu(page, "dock");
    await expect.poll(async () => !(await dockRail.isVisible().catch(() => false))
      || await dockRail.evaluate((el) => el.classList.contains("collapsed")).catch(() => false),
      { timeout: 3_000 }).toBe(true);
  }

  // Dismiss any open completion dropdown
  await ta.press("Escape", { timeout: 5_000 }).catch(() => {});

  // A split an earlier spec left on (Ctrl+Alt+S). Ctrl+L below clears the FOREGROUND process only,
  // so the other pane's blocks stay on screen — mounted, not parked — and the next spec's "this
  // desktop has no executions" counted them (ssh-output-routing after split-panes). Toggle it off.
  const split = page.locator(`${active}[data-testid="split-panes"]`);
  if (await split.isVisible().catch(() => false)) {
    await ta.press("Control+Alt+s", { timeout: 5_000 }).catch(() => {});
    await expect(split).toHaveCount(0, { timeout: 3_000 }).catch(() => {
      console.log("[resetAppState] a split survived Ctrl+Alt+S");
    });
  }

  // Clear all executions via Ctrl+L (frontend-only — PS history is unaffected).
  //
  // While a terminal has focus, Ctrl+L is THAT terminal's key, not the app's
  // (Terminal.svelte asks shouldYieldToTerminal first), so a reset that sends it then clears
  // nothing. The Escape above does put focus on the command input, but a freshly spawned inline
  // PTY focuses itself only once it has been sized (InlinePtyTerminal's sizeAndCreate) — on a slow
  // runner that lands AFTER the previous test has finished, i.e. here. The block then survived
  // the reset, and the next test's `.inline-pty .xterm` locator resolved to two terminals (the
  // macOS smoke leg's pty.spec strict-mode failures). So the focus check and the key are one
  // step in the page: nothing can take focus between them.
  const sendClear = () =>
    page.evaluate(() => {
      const el = document.activeElement as HTMLElement | null;
      const inTerminal = !!el?.closest?.(".xterm");
      if (inTerminal) el!.blur();
      window.dispatchEvent(
        new KeyboardEvent("keydown", { key: "l", ctrlKey: true, bubbles: true })
      );
      return inTerminal;
    });
  // Ends terminals still running in the transcript, and waits until they have: clearing DOCKS a running
  // terminal (as Ctrl+Shift+D does), so one still going at Ctrl+L stays mounted, parked, and the next test's
  // `.inline-pty .xterm` finds two. `withDocked` ends the docked ones too.
  const stopTerminals = async (withDocked: boolean): Promise<number> => {
    const live = (stop: boolean) => page.evaluate(async ({ stop, withDocked, active }) => {
      const m = (await import("/src/lib/stores/desktop.svelte.ts" as string)) as {
        desktopStore: {
          activeDesktopId: string | null;
          executionsForDesktop(id: string): { id: string; endTime?: unknown; outputs: { type: string }[] }[];
          stopExecution(id: string): void;
        };
      };
      const s = m.desktopStore;
      if (!s.activeDesktopId) return 0;
      const shown = new Set([...document.querySelectorAll(`${active}.exec-slot:not(.parked) .execution-block`)]
        .map((b) => b.getAttribute("data-execution-id")));
      const running = s.executionsForDesktop(s.activeDesktopId)
        .filter((e) => !e.endTime && e.outputs.some((o) => o.type === "pty") && (withDocked || shown.has(e.id)));
      if (stop) for (const e of running) s.stopExecution(e.id);
      return running.length;
    }, { stop, withDocked, active }).catch(() => 0);
    const stopped = await live(true);
    if (stopped > 0) {
      console.log(`[resetAppState] stopped ${stopped} terminal(s) still running in the transcript`);
      await expect.poll(() => live(false), { timeout: 10_000 }).toBe(0).catch(() => {});
    }
    return stopped;
  };
  const blocks = page.locator(`${active}.execution-block`);
  await stopTerminals(false);
  for (let attempt = 1; attempt <= 3; attempt++) {
    const tookFocusFromTerminal = await sendClear();
    if (tookFocusFromTerminal) {
      console.log(`[resetAppState] a terminal held focus at Ctrl+L (attempt ${attempt}); blurred it first`);
    }
    const cleared = await expect(blocks)
      .toHaveCount(0, { timeout: 3_000 })
      .then(() => true, () => false);
    if (cleared) break;
    console.log(`[resetAppState] Ctrl+L left ${await blocks.count()} execution block(s) (attempt ${attempt})`);
  }
  // A docked terminal comes back INTO its shell's transcript now (inline-pty-dock mergeTile), so a spec that
  // docked and restored one left it there for every later spec on this page — and through a backend restart,
  // since its inline record restores it. Reset means reset: end those too, then clear again.
  if ((await blocks.count()) > 0 && (await stopTerminals(true)) > 0) {
    await expect.poll(async () => { await sendClear(); return blocks.count(); }, { timeout: 10_000 })
      .toBe(0).catch(() => {});
  }
  const leftTerminals = await page.locator(`${active}.inline-pty .xterm`).count();
  if (leftTerminals > 0) {
    const parked = await page.locator(`${active}.exec-slot.parked .inline-pty .xterm`).count();
    console.log(`[resetAppState] ${leftTerminals} inline terminal(s) survived the reset (${parked} in parked slots)`);
  }

  // Ensure textarea is ready
  await expect(ta).toBeEnabled({ timeout: 5_000 });
  await expect(ta).toHaveAttribute("placeholder", /Enter command/, {
    timeout: 5_000,
  });

  // A test that went into its own directory leaves the shell there, and the directory goes with the test: the next
  // command is then refused ("this session's folder no longer exists"). `multi-desktop` after `claude-threads`.
  const folder = await page.locator(`${active}[data-testid="prompt-cwd"]`).first().getAttribute("title", { timeout: 1_000 }).catch(() => null);
  if (folder?.includes("beagle-e2e-tmp")) {
    await runCommand(page, "cd ~");
    await sendClear();
    await expect(blocks).toHaveCount(0, { timeout: 3_000 });
  }

  // Empty the input. Nothing above touches its text, and a test may leave some there on purpose
  // ('Escape … preserves textarea content' leaves 'Get-ChildItem -'). The next test that TYPES
  // rather than fills then appends to it: completion's phantom test typed 'Get-ChildIt' into
  // 'Get-ChildItem -Get-ChildIt', which has no ghost, and failed every smoke run that reached it
  // until its own spec cleared the input. An empty input also drops any completion and help popup.
  await ta.fill("");
}

/**
 * Check if WSL fixture is available for WSL connection tests.
 * Only available on Windows with WSL installed and at least one distro.
 * Also verifies that PowerShell Core is installed in the default WSL distro.
 */
/**
 * Whether a `claude` CLI exists inside the default WSL distro.
 *
 * The Claude mock is injected through BEAGLE_CLAUDE_PATH, which the SESSION SERVER reads —
 * and for a WSL workspace that server runs inside the distro, not on Windows. The Windows-side
 * variable does not cross the boundary (no WSLENV plumbing, and the mock path is a Windows
 * path besides), so the WSL specs exercise the real CLI or nothing. This is a genuine fixture
 * check, the only thing a skip may be based on — never a failed assertion.
 */
export async function checkWslClaudeCli(): Promise<boolean> {
  if (process.platform !== "win32" || !wslAgentAllowed("claude")) return false;
  try {
    const { execSync } = await import("child_process");
    // An interactive shell, as checkWslAcpAgent does: the CLI's installer puts ~/.local/bin on PATH
    // in ~/.bashrc, which a plain `wsl which claude` never reads — so the probe skipped exactly the
    // install that made /claude on WSL fail (the daemon not finding it), and the specs that guard
    // that fix never ran.
    const out = execSync(`${wslCommand()} bash -ic "command -v claude"`, {
      stdio: "pipe",
      encoding: "utf8",
      timeout: 30_000,
    });
    return out.trim().length > 0;
  } catch {
    return false;
  }
}

/**
 * Whether an ACP agent CLI is installed inside the default WSL distro.
 *
 * Probes an INTERACTIVE shell on purpose. Installers commonly append their bin directory to
 * ~/.bashrc alone, which bash sources only for interactive shells — `wsl which opencode` and
 * `bash -lc` both report "not found" for an install the user uses every day. Checking those
 * would skip the exact case this exists to cover.
 */
export async function checkWslAcpAgent(agent: string): Promise<boolean> {
  if (process.platform !== "win32" || !wslAgentAllowed(agent)) return false;
  try {
    const { execSync } = await import("child_process");
    const out = execSync(`${wslCommand()} bash -ic "command -v ${agent}"`, {
      stdio: "pipe",
      encoding: "utf8",
      timeout: 30_000,
    });
    return out.trim().length > 0;
  } catch {
    return false;
  }
}

/**
 * Whether an ACP agent CLI is installed on the machine running the backend.
 *
 * Deliberately searches the User and Machine PATH on Windows, and the interactive-shell PATH
 * on Unix, rather than this process's own PATH — because the whole point of the agents being
 * hard to launch is that they live in directories the running process never inherited. A check
 * against `process.env.PATH` would report "not installed" for a working install and skip the
 * case under test.
 */
export function localAcpAgentInstalled(agent: string): boolean {
  if (!realAgentAllowed(agent)) return false;
  const { execSync } = require("node:child_process") as typeof import("node:child_process");
  try {
    if (process.platform === "win32") {
      const ps =
        `$dirs = @($env:PATH, [Environment]::GetEnvironmentVariable('PATH','User'), ` +
        `[Environment]::GetEnvironmentVariable('PATH','Machine')) -join ';'; ` +
        `$exts = @('') + ($env:PATHEXT -split ';'); ` +
        `foreach ($d in ($dirs -split ';' | Where-Object { $_ })) { ` +
        `  foreach ($e in $exts) { if (Test-Path (Join-Path $d ('${agent}' + $e))) { 'YES'; exit } } }`;
      return execSync(`powershell -NoProfile -Command "${ps.replace(/"/g, '\\"')}"`, {
        stdio: "pipe",
        encoding: "utf8",
        timeout: 30_000,
      }).includes("YES");
    }

    return execSync(`bash -ic "command -v ${agent}"`, {
      stdio: "pipe",
      encoding: "utf8",
      timeout: 30_000,
    }).trim().length > 0;
  } catch {
    return false;
  }
}

export async function checkWslFixture(): Promise<boolean> {
  // WSL is Windows-only
  if (process.platform !== "win32") {
    return false;
  }
  // pwsh in the distro does not come and go during a run: a yes is asked once per worker.
  if (wslFixtureUp) return true;
  wslFixtureUp = await probeWslFixture();
  return wslFixtureUp;
}
let wslFixtureUp = false;

async function probeWslFixture(): Promise<boolean> {
  try {
    const { execSync } = await import("child_process");
    // Check if WSL is installed and has at least one distro
    const distros = await listWslDistros();
    if (distros.length === 0) {
      return false;
    }
    // A named E2E distro that is not registered is an absent fixture, not a reason to fall
    // back to the default distro: falling back is how a destructive test reaches the wrong one.
    const dedicated = e2eWslDistro();
    if (dedicated && !distros.includes(dedicated)) {
      return false;
    }
    // Check if PowerShell Core is available in WSL
    execSync(`${wslCommand()} which pwsh`, { stdio: "pipe" });
    return true;
  } catch {
    return false;
  }
}

/**
 * Why a LOCAL `bash` cannot give a terminal a shell here, or null when it can. Asked of the test
 * host, which is the session daemon's own machine and account, with the PATH the backend inherits.
 *
 * Being on PATH is not the question. On Windows `bash` is usually System32's bash.exe, the WSL
 * launcher, and for an account with no WSL distro — the CI runner's NETWORK SERVICE; distros are
 * per user — it prints "Windows Subsystem for Linux has no installed distributions" and exits. A
 * spec that types `/x bash` then waits for a `$` that never comes and fails as a PTY defect. So the
 * probe runs bash and looks for its answer. Asked once per worker.
 */
export async function localBashUnavailable(): Promise<string | null> {
  if (localBashProbe === undefined) localBashProbe = await probeLocalBash();
  return localBashProbe;
}
let localBashProbe: string | null | undefined;

async function probeLocalBash(): Promise<string | null> {
  const { spawnSync } = await import("child_process");
  // Resolve `bash` the way the daemon will. On Windows the daemon rebuilds its PATH as Machine PATH,
  // then User PATH, then whatever it inherited (WindowsEnvironmentRefresh.RebuildPath), so
  // System32's WSL launcher wins over a Git Bash this process found first on its own PATH. Probing
  // with this process's PATH said "bash works" on a runner where every PTY spec's bash was the WSL
  // launcher with no distro.
  const env: NodeJS.ProcessEnv = { ...process.env, WSL_UTF8: "1" };
  if (process.platform === "win32") {
    const reg = spawnSync("pwsh", ["-NoProfile", "-NonInteractive", "-Command",
      "[Environment]::GetEnvironmentVariable('Path','Machine'); [Environment]::GetEnvironmentVariable('Path','User')"],
      { encoding: "utf8", timeout: 30_000 });
    if (!reg.error && reg.status === 0) {
      const inherited = Object.entries(process.env).find(([k]) => k.toLowerCase() === "path")?.[1] ?? "";
      for (const k of Object.keys(env)) if (k.toLowerCase() === "path") delete env[k];
      env.Path = [...(reg.stdout ?? "").split(/\r?\n/), inherited].filter(Boolean).join(";");
    }
  }
  const r = spawnSync("bash", ["--norc", "--noprofile", "-c", "echo bt-bash-ok"], {
    encoding: "utf8",
    timeout: 60_000,
    env,
  });
  if (r.error) return `bash cannot be started here (${(r.error as NodeJS.ErrnoException).code ?? r.error.message})`;
  if ((r.stdout ?? "").includes("bt-bash-ok")) return null;
  const said = `${r.stdout ?? ""} ${r.stderr ?? ""}`.replace(/\0/g, "").replace(/\s+/g, " ").trim().slice(0, 160);
  return `the local bash does not run a shell for this account${said ? `: ${said}` : ""}`;
}

// ── Assertion helpers ──────────────────────────────────────────────────────────

/**
 * Assert that the last execution produced rich object output (table/fallback rows)
 * and zero error messages. This is the canonical check for any command that should
 * return PS objects (ls, Get-ChildItem, Get-Process, etc.).
 *
 * Fails if:
 *   - The command produced an error (.error-message visible)
 *   - The command produced only plain text (.output-block, no object rendering)
 *   - No output at all (empty execution)
 */
export async function assertRichObjectOutput(page: Page): Promise<void> {
  // Error messages must not appear — any error means the command failed.
  const errorCount = await page.locator('.error-message').count();
  if (errorCount > 0) {
    const errorText = await page.locator('.error-message').first().textContent();
    throw new Error(`Command produced an error: ${errorText?.trim()}`);
  }
  // Must render at least one object row — either a full table or a fallback row.
  // .no-output is acceptable only for intentionally-empty commands; here we expect entries.
  const objectTable = page.locator('.object-table-wrapper, .fallback-row');
  await expect(objectTable.first()).toBeVisible({ timeout: 15_000 });
}

/**
 * Assert that no error messages are present and the last output element contains
 * expected text. Checks both .output-block (plain text) and .object-table-wrapper
 * (PathInfo and other objects rendered as tables).
 */
export async function assertTextOutput(page: Page, pattern: string | RegExp): Promise<void> {
  const errorCount = await page.locator('.error-message').count();
  if (errorCount > 0) {
    const errorText = await page.locator('.error-message').first().textContent();
    throw new Error(`Command produced an error: ${errorText?.trim()}`);
  }
  // executionOutput covers .output-block, .object-table-wrapper, .fallback-row, etc.
  // toContainText searches innerText — works for both text blocks and table cells.
  await expect(executionOutput(page).last()).toContainText(pattern, { timeout: 15_000 });
}

// ── xterm focus helpers ────────────────────────────────────────────────────────

/**
 * Focus the xterm terminal so keyboard events reach it reliably.
 * Clicks the xterm container, waits for focus to settle, then focuses the
 * hidden helper textarea that xterm.js uses for keyboard input.
 */
export async function focusXterm(page: Page): Promise<void> {
  // Click near the top-left, where the rows are. An inline PTY shrinks to its content inside a
  // clipped wrapper while `.xterm` keeps its full height, so the element's CENTRE can sit outside
  // the visible area and the click lands on `.output-container` ("intercepts pointer events").
  // Passes locally only because a fast pwsh prompt arrives after the click, not before the shrink.
  await xtermContainer(page).click({ position: { x: 20, y: 6 } });
  await page.waitForTimeout(500);
  await page.evaluate(() =>
    (document.querySelector('.desktop-content:not(.hidden) .xterm:not(.exec-slot.parked *) .xterm-helper-textarea') as HTMLElement)?.focus()
  );
}

/**
 * Read visible xterm buffer text from the active desktop. This relies on the
 * dev/test-only __beagleXterm handle exposed by the frontend components.
 *
 * The first terminal ON SCREEN: another process's running terminal stays mounted in a parked slot, ahead of
 * it in the page when its process is, and empty after a reload (its output waits until it is shown). Read
 * instead of the one on screen, it made a working terminal look blank for a test's whole timeout.
 */
export async function readXtermContent(page: Page): Promise<string> {
  return page.evaluate(() => {
    const xterm = document.querySelector('.desktop-content:not(.hidden) .xterm:not(.exec-slot.parked *)') as
      | (HTMLElement & {
          __beagleXterm?: {
            buffer: {
              active: {
                length: number;
                getLine(index: number): { translateToString(trimRight?: boolean): string } | undefined;
              };
            };
          };
        })
      | null;

    const terminal = xterm?.__beagleXterm;
    if (!terminal) return '';

    const buffer = terminal.buffer.active;
    const rows: string[] = [];
    for (let i = 0; i < buffer.length; i++) {
      rows.push(buffer.getLine(i)?.translateToString(true) ?? '');
    }
    return rows.join('\n').trimEnd();
  });
}

/**
 * The text of the ONE terminal inside `scope` (a block, a pane), where {@link readXtermContent} reads
 * whichever xterm comes first on the desktop. '' while `scope` has no terminal yet.
 */
export async function readXtermContentIn(scope: Locator): Promise<string> {
  const xterm = scope.locator('.xterm').first();
  if ((await xterm.count()) === 0) return '';
  return xterm.evaluate((el) => {
    const terminal = (el as HTMLElement & {
      __beagleXterm?: { buffer: { active: { length: number; getLine(i: number): { translateToString(trimRight?: boolean): string } | undefined } } };
    }).__beagleXterm;
    if (!terminal) return '';
    const buffer = terminal.buffer.active;
    const rows: string[] = [];
    for (let i = 0; i < buffer.length; i++) rows.push(buffer.getLine(i)?.translateToString(true) ?? '');
    return rows.join('\n').trimEnd();
  });
}

/** Types into the ONE terminal inside `scope` (see {@link readXtermContentIn}), then Enter unless told not to. */
export async function typeInXtermIn(page: Page, scope: Locator, text: string, pressEnter = true): Promise<void> {
  const xterm = scope.locator('.xterm').first();
  // Near the top-left, where the rows are (see focusXterm).
  await xterm.click({ position: { x: 20, y: 6 } });
  await xterm.locator('.xterm-helper-textarea').focus();
  await page.keyboard.type(text);
  if (pressEnter) await page.keyboard.press('Enter');
}

/**
 * Count xterm cells carrying a non-default foreground colour.
 *
 * "The terminal is monochrome" is a claim about cell ATTRIBUTES, not text — the escape
 * codes are consumed by the parser, so `readXtermContent` looks identical whether colour
 * arrived or not. Reading the rendered attributes is the only way to tell, and it catches
 * both halves of the real failure: escape sequences stripped in transit, and the child
 * program deciding not to emit them because its stdout was not a TTY.
 */
export async function countColoredXtermCells(page: Page): Promise<number> {
  return page.evaluate(() => {
    const xterm = document.querySelector('.desktop-content:not(.hidden) .xterm:not(.exec-slot.parked *)') as
      | (HTMLElement & {
          __beagleXterm?: {
            buffer: {
              active: {
                length: number;
                getLine(index: number): {
                  length: number;
                  getCell(x: number): { isFgDefault(): boolean; getChars(): string } | undefined;
                } | undefined;
              };
            };
          };
        })
      | null;

    const terminal = xterm?.__beagleXterm;
    if (!terminal) return -1;

    const buffer = terminal.buffer.active;
    let colored = 0;
    for (let y = 0; y < buffer.length; y++) {
      const line = buffer.getLine(y);
      if (!line) continue;
      for (let x = 0; x < line.length; x++) {
        const cell = line.getCell(x);
        if (!cell) continue;
        if (cell.getChars().trim().length > 0 && !cell.isFgDefault()) colored++;
      }
    }
    return colored;
  });
}

export async function readXtermGeometry(page: Page): Promise<{ cols: number; rows: number } | null> {
  return page.evaluate(() => {
    const xterm = document.querySelector('.desktop-content:not(.hidden) .xterm:not(.exec-slot.parked *)') as
      | (HTMLElement & { __beagleXterm?: { cols: number; rows: number } })
      | null;
    const terminal = xterm?.__beagleXterm;
    return terminal ? { cols: terminal.cols, rows: terminal.rows } : null;
  });
}

/**
 * Focus the xterm terminal and type text, optionally pressing Enter afterward.
 */
export async function typeInXterm(page: Page, text: string, pressEnter = true): Promise<void> {
  await focusXterm(page);
  await page.keyboard.type(text);
  if (pressEnter) await page.keyboard.press('Enter');
}

// ── checkWorkspaceServer ───────────────────────────────────────────────────────

/**
 * Check if the workspace server binary is deployed in the SSH Docker fixture.
 * This checks the beagleterm-ssh-fixture container for the workspace-server binary.
 */
export async function checkWorkspaceServer(): Promise<boolean> {
  try {
    const { execSync } = await import("child_process");
    const dockerCmd = process.platform === "win32" ? "wsl docker" : "docker";
    const result = execSync(
      // The E2E instance's install directory (remote-layout.ts), where setup.sh pre-deploys.
      `${dockerCmd} exec beagleterm-ssh-fixture test -x ${FIXTURE_SERVER_DIR}/workspace-server && echo yes`,
      { encoding: "utf8", stdio: "pipe" }
    ).trim();
    return result === "yes";
  } catch {
    return false;
  }
}

// ── CodeMirror locator helpers ─────────────────────────────────────────────────

/**
 * Locator for the CodeMirror editor container (.cm-editor).
 */
export const cmEditor = (page: Page): Locator => page.locator('.cm-editor');

/**
 * Locator for the CodeMirror editable content area (.cm-content).
 */
export const cmContent = (page: Page): Locator => page.locator('.cm-content');

// ── Session setup factories ────────────────────────────────────────────────────

/**
 * Set up an SSH workspace session. Checks SSH fixture availability and workspace
 * server deployment, creates a browser context + page, and connects.
 *
 * Returns context, page, and status flags. Caller must close context when done.
 */
export async function setupSshWorkspaceSession(
  browser: Browser,
  uri = "workspace://testuser@beagle-test-ssh"
): Promise<{
  context: BrowserContext;
  page: Page;
  sshAvailable: boolean;
  workspaceServerDeployed: boolean;
  connected: boolean;
  /** Why the connect failed. A failed connect is a FAILURE for the caller, never a skip. */
  connectError?: string;
}> {
  const sshAvailable = await checkSshFixture();
  let workspaceServerDeployed = false;
  let connected = false;
  let connectError: string | undefined;
  let context: BrowserContext | undefined;
  let page: Page | undefined;

  if (sshAvailable) {
    workspaceServerDeployed = await checkWorkspaceServer();
  }

  if (sshAvailable && workspaceServerDeployed) {
    // A fresh page restores every desktop earlier specs left in the E2E database and reconnects
    // them beside this one — an unreachable host among them included — so start from none, as
    // gotoAppWithConnection does. waitForSession carries the remote cold-connect budget; the
    // hard 20s race here was below it.
    await closeAllSessions();
    context = await browser.newContext();
    page = await context.newPage();
    try {
      await waitForSession(page, `/?auto-session=${encodeURIComponent(uri)}`);
      connected = true;
    } catch (err) {
      connectError = (err as Error).message.split("\n")[0];
      await context.close();
      context = undefined;
      page = undefined;
    }
  }

  return {
    context: context!,
    page: page!,
    sshAvailable,
    workspaceServerDeployed,
    connected,
    connectError,
  };
}

/**
 * Set up a WSL session. Checks WSL fixture availability, gets the default distro,
 * checks the session server, creates a browser context + page, and connects.
 *
 * Returns context, page, and status flags. Caller must close context when done.
 */
export async function setupWslSession(browser: Browser): Promise<{
  context: BrowserContext;
  page: Page;
  wslAvailable: boolean;
  distro: string | null;
  sessionServerDeployed: boolean;
  connected: boolean;
}> {
  let wslAvailable = false;
  let distro: string | null = null;
  let sessionServerDeployed = false;
  let connected = false;
  let context: BrowserContext | undefined;
  let page: Page | undefined;

  if (isWindows) {
    wslAvailable = await checkWslFixture();
    if (wslAvailable) distro = await getDefaultWslDistro();
    sessionServerDeployed = await checkWslSessionServer();

    if (wslAvailable && distro && sessionServerDeployed) {
      context = await browser.newContext();
      page = await context.newPage();
      try {
        await waitForSession(
          page,
          `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`
        );
        connected = true;
      } catch {
        connected = false;
        await context.close();
        context = undefined;
        page = undefined;
      }
    }
  }

  return {
    context: context!,
    page: page!,
    wslAvailable,
    distro,
    sessionServerDeployed,
    connected,
  };
}

/**
 * Set up a Docker session. Checks Docker fixture availability, creates a browser
 * context + page, and starts a local session.
 *
 * Returns context, page, and status flags. Caller must close context when done.
 */
export async function setupDockerSession(browser: Browser): Promise<{
  context: BrowserContext;
  page: Page;
  dockerAvailable: boolean;
  connected: boolean;
}> {
  const dockerAvailable = await checkDockerFixture();
  let connected = false;
  let context: BrowserContext | undefined;
  let page: Page | undefined;

  if (dockerAvailable) {
    context = await browser.newContext();
    page = await context.newPage();
    try {
      await waitForSession(page, "/?auto-session");
      connected = true;
    } catch {
      connected = false;
      await context.close();
      context = undefined;
      page = undefined;
    }
  }

  return {
    context: context!,
    page: page!,
    dockerAvailable,
    connected,
  };
}

/**
 * The console's shell (docs/features/cli.md): the entry's target button reads `{machine} · {shell} ▾`, and the shell
 * is changed in its dialog. Switches between `ps-bash` and `pwsh` — what the old PS / bash toggle's click did.
 */
export async function toggleShell(page: Page): Promise<void> {
  const button = page.locator('.desktop-content:not(.hidden) [data-testid="console-target"]');
  const now = ((await button.textContent()) ?? '').includes('ps-bash') ? 'ps-bash' : 'pwsh';
  await button.click();
  const dialog = page.getByTestId('console-target-dialog');
  await dialog.getByTestId(`console-shell-${now === 'ps-bash' ? 'pwsh' : 'ps-bash'}`).click();
  await dialog.getByTestId('console-target-apply').click();
  await expect(dialog).toHaveCount(0);
}

/**
 * A terminal beside the active desktop's console: a desktop has one command window (docs/features/cli.md), so what a
 * test needs a second process for is a terminal. It joins the desktop once its session is connected, and comes to the
 * front then. The console is in front again after it, or with `front: 'terminal'` the terminal stays there. Answers
 * the process ids of both.
 */
export async function addTerminalBeside(page: Page, front: 'console' | 'terminal' = 'console'): Promise<{ console: string; terminal: string }> {
  const terminal = await page.evaluate(async () => {
    const { desktopStore } = await import('/src/lib/stores/desktop.svelte.ts' as string);
    return desktopStore.createPtyProcess(desktopStore.activeDesktopId, 'pwsh', ['-NoLogo', '-NoProfile']) as string;
  });
  const inFront = () => page.evaluate(async () => {
    const { desktopStore } = await import('/src/lib/stores/desktop.svelte.ts' as string);
    return desktopStore.activeForegroundProcess?.id as string | undefined;
  });
  await expect.poll(inFront, { message: 'the new terminal did not come to the front', timeout: 30_000 }).toBe(terminal);
  const console = await page.evaluate(async (show) => {
    const { desktopStore } = await import('/src/lib/stores/desktop.svelte.ts' as string);
    const cli = desktopStore.activeDesktop.processes.find((p: { cliRole?: string }) => p.cliRole === 'cli');
    if (show) desktopStore.foregroundProcess(desktopStore.activeDesktopId, cli.id);
    return cli.id as string;
  }, front === 'console');
  await expect.poll(inFront).toBe(front === 'console' ? console : terminal);
  if (front === 'console') await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  return { console, terminal };
}
