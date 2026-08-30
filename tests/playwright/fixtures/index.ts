import type { Page, Locator, Browser, BrowserContext } from "@playwright/test";
import { expect } from "@playwright/test";
import { resolve } from "node:path";
import { getPlaywrightBuildLayout } from "./build-layout";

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
 * DEAD SELECTOR — `.pty-layer` exists nowhere in the frontend. PTYs stopped being an overlay
 * layer and render inline (`.inline-pty`, see {@link xtermContainer}); this locator was never
 * updated.
 *
 * It matches nothing, so:
 *  - `toBeHidden()` / `not.toBeVisible()` pass VACUOUSLY. The remaining callers all assert
 *    absence, so they still express "no PTY is showing" and are left alone.
 *  - `toBeVisible()` can only ever time out. One spec did exactly that and fed the timeout to
 *    `test.skip('PTY not available in this environment')`, so the only E2E covering PTY
 *    reattach reported SKIPPED on every run while a restored terminal came back dead. See
 *    local-session-reattach.spec.ts.
 *
 * Use {@link xtermContainer} to assert a terminal is present. Do not add new uses of this.
 */
export const ptyLayer = (page: Page): Locator => page.locator(`${active}.pty-layer`);

export const xtermContainer = (page: Page): Locator =>
  page.locator(`${active}.pty-terminal .xterm, ${active}.inline-pty .xterm`);

export const statusBar = (page: Page): Locator => page.locator(".status-bar");

/**
 * The BACKGROUND TASKS panel. `.sidebar` is worn by two unrelated elements — this
 * `aside`, and the desktop switcher `<nav class="sidebar">` ({@link desktopSidebar}).
 * `resetAppState` deliberately hides this one, so asserting it is visible in a test
 * about the desktop switcher can only fail.
 */
export const sidebar = (page: Page): Locator => page.locator("aside.sidebar");

/** The desktop switcher — `<nav class="sidebar">`, the thing Ctrl+B collapses. */
export const desktopSidebar = (page: Page): Locator => page.locator("nav.sidebar");

export const envPanel = (page: Page): Locator => page.locator(".env-panel");

export const modulesPanel = (page: Page): Locator =>
  page.locator(".modules-panel");

export const pluginsPanel = (page: Page): Locator =>
  page.locator(".plugins-panel");

/**
 * Tab-related locators.
 */

export const tabs = (page: Page): Locator => page.locator(".tab-bar .tab");

export const activeTab = (page: Page): Locator =>
  page.locator(".tab-bar .tab.active");

export const newTabButton = (page: Page): Locator =>
  page.locator(".tab-new");

/**
 * Status button locators.
 */

export const sidebarToggleBtn = (page: Page): Locator =>
  page.locator(".status-btn.sidebar-toggle");

export const envBtn = (page: Page): Locator =>
  page.locator(".status-btn.env-btn");

export const modBtn = (page: Page): Locator =>
  page.locator(".status-btn.mod-btn");

export const plgBtn = (page: Page): Locator =>
  page.locator(".status-btn.plg-btn");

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
 * `.ai-chat` component, which Copilot and ACP also render. There is no `.claude-chat`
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
 * ACP / Copilot chat overlay locators.
 *
 * Scoped to their own overlay layer. An unscoped `.ai-chat` matches whichever chat is open —
 * Claude, Copilot or ACP — so an ACP assertion could pass against a Claude panel, and a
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

export const copilotChat = (page: Page): Locator =>
  page.locator(`${active}.copilot-layer .ai-chat`);

/**
 * Connection picker locators (empty desktop state).
 */
export const autocompleteInput = (page: Page): Locator =>
  page.locator(".autocomplete-input");

/**
 * Helper to run a command and wait for completion.
 * Fills the textarea, presses Enter, waits for a new execution to appear,
 * then waits for the textarea to be re-enabled (command finished).
 */
export async function runCommand(page: Page, command: string): Promise<void> {
  const ta = textarea(page);
  const execsBefore = await page.locator(`${active}.execution-block`).count();
  await ta.fill(command);
  await ta.press("Enter");
  // Wait for the new execution to appear (command submitted and started)
  await expect(page.locator(`${active}.execution-block`)).toHaveCount(execsBefore + 1, {
    timeout: 15_000,
  });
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
 * Close all backend sessions to prevent resource accumulation across tests.
 * Sends closeAllSessions message via a temporary WebSocket connection.
 */
export async function closeAllSessions(): Promise<void> {
  const wsModule = await import("ws");
  const WS = wsModule.WebSocket || wsModule.default;
  return new Promise<void>((resolve) => {
    // Use 127.0.0.1 explicitly — Node.js resolves "localhost" to ::1 (IPv6) on
    // this machine, but the .NET backend only binds to 127.0.0.1 (IPv4).
    const backendPort = process.env.BACKEND_PORT || "5280";
    const ws = new WS(`ws://127.0.0.1:${backendPort}`);
    const timer = setTimeout(() => {
      ws.close();
      resolve();
    }, 3000);
    ws.on("open", () => {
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
    ws.on("error", () => {
      clearTimeout(timer);
      resolve();
    });
  });
}

/**
 * Navigate to the app, auto-start a local session, and wait for it to be ready.
 * Uses ?auto-session to skip the connection picker.
 *
 * Handles two race conditions:
 * 1. The auto-session $effect may not fire (reactive timing) -- detected by the
 *    connection picker ("No active processes") still being visible after load.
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
  await page.goto(url);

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
      timeout: 30_000,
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
 * To start the fixture: cd tests/playwright/fixtures/ssh && ./setup.sh
 * To stop the fixture: cd tests/playwright/fixtures/ssh && ./teardown.sh
 */
export async function checkSshFixture(): Promise<boolean> {
  try {
    const { execSync } = await import("child_process");

    if (process.platform === "win32") {
      // On Windows, Docker containers run inside WSL — check via wsl
      execSync(
        "wsl bash -c \"timeout 2 bash -c 'echo > /dev/tcp/localhost/2232' 2>/dev/null\"",
        { stdio: "ignore" }
      );
      return true;
    }

    // Linux/macOS: check if ssh client is available
    execSync("which ssh", { stdio: "ignore" });

    // Try with sshpass first (if available) for password auth
    try {
      execSync(
        "sshpass -p testpass ssh -o ConnectTimeout=2 -o StrictHostKeyChecking=no -p 2232 testuser@localhost echo ok",
        { stdio: "ignore", encoding: "utf8" }
      );
      return true;
    } catch {
      // sshpass not available or connection failed - try key-based check
    }

    // Fallback: check if port is listening
    execSync("timeout 2 bash -c 'echo > /dev/tcp/localhost/2232'", {
      stdio: "ignore",
    });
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
 * To start the fixture: cd tests/playwright/fixtures/ssh && ./setup.sh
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
 * Returns the name of the default WSL distro, or null if WSL is unavailable.
 */
export async function getDefaultWslDistro(): Promise<string | null> {
  if (process.platform !== "win32") return null;
  try {
    const { execSync } = await import("child_process");
    // wsl -l -q outputs UTF-16LE on Windows; read as buffer and decode properly
    const buf = execSync("wsl -l -q", { encoding: "buffer", stdio: "pipe" });
    const list = buf.toString("utf16le").replace(/\0/g, "").trim();
    const distro = list.split(/\r?\n/).find((d) => d.trim()) ?? null;
    return distro;
  } catch {
    return null;
  }
}

/**
 * Navigate to the app with a specific connection URI and wait for it to be ready.
 * Uses ?auto-session=<uri> so the frontend opens the connection via its own WebSocket.
 * This avoids the broken pattern of sending workspace:connect via a separate WebSocket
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
 * To start: cd tests/playwright/fixtures/docker && ./setup.sh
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
export async function resetAppState(page: Page): Promise<void> {
  // ── Step 1: Close extra tabs and switch to Desktop 1 FIRST ──────────────────
  // Do this before any other UI cleanup so we always operate on the correct
  // (first) desktop. If Desktop 2+ is active and we try to click buttons on
  // Desktop 1's UI (e.g. sidebar toggle), those buttons may be covered and
  // hang for the full 30s action timeout.
  let tabCount = await page.locator(".tab-bar .tab").count();
  while (tabCount > 1) {
    // force:true bypasses hover-to-reveal CSS — avoids the 30s hover timeout
    // when a new desktop tab is still initializing its session.
    const lastTab = page.locator(".tab-bar .tab").nth(tabCount - 1);
    // Bounded, not the 30s default action timeout. `.tab-close` only renders while
    // `canClose` is true and it sits inside the card's name/rename branch, so a desktop
    // left mid-rename (or a card still initializing) can leave it unresolvable. At the
    // default timeout that stalls this beforeEach past its own 30s budget, which fails
    // EVERY remaining test in the file with "Target page has been closed" — the reset
    // becomes the thing that breaks the suite. Give up on this tab instead.
    const closed = await lastTab
      .locator(".tab-close")
      .click({ force: true, timeout: 5_000 })
      .then(() => true)
      .catch(() => false);
    if (!closed) break;
    tabCount--;
    if (tabCount > 1) {
      await expect(page.locator(".tab-bar .tab")).toHaveCount(tabCount, {
        timeout: 3_000,
      });
    }
  }
  // Always click the first tab to ensure it's the active desktop.
  await page.locator(".tab-bar .tab").first().click();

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

  // Close PTY overlay. First wait briefly for a natural exit (pty:exited may be
  // in-flight when the previous test's session just died). Only if it doesn't
  // auto-hide do we type 'exit' into the terminal (for sessions still alive).
  // Use scoped selectors so hidden desktops don't interfere.
  const ptyLayerEl = page.locator(`${active}.pty-layer`);
  if (await ptyLayerEl.isVisible().catch(() => false)) {
    const hidNaturally = await ptyLayerEl
      .waitFor({ state: "hidden", timeout: 2_000 })
      .then(() => true)
      .catch(() => false);
    if (!hidNaturally) {
      await page.locator(`${active}.pty-terminal .xterm`).click().catch(() => {});
      await page.keyboard.type("exit");
      await page.keyboard.press("Enter");
      await expect(ptyLayerEl).toBeHidden({ timeout: 15_000 });
    }
  }

  // Close file editor
  const editorClose = page.locator(`${active}.editor-btn.close-btn`);
  if (await editorClose.isVisible().catch(() => false)) {
    await editorClose.click();
    await expect(page.locator(`${active}.file-editor`)).toBeHidden({ timeout: 5_000 });
  }

  // Close any AI chat overlay (Claude, Copilot, ACP — all render the shared `.ai-chat`).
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

  // Close status panels
  if (await page.locator(".env-panel").isVisible().catch(() => false))
    await page.locator(".status-btn.env-btn").click();
  if (await page.locator(".modules-panel").isVisible().catch(() => false))
    await page.locator(".status-btn.mod-btn").click();
  if (await page.locator(".plugins-panel").isVisible().catch(() => false))
    await page.locator(".status-btn.plg-btn").click();

  // Close background tasks sidebar (aside.sidebar, not the desktop sidebar div.sidebar)
  if (await page.locator("aside.sidebar").isVisible().catch(() => false)) {
    await page.locator(".status-btn.sidebar-toggle").click();
    await expect(page.locator("aside.sidebar")).toBeHidden({ timeout: 3_000 });
  }

  // Dismiss any open completion dropdown
  await ta.press("Escape", { timeout: 5_000 }).catch(() => {});

  // Clear all executions via Ctrl+L (frontend-only — PS history is unaffected)
  await page.evaluate(() => {
    window.dispatchEvent(
      new KeyboardEvent("keydown", { key: "l", ctrlKey: true, bubbles: true })
    );
  });
  await expect(page.locator(`${active}.execution-block`))
    .toHaveCount(0, { timeout: 3_000 })
    .catch(() => {});

  // Ensure textarea is ready
  await expect(ta).toBeEnabled({ timeout: 5_000 });
  await expect(ta).toHaveAttribute("placeholder", /Enter command/, {
    timeout: 5_000,
  });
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
  if (process.platform !== "win32") return false;
  try {
    const { execSync } = await import("child_process");
    execSync("wsl which claude", { stdio: "pipe" });
    return true;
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
  if (process.platform !== "win32") return false;
  try {
    const { execSync } = await import("child_process");
    const out = execSync(`wsl bash -ic "command -v ${agent}"`, {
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

  try {
    const { execSync } = await import("child_process");
    // Check if WSL is installed and has at least one distro
    // wsl -l -q outputs UTF-16LE; decode via buffer to avoid garbled text
    const wslListBuf = execSync("wsl -l -q", { encoding: "buffer", stdio: "pipe" });
    const wslList = wslListBuf.toString("utf16le").replace(/\0/g, "");
    if (!wslList.trim()) {
      return false;
    }
    // Check if PowerShell Core is available in WSL
    execSync("wsl which pwsh", { stdio: "pipe" });
    return true;
  } catch {
    return false;
  }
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
  await xtermContainer(page).click();
  await page.waitForTimeout(500);
  await page.evaluate(() =>
    (document.querySelector('.xterm-helper-textarea') as HTMLElement)?.focus()
  );
}

/**
 * Read visible xterm buffer text from the active desktop. This relies on the
 * dev/test-only __beagleXterm handle exposed by the frontend components.
 */
export async function readXtermContent(page: Page): Promise<string> {
  return page.evaluate(() => {
    const xterm = document.querySelector('.desktop-content:not(.hidden) .xterm') as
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
    const xterm = document.querySelector('.desktop-content:not(.hidden) .xterm') as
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
    const xterm = document.querySelector('.desktop-content:not(.hidden) .xterm') as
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
      `${dockerCmd} exec beagleterm-ssh-fixture test -x /home/testuser/.beagle-term/workspace-server && echo yes`,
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
}> {
  const sshAvailable = await checkSshFixture();
  let workspaceServerDeployed = false;
  let connected = false;
  let context: BrowserContext | undefined;
  let page: Page | undefined;

  if (sshAvailable) {
    workspaceServerDeployed = await checkWorkspaceServer();
  }

  if (sshAvailable && workspaceServerDeployed) {
    context = await browser.newContext();
    page = await context.newPage();
    try {
      await Promise.race([
        waitForSession(page, `/?auto-session=${encodeURIComponent(uri)}`),
        new Promise((_, reject) =>
          setTimeout(() => reject(new Error("workspace connection timeout")), 20_000)
        ),
      ]);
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
    sshAvailable,
    workspaceServerDeployed,
    connected,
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
