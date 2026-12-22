import type { Page } from "@playwright/test";
import { backendWsOptions } from './dev-token';

/**
 * Perf-harness plumbing: pulls the frontend ring (window.__beaglePerf) and the backend ring
 * (perf:* over the message bus), merges them, and renders a comparison report.
 *
 * Both halves must be armed by starting the backend with BEAGLE_TRACE=perf — the frontend
 * mirrors that setting via the config:trace handshake, so there is a single switch.
 */

export interface OpStats {
  op: string;
  /** Low-cardinality bucket dimension: message type, RPC method, connect stage, host. */
  key?: string;
  count: number;
  meanMs: number;
  p50Ms: number;
  p95Ms: number;
  p99Ms: number;
  maxMs: number;
  totalMs: number;
}

export interface PerfSnapshot {
  /** Frontend ops (fe.*) as recorded in the browser. */
  frontend: OpStats[];
  /** Backend ops (msg.*, rpc.*, bridge.*, connect.*) pulled over the bus. */
  backend: OpStats[];
  /** False when BEAGLE_TRACE=perf was not set — results would otherwise read as "all fast". */
  backendEnabled: boolean;
  frontendEnabled: boolean;
}

/** Journey timings for one connection type, in milliseconds. */
export interface JourneyResult {
  transport: string;
  /** Wall-clock from navigation start to an interactive session. */
  connectMs: number;
  /** Per-keystroke echo latencies measured in the terminal. */
  echoMs: number[];
  /** Submit→first-output latencies for immediate commands. */
  commandMs: number[];
  /**
   * Spans recorded during connection (connect.stage / connect.total live here). Captured
   * before the interaction phase, which resets the rings — otherwise bootstrap costs would
   * be averaged into steady-state typing numbers, flattering both.
   */
  connectSnapshot: PerfSnapshot;
  /** Spans recorded during the typing/command phase only. */
  snapshot: PerfSnapshot;
  /** Populated when a transport was unavailable; the row is reported as skipped. */
  skipped?: string;
  /**
   * Why a column is empty (shell wouldn't start, no samples recorded). Without this an
   * empty cell reads as "zero latency" instead of "not measured".
   */
  note?: string;
}

const PERF_TIMEOUT_MS = 10_000;

/**
 * Round-trips a perf:* request over a short-lived WebSocket to the backend.
 *
 * Deliberately not routed through the page: the page's own bridge would deliver the reply
 * to application handlers, and adding a harness-only subscription there would itself
 * perturb the fe.msg.in numbers we are trying to measure.
 */
async function backendPerfRequest(
  type: "perf:snapshot" | "perf:reset" | "perf:enable",
  backendUrl: string,
  payload: Record<string, unknown> = {}
): Promise<{ enabled: boolean; ops: OpStats[] }> {
  const wsModule = await import("ws");
  const WS = (wsModule as any).WebSocket || (wsModule as any).default;
  const replyType = `${type}:result`;

  return new Promise((resolve, reject) => {
    const ws = new WS(backendUrl, backendWsOptions());
    const timer = setTimeout(() => {
      try { ws.close(); } catch { /* already closing */ }
      reject(new Error(`Timed out waiting for ${replyType}`));
    }, PERF_TIMEOUT_MS);

    ws.on("open", () => ws.send(JSON.stringify({ type, payload })));
    ws.on("error", (err: Error) => {
      clearTimeout(timer);
      reject(err);
    });
    ws.on("message", (raw: Buffer | string) => {
      let msg: any;
      try { msg = JSON.parse(raw.toString()); } catch { return; }
      if (msg?.type !== replyType) return;
      clearTimeout(timer);
      try { ws.close(); } catch { /* already closing */ }
      resolve({
        enabled: Boolean(msg.payload?.enabled),
        ops: (msg.payload?.ops ?? []) as OpStats[],
      });
    });
  });
}

function backendWsUrl(): string {
  const port = process.env.BACKEND_PORT || "5280";
  // 127.0.0.1, not "localhost": Node resolves localhost to ::1 while the .NET backend
  // binds IPv4 only. No "/ws" suffix either — that path exists only on the Vite proxy;
  // the backend's own listener is at the root. Matches closeAllSessions in ./index.ts.
  return `ws://127.0.0.1:${port}`;
}

/**
 * Arms both halves of the measurement.
 *
 * Uses the runtime toggle rather than requiring BEAGLE_TRACE=perf, so the harness can
 * profile an already-running dev server. Returns whether the backend actually armed —
 * a false here means the backend predates the perf handler and its columns will be empty.
 */
export async function armPerf(page: Page): Promise<boolean> {
  let backendArmed = false;
  try {
    const res = await backendPerfRequest("perf:enable", backendWsUrl(), { enabled: true });
    backendArmed = res.enabled;
  } catch {
    backendArmed = false;
  }
  // The frontend switch is independent: window.__beaglePerf is installed as soon as the
  // bridge exists, so it can be armed without waiting on the config:trace handshake.
  await page.evaluate(() => {
    const p = (window as any).__beaglePerf;
    p?.setEnabled?.(true);
    p?.reset?.();
  });
  return backendArmed;
}

/** Clears both rings so a measured phase isn't polluted by setup traffic. */
export async function resetPerf(page: Page): Promise<void> {
  await backendPerfRequest("perf:reset", backendWsUrl()).catch(() => {
    // A backend without the perf handler (older build) still lets the frontend half run.
  });
  await page.evaluate(() => (window as any).__beaglePerf?.reset?.());
}

/** Pulls and merges both rings. */
export async function collectPerf(page: Page): Promise<PerfSnapshot> {
  const backend = await backendPerfRequest("perf:snapshot", backendWsUrl()).catch(() => ({
    enabled: false,
    ops: [] as OpStats[],
  }));

  const frontend = await page.evaluate(() => {
    const p = (window as any).__beaglePerf;
    return {
      enabled: Boolean(p?.enabled?.()),
      ops: (p?.snapshot?.() ?? []) as OpStats[],
    };
  });

  return {
    frontend: frontend.ops,
    backend: backend.ops,
    frontendEnabled: frontend.enabled,
    backendEnabled: backend.enabled,
  };
}

/**
 * Measures keystroke→echo latency in an xterm terminal by typing single characters with a
 * gap between them, then reading the frontend's own echo ring.
 *
 * A gap is essential: typing a burst lets several keystrokes share one echo frame, which
 * would report a latency far below what a human typing at speed actually experiences.
 */
export async function measureEcho(
  page: Page,
  keystrokes = 20,
  gapMs = 120
): Promise<number[]> {
  const target = page.locator(
    ".desktop-content:not(.hidden) .pty-terminal .xterm, .desktop-content:not(.hidden) .inline-pty .xterm"
  );
  // Top-left, where the rows are, and bounded. An inline PTY shrinks to its content inside a
  // clipped wrapper while `.xterm` keeps its full height, so a click on the element's CENTRE
  // lands on `.output-container` ("intercepts pointer events") — and with no action timeout
  // playwright retried it until the 15-minute test timeout, holding the batch and its servers
  // (see focusXterm in fixtures/index.ts, which learned this first).
  await target.first().click({ position: { x: 20, y: 6 }, timeout: 30_000 });

  // Wait for the shell to finish starting: its output stops changing. Keystrokes typed while
  // pwsh is still loading PSReadLine are buffered and echoed together at the prompt, so the
  // first samples measured shell startup (221ms, 1122ms) rather than typing — and only 11 of
  // 20 keystrokes produced a sample at all. bash starts in milliseconds, which hid it on
  // WSL/SSH. Quiet alone is not enough — pwsh prints its banner and then loads the profile in
  // silence — so the text must also end at a prompt. Bounded: a shell that never settles is
  // measured as it is.
  const text = () => target.first().innerText({ timeout: 5_000 }).catch(() => "");
  let last = await text();
  let stableSince = Date.now();
  for (const deadline = Date.now() + 15_000; Date.now() < deadline; ) {
    await page.waitForTimeout(100);
    const now = await text();
    if (now !== last) {
      last = now;
      stableSince = Date.now();
    } else if (/[>$#%]\s*$/.test(now.trimEnd()) && Date.now() - stableSince >= 500) {
      break;
    }
  }
  const startedAt = await page.evaluate(() => performance.now());

  for (let i = 0; i < keystrokes; i++) {
    // Printable characters only — control keys may not echo at all, which would leave
    // the echo tracker holding a pending timestamp and skew the next sample high.
    await page.keyboard.type("x");
    await page.waitForTimeout(gapMs);
  }
  // Let the final echo land before reading the ring.
  await page.waitForTimeout(300);

  return page.evaluate((since) => {
    const p = (window as any).__beaglePerf;
    return ((p?.events?.("fe.pty.echo", 500) ?? []) as { durationMs: number; atMs: number }[])
      .filter((e) => e.atMs >= since)
      .map((e) => e.durationMs);
  }, startedAt);
}

/** Reads recorded submit→first-output latencies for the rich command path. */
export async function readCommandLatencies(page: Page): Promise<number[]> {
  return page.evaluate(() => {
    const p = (window as any).__beaglePerf;
    return ((p?.events?.("fe.cmd.firstOutput", 500) ?? []) as { durationMs: number }[]).map(
      (e) => e.durationMs
    );
  });
}

function pct(values: number[], q: number): number {
  if (values.length === 0) return NaN;
  const sorted = [...values].sort((a, b) => a - b);
  if (sorted.length === 1) return sorted[0];
  const rank = Math.ceil(q * sorted.length) - 1;
  return sorted[Math.min(Math.max(rank, 0), sorted.length - 1)];
}

function fmt(n: number): string {
  return Number.isNaN(n) ? "—" : n.toFixed(1);
}

/** One aggregated bucket as a fixed-width row: `op key   n=..  p50=..  p95=..  max=..` */
function statLine(op: OpStats): string {
  const label = op.key ? `${op.op} ${op.key}` : op.op;
  return (
    `${label.slice(0, 34).padEnd(34)} n=${String(op.count).padEnd(5)} ` +
    `p50=${fmt(op.p50Ms).padStart(8)}  p95=${fmt(op.p95Ms).padStart(8)}  max=${fmt(op.maxMs).padStart(9)}`
  );
}

/** Renders the cross-transport comparison table plus per-transport backend breakdowns. */
export function formatReport(results: JourneyResult[]): string {
  const lines: string[] = [];
  lines.push("");
  lines.push("═".repeat(78));
  lines.push("  BeagleTerm connection performance — all transports");
  lines.push("═".repeat(78));
  lines.push("");
  lines.push(
    "  transport      connect      echo p50/p95      command p50/p95   samples"
  );
  lines.push("  " + "─".repeat(74));

  for (const r of results) {
    if (r.skipped) {
      lines.push(`  ${r.transport.padEnd(13)} SKIPPED — ${r.skipped}`);
      continue;
    }
    const echo = `${fmt(pct(r.echoMs, 0.5))}/${fmt(pct(r.echoMs, 0.95))} ms`;
    const cmd = `${fmt(pct(r.commandMs, 0.5))}/${fmt(pct(r.commandMs, 0.95))} ms`;
    lines.push(
      `  ${r.transport.padEnd(13)} ${(fmt(r.connectMs) + " ms").padEnd(12)} ${echo.padEnd(17)} ${cmd.padEnd(17)} ${r.echoMs.length}/${r.commandMs.length}`
    );
    if (r.note) lines.push(`  ${"".padEnd(13)} ⚠ ${r.note}`);
  }

  for (const r of results) {
    if (r.skipped) continue;

    lines.push("");
    lines.push(`  ── ${r.transport}: connection stages ──`);
    if (!r.connectSnapshot.backendEnabled) {
      lines.push("     backend perf was NOT armed — no backend spans were recorded");
    }
    const stages = r.connectSnapshot.backend.filter((o) => o.op.startsWith("connect."));
    if (stages.length === 0) {
      lines.push("     (none — the transport may have reused an already-open bridge)");
    }
    for (const op of stages) {
      lines.push(`     ${statLine(op)}`);
    }

    lines.push("");
    lines.push(`  ── ${r.transport}: slowest backend spans during typing/commands ──`);
    for (const op of r.snapshot.backend.slice(0, 12)) {
      lines.push(`     ${statLine(op)}`);
    }

    lines.push(`  ── ${r.transport}: slowest frontend spans ──`);
    if (!r.snapshot.frontendEnabled) {
      lines.push("     frontend perf was NOT armed");
    }
    for (const op of r.snapshot.frontend.slice(0, 10)) {
      lines.push(`     ${statLine(op)}`);
    }
  }

  lines.push("");
  lines.push("═".repeat(78));
  return lines.join("\n");
}
