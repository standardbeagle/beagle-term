import { execFileSync } from "node:child_process";
import { randomUUID } from "node:crypto";
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { WebSocket } from "ws";
import { backendWsOptions, unauthorized } from "./dev-token.ts";
import { E2E_INSTANCE } from "./remote-layout.ts";
import { appRuntimeRoot } from "./temp.ts";

// The E2E stack's local session daemon from outside the page: find it, restart it, end its sessions. A plain module, so
// that the specs (through fixtures/index.ts) and a program run by node alone use the same one.

const isWindows = process.platform === "win32";

/** How long the reset may spend on posts. They are no reason to fail a spec that has nothing to do with them. */
const CLEAR_POSTS_MS = 5_000;

/**
 * Takes every post off this computer's daemon, over a session of its own that the reset then closes with the rest. The daemon
 * keeps posts when the terminals that posted them end, and it posts by itself (a plan is ready, a message waits for an agent that
 * ended). The next spec's page listed those too, and opened its panel with them: over the terminals, which were then narrower.
 *
 * @param {WebSocket} ws an open connection to the GUI backend
 * @returns {Promise<void>}
 */
async function clearPosts(ws) {
  const signal = AbortSignal.timeout(CLEAR_POSTS_MS);
  /** @returns {Promise<any>} the answer's payload */
  const ask = (type, payload, answer = `${type}:result`) => new Promise((resolve, reject) => {
    const correlationId = randomUUID();
    const settle = (/** @type {() => void} */ how) => {
      ws.off("message", heard);
      signal.removeEventListener("abort", late);
      how();
    };
    const late = () => settle(() => reject(new Error(`${type} was not answered`)));
    const heard = (/** @type {any} */ data) => {
      const msg = JSON.parse(data.toString());
      if (msg.payload?.correlationId !== correlationId) return;
      if (msg.type === answer) settle(() => resolve(msg.payload));
      else if (msg.type.endsWith(":error")) settle(() => reject(new Error(`${type}: ${msg.payload.error ?? msg.type}`)));
    };
    if (signal.aborted) return late();
    signal.addEventListener("abort", late);
    ws.on("message", heard);
    ws.send(JSON.stringify({ type, payload: { ...payload, correlationId } }));
  });

  const sessionManagerId = randomUUID();
  await ask("createSession", { name: "reset", sessionManagerId }, "session:created");
  const open = async () => (await ask("post:list", { sessionManagerId })).posts.filter((/** @type {any} */ p) => !p.dismissedAt);
  const ids = (await open()).map((/** @type {any} */ p) => p.id);
  // The daemon takes at most 500 at a time (ProjectMessageHandler.MaxNoticeIds).
  for (let i = 0; i < ids.length; i += 500) await ask("post:dismiss", { sessionManagerId, ids: ids.slice(i, i + 500) });
  // The window remembers what its panel showed (notice-column.svelte.ts), and would open with that post, dismissed or not.
  ws.send(JSON.stringify({ type: "ui:pref:set", payload: { key: "noticeColumn.shown", value: "closed" } }));
}

/**
 * Asks the GUI backend (BACKEND_PORT) to close every session, over a WebSocket of its own, and waits for the answer. What the
 * specs before posted goes first (`clearPosts`).
 *
 * @param {() => void} [onSent] called when the request is on its way: from then on the sessions may be gone
 * @returns {Promise<void>}
 */
export function requestCloseAllSessions(onSent) {
  return new Promise((resolve, reject) => {
    // Use 127.0.0.1 explicitly — Node.js resolves "localhost" to ::1 (IPv6) on
    // this machine, but the .NET backend only binds to 127.0.0.1 (IPv4).
    const backendPort = process.env.BACKEND_PORT || "5280";
    const ws = new WebSocket(`ws://127.0.0.1:${backendPort}`, backendWsOptions(backendPort));
    // Above the backend's own bound on the daemon-side stops (TerminalExecutionHandler
    // CloseAllDisconnectBudget, 10s): the layout is cleared only after them, so resolving
    // earlier let the next page restore the previous test's desktop — and the clear then land
    // underneath it.
    const timer = setTimeout(() => {
      ws.close();
      resolve();
    }, 15_000 + CLEAR_POSTS_MS);
    ws.on("open", async () => {
      await clearPosts(ws).catch((err) => console.log(`[closeAllSessions] posts stay: ${err.message}`));
      if (ws.readyState !== WebSocket.OPEN) return;
      onSent?.();
      ws.send(JSON.stringify({ type: "closeAllSessions", payload: {} }));
    });
    ws.on("message", (data) => {
      const msg = JSON.parse(data.toString());
      if (msg.type === "sessions:allClosed") {
        clearTimeout(timer);
        ws.close();
        resolve();
      }
    });
    ws.on("error", (err) => {
      clearTimeout(timer);
      const refused = unauthorized(err, backendPort);
      if (refused) reject(refused);
      else resolve();
    });
  });
}

/**
 * The E2E instance's local session daemons, read from their discovery files.
 *
 * The runtime dir is `$XDG_RUNTIME_DIR/beagle-term-<instance>` where that is set (most Linux hosts), else
 * `beagle-term-<user>-<instance>` in the temp directory; this worker's E2E backend runs as
 * instance E2E_INSTANCE (`e2e`, or a lane's `e2e-wN`), so its dirs end in `-<instance>`. The file is three lines: socket path, pid, start ticks
 * (see LocalServerDiscovery.Endpoint).
 *
 * @returns {{ infoPath: string, pid: number }[]}
 */
export function e2eSessionDaemons() {
  const root = appRuntimeRoot();
  const out = [];
  for (const dir of readdirSync(root)) {
    // This worker's instance only: `e2e`, or a lane's `e2e-wN` (fixtures/lanes.ts). `-e2e` is not
    // a suffix of `-e2e-w1`, so lane 0 never kills a sibling lane's daemon, nor the reverse.
    if (!dir.startsWith("beagle-term-") || !dir.endsWith(`-${E2E_INSTANCE}`)) continue;
    const infoPath = join(root, dir, "local-server.info");
    try {
      const lines = readFileSync(infoPath, "utf8").split(/\r?\n/);
      const pid = Number(lines[1]);
      if (Number.isInteger(pid) && pid > 0) out.push({ infoPath, pid });
    } catch {
      /* no daemon recorded in this dir */
    }
  }
  return out;
}

/**
 * This worker's PTY host(s), by the pipe on their command line (PtyHostProtocol.PipeName). Empty where there is none.
 *
 * @returns {number[]}
 */
export function e2ePtyHosts() {
  const suffix = `-${E2E_INSTANCE}-v`;
  try {
    const listed = isWindows
      ? execFileSync("powershell", ["-NoLogo", "-NoProfile", "-Command",
          "Get-CimInstance Win32_Process -Filter \"CommandLine LIKE '%beagle-ptyhost-%'\" | ForEach-Object { \"$($_.ProcessId) $($_.CommandLine)\" }"],
          { encoding: "utf8", timeout: 30_000, windowsHide: true })
      : execFileSync("pgrep", ["-af", "beagle-ptyhost-"], { encoding: "utf8", timeout: 10_000 });
    return listed.split(/\r?\n/)
      .filter((line) => /PtyHost(\.dll|\.exe)/i.test(line) && new RegExp(`--pipe\\s+"?\\S*beagle-ptyhost-\\S*${suffix}\\d`).test(line))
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
 * Where terminals and /claude agents live in the PTY host, a killed daemon leaves them running and the next
 * one takes them over (live-upgrade.md §10.7). `endTerminals` kills the PTY host too: what a
 * restart of the computer, or a sign-out, does to both.
 *
 * @param {number} [timeoutMs]
 * @param {{ endTerminals?: boolean }} [opts]
 * @returns {Promise<number[]>}
 */
export async function restartSessionDaemon(timeoutMs = 90_000, opts = {}) {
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
  const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
  const oldPids = new Set(before.map((d) => d.pid));
  const upBy = Date.now() + timeoutMs;
  while (Date.now() < upBy) {
    const now = e2eSessionDaemons();
    if (now.length > 0 && now.every((d) => !oldPids.has(d.pid))) break;
    await sleep(1_000);
  }
  return before.map((d) => d.pid);
}
