// e2e: windows: drives WSL
import { test, expect, type Page } from "@playwright/test";
import { mkdirSync, writeFileSync, statSync } from "node:fs";
import { join, resolve } from "node:path";
import {
  gotoApp,
  gotoAppWithConnection,
  textarea,
  checkWslFixture,
  getDefaultWslDistro,
} from "../fixtures";
import { e2eTmpdir } from '../fixtures/temp';

/**
 * PTY throughput benchmark: what a flood of terminal output costs the page.
 *
 * Measures the frontend half of the output path (arrival → decode → xterm parse → paint) under the
 * kind of output that hurts: a long build log, `cat` of a big file, Claude Code streaming. Three
 * questions, per transport:
 *
 *  - **flood** — how fast N MB of coloured, Unicode-bearing lines go from first byte to fully
 *    parsed, and what the page's main thread suffered meanwhile (long tasks, frame gaps, heap).
 *  - **ctrl-c** — an endless flood, then Ctrl+C: how long until the screen is quiet, and how much
 *    was still delivered after the keypress. Without flow control the answer is "everything the
 *    daemon had already read", and the user watches it scroll past after asking it to stop.
 *
 * A MEASUREMENT, not a gate: it asserts only that each scenario ran to completion, and writes
 * `perf-pty-report.{txt,json}` here. Compare runs by hand; thresholds belong elsewhere once the
 * numbers are agreed.
 *
 *   BEAGLE_E2E_PERF=1 tman e2e1 tests/perf-pty-throughput.spec.ts --headed
 *
 * Skipped unless BEAGLE_E2E_PERF=1 (it would add ~4.5 min to every full run).
 *
 * `--headed`: a GPU-backed window, so the WebGL renderer measured is the one users get (headless
 * Chromium falls back to software GL) and requestAnimationFrame runs at display rate.
 *
 * Knobs: BEAGLE_PERF_FLOOD_MB (16), BEAGLE_PERF_REPS (3), BEAGLE_PERF_RENDERER (webgl | dom),
 * BEAGLE_PERF_TRANSPORTS (local,wsl).
 *
 * The page talks to a dev backend over WebSocket. The installed app uses Photino's native message
 * bridge instead, so delivery cost differs there; everything from arrival on is the same code.
 */

const FLOOD_MB = Number(process.env.BEAGLE_PERF_FLOOD_MB ?? 16);
const REPS = Number(process.env.BEAGLE_PERF_REPS ?? 3);
const RENDERER = (process.env.BEAGLE_PERF_RENDERER ?? "webgl") as "webgl" | "dom";
const TRANSPORTS = (process.env.BEAGLE_PERF_TRANSPORTS ?? "local,wsl").split(",").map((t) => t.trim());
/** Bytes of endless flood to let through before Ctrl+C: enough to fill every buffer on the path. */
const CTRL_C_AFTER_CHARS = 8 * 1024 * 1024;
const END_MARKER = "BEAGLE-PERF-END";

const active = ".desktop-content:not(.hidden) ";

// ── generators ─────────────────────────────────────────────────────────────────────────────

interface Fixture {
  /** Windows path with forward slashes (pwsh and the prompt's tokenizer both take it). */
  data: string;
  dataBytes: number;
  localScript: string;
  wslScript: string;
}

/** `C:/Users/x` → `/mnt/c/Users/x`: the distro reads the Windows file system through /mnt. */
const toWsl = (p: string) => p.replace(/^([A-Za-z]):/, (_, d: string) => `/mnt/${d.toLowerCase()}`);

/**
 * Lines shaped like the output that matters: SGR colour runs, a wide-ish Unicode glyph, box
 * drawing, and plain ASCII. Deterministic, so every run parses the same bytes.
 */
function buildFixture(): Fixture {
  const dir = join(e2eTmpdir(), "beagle-perf-pty").replace(/\\/g, "/");
  mkdirSync(dir, { recursive: true });
  const target = FLOOD_MB * 1024 * 1024;
  const parts: string[] = [];
  let size = 0;
  for (let i = 0; size < target; i++) {
    const n = String(i).padStart(7, "0");
    const line =
      i % 3 === 0
        ? `\x1b[32m●\x1b[0m \x1b[1mUpdate\x1b[0m(src/lib/module-${n}.ts) \x1b[2m⎿\x1b[0m Updated with 3 additions and 1 removal\r\n`
        : i % 3 === 1
          ? `    ${n} \x1b[38;5;244m│\x1b[0m \x1b[34mconst\x1b[0m value${n} = compute(\x1b[33m'${n}'\x1b[0m, options);\r\n`
          : `Some prose line ${n} that is long enough to look like a sentence from an agent's reply.\r\n`;
    parts.push(line);
    size += Buffer.byteLength(line);
  }
  parts.push(`${END_MARKER}\r\n`);
  const data = `${dir}/flood.txt`;
  writeFileSync(data, parts.join(""));

  const localScript = `${dir}/flood.ps1`;
  writeFileSync(
    localScript,
    [
      "param([string]$Path, [switch]$Loop)",
      "$out = [Console]::OpenStandardOutput()",
      "$bytes = [IO.File]::ReadAllBytes($Path)",
      "do { $out.Write($bytes, 0, $bytes.Length); $out.Flush() } while ($Loop)",
      "",
    ].join("\n")
  );

  // Copied into the distro first: reading /mnt/c over 9p is slow enough to be the bottleneck.
  const wslScript = `${dir}/flood.sh`;
  writeFileSync(
    wslScript,
    [
      "#!/bin/sh",
      'cp "$1" /tmp/beagle-perf-flood.txt',
      'if [ "$2" = loop ]; then while :; do cat /tmp/beagle-perf-flood.txt; done',
      "else cat /tmp/beagle-perf-flood.txt; fi",
      "",
    ].join("\n")
  );

  return { data, dataBytes: statSync(data).size, localScript, wslScript };
}

function floodCommand(transport: string, fx: Fixture, loop: boolean): string {
  if (transport === "local") {
    return `/x pwsh -NoProfile -File ${fx.localScript} -Path ${fx.data}${loop ? " -Loop" : ""}`;
  }
  return `/x sh ${toWsl(fx.wslScript)} ${toWsl(fx.data)}${loop ? " loop" : ""}`;
}

// ── in-page instrumentation ────────────────────────────────────────────────────────────────

/**
 * Installed before the app loads. Counts process output where it ARRIVES (our message listener is
 * added in the socket's constructor, so it runs before the app's `onmessage`), and, while armed,
 * records long tasks, frame-to-frame gaps and heap. Identical for every run, so its own small cost
 * cancels out of a before/after comparison.
 */
function instrument(renderer: "webgl" | "dom") {
  const w = window as any;
  w.__beagleGpuTerminals = renderer === "webgl";
  const b = (w.__ptyBench = {
    armed: false,
    frames: 0,
    chars: 0,
    firstAt: 0,
    lastAt: 0,
    exitedAt: 0,
    /** Last time the watched terminal finished a parse slice (term.onWriteParsed). */
    parsedAt: 0,
    /** When the bulk began (64K chars in): the command echo and interpreter startup come first. */
    bulkAt: 0,
    longTasks: [] as Array<[number, number]>,
    gaps: [] as number[],
    heapBase: 0,
    heapPeak: 0,
  });
  const Native = window.WebSocket;
  class BenchSocket extends Native {
    constructor(url: string | URL, protocols?: string | string[]) {
      super(url, protocols);
      this.addEventListener("message", (e: MessageEvent) => {
        const d = e.data;
        if (!b.armed || typeof d !== "string") return;
        if (d.lastIndexOf('"process:output"', 64) !== -1) {
          const now = performance.now();
          if (!b.firstAt) b.firstAt = now;
          b.lastAt = now;
          b.frames++;
          b.chars += d.length;
          if (!b.bulkAt && b.chars > 65_536) b.bulkAt = now;
        } else if (d.lastIndexOf('"process:exited"', 64) !== -1) {
          b.exitedAt = performance.now();
        }
      });
    }
  }
  w.WebSocket = BenchSocket;
  try {
    new PerformanceObserver((list) => {
      if (!b.armed) return;
      for (const e of list.getEntries()) b.longTasks.push([e.startTime, e.duration]);
    }).observe({ type: "longtask" });
  } catch {
    /* no longtask support: reported as zero */
  }
  let prev = 0;
  const heap = () => (performance as any).memory?.usedJSHeapSize ?? 0;
  const frame = (t: number) => {
    if (b.armed) {
      if (prev) b.gaps.push(t - prev);
      const h = heap();
      if (h > b.heapPeak) b.heapPeak = h;
    }
    prev = t;
    requestAnimationFrame(frame);
  };
  requestAnimationFrame(frame);
  w.__ptyBenchArm = () => {
    Object.assign(b, { frames: 0, chars: 0, firstAt: 0, lastAt: 0, exitedAt: 0, parsedAt: 0, bulkAt: 0, longTasks: [], gaps: [] });
    b.heapBase = heap();
    b.heapPeak = b.heapBase;
    prev = 0;
    b.armed = true;
    return performance.now();
  };
}

/** The newest terminal block's xterm, via the dev-only `__beagleXterm` handle. */
/** Parked blocks (dock, background tabs) stay mounted and hidden; never measure one of those. */
const BLOCK = `${active}.exec-slot:not(.parked) .inline-pty`;
const NEWEST_XTERM = `${BLOCK} .xterm`;

async function newestBlockCount(page: Page): Promise<number> {
  return page.locator(BLOCK).count();
}

/** Resolves when everything written to the newest terminal so far has been parsed. */
async function drained(page: Page): Promise<number> {
  return page.evaluate(
    (sel) =>
      new Promise<number>((resolveDrain) => {
        const all = document.querySelectorAll(sel);
        const term = (all[all.length - 1] as any)?.__beagleXterm;
        if (!term) return resolveDrain(performance.now());
        term.write("", () => resolveDrain(performance.now()));
      }),
    NEWEST_XTERM
  );
}

async function newestTail(page: Page): Promise<string> {
  return page.evaluate((sel) => {
    const all = document.querySelectorAll(sel);
    const term = (all[all.length - 1] as any)?.__beagleXterm;
    if (!term) return "";
    const buf = term.buffer.active;
    const out: string[] = [];
    for (let i = Math.max(0, buf.length - 6); i < buf.length; i++) {
      out.push(buf.getLine(i)?.translateToString(true) ?? "");
    }
    return out.join("\n");
  }, NEWEST_XTERM);
}

async function rendererInUse(page: Page): Promise<string> {
  return page.evaluate((sel) => {
    const all = document.querySelectorAll(sel);
    const el = all[all.length - 1] as HTMLElement | undefined;
    if (!el) return "none";
    return el.querySelector("canvas") ? "webgl" : "dom";
  }, NEWEST_XTERM);
}

interface PageStats {
  frames: number;
  chars: number;
  firstAt: number;
  lastAt: number;
  exitedAt: number;
  parsedAt: number;
  bulkAt: number;
  longTasks: Array<[number, number]>;
  gaps: number[];
  heapBase: number;
  heapPeak: number;
}

async function readStats(page: Page): Promise<PageStats> {
  return page.evaluate(() => {
    const b = (window as any).__ptyBench;
    b.armed = false;
    return JSON.parse(JSON.stringify(b));
  });
}

async function submit(page: Page, command: string): Promise<{ submittedAt: number; blocksBefore: number }> {
  const blocksBefore = await newestBlockCount(page);
  await textarea(page).fill(command);
  const submittedAt = await page.evaluate(() => (window as any).__ptyBenchArm());
  await textarea(page).press("Enter");
  await expect(page.locator(BLOCK)).toHaveCount(blocksBefore + 1, { timeout: 30_000 });
  // "Parsed" is when xterm last finished a slice, not when the block shows "exited": that also
  // counts the exit notification and the exit-shrink, which are not throughput.
  await expect
    .poll(
      () =>
        page.evaluate((sel) => {
          const all = document.querySelectorAll(sel);
          const term = (all[all.length - 1] as any)?.__beagleXterm;
          if (!term) return false;
          const b = (window as any).__ptyBench;
          term.onWriteParsed(() => (b.parsedAt = performance.now()));
          return true;
        }, NEWEST_XTERM),
      { timeout: 30_000 }
    )
    .toBe(true);
  return { submittedAt, blocksBefore };
}

async function waitExited(page: Page, timeout: number): Promise<void> {
  await expect(page.locator(BLOCK).last()).toHaveClass(/\bexited\b/, { timeout });
}

// ── statistics ────────────────────────────────────────────────────────────────────────────

const pct = (xs: number[], p: number) => {
  if (xs.length === 0) return 0;
  const s = [...xs].sort((a, b) => a - b);
  return s[Math.min(s.length - 1, Math.floor((p / 100) * s.length))];
};
const median = (xs: number[]) => pct(xs, 50);
const mb = (bytes: number) => bytes / (1024 * 1024);
/** Base64 in JSON: payload chars × ¾ is the byte count, near enough for a rate. */
const charsToBytes = (chars: number) => chars * 0.75;

function mainThread(stats: PageStats, from: number, to: number) {
  const tasks = stats.longTasks.filter(([start]) => start >= from && start <= to);
  return {
    longTaskCount: tasks.length,
    longTaskTotalMs: tasks.reduce((sum, [, d]) => sum + d, 0),
    longTaskMaxMs: tasks.reduce((max, [, d]) => Math.max(max, d), 0),
    frameP95Ms: pct(stats.gaps, 95),
    frameMaxMs: pct(stats.gaps, 100),
    framesOver50: stats.gaps.filter((g) => g > 50).length,
    heapPeakMb: mb(stats.heapPeak - stats.heapBase),
  };
}

interface FloodRun {
  firstByteMs: number;
  arrivalMbps: number;
  parsedMbps: number;
  drainLagMs: number;
  /** Last output frame → process:exited frame (exit delivery, not parsing). */
  exitLagMs: number;
  /** Bytes that actually crossed the wire: ConPTY rewrites the stream, so local can exceed the fixture. */
  wireMb: number;
  longTaskCount: number;
  longTaskTotalMs: number;
  longTaskMaxMs: number;
  frameP95Ms: number;
  frameMaxMs: number;
  framesOver50: number;
  heapPeakMb: number;
}

interface CtrlCRun {
  ctrlCToLastByteMs: number;
  ctrlCToQuietMs: number;
  mbAfterCtrlC: number;
  /** Ctrl+C presses it took to stop the program (1 is right; more means one was lost). */
  presses: number;
  longTaskMaxMs: number;
  frameMaxMs: number;
}

interface Row {
  transport: string;
  renderer: string;
  flood: FloodRun[];
  ctrlC: CtrlCRun[];
  skipped?: string;
  /** Frames the page received over the whole test, by message type (the wire's composition). */
  wireFrames?: Record<string, { n: number; bytes: number }>;
  /** Frames the page sent, by message type (acks, input). */
  sentFrames?: Record<string, { n: number; bytes: number }>;
}

// ── scenarios ─────────────────────────────────────────────────────────────────────────────

/**
 * BEAGLE_PERF_PROFILE=1: a CPU profile of the page across the first flood of each transport, as
 * `perf-pty-<transport>.cpuprofile` (open it in DevTools' Performance panel) plus the top self-time
 * functions in the report. The answer to "where did the main thread go", before guessing.
 */
const PROFILE = process.env.BEAGLE_PERF_PROFILE === "1";
const profiles: string[] = [];

interface ProfileNode {
  id: number;
  callFrame: { functionName: string; url: string; lineNumber: number };
}

function topSelfTime(profile: { nodes: ProfileNode[]; samples: number[]; timeDeltas: number[] }, n = 20): string[] {
  const byId = new Map(profile.nodes.map((node) => [node.id, node]));
  const self = new Map<string, number>();
  let total = 0;
  profile.samples.forEach((id, i) => {
    const dt = (profile.timeDeltas[i] ?? 0) / 1000;
    total += dt;
    const f = byId.get(id)!.callFrame;
    const file = f.url.split("/").pop()?.split("?")[0] ?? "";
    const key = `${f.functionName || "(anonymous)"}  ${file}:${f.lineNumber + 1}`;
    self.set(key, (self.get(key) ?? 0) + dt);
  });
  return [...self.entries()]
    .sort((a, b) => b[1] - a[1])
    .slice(0, n)
    .map(([key, ms]) => `${ms.toFixed(0).padStart(7)}ms ${((ms / total) * 100).toFixed(1).padStart(5)}%  ${key}`);
}

async function floodOnce(page: Page, transport: string, fx: Fixture, profile = false): Promise<FloodRun> {
  const cdp = profile ? await page.context().newCDPSession(page) : undefined;
  if (cdp) {
    await cdp.send("Profiler.enable");
    await cdp.send("Profiler.setSamplingInterval", { interval: 200 });
    await cdp.send("Profiler.start");
  }
  const { submittedAt } = await submit(page, floodCommand(transport, fx, false));
  await waitExited(page, 300_000);
  const drainedAt = await drained(page);
  if (cdp) {
    const { profile: cpu } = await cdp.send("Profiler.stop");
    writeFileSync(resolve(`perf-pty-${transport}.cpuprofile`), JSON.stringify(cpu));
    profiles.push(`top self time, ${transport} flood:`, ...topSelfTime(cpu as never), "");
    await cdp.detach();
  }
  const stats = await readStats(page);
  expect(await newestTail(page), "the whole flood reached the terminal").toContain(END_MARKER);

  const parsedAt = stats.parsedAt || drainedAt;
  const bulkAt = stats.bulkAt || stats.firstAt;
  const span = Math.max(1, parsedAt - bulkAt);
  return {
    firstByteMs: stats.firstAt - submittedAt,
    arrivalMbps: mb(fx.dataBytes) / (Math.max(1, stats.lastAt - bulkAt) / 1000),
    parsedMbps: mb(fx.dataBytes) / (span / 1000),
    drainLagMs: parsedAt - stats.lastAt,
    exitLagMs: (stats.exitedAt || drainedAt) - stats.lastAt,
    wireMb: mb(charsToBytes(stats.chars)),
    ...mainThread(stats, stats.firstAt, parsedAt),
  };
}

async function ctrlCOnce(page: Page, transport: string, fx: Fixture, row: Row): Promise<CtrlCRun> {
  await submit(page, floodCommand(transport, fx, true));
  await expect
    .poll(() => page.evaluate(() => (window as any).__ptyBench.chars), { timeout: 120_000 })
    .toBeGreaterThan(CTRL_C_AFTER_CHARS);
  // Read while it runs: an exited block hands its WebGL context back (gpu-renderer.ts).
  if (row.renderer === "?") row.renderer = await rendererInUse(page);

  const charsBefore = await page.evaluate((sel) => {
    const all = document.querySelectorAll(sel);
    const el = all[all.length - 1] as HTMLElement;
    (el.querySelector(".xterm-helper-textarea") as HTMLElement).focus();
    return (window as any).__ptyBench.chars as number;
  }, NEWEST_XTERM);
  const ctrlCAt = await page.evaluate(() => performance.now());
  // A Ctrl+C that does not stop the program is a finding, not a harness failure: press again and
  // count. Each press waits long enough for any backlog in flight to drain.
  let presses = 0;
  for (;;) {
    presses++;
    await page.keyboard.press("Control+c");
    try {
      await waitExited(page, 30_000);
      break;
    } catch (err) {
      if (presses >= 3) throw err;
    }
  }
  const drainedAt = await drained(page);
  const stats = await readStats(page);
  const quietAt = stats.parsedAt || drainedAt;
  return {
    ctrlCToLastByteMs: stats.lastAt - ctrlCAt,
    ctrlCToQuietMs: quietAt - ctrlCAt,
    mbAfterCtrlC: mb(charsToBytes(stats.chars - charsBefore)),
    presses,
    longTaskMaxMs: mainThread(stats, stats.firstAt, quietAt).longTaskMaxMs,
    frameMaxMs: mainThread(stats, stats.firstAt, quietAt).frameMaxMs,
  };
}

// ── report ────────────────────────────────────────────────────────────────────────────────

function summarize<T extends object>(runs: T[]): Record<keyof T, number> {
  const out = {} as Record<keyof T, number>;
  if (runs.length === 0) return out;
  for (const key of Object.keys(runs[0]) as Array<keyof T>) {
    out[key] = median(runs.map((r) => r[key] as unknown as number));
  }
  return out;
}

function formatReport(rows: Row[], fx: Fixture): string {
  const f = (n: number | undefined, d = 0) => (n === undefined ? "—" : n.toFixed(d));
  const lines = [
    `PTY throughput — ${new Date().toISOString()}`,
    `flood ${mb(fx.dataBytes).toFixed(1)} MB, ${REPS} reps (medians), renderer requested: ${RENDERER}`,
    "",
    "flood         first-byte  arrive  parsed  drain-lag  exit-lag   wire  longtasks(n/total/max)  frame p95/max  >50ms  heap",
  ];
  for (const r of rows) {
    if (r.skipped) {
      lines.push(`${r.transport.padEnd(6)} skipped: ${r.skipped}`);
      continue;
    }
    const s = summarize(r.flood);
    lines.push(
      `${`${r.transport}/${r.renderer}`.padEnd(13)} ${f(s.firstByteMs).padStart(7)}ms ${f(s.arrivalMbps, 1).padStart(5)}MB/s ${f(s.parsedMbps, 1).padStart(5)}MB/s ${f(s.drainLagMs).padStart(7)}ms ${f(s.exitLagMs).padStart(7)}ms ${f(s.wireMb, 1).padStart(5)}MB  ` +
        `${f(s.longTaskCount)}/${f(s.longTaskTotalMs)}/${f(s.longTaskMaxMs)}ms`.padEnd(24) +
        `${f(s.frameP95Ms)}/${f(s.frameMaxMs)}ms`.padStart(13) +
        `${f(s.framesOver50)}`.padStart(7) +
        `${f(s.heapPeakMb, 1)}MB`.padStart(9)
    );
  }
  lines.push("", "ctrl-c        ^C→last byte  ^C→quiet  MB after ^C  longtask max  frame max  presses(max)");
  for (const r of rows) {
    if (r.skipped) continue;
    const s = summarize(r.ctrlC);
    lines.push(
      `${`${r.transport}/${r.renderer}`.padEnd(13)} ${f(s.ctrlCToLastByteMs).padStart(10)}ms ${f(s.ctrlCToQuietMs).padStart(7)}ms ` +
        `${f(s.mbAfterCtrlC, 1).padStart(10)}  ${f(s.longTaskMaxMs).padStart(10)}ms ${f(s.frameMaxMs).padStart(8)}ms` +
        `${String(Math.max(...r.ctrlC.map((c) => c.presses))).padStart(13)}`
    );
  }
  for (const r of rows) {
    if (!r.wireFrames) continue;
    const top = Object.entries(r.wireFrames).sort((a, b) => b[1].n - a[1].n).slice(0, 8);
    lines.push("", `frames received, ${r.transport} (whole test, by count):`);
    for (const [type, { n, bytes }] of top) lines.push(`  ${String(n).padStart(8)}  ${mb(bytes).toFixed(1).padStart(7)}MB  ${type}`);
    const sent = Object.entries(r.sentFrames ?? {}).sort((a, b) => b[1].n - a[1].n).slice(0, 5);
    lines.push(`frames sent, ${r.transport}:`);
    for (const [type, { n }] of sent) lines.push(`  ${String(n).padStart(8)}  ${type}`);
  }
  if (profiles.length > 0) lines.push("", ...profiles);
  return lines.join("\n");
}

// ── the run ───────────────────────────────────────────────────────────────────────────────

test.describe("PTY throughput", () => {
  // Opt-in: a measurement, not a gate, and the longest spec in the suite (~4.5 min, 191s for the
  // local case alone). A full run would pay that every time for numbers nobody compares.
  test.skip(
    process.env.BEAGLE_E2E_PERF !== "1",
    "throughput benchmark is opt-in: set BEAGLE_E2E_PERF=1 to run it",
  );
  test.setTimeout(1_800_000);
  const rows: Row[] = [];
  let fx: Fixture;

  test.beforeAll(() => {
    fx = buildFixture();
  });

  test.afterAll(() => {
    const report = formatReport(rows, fx);
    // eslint-disable-next-line no-console
    console.log(`\n${report}\n`);
    writeFileSync(resolve("perf-pty-report.txt"), `${report}\n`);
    writeFileSync(
      resolve("perf-pty-report.json"),
      JSON.stringify({ at: new Date().toISOString(), floodBytes: fx.dataBytes, reps: REPS, renderer: RENDERER, rows }, null, 2)
    );
  });

  async function measure(page: Page, transport: string, open: () => Promise<void>) {
    await page.addInitScript(instrument, RENDERER);
    // What the page is asked to swallow, by type: a flood that overflows the backend's per-client
    // queue (WebSocketTransport disconnects the page) is a frame-count problem as often as a
    // byte problem, and only the wire says which messages make up the count.
    const wireFrames: Record<string, { n: number; bytes: number }> = {};
    const sentFrames: Record<string, { n: number; bytes: number }> = {};
    const tally = (into: typeof wireFrames) => ({ payload }: { payload: string | Buffer }) => {
      const text = typeof payload === "string" ? payload : payload.toString("utf8");
      const type = /"type"\s*:\s*"([^"]+)"/.exec(text.slice(0, 200))?.[1] ?? "?";
      const slot = (into[type] ??= { n: 0, bytes: 0 });
      slot.n++;
      slot.bytes += text.length;
    };
    page.on("websocket", (ws) => {
      ws.on("framereceived", tally(wireFrames));
      ws.on("framesent", tally(sentFrames));
    });
    await open();
    const row: Row = { transport, renderer: "?", flood: [], ctrlC: [], wireFrames, sentFrames };
    rows.push(row);
    for (let i = 0; i < REPS; i++) row.flood.push(await floodOnce(page, transport, fx, PROFILE && i === 0));
    for (let i = 0; i < REPS; i++) row.ctrlC.push(await ctrlCOnce(page, transport, fx, row));
  }

  test("local", async ({ page }) => {
    test.skip(!TRANSPORTS.includes("local"), "not in BEAGLE_PERF_TRANSPORTS");
    await measure(page, "local", () => gotoApp(page));
  });

  test("wsl", async ({ page }) => {
    test.skip(!TRANSPORTS.includes("wsl"), "not in BEAGLE_PERF_TRANSPORTS");
    const distro = (await checkWslFixture()) ? await getDefaultWslDistro() : null;
    if (!distro) {
      rows.push({ transport: "wsl", renderer: "-", flood: [], ctrlC: [], skipped: "no WSL distro" });
      test.skip(true, "no WSL distro");
      return;
    }
    await measure(page, "wsl", () => gotoAppWithConnection(page, `wsl://${distro}`));
  });
});
